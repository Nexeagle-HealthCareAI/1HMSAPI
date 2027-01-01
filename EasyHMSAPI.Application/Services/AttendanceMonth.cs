using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// Everything needed to say where each working staff member stood on each day of a range: attendance,
    /// duty plan, leave, weekly offs and holidays. Read once for the whole hospital, then asked per day,
    /// so the Day list, the To fix list, one person's calendar and the payroll check always follow the same rules.
    /// </summary>
    public sealed class AttendanceMonth
    {
        /// <summary>A punch this long after a shift ends still belongs to it, so a missing out is not certain before then.</summary>
        public static readonly TimeSpan OutGrace = new AttendanceEngineOptions().LateWindow;

        public DateTime Now { get; private init; }
        public List<HrEmployee> Staff { get; private init; } = new();
        public Dictionary<Guid, string> Departments { get; private init; } = new();
        public HashSet<Guid> WithReaderId { get; private init; } = new();
        public Dictionary<Guid, DateOnly> FirstRecorded { get; private init; } = new();

        private DateOnly _from, _to;
        private Dictionary<(Guid, DateOnly), HrAttendanceLog> _logs = new();
        private ILookup<Guid, HrDutyRoster> _duties = null!;
        private ILookup<Guid, HrLeaveRequest> _leave = null!;
        private PayrollCalendarPolicy _calendar = PayrollCalendarPolicy.Default;
        private Dictionary<Guid, DayOfWeek> _ownOff = new();

        public static DateTime IndiaNow() => DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(330), DateTimeKind.Unspecified);

        public static async Task<AttendanceMonth> LoadAsync(AppDbContext context, Guid hospitalId, DateOnly from, DateOnly to, DateTime? now, CancellationToken ct, Guid? only = null)
        {
            // One person is read whatever their status, so the record of someone who has left still opens.
            var people = context.HrEmployee.AsNoTracking().Where(e => e.HospitalId == hospitalId);
            people = only != null
                ? people.Where(e => e.HrEmployeeId == only)
                : people.Where(e => e.IsActive && e.Status != "INACTIVE" && e.Status != "EXITED");
            var staff = await people
                .OrderBy(e => e.FirstName).ThenBy(e => e.LastName)
                .ToListAsync(ct);
            var deptIds = staff.Select(e => e.DepartmentId).Distinct().ToList();

            // The duty plan is read a week either side: whether a person is planned at all that week decides
            // whether the plan or their weekly off says a day was free.
            var planFrom = PayrollCalendarPolicy.MondayOf(from);
            var planTo = PayrollCalendarPolicy.MondayOf(to).AddDays(6);

            var logs = await context.HrAttendanceLog.AsNoTracking()
                .Where(a => a.HrEmployee.HospitalId == hospitalId && (only == null || a.HrEmployeeId == only) && a.AttendanceDate >= planFrom && a.AttendanceDate <= planTo)
                .ToListAsync(ct);

            return new AttendanceMonth
            {
                Now = now ?? IndiaNow(),
                _from = from,
                _to = to,
                Staff = staff,
                Departments = await context.Departments.AsNoTracking().Where(d => deptIds.Contains(d.DepartmentID))
                    .ToDictionaryAsync(d => d.DepartmentID, d => d.Name, ct),
                WithReaderId = (await context.HrEmployeeDeviceUser.AsNoTracking().Where(m => m.HospitalId == hospitalId && (only == null || m.HrEmployeeId == only))
                    .Select(m => m.HrEmployeeId).ToListAsync(ct)).ToHashSet(),
                FirstRecorded = await context.HrAttendanceLog.AsNoTracking()
                    .Where(a => a.HrEmployee.HospitalId == hospitalId && (only == null || a.HrEmployeeId == only) && a.PunchIn != null)
                    .GroupBy(a => a.HrEmployeeId)
                    .Select(g => new { g.Key, First = g.Min(x => x.AttendanceDate) })
                    .ToDictionaryAsync(x => x.Key, x => x.First, ct),
                _logs = logs.GroupBy(l => (l.HrEmployeeId, l.AttendanceDate))
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.CreatedAt).First()),
                _duties = (await context.HrDutyRoster.AsNoTracking().Include(r => r.HrHospitalShift)
                    .Where(r => r.HospitalId == hospitalId && (only == null || r.HrEmployeeId == only) && r.RosterDate >= planFrom && r.RosterDate <= planTo
                             && r.Status != "CANCELLED" && r.Status != "SWAPPED")
                    .ToListAsync(ct)).ToLookup(r => r.HrEmployeeId),
                _leave = (await context.HrLeaveRequest.AsNoTracking()
                    .Where(l => l.HrEmployee.HospitalId == hospitalId && (only == null || l.HrEmployeeId == only) && l.StartDate <= to && l.EndDate >= from
                             && (l.Status == "APPROVED" || l.Status == "PENDING"))
                    .ToListAsync(ct)).ToLookup(l => l.HrEmployeeId),
                _calendar = await PayrollCalendarPolicy.LoadRangeAsync(context, hospitalId, from, to, ct),
                _ownOff = await PayrollCalendarPolicy.OwnWeeklyOffsAsync(context, hospitalId, ct),
            };
        }

        public HrAttendanceLog? Log(Guid employeeId, DateOnly date) => _logs.GetValueOrDefault((employeeId, date));

        public HrDutyRoster? Duty(Guid employeeId, DateOnly date) =>
            _duties[employeeId].Where(r => r.RosterDate == date).OrderBy(r => r.HrHospitalShift.StartTime).FirstOrDefault();

        public HrLeaveRequest? Leave(Guid employeeId, DateOnly date, string status) =>
            _leave[employeeId].FirstOrDefault(l => l.Status == status && l.StartDate <= date && l.EndDate >= date);

        public bool IsHoliday(DateOnly date) => _calendar.Holidays.Contains(date);

        /// <summary>
        /// A free day. When the person is on the duty plan that week, the plan decides; otherwise their own
        /// weekly off, or the hospital's when they have none.
        /// </summary>
        public bool IsOff(Guid employeeId, DateOnly date)
        {
            var monday = PayrollCalendarPolicy.MondayOf(date);
            if (_duties[employeeId].Any(r => r.RosterDate >= monday && r.RosterDate <= monday.AddDays(6)))
                return Duty(employeeId, date) == null;
            return _ownOff.TryGetValue(employeeId, out var own)
                ? own == date.DayOfWeek
                : _calendar.WeeklyOffDays.Contains(date.DayOfWeek);
        }

        public static bool IsOnCall(HrDutyRoster duty) => duty.IsOnCall || duty.HrHospitalShift.ShiftCode == "SFT_CALL";

        public static (DateTime Start, DateTime End) Times(HrDutyRoster duty)
        {
            var s = duty.HrHospitalShift;
            var shift = new RosteredShift(duty.RosterDate, s.ShiftCode, s.StartTime, s.EndTime, s.GracePeriodMinutes);
            return (shift.StartsAt, shift.EndsAt);
        }

        /// <summary>In but no out, and too late for the out to still come.</summary>
        public bool OutIsMissing(HrAttendanceLog log, HrDutyRoster? duty)
        {
            if (log.PunchIn == null || log.PunchOut != null || log.PunchSource == "MANUAL_OVERRIDE" || log.Status is "ABSENT" or "ON_LEAVE") return false;
            return duty != null && !IsOnCall(duty)
                ? Now > Times(duty).End + OutGrace
                : log.AttendanceDate < DateOnly.FromDateTime(Now);
        }

        /// <summary>What HR must settle about this day, or null when nothing is wrong with it.</summary>
        public AttendanceToFixDto? ToFix(HrEmployee e, DateOnly date)
        {
            var log = Log(e.HrEmployeeId, date);
            var duty = Duty(e.HrEmployeeId, date);
            string kind;
            if (log?.PunchIn != null)
            {
                if (!OutIsMissing(log, duty)) return null;
                kind = "NO_PUNCH_OUT";
            }
            else
            {
                if (log != null && (log.PunchSource == "MANUAL_OVERRIDE" || log.Status != "ABSENT")) return null;
                if (Leave(e.HrEmployeeId, date, "APPROVED") != null) return null;
                if (duty != null)
                {
                    if (IsOnCall(duty) || Now <= Times(duty).End) return null;
                }
                else if (date >= DateOnly.FromDateTime(Now) || IsHoliday(date) || IsOff(e.HrEmployeeId, date)) return null;
                kind = "NO_PUNCH";
            }

            var times = duty != null && !IsOnCall(duty) ? Times(duty) : ((DateTime Start, DateTime End)?)null;
            return new AttendanceToFixDto
            {
                EmployeeId = e.HrEmployeeId,
                Name = $"{e.FirstName} {e.LastName}".Trim(),
                EmployeeCode = e.EmployeeCode,
                Designation = e.Designation,
                Date = date,
                Kind = kind,
                PunchIn = log?.PunchIn,
                Status = log?.Status,
                ShiftStart = times?.Start,
                ShiftEnd = times?.End,
                LeaveWaiting = Leave(e.HrEmployeeId, date, "PENDING") != null,
            };
        }

        /// <summary>The person's recorded days in the range, one per date.</summary>
        public IEnumerable<HrAttendanceLog> Logs(Guid employeeId) => _logs.Values.Where(l => l.HrEmployeeId == employeeId && l.AttendanceDate >= _from && l.AttendanceDate <= _to);

        /// <summary>The calendar payroll pays this person by (see PayrollCalendarPolicy.LoadForStaffAsync).</summary>
        public PayrollCalendarPolicy PayCalendar(HrEmployee e)
        {
            var calendar = _ownOff.TryGetValue(e.HrEmployeeId, out var own) ? _calendar with { WeeklyOffDays = new HashSet<DayOfWeek> { own } } : _calendar;
            var paid = _logs.Values.Where(l => l.HrEmployeeId == e.HrEmployeeId && PayrollCalendarPolicy.PaysInFull(l.Status)).Select(l => l.AttendanceDate).ToHashSet();
            return calendar.WithPlan(_duties[e.HrEmployeeId].Select(d => d.RosterDate), paid, e.DateOfJoining);
        }
    }
}
