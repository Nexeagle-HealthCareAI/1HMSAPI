using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.QueryHandlerTests
{
    /// <summary>The Day list, To fix and weekly offs. Thursday 31 Dec 2026, 2:10 PM at the hospital.</summary>
    [TestFixture]
    public class HrAttendanceViewTests
    {
        private static readonly DateTime Now = new(2026, 12, 31, 14, 10, 0);
        private static readonly DateOnly Today = new(2026, 12, 31);
        private static readonly DateOnly Wed = new(2026, 12, 30);

        private AppDbContext _context = null!;
        private Guid _hospital;
        private Guid _dept;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _hospital = Guid.NewGuid();
            _dept = Guid.NewGuid();
            _context.Departments.Add(new Department { DepartmentID = _dept, Name = "Nursing" });
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private HrEmployee Staff(string name, Guid? hospital = null)
        {
            var e = new HrEmployee
            {
                HospitalId = hospital ?? _hospital, EmployeeCode = "EMP-" + name, FirstName = name, LastName = "Test", Gender = "Female",
                ContactNumber = "9800000000", EmploymentType = "FULL_TIME_SALARIED", DepartmentId = _dept, Designation = "Staff Nurse",
                DateOfJoining = new DateOnly(2020, 1, 1), PanNumber = "ABCDE1234F",
            };
            _context.HrEmployee.Add(e);
            _context.SaveChanges();
            return e;
        }

        private HrAttendanceLog Punched(HrEmployee e, DateOnly day, string? @in, string? @out = null, string status = "PRESENT", string source = "BIOMETRIC", int outDay = 0)
        {
            var log = new HrAttendanceLog
            {
                HrEmployeeId = e.HrEmployeeId, AttendanceDate = day, Status = status, PunchSource = source,
                PunchIn = @in == null ? null : day.ToDateTime(TimeOnly.Parse(@in)),
                PunchOut = @out == null ? null : day.AddDays(outDay).ToDateTime(TimeOnly.Parse(@out)),
            };
            _context.HrAttendanceLog.Add(log);
            _context.SaveChanges();
            return log;
        }

        private void Duty(HrEmployee e, DateOnly day, string start, string end, bool onCall = false, string status = "SCHEDULED")
        {
            var shift = new HrHospitalShift { HospitalId = _hospital, ShiftCode = "S" + Guid.NewGuid().ToString("N")[..6], ShiftName = "Shift", StartTime = TimeOnly.Parse(start), EndTime = TimeOnly.Parse(end), GracePeriodMinutes = 15 };
            _context.Add(shift);
            _context.HrDutyRoster.Add(new HrDutyRoster { HospitalId = _hospital, HrEmployeeId = e.HrEmployeeId, HrHospitalShiftId = shift.HrHospitalShiftId, RosterDate = day, IsOnCall = onCall, Status = status });
            _context.SaveChanges();
        }

        private void Leave(HrEmployee e, DateOnly day, string status)
        {
            _context.HrLeaveRequest.Add(new HrLeaveRequest { HrEmployeeId = e.HrEmployeeId, LeaveType = "CASUAL", StartDate = day, EndDate = day, TotalDays = 1, Reason = "x", Status = status });
            _context.SaveChanges();
        }

        private void WeeklyOff(HrEmployee e, string day)
        {
            _context.Add(new HrEmployeeWeeklyOff { HrEmployeeId = e.HrEmployeeId, HospitalId = e.HospitalId, DayCode = day });
            _context.SaveChanges();
        }

        private async Task<AttendanceDayRowDto> Row(HrEmployee e, DateOnly? date = null, DateTime? now = null) =>
            (await new GetAttendanceDayHandler(_context).Handle(new GetAttendanceDayRequestModel { HospitalId = _hospital, Date = date ?? Today, Now = now ?? Now }, CancellationToken.None))
            .Rows.Single(r => r.EmployeeId == e.HrEmployeeId);

        private Task<GetAttendanceToFixResponseModel> ToFix(DateTime? now = null, int month = 12) =>
            new GetAttendanceToFixHandler(_context).Handle(new GetAttendanceToFixRequestModel { HospitalId = _hospital, Year = 2026, Month = month, Now = now ?? Now }, CancellationToken.None);

        // ── Day ──

        [Test]
        public async Task Day_WithoutDutyPlan_ShowsInAndHours_ButNeverLate()
        {
            var e = Staff("Deepak");
            Punched(e, Today, "09:40");
            var row = await Row(e);
            Assert.Multiple(() =>
            {
                Assert.That(row.State, Is.EqualTo("IN"));
                Assert.That(row.MinutesWorked, Is.EqualTo(270));
                Assert.That(row.MinutesLate, Is.Null);
                Assert.That(row.ShiftName, Is.Null);
            });
        }

        [TestCase("09:15", null)]
        [TestCase("09:16", 16)]
        public async Task Day_OnDutyPlan_LateOnlyAfterGrace(string punchIn, int? late)
        {
            var e = Staff("Imran");
            Duty(e, Today, "09:00", "18:00");
            Punched(e, Today, punchIn);
            Assert.That((await Row(e)).MinutesLate, Is.EqualTo(late));
        }

        [Test]
        public async Task Day_HrCorrectionToPresent_ClearsLate()
        {
            var e = Staff("Imran");
            Duty(e, Today, "09:00", "18:00");
            Punched(e, Today, "10:00", source: "MANUAL_OVERRIDE");
            Assert.That((await Row(e)).MinutesLate, Is.Null);
        }

        [Test]
        public async Task Day_LeftEarly_ShowsMinutes()
        {
            var e = Staff("Kavita");
            Duty(e, Today, "08:00", "16:00");
            Punched(e, Today, "07:48", "13:02");
            var row = await Row(e);
            Assert.That((row.State, row.MinutesEarly, row.MinutesWorked), Is.EqualTo(("LEFT", 178, 314)));
        }

        [Test]
        public async Task Day_NoPunch_StatesFollowPlanLeaveAndOff()
        {
            var none = Staff("NoPlan");
            var evening = Staff("Evening"); Duty(evening, Today, "14:00", "22:00");
            var night = Staff("Night"); Duty(night, Today, "20:00", "08:00");
            var call = Staff("Call"); Duty(call, Today, "09:00", "18:00", onCall: true);
            var leave = Staff("Leave"); Leave(leave, Today, "APPROVED");
            var off = Staff("Off"); WeeklyOff(off, "THU");
            var planned = Staff("PlannedWeek"); Duty(planned, Wed, "09:00", "18:00");
            Assert.Multiple(async () =>
            {
                Assert.That((await Row(none)).State, Is.EqualTo("NO_PUNCH"));
                Assert.That((await Row(evening)).State, Is.EqualTo("NOT_IN"));
                Assert.That((await Row(night)).State, Is.EqualTo("STARTS_LATER"));
                Assert.That((await Row(call)).State, Is.EqualTo("ON_CALL"));
                Assert.That((await Row(leave)).State, Is.EqualTo("LEAVE"));
                Assert.That((await Row(leave)).LeaveType, Is.EqualTo("CASUAL"));
                Assert.That((await Row(off)).State, Is.EqualTo("OFF"));
                Assert.That((await Row(planned)).State, Is.EqualTo("OFF"), "on the plan that week, but not today");
            });
        }

        [Test]
        public async Task Day_OwnWeeklyOff_ReplacesTheHospitals()
        {
            var sunday = new DateOnly(2026, 12, 27);
            var own = Staff("Own"); WeeklyOff(own, "THU");
            var usual = Staff("Usual");
            Assert.That((await Row(own, sunday)).State, Is.EqualTo("NO_PUNCH"));
            Assert.That((await Row(usual, sunday)).State, Is.EqualTo("OFF"));
        }

        [Test]
        public async Task Day_NightShiftStillRunningNextMorning_IsInNotMissing()
        {
            var e = Staff("Night");
            Duty(e, Wed, "20:00", "08:00");
            Punched(e, Wed, "19:55");
            Assert.That((await Row(e, Wed, new DateTime(2026, 12, 31, 7, 0, 0))).State, Is.EqualTo("IN"));
            Assert.That((await Row(e, Wed, new DateTime(2026, 12, 31, 12, 1, 0))).State, Is.EqualTo("NO_PUNCH_OUT"));
        }

        [Test]
        public async Task Day_LeavesOutOtherHospitalsAndPeopleWhoLeft()
        {
            Staff("Here");
            Staff("Elsewhere", Guid.NewGuid());
            var gone = Staff("Gone"); gone.Status = "EXITED"; gone.IsActive = false;
            _context.SaveChanges();
            var rows = (await new GetAttendanceDayHandler(_context).Handle(new GetAttendanceDayRequestModel { HospitalId = _hospital, Date = Today, Now = Now }, CancellationToken.None)).Rows;
            Assert.That(rows.Select(r => r.Name), Is.EqualTo(new[] { "Here Test" }));
        }

        // ── To fix ──

        [Test]
        public async Task ToFix_MissingOut_WithAndWithoutAPlan()
        {
            var plan = Staff("Arif"); Duty(plan, Wed, "08:00", "16:00"); Punched(plan, Wed, "08:40", status: "LATE");
            var noPlan = Staff("Manoj"); Punched(noPlan, Wed, "09:01"); Punched(noPlan, Today, "09:00");
            var items = (await ToFix()).Items;
            var a = items.Single(i => i.EmployeeId == plan.HrEmployeeId);
            var m = items.Single(i => i.EmployeeId == noPlan.HrEmployeeId);
            Assert.Multiple(() =>
            {
                Assert.That(a.Kind, Is.EqualTo("NO_PUNCH_OUT"));
                Assert.That(a.ShiftEnd, Is.EqualTo(new DateTime(2026, 12, 30, 16, 0, 0)));
                Assert.That(a.Status, Is.EqualTo("LATE"));
                Assert.That(m.Date, Is.EqualTo(Wed), "today may still get its punch out");
                Assert.That(m.ShiftEnd, Is.Null);
            });
        }

        [Test]
        public async Task ToFix_CorrectedDay_IsSettled()
        {
            var e = Staff("Arif");
            Punched(e, Wed, "08:04", source: "MANUAL_OVERRIDE");
            Assert.That((await ToFix()).Items, Is.Empty);
        }

        [Test]
        public async Task ToFix_EmptyDays_CountOnlyAfterTheFirstPunch()
        {
            var e = Staff("Rakesh");
            Punched(e, new DateOnly(2026, 12, 25), "09:00", "18:00"); // Friday; Sat, Mon, Tue, Wed are empty, Sun is off
            Staff("Unlinked");
            var r = await ToFix();
            Assert.That(r.Items.Select(i => i.Date.Day), Is.EqualTo(new[] { 30, 29, 28, 26 }));
            Assert.That(r.Items.Select(i => i.Kind).Distinct(), Is.EqualTo(new[] { "NO_PUNCH" }));
            Assert.That(r.StaffWithoutAttendance, Is.EqualTo(1));
        }

        [Test]
        public async Task ToFix_LeaveOffAndMarkedAbsent_AreNotListed()
        {
            var e = Staff("Nazia");
            WeeklyOff(e, "TUE");
            Punched(e, new DateOnly(2026, 12, 26), "09:00", "18:00");
            Punched(e, new DateOnly(2026, 12, 27), null, status: "ABSENT", source: "MANUAL_OVERRIDE");
            Leave(e, new DateOnly(2026, 12, 28), "APPROVED");
            Leave(e, Wed, "PENDING");
            var items = (await ToFix()).Items;
            Assert.That(items.Select(i => (i.Date, i.LeaveWaiting)), Is.EqualTo(new[] { (Wed, true) }));
        }

        [Test]
        public async Task ToFix_FutureMonth_IsEmpty()
        {
            var e = Staff("Arif"); Punched(e, Wed, "08:00");
            Assert.That((await ToFix(new DateTime(2026, 11, 30, 9, 0, 0))).Items, Is.Empty);
        }

        // ── Weekly off ──

        [Test]
        public async Task WeeklyOff_SetChangeAndClear()
        {
            var e = Staff("Anita");
            var hr = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_employees");
            async Task<bool> Set(string? day, Guid who) => (await new SetHrWeeklyOffHandler(_context).Handle(
                new SetHrWeeklyOffRequestModel { HospitalId = _hospital, HrEmployeeId = e.HrEmployeeId, CallerUserId = who, Day = day }, CancellationToken.None)).Success;
            async Task<string?> Get() => (await new GetHrWeeklyOffsHandler(_context).Handle(new GetHrWeeklyOffsRequestModel { HospitalId = _hospital }, CancellationToken.None)).Staff.Single().Day;

            Assert.That(await Set("fri", hr), Is.True); Assert.That(await Get(), Is.EqualTo("FRI"));
            Assert.That(await Set("MON", hr), Is.True); Assert.That(await Get(), Is.EqualTo("MON"));
            Assert.That(await Set("XYZ", hr), Is.False); Assert.That(await Get(), Is.EqualTo("MON"));
            Assert.That(await Set(null, hr), Is.True); Assert.That(await Get(), Is.Null);
            Assert.That(await Set("FRI", HrAuthSeed.SeedMember(_context, _hospital)), Is.False, "a plain member may not");
        }

        [Test]
        public async Task WeeklyOff_IsTheOnePayrollUses()
        {
            var e = Staff("Anita"); WeeklyOff(e, "THU");
            var other = Staff("Other");
            var from = new DateOnly(2026, 12, 1);
            var own = await PayrollCalendarPolicy.LoadForStaffAsync(_context, _hospital, e.HrEmployeeId, from, Today, CancellationToken.None);
            var usual = await PayrollCalendarPolicy.LoadForStaffAsync(_context, _hospital, other.HrEmployeeId, from, Today, CancellationToken.None);
            Assert.That(own.WeeklyOffDays, Is.EquivalentTo(new[] { DayOfWeek.Thursday }));
            Assert.That(usual.WeeklyOffDays, Is.EquivalentTo(new[] { DayOfWeek.Sunday }));
            // December 2026 has five Thursdays and four Sundays: a paid off day each.
            Assert.That(PayableDayCalculator.Compute(new PayrollPeriod(12, 2026), from, Array.Empty<(DateOnly, string)>(), own), Is.EqualTo(5m));
            Assert.That(PayableDayCalculator.Compute(new PayrollPeriod(12, 2026), from, Array.Empty<(DateOnly, string)>(), usual), Is.EqualTo(4m));
        }

        // ── Payroll check ──

        private Guid Manager() => HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_payroll");

        private void Salary(HrEmployee e)
        {
            _context.HrSalaryStructure.Add(new HrSalaryStructure { HrEmployeeId = e.HrEmployeeId, EffectiveFrom = new DateOnly(2020, 1, 1), MonthlyGrossCtc = 31000, BasicSalary = 31000, IsActive = true });
            _context.SaveChanges();
        }

        private async Task<Guid> RunPayroll() =>
            (await new RunMonthlyPayrollHandler(_context).Handle(new RunMonthlyPayrollRequestModel { HospitalId = _hospital, Month = 12, Year = 2026 }, CancellationToken.None)).HrPayrollRunId;

        private Task<GetPayrollCheckResponseModel> Check(Guid run, Guid user, DateTime? now = null) =>
            new GetPayrollCheckHandler(_context).Handle(new GetPayrollCheckRequestModel { HrPayrollRunId = run, LoggedInUserId = user, Now = now ?? new DateTime(2027, 1, 2, 10, 0, 0) }, CancellationToken.None);

        private void Worked(HrEmployee e, int from, int to)
        {
            for (var d = from; d <= to; d++) Punched(e, new DateOnly(2026, 12, d), "09:00", "17:00");
        }

        [Test]
        public async Task PayrollCheck_ListsDaysPaidWithoutOut_AndUnpaidDays()
        {
            var e = Staff("Arif"); Salary(e);
            Worked(e, 1, 25);
            Punched(e, new DateOnly(2026, 12, 28), "09:00"); // no out; 26 and 29 to 31 missing, 27 is a Sunday
            Leave(e, new DateOnly(2026, 12, 26), "PENDING");
            var run = await RunPayroll();
            var c = await Check(run, Manager());
            Assert.Multiple(() =>
            {
                Assert.That(c.Success && c.MonthOver && !c.OutOfDate);
                Assert.That(c.NoPunchOut.Single().Date, Is.EqualTo(new DateOnly(2026, 12, 28)));
                Assert.That(c.Unpaid.Single().Dates.Select(d => d.Day), Is.EqualTo(new[] { 26, 29, 30, 31 }));
                Assert.That(c.Unpaid.Single().LeaveWaiting, Is.True);
                Assert.That(c.NotRecorded, Is.Empty);
                // The warning and the payslip agree: 31 days less the 4 named as unpaid.
                Assert.That(_context.HrPayslip.Single().PayableDays, Is.EqualTo(27m));
            });
        }

        [Test]
        public async Task PayrollCheck_SaysWhoHasNoAttendance_FromWhen()
        {
            var late = Staff("Fahim"); Salary(late); Worked(late, 18, 31);
            var never = Staff("Mahzbi"); Salary(never);
            var c = await Check(await RunPayroll(), Manager());
            Assert.Multiple(() =>
            {
                Assert.That(c.Unpaid, Is.Empty);
                Assert.That(c.NotRecorded.Single(n => n.Name.StartsWith("Fahim")).FirstPunch, Is.EqualTo(new DateOnly(2026, 12, 18)));
                Assert.That(c.NotRecorded.Single(n => n.Name.StartsWith("Fahim")).Dates, Has.Count.EqualTo(15)); // 1 to 17, less Sundays 6 and 13
                Assert.That(c.NotRecorded.Single(n => n.Name.StartsWith("Mahzbi")).FirstPunch, Is.Null);
                Assert.That(c.NotRecorded.Single(n => n.Name.StartsWith("Mahzbi")).Dates, Has.Count.EqualTo(27));
            });
        }

        [Test]
        public async Task PayrollCheck_NothingWrong_IsEmpty_AndLeavesOutPeopleWithoutPayslip()
        {
            var e = Staff("Arif"); Salary(e); Worked(e, 1, 31);
            Staff("NoSalary");
            var consultant = Staff("Visiting"); consultant.PayrollTrack = "TRACK_B_CONSULTANT";
            _context.HrConsultantFeeConfig.Add(new HrConsultantFeeConfig { HrEmployeeId = consultant.HrEmployeeId, EffectiveFrom = new DateOnly(2020, 1, 1), MonthlyRetainer = 1000, IsActive = true });
            _context.SaveChanges();
            var c = await Check(await RunPayroll(), Manager());
            Assert.That(c.NoPunchOut.Count + c.Unpaid.Count + c.NotRecorded.Count, Is.Zero);
            Assert.That(c.OutOfDate, Is.False);
        }

        [Test]
        public async Task PayrollCheck_AttendanceChangedAfterwards_IsOutOfDate()
        {
            var e = Staff("Arif"); Salary(e); Worked(e, 1, 30);
            var run = await RunPayroll();
            var user = Manager();
            Assert.That((await Check(run, user)).OutOfDate, Is.False);
            Punched(e, Today, "09:00", "17:00");
            Assert.That((await Check(run, user)).OutOfDate, Is.True);
        }

        [Test]
        public async Task PayrollCheck_MonthNotOver_DoesNotCountDaysToCome()
        {
            var e = Staff("Arif"); Salary(e); Worked(e, 1, 9);
            var c = await Check(await RunPayroll(), Manager(), new DateTime(2026, 12, 11, 10, 0, 0));
            Assert.That(c.MonthOver, Is.False);
            Assert.That(c.Unpaid.Single().Dates.Select(d => d.Day), Is.EqualTo(new[] { 10 }));
        }

        [Test]
        public async Task PayrollCheck_PlannedOnAPaidOff_IsNotCalledUnpaid()
        {
            var e = Staff("Arif"); Salary(e); Worked(e, 1, 26); Worked(e, 28, 31);
            foreach (var d in Enumerable.Range(21, 7)) Duty(e, new DateOnly(2026, 12, d), "09:00", "17:00");
            Assert.That((await Check(await RunPayroll(), Manager())).Unpaid, Is.Empty);
        }

        [Test]
        public async Task PayrollCheck_ManagerOfAnotherHospital_GetsNothing()
        {
            var e = Staff("Arif"); Salary(e);
            var run = await RunPayroll();
            var c = await Check(run, HrAuthSeed.SeedMember(_context, Guid.NewGuid(), "hr.manage_payroll"));
            Assert.That(c.Success, Is.False);
            Assert.That(c.NotRecorded, Is.Empty);
        }
    }
}
