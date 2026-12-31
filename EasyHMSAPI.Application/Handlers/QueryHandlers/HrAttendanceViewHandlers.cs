using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    public class GetAttendanceDayHandler : IRequestHandler<GetAttendanceDayRequestModel, GetAttendanceDayResponseModel>
    {
        private readonly AppDbContext _context;
        public GetAttendanceDayHandler(AppDbContext context) => _context = context;

        public async Task<GetAttendanceDayResponseModel> Handle(GetAttendanceDayRequestModel request, CancellationToken cancellationToken)
        {
            var date = request.Date;
            var month = await AttendanceMonth.LoadAsync(_context, request.HospitalId, date, date, request.Now, cancellationToken);
            return new GetAttendanceDayResponseModel
            {
                Date = date,
                Now = month.Now,
                Rows = month.Staff.Where(e => e.DateOfJoining <= date).Select(e => Row(month, e, date)).ToList(),
            };
        }

        private static AttendanceDayRowDto Row(AttendanceMonth month, HrEmployee e, DateOnly date)
        {
            var log = month.Log(e.HrEmployeeId, date);
            var duty = month.Duty(e.HrEmployeeId, date);
            var byHr = log?.PunchSource == "MANUAL_OVERRIDE";
            var row = new AttendanceDayRowDto
            {
                EmployeeId = e.HrEmployeeId,
                Name = $"{e.FirstName} {e.LastName}".Trim(),
                EmployeeCode = e.EmployeeCode,
                Designation = e.Designation,
                DepartmentName = month.Departments.GetValueOrDefault(e.DepartmentId),
                ShiftName = duty?.HrHospitalShift.ShiftName,
                ShiftStart = duty?.HrHospitalShift.StartTime,
                ShiftEnd = duty?.HrHospitalShift.EndTime,
                PunchIn = log?.PunchIn,
                PunchOut = log?.PunchOut,
                HasReaderId = month.WithReaderId.Contains(e.HrEmployeeId),
                CorrectedByHr = byHr,
            };

            if (log?.Status == "ABSENT") { row.State = "ABSENT"; return row; }

            var leave = month.Leave(e.HrEmployeeId, date, "APPROVED");
            if (log?.Status == "ON_LEAVE" || (leave != null && log?.PunchIn == null))
            {
                row.State = "LEAVE";
                row.LeaveType = leave?.LeaveType;
                return row;
            }

            if (log != null)
            {
                Worked(month, row, log, duty, byHr);
                return row;
            }

            row.State = Unpunched(month, e, duty, date);
            return row;
        }

        private static void Worked(AttendanceMonth month, AttendanceDayRowDto row, HrAttendanceLog log, HrDutyRoster? duty, bool byHr)
        {
            if (log.PunchIn is not { } punchIn)
            {
                row.State = "PRESENT"; // HR recorded the day without times
                return;
            }

            var end = log.PunchOut;
            if (end != null) row.State = "LEFT";
            else if (month.OutIsMissing(log, duty)) row.State = "NO_PUNCH_OUT";
            else if (byHr && log.AttendanceDate < DateOnly.FromDateTime(month.Now)) row.State = "PRESENT";
            else { row.State = "IN"; end = month.Now; }
            if (end >= punchIn) row.MinutesWorked = (int)(end.Value - punchIn).TotalMinutes;

            if (duty == null || AttendanceMonth.IsOnCall(duty)) return;
            var (shiftStart, shiftEnd) = AttendanceMonth.Times(duty);
            // HR's own word on the day stands: a correction to Present clears the late mark.
            var late = byHr ? log.Status == "LATE" : punchIn > shiftStart.AddMinutes(duty.HrHospitalShift.GracePeriodMinutes);
            if (late && punchIn > shiftStart) row.MinutesLate = (int)(punchIn - shiftStart).TotalMinutes;
            if (!byHr && log.PunchOut < shiftEnd.AddMinutes(-duty.HrHospitalShift.GracePeriodMinutes))
                row.MinutesEarly = (int)(shiftEnd - log.PunchOut.Value).TotalMinutes;
        }

        private static string Unpunched(AttendanceMonth month, HrEmployee e, HrDutyRoster? duty, DateOnly date)
        {
            if (duty != null)
            {
                if (AttendanceMonth.IsOnCall(duty)) return "ON_CALL";
                return month.Now < AttendanceMonth.Times(duty).Start ? "STARTS_LATER" : "NOT_IN";
            }
            if (month.IsHoliday(date)) return "HOLIDAY";
            return month.IsOff(e.HrEmployeeId, date) ? "OFF" : "NO_PUNCH";
        }
    }

    public class GetAttendanceToFixHandler : IRequestHandler<GetAttendanceToFixRequestModel, GetAttendanceToFixResponseModel>
    {
        private readonly AppDbContext _context;
        public GetAttendanceToFixHandler(AppDbContext context) => _context = context;

        public async Task<GetAttendanceToFixResponseModel> Handle(GetAttendanceToFixRequestModel request, CancellationToken cancellationToken)
        {
            var now = request.Now ?? AttendanceMonth.IndiaNow();
            var today = DateOnly.FromDateTime(now);
            var year = request.Year is >= 2000 and <= 2100 ? request.Year : today.Year;
            var number = request.Month is >= 1 and <= 12 ? request.Month : today.Month;
            var first = new DateOnly(year, number, 1);
            var last = first.AddMonths(1).AddDays(-1);
            if (last > today) last = today;
            var result = new GetAttendanceToFixResponseModel { Year = year, Month = number };
            if (first > today) return result;

            var month = await AttendanceMonth.LoadAsync(_context, request.HospitalId, first, last, now, cancellationToken);
            foreach (var e in month.Staff)
            {
                // Until a person's first punch arrives, an empty day says their reader ID is not linked, not
                // that they were away.
                if (!month.FirstRecorded.TryGetValue(e.HrEmployeeId, out var started)) { result.StaffWithoutAttendance++; continue; }
                var from = new[] { first, started, e.DateOfJoining }.Max();
                for (var d = from; d <= last; d = d.AddDays(1))
                    if (Item(month, e, d, today) is { } item) result.Items.Add(item);
            }
            result.Items = result.Items.OrderByDescending(i => i.Date).ThenBy(i => i.Name).ToList();
            return result;
        }

        private static AttendanceToFixDto? Item(AttendanceMonth month, HrEmployee e, DateOnly date, DateOnly today)
        {
            var log = month.Log(e.HrEmployeeId, date);
            var duty = month.Duty(e.HrEmployeeId, date);
            string kind;
            if (log?.PunchIn != null)
            {
                if (!month.OutIsMissing(log, duty)) return null;
                kind = "NO_PUNCH_OUT";
            }
            else
            {
                if (log != null && (log.PunchSource == "MANUAL_OVERRIDE" || log.Status != "ABSENT")) return null;
                if (month.Leave(e.HrEmployeeId, date, "APPROVED") != null) return null;
                if (duty != null)
                {
                    if (AttendanceMonth.IsOnCall(duty) || month.Now <= AttendanceMonth.Times(duty).End) return null;
                }
                else if (date >= today || month.IsHoliday(date) || month.IsOff(e.HrEmployeeId, date)) return null;
                kind = "NO_PUNCH";
            }

            var times = duty != null && !AttendanceMonth.IsOnCall(duty) ? AttendanceMonth.Times(duty) : ((DateTime Start, DateTime End)?)null;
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
                LeaveWaiting = month.Leave(e.HrEmployeeId, date, "PENDING") != null,
            };
        }
    }

    public class GetHrWeeklyOffsHandler : IRequestHandler<GetHrWeeklyOffsRequestModel, GetHrWeeklyOffsResponseModel>
    {
        private readonly AppDbContext _context;
        public GetHrWeeklyOffsHandler(AppDbContext context) => _context = context;

        public async Task<GetHrWeeklyOffsResponseModel> Handle(GetHrWeeklyOffsRequestModel request, CancellationToken cancellationToken)
        {
            var today = DateOnly.FromDateTime(AttendanceMonth.IndiaNow());
            var policy = await PayrollCalendarPolicy.LoadRangeAsync(_context, request.HospitalId, today, today, cancellationToken);
            var own = await _context.Set<HrEmployeeWeeklyOff>().AsNoTracking()
                .Where(w => w.HospitalId == request.HospitalId)
                .ToDictionaryAsync(w => w.HrEmployeeId, w => w.DayCode, cancellationToken);
            var staff = await _context.HrEmployee.AsNoTracking()
                .Where(e => e.HospitalId == request.HospitalId && e.IsActive && e.Status != "INACTIVE" && e.Status != "EXITED")
                .OrderBy(e => e.FirstName).ThenBy(e => e.LastName)
                .Select(e => new StaffWeeklyOffDto { EmployeeId = e.HrEmployeeId, Name = (e.FirstName + " " + e.LastName).Trim(), EmployeeCode = e.EmployeeCode, Designation = e.Designation })
                .ToListAsync(cancellationToken);
            foreach (var s in staff) s.Day = own.GetValueOrDefault(s.EmployeeId);
            return new GetHrWeeklyOffsResponseModel
            {
                HospitalDays = PayrollCalendarPolicy.FormatWeeklyOffDays(policy.WeeklyOffDays).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                Staff = staff,
            };
        }
    }

    public class SetHrWeeklyOffHandler : IRequestHandler<SetHrWeeklyOffRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public SetHrWeeklyOffHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(SetHrWeeklyOffRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            var code = HrStaffRecordGuard.Clean(request.Day)?.ToUpperInvariant();
            if (code != null && (code.Length != 3 || PayrollCalendarPolicy.ParseWeeklyOffDays(code).Count != 1))
                return HrStaffRecordGuard.Invalid("Choose a day of the week.");

            var row = await _context.Set<HrEmployeeWeeklyOff>().FirstOrDefaultAsync(w => w.HrEmployeeId == employee!.HrEmployeeId, cancellationToken);
            if (code == null)
            {
                if (row != null) _context.Remove(row);
            }
            else
            {
                if (row == null)
                {
                    row = new HrEmployeeWeeklyOff { HrEmployeeId = employee!.HrEmployeeId, HospitalId = employee.HospitalId };
                    _context.Add(row);
                }
                row.DayCode = code;
                row.UpdatedAt = DateTime.UtcNow;
                row.UpdatedByUserId = request.CallerUserId;
            }
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Weekly off saved.", Id = employee!.HrEmployeeId };
        }
    }
}
