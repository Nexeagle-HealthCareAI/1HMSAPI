using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class HrRosterHandlerTests
    {
        private AppDbContext _context = null!;
        private Guid _hospital;
        private Guid _hr;
        private HrEmployee _nurse = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _hospital = Guid.NewGuid();
            _hr = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_roster");
            _nurse = new HrEmployee
            {
                HrEmployeeId = Guid.NewGuid(), HospitalId = _hospital, EmployeeCode = "EMP-1", FirstName = "Rekha", LastName = "Kumari",
                Gender = "Female", DateOfBirth = new DateOnly(1994, 5, 2), ContactNumber = "9811111111", EmploymentType = "FULL_TIME_SALARIED",
                DepartmentId = Guid.NewGuid(), Designation = "Staff Nurse", DateOfJoining = new DateOnly(2026, 1, 1), PanNumber = "PQRST6789K",
                PayrollTrack = "TRACK_A_SALARIED", IsActive = true, Status = "ACTIVE",
            };
            _context.HrEmployee.Add(_nurse);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private async Task<Guid> Shift(string code, string start, string end)
        {
            var r = await new SaveHrShiftHandler(_context).Handle(new SaveHrShiftRequestModel
            { HospitalId = _hospital, ShiftCode = code, ShiftName = code, StartTime = start, EndTime = end, CallerUserId = _hr }, CancellationToken.None);
            Assert.That(r.Success, Is.True, r.Message);
            return r.Id!.Value;
        }

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.HrRosterResponseModel> Assign(Guid shift, params DateOnly[] dates) =>
            new AssignHrRosterHandler(_context).Handle(new AssignHrRosterRequestModel
            { HospitalId = _hospital, HrEmployeeId = _nurse.HrEmployeeId, HrHospitalShiftId = shift, Dates = dates.ToList(), CallerUserId = _hr }, CancellationToken.None);

        [Test]
        public async Task AShiftCodeIsUniquePerHospital_AndTimesMustMakeSense()
        {
            await Shift("SFT_M", "08:00", "14:00");
            var dup = await new SaveHrShiftHandler(_context).Handle(new SaveHrShiftRequestModel
            { HospitalId = _hospital, ShiftCode = "sft_m", ShiftName = "Again", StartTime = "09:00", EndTime = "15:00", CallerUserId = _hr }, CancellationToken.None);
            Assert.That(dup.Success, Is.False);

            var same = await new SaveHrShiftHandler(_context).Handle(new SaveHrShiftRequestModel
            { HospitalId = _hospital, ShiftCode = "X", ShiftName = "X", StartTime = "09:00", EndTime = "09:00", CallerUserId = _hr }, CancellationToken.None);
            Assert.That(same.Success, Is.False);
        }

        [Test]
        public async Task AssigningAWeek_CreatesOneDutyPerDay_AndReassigningADayReplacesIt()
        {
            var m = await Shift("SFT_M", "08:00", "14:00");
            var e = await Shift("SFT_E", "14:00", "20:00");
            var days = Enumerable.Range(0, 7).Select(i => new DateOnly(2026, 11, 2).AddDays(i)).ToArray();

            var week = await Assign(m, days);
            Assert.That(week.Success, Is.True, week.Message);
            Assert.That(_context.HrDutyRoster.Count(), Is.EqualTo(7));

            var swap = await Assign(e, new DateOnly(2026, 11, 4));
            Assert.That(swap.Success, Is.True, swap.Message);
            Assert.That(_context.HrDutyRoster.Count(), Is.EqualTo(7));
            Assert.That(_context.HrDutyRoster.Single(r => r.RosterDate == new DateOnly(2026, 11, 4)).HrHospitalShiftId, Is.EqualTo(e));
        }

        [Test]
        public async Task AMorningAfterANight_IsFlaggedForShortRest()
        {
            var n = await Shift("SFT_N", "20:00", "08:00");
            var m = await Shift("SFT_M", "08:00", "14:00");
            await Assign(n, new DateOnly(2026, 11, 2));

            var result = await Assign(m, new DateOnly(2026, 11, 3));

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(result.Warnings, Has.Count.EqualTo(1));
            Assert.That(_context.HrDutyRoster.Single(r => r.RosterDate == new DateOnly(2026, 11, 3)).RestPeriodViolation, Is.True);
        }

        [Test]
        public async Task RosteringBeforeJoining_OrAnExitedStaffMember_IsRefused()
        {
            var m = await Shift("SFT_M", "08:00", "14:00");
            Assert.That((await Assign(m, new DateOnly(2025, 12, 31))).Success, Is.False);

            _nurse.Status = "EXITED"; _nurse.IsActive = false; _context.SaveChanges();
            Assert.That((await Assign(m, new DateOnly(2026, 11, 2))).Success, Is.False);
        }

        [Test]
        public async Task AScheduledDutyCanBeRemoved_AWorkedOneCannot()
        {
            var m = await Shift("SFT_M", "08:00", "14:00");
            await Assign(m, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 3));
            var duties = _context.HrDutyRoster.OrderBy(r => r.RosterDate).ToList();
            duties[1].Status = "COMPLETED"; _context.SaveChanges();

            var ok = await new RemoveHrRosterHandler(_context).Handle(new RemoveHrRosterRequestModel { HospitalId = _hospital, HrDutyRosterId = duties[0].HrDutyRosterId, CallerUserId = _hr }, CancellationToken.None);
            var no = await new RemoveHrRosterHandler(_context).Handle(new RemoveHrRosterRequestModel { HospitalId = _hospital, HrDutyRosterId = duties[1].HrDutyRosterId, CallerUserId = _hr }, CancellationToken.None);

            Assert.That(ok.Success, Is.True);
            Assert.That(no.Success, Is.False);
            Assert.That((await Assign(m, new DateOnly(2026, 11, 3))).Success, Is.False, "a worked day cannot be re-rostered");
        }

        [Test]
        public async Task AWorkedNightDuty_EarnsTheNightAllowance_EvenWithoutBeingMarkedCompleted()
        {
            var n = await Shift("NIGHT", "21:00", "07:00");
            await Assign(n, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 3));
            _context.HrSalaryStructure.Add(new HrSalaryStructure
            {
                HrSalaryStructureId = Guid.NewGuid(), HrEmployeeId = _nurse.HrEmployeeId, EffectiveFrom = new DateOnly(2026, 1, 1),
                BasicSalary = 15000m, MonthlyGrossCtc = 15000m, NightShiftAllowanceRate = 300m, IsActive = true,
            });
            // Worked the 2nd only; absent on the 3rd.
            _context.HrAttendanceLog.Add(new HrAttendanceLog { HrEmployeeId = _nurse.HrEmployeeId, AttendanceDate = new DateOnly(2026, 11, 2), Status = "PRESENT", PunchSource = "BIOMETRIC" });
            _context.SaveChanges();

            var result = await new SalariedPayrollStrategy(_context).ComputeAsync(_nurse, new PayrollPeriod(11, 2026), CancellationToken.None);

            Assert.That(result.NightShiftCount, Is.EqualTo(1));
            Assert.That(result.NightAllowanceAmount, Is.EqualTo(300m));
        }

        [Test]
        public async Task ProratedPay_AddsUpToThePennyAcrossTheHeads()
        {
            _context.HrSalaryStructure.Add(new HrSalaryStructure
            {
                HrSalaryStructureId = Guid.NewGuid(), HrEmployeeId = _nurse.HrEmployeeId, EffectiveFrom = new DateOnly(2026, 1, 1),
                BasicSalary = 20000m, Hra = 8000m, SpecialAllowance = 2000m, MonthlyGrossCtc = 30000m, IsActive = true,
            });
            // Present every day of November except the 26th: 29 of 30 payable (Sundays are paid offs).
            for (var d = new DateOnly(2026, 11, 1); d <= new DateOnly(2026, 11, 30); d = d.AddDays(1))
                if (d.Day != 26 && d.DayOfWeek != DayOfWeek.Sunday)
                    _context.HrAttendanceLog.Add(new HrAttendanceLog { HrEmployeeId = _nurse.HrEmployeeId, AttendanceDate = d, Status = "PRESENT", PunchSource = "BIOMETRIC" });
            _context.SaveChanges();

            var r = await new SalariedPayrollStrategy(_context).ComputeAsync(_nurse, new PayrollPeriod(11, 2026), CancellationToken.None);

            Assert.That(r.PayableDays, Is.EqualTo(29m));
            Assert.That(r.BasicEarned + r.HraEarned + r.AllowancesEarned, Is.EqualTo(29000m));
            Assert.That(r.GrossEarnings, Is.EqualTo(29000m));
        }
    }
}
