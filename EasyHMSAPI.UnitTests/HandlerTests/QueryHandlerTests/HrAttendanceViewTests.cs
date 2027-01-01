using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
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
        public async Task PayrollCheck_MissedDutyOnAPaidHoliday_IsNotCalledUnpaid()
        {
            var e = Staff("Arif"); Salary(e); Worked(e, 1, 24); Worked(e, 26, 31);
            _context.Add(new HrHoliday { HospitalId = _hospital, HolidayDate = new DateOnly(2026, 12, 25), Name = "Christmas" });
            _context.SaveChanges();
            Duty(e, new DateOnly(2026, 12, 25), "09:00", "17:00");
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

        // ── One person ──

        private Task<GetMyHrResponseModel> Person(HrEmployee e, Guid? hospital = null, params string[] keys) =>
            new GetStaffHrHandler(_context).Handle(new GetStaffHrRequestModel
            {
                HospitalId = hospital ?? _hospital, HrEmployeeId = e.HrEmployeeId, Year = 2026, Month = 12, Now = Now,
                CallerUserId = HrAuthSeed.SeedMember(_context, _hospital, keys.Length > 0 ? keys : new[] { "hr.manage_leaves" }),
            }, CancellationToken.None);

        [Test]
        public async Task Person_ShowsMissedPunches_LeaveAndDaysOff()
        {
            var e = Staff("Arif");
            Punched(e, new DateOnly(2026, 12, 21), "09:00", "17:00");
            Punched(e, new DateOnly(2026, 12, 22), "09:00"); // no out
            Leave(e, new DateOnly(2026, 12, 24), "PENDING");
            Punched(e, new DateOnly(2026, 12, 25), null, status: "ON_LEAVE", source: "MANUAL_OVERRIDE");
            var p = await Person(e);
            string On(int d) => p.Days[d - 1].Status;
            Assert.Multiple(() =>
            {
                Assert.That(p.Days, Has.Count.EqualTo(31));
                Assert.That(On(18), Is.EqualTo("NONE")); // before the first punch
                Assert.That(On(20), Is.EqualTo("WEEKLY_OFF"));
                Assert.That(On(21), Is.EqualTo("PRESENT"));
                Assert.That(On(22), Is.EqualTo("MISSED_PUNCH"));
                Assert.That(On(23), Is.EqualTo("NO_PUNCH"));
                Assert.That(p.Days[23].LeaveWaiting, Is.True);
                Assert.That(On(25), Is.EqualTo("ON_LEAVE"));
                Assert.That(On(31), Is.EqualTo("NONE")); // today is not over
                Assert.That(p.FirstPunch, Is.EqualTo(new DateOnly(2026, 12, 21)));
                Assert.That(p.HasLogin, Is.False);
                Assert.That(p.Balances.Single(b => b.LeaveType == "CASUAL").Pending, Is.EqualTo(1m));
            });
        }

        [Test]
        public async Task Person_ListsEveryReaderPunch_AndOnlyTheirOwn()
        {
            var e = Staff("Fahim"); var other = Staff("Other");
            Punched(other, Wed, "09:00", "17:00");
            foreach (var (who, t) in new[] { (e, "14:06"), (e, "14:16"), (other, "09:00") })
                _context.Add(new HrBiometricPunch { HospitalId = _hospital, HrBiometricDeviceId = Guid.NewGuid(), DeviceUserId = "1", HrEmployeeId = who.HrEmployeeId, PunchTime = Wed.ToDateTime(TimeOnly.Parse(t)) });
            _context.SaveChanges();
            var p = await Person(e);
            Assert.That(p.Days[29].Punches.Select(x => x.ToString("HH:mm")), Is.EqualTo(new[] { "14:06", "14:16" }));
            Assert.That(p.Days[29].PunchIn, Is.Null);
        }

        [Test]
        public async Task Person_DutyPlanDecidesDaysOff()
        {
            var e = Staff("Gopal");
            Punched(e, new DateOnly(2026, 12, 21), "09:00", "17:00");
            Duty(e, new DateOnly(2026, 12, 21), "09:00", "17:00");
            Duty(e, new DateOnly(2026, 12, 27), "09:00", "17:00"); // a Sunday on duty, missed
            var p = await Person(e);
            Assert.That(p.Days[22].Status, Is.EqualTo("WEEKLY_OFF"));
            Assert.That(p.Days[26].Status, Is.EqualTo("NO_PUNCH"));
        }

        [Test]
        public async Task Person_ReasonForLeave_OnlyForPeopleWhoHandleLeaveOrStaff()
        {
            var e = Staff("Kavita");
            Leave(e, Today, "PENDING");
            Assert.That((await Person(e)).Requests.Single().Reason, Is.EqualTo("x"));
            Assert.That((await Person(e, null, "hr.view_dashboard")).Requests.Single().Reason, Is.Empty);
        }

        [Test]
        public async Task Person_AtAnotherHospital_IsNotFound()
        {
            var e = Staff("Far", Guid.NewGuid());
            Assert.That((await Person(e)).Success, Is.False);
        }

        // ── Payroll and the duty plan ──

        [Test]
        public async Task Payroll_PaysTheFreeDayInThePlan_InPlaceOfTheWeeklyOff()
        {
            var e = Staff("Gopal"); Salary(e);
            // 21 to 27 Dec planned: on duty Sunday 27, free Wednesday 23. Everything else worked as usual, Sundays off.
            foreach (var d in new[] { 21, 22, 24, 25, 26, 27 }) Duty(e, new DateOnly(2026, 12, d), "09:00", "17:00");
            foreach (var d in Enumerable.Range(1, 31).Where(d => d != 23 && (d == 27 || new DateOnly(2026, 12, d).DayOfWeek != DayOfWeek.Sunday)))
                Punched(e, new DateOnly(2026, 12, d), "09:00", "17:00");
            var run = await RunPayroll();
            Assert.That(_context.HrPayslip.Single().PayableDays, Is.EqualTo(31m));
            var c = await Check(run, Manager());
            Assert.That(c.OutOfDate, Is.False);
            Assert.That(c.Unpaid, Is.Empty);
        }

        [Test]
        public async Task Payroll_SecondFreeDayInThePlan_AndMissedSundayDuty_AreUnpaid()
        {
            var e = Staff("Gopal"); Salary(e);
            foreach (var d in new[] { 21, 24, 25, 26, 27 }) Duty(e, new DateOnly(2026, 12, d), "09:00", "17:00"); // free 22 and 23
            foreach (var d in Enumerable.Range(1, 31).Where(d => d is not (22 or 23 or 27) && new DateOnly(2026, 12, d).DayOfWeek != DayOfWeek.Sunday))
                Punched(e, new DateOnly(2026, 12, d), "09:00", "17:00");
            var run = await RunPayroll();
            Assert.That(_context.HrPayslip.Single().PayableDays, Is.EqualTo(29m)); // 23 (second free day) and 27 (missed duty)
            var c = await Check(run, Manager());
            Assert.That(c.Unpaid.Single().Dates.Single().Day, Is.EqualTo(27));
            Assert.That(c.OutOfDate, Is.False);
        }

        // ── Staff logins ──

        private Task<GiveStaffLoginsResponseModel> GiveLogins(Guid caller, params HrEmployee[] who) =>
            new GiveStaffLoginsHandler(_context).Handle(new GiveStaffLoginsRequestModel { HospitalId = _hospital, CallerUserId = caller, EmployeeIds = who.Select(w => w.HrEmployeeId).ToList() }, CancellationToken.None);

        private HrEmployee WithMobile(string name, string mobile, Guid? hospital = null)
        {
            var e = Staff(name, hospital); e.ContactNumber = mobile; _context.SaveChanges(); return e;
        }

        [Test]
        public async Task StaffLogin_HasNoRole_AndOpensOnlyTheirOwnPage()
        {
            var hr = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_employees");
            var e = WithMobile("Ajmeri", "+91 78568 55904");
            var r = (await GiveLogins(hr, e)).Results.Single();
            Assert.That(r.Done, Is.True);
            var user = _context.Users.Single(u => u.MobileNumber == "7856855904");
            Assert.Multiple(() =>
            {
                Assert.That(e.UserId, Is.EqualTo(user.UserID));
                Assert.That(_context.UserRoles.Any(x => x.UserID == user.UserID), Is.False);
                Assert.That(_context.HospitalUsers.Count(h => h.UserID == user.UserID && h.HospitalID == _hospital), Is.EqualTo(1));
            });
            var page = await new GetMyHrHandler(_context).Handle(new GetMyHrRequestModel { HospitalId = _hospital, CallerUserId = user.UserID, Today = Today }, CancellationToken.None);
            Assert.That(page.Linked, Is.True);
            Assert.That((await GiveLogins(hr, e)).Results.Single().Problem, Does.Contain("Already"));
        }

        [Test]
        public async Task StaffLogin_RefusesWrongSharedOrForeignNumbers()
        {
            var hr = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_employees");
            var wrong = WithMobile("Mahzbi", "96611531846");
            var a = WithMobile("A", "9000000001"); var b = WithMobile("B", "9000000001");
            var foreign = WithMobile("Elsewhere", "9000000002");
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = "+919000000002", UserStatusId = 1 });
            _context.SaveChanges();
            var r = (await GiveLogins(hr, wrong, a, b, foreign)).Results;
            Assert.That(r, Has.Count.EqualTo(4));
            Assert.That(r.All(x => !x.Done && x.Problem != null), Is.True);
            Assert.That(r.Single(x => x.Name.StartsWith("Mahzbi")).Problem, Does.Contain("10-digit"));
        }

        [Test]
        public async Task StaffLogin_NeedsThePermission_AndOnlyReachesOwnHospital()
        {
            var e = WithMobile("Ajmeri", "7856855904");
            Assert.That((await GiveLogins(HrAuthSeed.SeedMember(_context, _hospital, "hr.view_dashboard"), e)).Forbidden, Is.True);
            var far = WithMobile("Far", "7856855905", Guid.NewGuid());
            Assert.That((await GiveLogins(HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_employees"), far)).Results, Is.Empty);
        }

        [Test]
        public async Task SameMobileAsALogin_CountsAsHavingOne_BeforeTheyAreLinked()
        {
            var caller = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_employees");
            var fahim = WithMobile("Fahim", "8002890676");
            var ajmeri = WithMobile("Ajmeri", "7856855904");
            var login = HrAuthSeed.SeedMember(_context, _hospital);
            var user = _context.Users.Find(login);
            if (user == null) _context.Users.Add(new User { UserID = login, MobileNumber = "+918002890676", UserStatusId = 1 });
            else user.MobileNumber = "+918002890676";
            _context.SaveChanges();

            var list = await new GetHrEmployeesHandler(_context).Handle(new GetHrEmployeesRequestModel { HospitalId = _hospital, LoggedInUserId = caller, PageNumber = 1, PageSize = 50 }, CancellationToken.None);
            Assert.That(list.Employees.Single(e => e.HrEmployeeId == fahim.HrEmployeeId).HasLogin, Is.True);
            Assert.That(list.Employees.Single(e => e.HrEmployeeId == ajmeri.HrEmployeeId).HasLogin, Is.False);
            Assert.That((await Person(fahim)).HasLogin, Is.True);
            Assert.That(fahim.UserId, Is.Null); // looking does not link
        }
    }
}
