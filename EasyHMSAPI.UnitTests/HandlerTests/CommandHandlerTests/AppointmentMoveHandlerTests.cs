using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Exceptions;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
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
    // Appointment standardisation step 3: the rules for moving a visit (status, past, doctor's day off, history, reminders, overbooking, date shift).
    [TestFixture]
    public class AppointmentMoveHandlerTests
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

        private async Task<(User user, Doctor doctor, Guid hospitalId, Guid apptId)> BookAsync(DateTime? start = null, string mobile = "9000000001", string name = "Aarav Sharma", User? user = null, Doctor? doctor = null, Guid? hospital = null)
        {
            user ??= TestDataFactory.SeedUser(_context);
            doctor ??= TestDataFactory.SeedDoctor(_context, user);
            var hospitalId = hospital ?? Guid.NewGuid();
            if (hospital is null)
            {
                _context.Hospitals.Add(new Hospital { HospitalID = hospitalId, Name = "Hosp", Email = "e@m.com", Type = "General", RegistrationNumber = "REG100", Contact = "1234567890", Location = "Test Location", City = "Test City", State = "Test State", Country = "Test Country", Pincode = "123456", CreatedByUserID = Guid.NewGuid() });
                await _context.SaveChangesAsync();
            }
            var s = start ?? Day(2).AddHours(10);
            var response = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = user.UserID, DoctorId = doctor.DoctorID, HospitalId = hospitalId,
                ApptDate = s.Date, StartAt = s,
                Patient = new Patient { FullName = name, Mobile = mobile, Age = 8, AgeUnit = "Y", Sex = "Male" },
                AllocateToken = true,
            }, CancellationToken.None);
            return (user, doctor, hospitalId, response.AppointmentId!.Value);
        }

        private Task<RegisterAppointmentResponseModel> MoveAsync((User user, Doctor doctor, Guid hospitalId, Guid apptId) v, DateTime date, DateTime? start = null)
            => _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.apptId, UserId = v.user.UserID, DoctorId = v.doctor.DoctorID, HospitalId = v.hospitalId,
                ApptDate = date, StartAt = start,
            }, CancellationToken.None);

        private async Task SetStatus(Guid apptId, string status)
        {
            var a = await _context.Appointments.SingleAsync(x => x.ApptId == apptId);
            a.CurrentStatusCode = status;
            await _context.SaveChangesAsync();
        }

        [TestCase("UNDER_CONSULT")]
        [TestCase("LAB_REQUIRED")]
        [TestCase("AWAITING_RECONSULT")]
        [TestCase("COMPLETED")]
        [TestCase("CANCELLED")]
        public async Task Move_OnceTheDoctorHasStarted_IsRefused_AndNothingChanges(string status)
        {
            var v = await BookAsync();
            await SetStatus(v.apptId, status);
            var before = await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == v.apptId);

            var ex = Assert.ThrowsAsync<AppointmentChangeException>(() => MoveAsync(v, Day(4)));
            Assert.That(ex!.Code, Is.EqualTo("APPT_CHANGE_BLOCKED_STATUS"));
            var after = await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == v.apptId);
            Assert.That(after.ApptDate, Is.EqualTo(before.ApptDate));
            Assert.That(after.StartAt, Is.EqualTo(before.StartAt));
            Assert.That(after.CurrentStatusCode, Is.EqualTo(status));
        }

        [TestCase("VITALS_REQUIRED")]
        [TestCase("READY")]
        public async Task Move_WhileVitalsRequiredOrReady_IsAllowed(string status)
        {
            var v = await BookAsync();
            await SetStatus(v.apptId, status);
            await MoveAsync(v, Day(4));
            var a = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == v.apptId);
            Assert.That(a.ApptDate.Date, Is.EqualTo(Day(4)));
        }

        [Test]
        public async Task EditingOnlyThePatient_DuringTheConsultation_IsNotAMove_AndIsAllowed()
        {
            var v = await BookAsync();
            await SetStatus(v.apptId, "UNDER_CONSULT");
            var start = (await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == v.apptId)).StartAt;

            await _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.apptId, UserId = v.user.UserID, DoctorId = v.doctor.DoctorID, HospitalId = v.hospitalId,
                ApptDate = start.Date, StartAt = start, Reason = "Cough for three days",
            }, CancellationToken.None);

            var a = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == v.apptId);
            Assert.That(a.Reason, Is.EqualTo("Cough for three days"));
            Assert.That(a.CurrentStatusCode, Is.EqualTo("UNDER_CONSULT"));
        }

        [Test]
        public async Task Move_ToADayThatHasPassed_IsRefused()
        {
            var v = await BookAsync();
            var ex = Assert.ThrowsAsync<AppointmentChangeException>(() => MoveAsync(v, Day(-1)));
            Assert.That(ex!.Code, Is.EqualTo("APPT_CHANGE_PAST"));
        }

        [Test]
        public async Task Move_ToATimeThatHasEndedToday_IsRefused()
        {
            var v = await BookAsync();
            var ex = Assert.ThrowsAsync<AppointmentChangeException>(() => MoveAsync(v, Day(0), Day(-1).AddHours(9)));
            Assert.That(ex!.Code, Is.EqualTo("APPT_CHANGE_PAST"));
        }

        [Test]
        public async Task Move_OnTheDoctorsDayOff_IsRefused_ButAnotherDayIsFine()
        {
            var v = await BookAsync();
            _context.DoctorTimeOffs.Add(new DoctorTimeOff { TimeOffID = Guid.NewGuid(), DoctorID = v.doctor.DoctorID, HospitalId = v.hospitalId, FromDate = Day(5), ToDate = Day(6), Reason = "Leave" });
            await _context.SaveChangesAsync();

            var ex = Assert.ThrowsAsync<AppointmentChangeException>(() => MoveAsync(v, Day(5).Date, Day(5).AddHours(10)));
            Assert.That(ex!.Code, Is.EqualTo("APPT_CHANGE_DOCTOR_OFF"));

            await MoveAsync(v, Day(7).Date, Day(7).AddHours(10));
            Assert.That((await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == v.apptId)).ApptDate.Date, Is.EqualTo(Day(7)));
        }

        [Test]
        public async Task Move_WritesAHistoryLine_AndClearsTheReminderFlags()
        {
            var v = await BookAsync();
            var a = await _context.Appointments.SingleAsync(x => x.ApptId == v.apptId);
            a.ConfirmationSentAt = DateTime.UtcNow; a.MorningReminderSentAt = DateTime.UtcNow; a.BeforeVisitReminderSentAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            await MoveAsync(v, Day(4).Date, Day(4).AddHours(11));

            var after = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == v.apptId);
            Assert.That(after.StatusHistoryJson, Does.Contain("\"change\":\"moved\""));
            Assert.That(after.StatusHistoryJson, Does.Contain(v.user.UserID.ToString()));
            Assert.That(after.ConfirmationSentAt, Is.Null);
            Assert.That(after.MorningReminderSentAt, Is.Null);
            Assert.That(after.BeforeVisitReminderSentAt, Is.Null);
        }

        [Test]
        public async Task EditingWithoutMoving_LeavesTheRemindersAndHistoryAlone()
        {
            var v = await BookAsync();
            var a = await _context.Appointments.SingleAsync(x => x.ApptId == v.apptId);
            a.MorningReminderSentAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            var historyBefore = a.StatusHistoryJson;

            await _handler.Handle(new RegisterAppointmentRequestModel
            {
                AppointmentId = v.apptId, UserId = v.user.UserID, DoctorId = v.doctor.DoctorID, HospitalId = v.hospitalId,
                ApptDate = a.StartAt.Date, StartAt = a.StartAt, Reason = "Follow up",
            }, CancellationToken.None);

            var after = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == v.apptId);
            Assert.That(after.MorningReminderSentAt, Is.Not.Null);
            Assert.That(after.StatusHistoryJson, Is.EqualTo(historyBefore));
        }

        [Test]
        public async Task Move_ToATimeAnotherVisitAlreadyHas_IsSaved_WithAWarning()
        {
            var first = await BookAsync(Day(2).AddHours(10), "9000000001", "Aarav Sharma");
            await BookAsync(Day(3).AddHours(10), "9000000002", "Riya Verma", first.user, first.doctor, first.hospitalId);

            var response = await MoveAsync(first, Day(3).Date, Day(3).AddHours(10));

            Assert.That(response.Warnings.Any(w => w.Code == "SLOT_OCCUPIED"), Is.True);
            Assert.That((await _context.Appointments.AsNoTracking().SingleAsync(a => a.ApptId == first.apptId)).StartAt, Is.EqualTo(Day(3).AddHours(10)));
        }

        [Test]
        public async Task Move_ToAFreeTime_HasNoWarnings()
        {
            var v = await BookAsync();
            var response = await MoveAsync(v, Day(4).Date, Day(4).AddHours(15));
            Assert.That(response.Warnings, Is.Empty);
        }

        [Test]
        public async Task ATimeOnlyChangeOnTheSameDay_IsAMove_AndKeepsTheToken()
        {
            var v = await BookAsync();
            var tokenBefore = await _context.AppointmentTokens.AsNoTracking().SingleAsync(t => t.ApptId == v.apptId);
            var date = Day(2).Date;

            await MoveAsync(v, date, date.AddHours(16));

            var a = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == v.apptId);
            Assert.That(a.StartAt, Is.EqualTo(date.AddHours(16)));
            Assert.That(a.StatusHistoryJson, Does.Contain("\"change\":\"moved\""));
            var tokenAfter = await _context.AppointmentTokens.AsNoTracking().SingleAsync(t => t.ApptId == v.apptId);
            Assert.That(tokenAfter.TokenNo, Is.EqualTo(tokenBefore.TokenNo));
        }

        [Test]
        public async Task AVisitAtThreeInTheMorning_IsFiledOnItsOwnDay_NotTheDayBefore()
        {
            var user = TestDataFactory.SeedUser(_context);
            var doctor = TestDataFactory.SeedDoctor(_context, user);
            var hospitalId = Guid.NewGuid();
            _context.Hospitals.Add(new Hospital { HospitalID = hospitalId, Name = "Hosp", Email = "e@m.com", Type = "General", RegistrationNumber = "REG100", Contact = "1234567890", Location = "Test Location", City = "Test City", State = "Test State", Country = "Test Country", Pincode = "123456", CreatedByUserID = Guid.NewGuid() });
            await _context.SaveChangesAsync();
            var start = Day(6).AddHours(3);

            var response = await _handler.Handle(new RegisterAppointmentRequestModel
            {
                UserId = user.UserID, DoctorId = doctor.DoctorID, HospitalId = hospitalId,
                // What the browser sends: the same moment as UTC, which is the day before in India.
                ApptDate = start.AddHours(-5.5), StartAt = start,
                Patient = new Patient { FullName = "Night Patient", Mobile = "9000000003", Age = 30, AgeUnit = "Y", Sex = "Male" },
                AllocateToken = true,
            }, CancellationToken.None);

            var a = await _context.Appointments.AsNoTracking().SingleAsync(x => x.ApptId == response.AppointmentId);
            Assert.That(a.ApptDate.Date, Is.EqualTo(Day(6)));
        }
    }
}
