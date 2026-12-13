using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Exceptions;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services.Interfaces;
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
    // Appointment standardisation step 1: correcting the patient on an appointment Edit. A plain correction is saved and logged,
    // one major change needs a reason, two or more need an admin, and an ABHA patient's name, age and gender are locked.
    [TestFixture]
    public class PatientDetailChangeEditTests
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

        private async Task<(User user, Doctor doctor, Guid hospitalId, Guid apptId, string patientId)> BookAsync(string name = "Aarav Sharma", short age = 8, string sex = "Male")
        {
            var user = TestDataFactory.SeedUser(_context);
            var doctor = TestDataFactory.SeedDoctor(_context, user);
            var hospitalId = Guid.NewGuid();
            _context.Hospitals.Add(new Hospital { HospitalID = hospitalId, Name = "Hosp", Email = "e@m.com", Type = "General", RegistrationNumber = "REG100", Contact = "1234567890", Location = "Test Location", City = "Test City", State = "Test State", Country = "Test Country", Pincode = "123456", CreatedByUserID = Guid.NewGuid() });
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = hospitalId, UserID = user.UserID });
            await _context.SaveChangesAsync();
            var response = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = user.UserID, DoctorId = doctor.DoctorID, HospitalId = hospitalId,
                ApptDate = DateTime.Today.AddDays(1), StartAt = DateTime.Today.AddDays(1).AddHours(10),
                Patient = new Patient { FullName = name, Mobile = "9000000001", Age = age, AgeUnit = "Y", Sex = sex },
                AllocateToken = true,
            }, CancellationToken.None);
            return (user, doctor, hospitalId, response.AppointmentId!.Value, response.PatientId!);
        }

        private Task EditAsync((User user, Doctor doctor, Guid hospitalId, Guid apptId, string patientId) v, Guid? caller, string name, short age, string sex,
            string? reason = null, bool idSeen = false, string mobile = "9000000001")
            => _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.apptId, UserId = caller ?? v.user.UserID, DoctorId = v.doctor.DoctorID, HospitalId = v.hospitalId,
                ApptDate = DateTime.Today.AddDays(1),
                Patient = new Patient { PatientId = v.patientId, FullName = name, Mobile = mobile, Age = age, AgeUnit = "Y", Sex = sex },
                PatientChangeReason = reason, PatientChangeIdentityDocumentSeen = idSeen,
            }, CancellationToken.None);

        private Guid MakeAdmin(Guid hospitalId)
        {
            var admin = TestDataFactory.SeedUser(_context);
            var role = new Role { RoleID = Guid.NewGuid(), HospitalID = hospitalId, RoleName = "Admin" };
            _context.Roles.Add(role);
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = hospitalId, UserID = admin.UserID });
            _context.UserRoles.Add(new UserRole { UserID = admin.UserID, RoleID = role.RoleID });
            _context.SaveChanges();
            return admin.UserID;
        }

        [Test]
        public async Task SpellingFix_IsSaved_AndLoggedAsMinor()
        {
            var v = await BookAsync("Arav Sharma", 5);
            await EditAsync(v, null, "Aarav Sharma", 5, "Male");

            var p = await _context.PatientRegistrations.AsNoTracking().SingleAsync(x => x.PatientId == v.patientId);
            Assert.That(p.FullName, Is.EqualTo("Aarav Sharma"));
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Severity, Is.EqualTo("minor"));
            Assert.That(log.OldName, Is.EqualTo("Arav Sharma"));
            Assert.That(log.NewName, Is.EqualTo("Aarav Sharma"));
            Assert.That(log.AppointmentId, Is.EqualTo(v.apptId));
        }

        [Test]
        public async Task NothingChanged_WritesNoLogRow()
        {
            var v = await BookAsync();
            await EditAsync(v, null, "Aarav Sharma", 8, "Male");
            Assert.That(await _context.PatientDetailChangeLogs.AnyAsync(), Is.False);
        }

        [Test]
        public async Task OneMajorChange_WithoutAReason_IsRefused_AndNothingIsSaved()
        {
            var v = await BookAsync();
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "Aarav Sharma", 8, "Female"));
            Assert.That(ex!.Code, Is.EqualTo("REASON_REQUIRED"));
            Assert.That(ex.MajorFields, Is.EquivalentTo(new[] { "gender" }));
            Assert.That(ex.PatientId, Is.EqualTo(v.patientId));
            var p = await _context.PatientRegistrations.AsNoTracking().SingleAsync(x => x.PatientId == v.patientId);
            Assert.That(p.Sex, Is.EqualTo("Male"));
            Assert.That(await _context.PatientDetailChangeLogs.AnyAsync(), Is.False);
        }

        [Test]
        public async Task OneMajorChange_WithAReason_IsSaved_AndLoggedAsMajor()
        {
            var v = await BookAsync();
            await EditAsync(v, null, "Aarav Sharma", 8, "Female", reason: "Recorded the wrong gender at the counter");
            var p = await _context.PatientRegistrations.AsNoTracking().SingleAsync(x => x.PatientId == v.patientId);
            Assert.That(p.Sex, Is.EqualTo("Female"));
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Severity, Is.EqualTo("major"));
            Assert.That(log.Reason, Does.Contain("wrong gender"));
        }

        [Test]
        public async Task TheDevCase_NameAgeAndGender_ByReception_NeedsTheReasonAndTheIdentityDocument_AndChangesNothingUntilThen()
        {
            var v = await BookAsync("demo p 1", 8);
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "patient named changed", 67, "Female"));
            Assert.That(ex!.Code, Is.EqualTo("APPROVAL_DETAILS_REQUIRED"));
            var ex2 = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "patient named changed", 67, "Female", reason: "Wrong patient booked at counter", idSeen: false));
            Assert.That(ex2!.Code, Is.EqualTo("APPROVAL_DETAILS_REQUIRED"));
            var p = await _context.PatientRegistrations.AsNoTracking().SingleAsync(x => x.PatientId == v.patientId);
            Assert.That(p.FullName, Is.EqualTo("demo p 1"));
            Assert.That(p.Age, Is.EqualTo((short)8));
            Assert.That(p.Sex, Is.EqualTo("Male"));
            Assert.That(await _context.PatientDetailChangeLogs.AnyAsync(), Is.False);
        }

        [Test]
        public async Task TwoMajorChanges_ByReception_WithTheReasonAndTheIdentityDocument_AreSaved_AndLoggedWithWhoChecked()
        {
            var v = await BookAsync("demo p 1", 8);
            await EditAsync(v, null, "patient named changed", 67, "Female", reason: "Wrong patient booked at counter", idSeen: true);

            var p = await _context.PatientRegistrations.AsNoTracking().SingleAsync(x => x.PatientId == v.patientId);
            Assert.That(p.FullName, Is.EqualTo("patient named changed"));
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Severity, Is.EqualTo("approved"));
            Assert.That(log.ApprovedBy, Is.EqualTo(v.user.UserID));
            Assert.That(log.IdentityDocumentSeen, Is.True);
            Assert.That(log.MajorChangeCount, Is.EqualTo(3));
        }

        [Test]
        public async Task TwoMajorChanges_ByAnAdmin_AreSavedTheSameWay()
        {
            var v = await BookAsync("demo p 1", 8);
            var admin = MakeAdmin(v.hospitalId);
            await EditAsync(v, admin, "patient named changed", 67, "Female", reason: "Wrong patient booked at counter", idSeen: true);
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.ApprovedBy, Is.EqualTo(admin));
        }

        [Test]
        public async Task TwoMajorChanges_ByAUserWhoIsNotStaffOfThisHospital_AreRefused()
        {
            var v = await BookAsync("demo p 1", 8);
            var outsider = TestDataFactory.SeedUser(_context).UserID;
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, outsider, "patient named changed", 67, "Female", reason: "Wrong patient booked at counter", idSeen: true));
            Assert.That(ex!.Code, Is.EqualTo("APPROVAL_REQUIRED"));
        }

        [Test]
        public async Task AnAbhaPatient_NameAndGenderAreLocked()
        {
            var v = await BookAsync();
            var p = await _context.PatientRegistrations.SingleAsync(x => x.PatientId == v.patientId);
            p.AbhaId = "91-1234-5678-9012";
            await _context.SaveChangesAsync();

            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "Aarav Sharma", 8, "Female", reason: "wrong gender entered"));
            Assert.That(ex!.Code, Is.EqualTo("ABHA_LOCKED"));
        }

        [Test]
        public async Task OnlyTheMobileChanges_IsSaved_AndLogged()
        {
            var v = await BookAsync();
            await EditAsync(v, null, "Aarav Sharma", 8, "Male", mobile: "9000000002");
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.OldMobile, Is.EqualTo("9000000001"));
            Assert.That(log.NewMobile, Is.EqualTo("9000000002"));
            Assert.That(log.Severity, Is.EqualTo("minor"));
        }

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.RegisterAppointmentResponseModel> BookAgainAsync((User user, Doctor doctor, Guid hospitalId, Guid apptId, string patientId) v, string? patientId, string name, string mobile, string? reason = null)
            => _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = v.user.UserID, DoctorId = v.doctor.DoctorID, HospitalId = v.hospitalId,
                ApptDate = DateTime.Today.AddDays(2), StartAt = DateTime.Today.AddDays(2).AddHours(11),
                Patient = new Patient { PatientId = patientId, FullName = name, Mobile = mobile, Age = 8, AgeUnit = "Y", Sex = "Male" },
                AllocateToken = true, PatientChangeReason = reason,
            }, CancellationToken.None);

        [Test]
        public async Task Booking_ForAPatientPickedFromTheList_UsesThatPatient_NotACopy()
        {
            var v = await BookAsync();
            // The mobile differs from the saved one, so the old name-and-mobile match found nobody and made a second patient.
            var second = await BookAgainAsync(v, v.patientId, "Aarav Sharma", "9000000077");

            Assert.That(await _context.PatientRegistrations.CountAsync(), Is.EqualTo(1));
            Assert.That(second.PatientId, Is.EqualTo(v.patientId));
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Source, Is.EqualTo("appointment-booking"));
            Assert.That(log.NewMobile, Is.EqualTo("9000000077"));
        }

        [Test]
        public async Task Booking_ForAPatientPickedFromTheList_WithAnotherPersonsName_NeedsAReason()
        {
            var v = await BookAsync();
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => BookAgainAsync(v, v.patientId, "Someone Entirely Different", "9000000001"));
            Assert.That(ex!.Code, Is.EqualTo("REASON_REQUIRED"));
            Assert.That(await _context.PatientRegistrations.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.Appointments.CountAsync(), Is.EqualTo(1));
        }

        [Test]
        public async Task Booking_WithAnIdThatIsNotAPatientHere_StillCreatesANewPatient()
        {
            var v = await BookAsync();
            await BookAgainAsync(v, "PTID-GENERATED-BY-SCREEN", "Riya Verma", "9000000055");
            Assert.That(await _context.PatientRegistrations.CountAsync(), Is.EqualTo(2));
        }

        [Test]
        public async Task TheSecondCorrection_IsJudgedFromTheFirst_NotFromTheOriginal()
        {
            var v = await BookAsync("Aarav Sharma", 8);
            await EditAsync(v, null, "Aarav Sharma", 13, "Male");          // 5 years: allowed, logged
            var ex = Assert.ThrowsAsync<PatientChangeException>(() => EditAsync(v, null, "Aarav Sharma", 19, "Male")); // 6 more years: outside
            Assert.That(ex!.Code, Is.EqualTo("REASON_REQUIRED"));
            Assert.That(ex.MajorFields, Is.EquivalentTo(new[] { "age" }));
        }
    }
}
