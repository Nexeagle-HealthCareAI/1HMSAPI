using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Exceptions;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    // Tests for behaviour that was built in the appointment standardisation work but had no automated test
    // (see the workbook "Edit patient Appointment details.xlsx", rows with Automated test = None).
    [TestFixture]
    public class AppointmentCoverageGapTests
    {
        private AppDbContext _context = null!;
        private RegisterAppointmentHandler _handler = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _handler = new RegisterAppointmentHandler(_context, new Mock<ISmsService>().Object, new Mock<IWhatsAppMessagingService>().Object,
                new Mock<IEmailService>().Object, new Mock<IMediator>().Object, new MemoryCache(new MemoryCacheOptions()), UsageLimitTestHelper.AlwaysAllow());
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private static DateTime Day(int daysAhead) => DateTime.Today.AddDays(daysAhead);

        private record Visit(User User, Doctor Doctor, Guid HospitalId, Guid ApptId, string PatientId);

        private async Task<Visit> BookAsync(DateTime? start = null, string name = "Aarav Sharma", string mobile = "9000000001", short age = 8, string sex = "Male",
            User? user = null, Doctor? doctor = null, Guid? hospital = null)
        {
            user ??= TestDataFactory.SeedUser(_context);
            doctor ??= TestDataFactory.SeedDoctor(_context, user);
            var hospitalId = hospital ?? Guid.NewGuid();
            if (hospital is null)
            {
                _context.Hospitals.Add(new Hospital { HospitalID = hospitalId, Name = "Hosp", Email = "e@m.com", Type = "General", RegistrationNumber = "REG100", Contact = "1234567890", Location = "Test Location", City = "Test City", State = "Test State", Country = "Test Country", Pincode = "123456", CreatedByUserID = Guid.NewGuid() });
                _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = hospitalId, UserID = user.UserID });
                await _context.SaveChangesAsync();
            }
            var s = start ?? Day(2).AddHours(10);
            var response = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = user.UserID, DoctorId = doctor.DoctorID, HospitalId = hospitalId,
                ApptDate = s.Date, StartAt = s,
                Patient = new Patient { FullName = name, Mobile = mobile, Age = age, AgeUnit = "Y", Sex = sex },
                AllocateToken = true,
            }, CancellationToken.None);
            return new Visit(user, doctor, hospitalId, response.AppointmentId!.Value, response.PatientId!);
        }

        private Task<RegisterAppointmentResponseModel> EditAsync(Visit v, Guid? caller, string name, short age, string sex, string? reason = null, bool idSeen = false,
            string? patientIdSent = null, string? visitReason = null, DateTime? date = null)
            => _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.ApptId, UserId = caller ?? v.User.UserID, DoctorId = v.Doctor.DoctorID, HospitalId = v.HospitalId,
                ApptDate = date ?? Day(2),
                Reason = visitReason,
                Patient = new Patient { PatientId = patientIdSent ?? v.PatientId, FullName = name, Mobile = "9000000001", Age = age, AgeUnit = "Y", Sex = sex },
                PatientChangeReason = reason, PatientChangeIdentityDocumentSeen = idSeen,
            }, CancellationToken.None);

        private Task<RegisterAppointmentResponseModel> MoveAsync(Visit v, DateTime date, DateTime? start = null)
            => _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.ApptId, UserId = v.User.UserID, DoctorId = v.Doctor.DoctorID, HospitalId = v.HospitalId,
                ApptDate = date, StartAt = start,
            }, CancellationToken.None);

        // ---- P-24, P-25: the reason rules on the server ----

        [Test]
        public async Task OneMajorChange_WithAReasonOfFourLetters_IsRefused_AndFiveLettersAreEnough()
        {
            var v = await BookAsync();
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "Aarav Sharma", 8, "Female", reason: "wxyz"));
            Assert.That(ex!.Code, Is.EqualTo("REASON_REQUIRED"));
            Assert.That((await _context.PatientRegistrations.AsNoTracking().SingleAsync(p => p.PatientId == v.PatientId)).Sex, Is.EqualTo("Male"));

            await EditAsync(v, null, "Aarav Sharma", 8, "Female", reason: "wxyza");
            Assert.That((await _context.PatientRegistrations.AsNoTracking().SingleAsync(p => p.PatientId == v.PatientId)).Sex, Is.EqualTo("Female"));
        }

        [Test]
        public async Task AReasonLongerThan500Characters_IsSaved_ButStoredCutTo500()
        {
            var v = await BookAsync();
            await EditAsync(v, null, "Aarav Sharma", 8, "Female", reason: new string('r', 600));
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Reason, Has.Length.EqualTo(500));
        }

        // ---- P-30: who may confirm a two-change correction (pins what is built today) ----

        [Test]
        public async Task TwoMajorChanges_ByAUserWithAnotherRoleInTheHospital_AreSaved_BecauseAnyStaffRowCounts()
        {
            var v = await BookAsync(name: "Aarav Sharma", age: 8);
            var nurse = TestDataFactory.SeedUser(_context);
            var role = new Role { RoleID = Guid.NewGuid(), HospitalID = v.HospitalId, RoleName = "Nurse" };
            _context.Roles.Add(role);
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = v.HospitalId, UserID = nurse.UserID });
            _context.UserRoles.Add(new UserRole { UserID = nurse.UserID, RoleID = role.RoleID });
            await _context.SaveChangesAsync();

            // Name of another person and a different gender: two major changes.
            await EditAsync(v, nurse.UserID, "Riya Verma", 8, "Female", reason: "Wrong patient booked at the counter", idSeen: true);

            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Severity, Is.EqualTo("approved"));
            Assert.That(log.ApprovedBy, Is.EqualTo(nurse.UserID));
        }

        // ---- B-04: a merged patient is not picked ----

        [Test]
        public async Task Booking_ForAPatientThatWasMergedIntoAnother_DoesNotUseThatRecord()
        {
            var first = await BookAsync(name: "Aarav Sharma");
            var merged = await _context.PatientRegistrations.SingleAsync(p => p.PatientId == first.PatientId);
            merged.MergedIntoPatientId = "PTID99999999";
            await _context.SaveChangesAsync();

            var response = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = first.User.UserID, DoctorId = first.Doctor.DoctorID, HospitalId = first.HospitalId,
                ApptDate = Day(3).Date, StartAt = Day(3).AddHours(10),
                Patient = new Patient { PatientId = first.PatientId, FullName = "Kabir Singh", Mobile = "9111111111", Age = 30, AgeUnit = "Y", Sex = "Male" },
                AllocateToken = true,
            }, CancellationToken.None);

            Assert.That(response.PatientId, Is.Not.EqualTo(first.PatientId));
            var old = await _context.PatientRegistrations.AsNoTracking().SingleAsync(p => p.PatientId == first.PatientId);
            Assert.That(old.FullName, Is.EqualTo("Aarav Sharma"));
            Assert.That(await _context.PatientDetailChangeLogs.AnyAsync(l => l.Source == "appointment-booking"), Is.False);
        }

        // ---- S0-07: a same-day edit that is not a move keeps the token ----

        [Test]
        public async Task EditingTheReasonOnTheSameDay_KeepsTheTokenNumber()
        {
            var v = await BookAsync();
            var before = await _context.AppointmentTokens.AsNoTracking().SingleAsync(t => t.ApptId == v.ApptId);

            await EditAsync(v, null, "Aarav Sharma", 8, "Male", visitReason: "Follow up for the cough");

            var after = await _context.AppointmentTokens.AsNoTracking().SingleAsync(t => t.ApptId == v.ApptId);
            Assert.That(after.TokenNo, Is.EqualTo(before.TokenNo));
            Assert.That(after.TokenDate, Is.EqualTo(before.TokenDate));
        }

        // ---- S0-09: the fee type of an update is judged on the visit's own patient ----

        [Test]
        public async Task EditingAFreeFollowUp_WithANewSpellingAndAMadeUpId_StaysAFreeFollowUp()
        {
            var first = await BookAsync(Day(2).AddHours(10), "Meera Sharma", age: 30, sex: "Female");
            _context.DoctorFees.Add(new DoctorFee { DoctorFeeId = Guid.NewGuid(), HospitalId = first.HospitalId, DoctorId = first.Doctor.DoctorID, FeeType = "OPD_CONSULT", Amount = 600, FreeFollowUpDays = 5, IsActive = true });
            await _context.SaveChangesAsync();
            var second = await BookAsync(Day(4).AddHours(10), "Meera Sharma", age: 30, sex: "Female", user: first.User, doctor: first.Doctor, hospital: first.HospitalId);
            Assert.That((await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == second.ApptId)).AppointmentType, Is.EqualTo(AppConstants.AppointmentType_OldNoFee));

            // An older screen sends a made-up id after the name is retyped. A title added is a plain correction.
            await EditAsync(second, null, "Mrs Meera Sharma", 30, "Female", patientIdSent: "PTID00000001", date: Day(4));

            var type = (await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == second.ApptId)).AppointmentType;
            Assert.That(type, Is.EqualTo(AppConstants.AppointmentType_OldNoFee));
        }

        // ---- M-14: a time outside the doctor's shift overrides gets a heads-up ----

        [Test]
        public async Task Move_ToATimeOutsideTheShiftOverride_IsSaved_WithAWarning_AndInsideTheShiftHasNone()
        {
            var v = await BookAsync();
            _context.DoctorShiftOverrides.Add(new DoctorShiftOverride
            {
                OverrideID = Guid.NewGuid(), DoctorID = v.Doctor.DoctorID, HospitalId = v.HospitalId, ShiftName = "Morning",
                StartTime = TimeSpan.FromHours(9), EndTime = TimeSpan.FromHours(12), SlotDurationInMinutes = 15,
                StartDate = Day(5).Date, EndDate = Day(5).Date,
            });
            await _context.SaveChangesAsync();

            var outside = await MoveAsync(v, Day(5).Date, Day(5).AddHours(15));
            Assert.That(outside.Warnings.Select(w => w.Code), Does.Contain("OUTSIDE_SHIFT"));

            var inside = await MoveAsync(v, Day(5).Date, Day(5).AddHours(10));
            Assert.That(inside.Warnings.Select(w => w.Code), Does.Not.Contain("OUTSIDE_SHIFT"));
        }

        // ---- F-04: only a date move gives a fee note ----

        [Test]
        public async Task ATimeOnlyChange_AndANewBooking_GiveNoFeeNote()
        {
            var first = await BookAsync(Day(2).AddHours(10), "Meera Sharma", age: 30, sex: "Female");
            _context.DoctorFees.Add(new DoctorFee { DoctorFeeId = Guid.NewGuid(), HospitalId = first.HospitalId, DoctorId = first.Doctor.DoctorID, FeeType = "OPD_CONSULT", Amount = 600, FreeFollowUpDays = 5, IsActive = true });
            await _context.SaveChangesAsync();

            // A new booking inside the free window is a free follow-up from the start: no note.
            var newBooking = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = first.User.UserID, DoctorId = first.Doctor.DoctorID, HospitalId = first.HospitalId,
                ApptDate = Day(4).Date, StartAt = Day(4).AddHours(10),
                Patient = new Patient { FullName = "Meera Sharma", Mobile = "9000000001", Age = 30, AgeUnit = "Y", Sex = "Female" },
                AllocateToken = true,
            }, CancellationToken.None);
            Assert.That(newBooking.Warnings.Select(w => w.Code), Does.Not.Contain("FEE_BECAME_FREE").And.Not.Contain("FEE_NOW_APPLIES"));

            // Moving the time on the same day does not change the date, so there is no fee note either.
            var timeOnly = await MoveAsync(new Visit(first.User, first.Doctor, first.HospitalId, newBooking.AppointmentId!.Value, newBooking.PatientId!), Day(4).Date, Day(4).AddHours(11));
            Assert.That(timeOnly.Warnings.Select(w => w.Code), Does.Not.Contain("FEE_BECAME_FREE").And.Not.Contain("FEE_NOW_APPLIES"));
        }

        // ---- BD-05: the board row of a cancelled, refunded visit ----

        [Test]
        public async Task TheBoard_ShowsAPaidVisitAsPaid_AndARefundedOneAsNotPaid()
        {
            var v = await BookAsync();
            var encounter = new Encounter { EncounterId = Guid.NewGuid(), HospitalId = v.HospitalId, PatientId = v.PatientId, SourceType = "Appointments", SourceId = v.ApptId, EncounterTypeCode = "OPD", StatusCode = "OPEN" };
            _context.Encounter.Add(encounter);
            var charge = new BillingChargeEvent { ChargeEventId = Guid.NewGuid(), HospitalId = v.HospitalId, EncounterId = encounter.EncounterId, CategoryCode = "CONSULT", DisplayName = "Consultation", Qty = 1, UnitPrice = 600, NetAmount = 600, StatusCode = "POSTED" };
            _context.BillingChargeEvent.Add(charge);
            _context.BillingPayment.Add(new BillingPayment { PaymentId = Guid.NewGuid(), HospitalId = v.HospitalId, EncounterId = encounter.EncounterId, PatientId = v.PatientId, PaymentType = "PAYMENT", PaymentMode = "CASH", Amount = 600, ReceiptNo = "R1", PaidAt = DateTime.UtcNow.AddMinutes(-10) });
            await _context.SaveChangesAsync();

            var board = new GetPatientAppointmentDetailsHandler(_context);
            var request = new GetPatientAppointmentDetailsRequestModel { HospitalId = v.HospitalId };

            var paid = (await board.Handle(request, CancellationToken.None)).Items.Single(a => a.AppointmentId == v.ApptId);
            Assert.That(paid.ConsultPaid, Is.True);

            // The visit is cancelled: the money goes back and the line is voided.
            _context.BillingPayment.Add(new BillingPayment { PaymentId = Guid.NewGuid(), HospitalId = v.HospitalId, EncounterId = encounter.EncounterId, PatientId = v.PatientId, PaymentType = "REFUND", PaymentMode = "CASH", Amount = 600, ReceiptNo = "R2", PaidAt = DateTime.UtcNow.AddMinutes(-5) });
            var line = await _context.BillingChargeEvent.SingleAsync(c => c.ChargeEventId == charge.ChargeEventId);
            line.StatusCode = BillingConstants.ChargeEventStatus.Void;
            await _context.SaveChangesAsync();

            var refunded = (await board.Handle(request, CancellationToken.None)).Items.Single(a => a.AppointmentId == v.ApptId);
            Assert.That(refunded.ConsultPaid, Is.False);
        }
    }
}
