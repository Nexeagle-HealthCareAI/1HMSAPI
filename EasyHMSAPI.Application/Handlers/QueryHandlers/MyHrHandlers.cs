using System.Text.Json.Serialization;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    public class GetMyHrHandler : IRequestHandler<GetMyHrRequestModel, GetMyHrResponseModel>
    {
        private readonly AppDbContext _context;
        public GetMyHrHandler(AppDbContext context) => _context = context;

        public async Task<GetMyHrResponseModel> Handle(GetMyHrRequestModel request, CancellationToken cancellationToken)
        {
            var now = request.Today?.ToDateTime(new TimeOnly(12, 0)) ?? AttendanceMonth.IndiaNow();
            var employee = await MyHrLink.FindOrLinkAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
            var ids = new[] { request.CallerUserId };
            var isHead = (await HrAccess.HeadsAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
            var isManager = !isHead && (await HrAccess.ManagersAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
            if (employee == null)
                return new GetMyHrResponseModel
                {
                    Success = true,
                    Linked = false,
                    Message = MyHrLink.NotLinkedMessage,
                    IsHead = isHead,
                    IsManager = isManager,
                    HasLogin = true,
                    LoginMobile = await _context.Users.Where(u => u.UserID == request.CallerUserId).Select(u => u.MobileNumber).FirstOrDefaultAsync(cancellationToken),
                    Year = request.Year ?? now.Year,
                    Month = request.Month is >= 1 and <= 12 ? request.Month.Value : now.Month,
                };
            return await StaffHrPage.BuildAsync(_context, employee, request.CallerUserId, isHead, isManager, request.Year, request.Month, now, cancellationToken);
        }
    }

    /// <summary>
    /// The same page for one staff member, opened by HR: most staff never sign in, so HR looks after their
    /// leave and attendance for them.
    /// </summary>
    public class GetStaffHrHandler : IRequestHandler<GetStaffHrRequestModel, GetMyHrResponseModel>
    {
        private readonly AppDbContext _context;
        public GetStaffHrHandler(AppDbContext context) => _context = context;

        public async Task<GetMyHrResponseModel> Handle(GetStaffHrRequestModel request, CancellationToken cancellationToken)
        {
            var keys = await HrAccess.KeysAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
            var isAdmin = await CallerGuards.IsAdminAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
            var employee = await _context.HrEmployee.AsNoTracking()
                .FirstOrDefaultAsync(e => e.HrEmployeeId == request.HrEmployeeId && e.HospitalId == request.HospitalId, cancellationToken);
            if (employee == null)
                return new GetMyHrResponseModel { Success = false, Message = "Staff member not found at this hospital." };

            var ids = employee.UserId.HasValue ? new[] { employee.UserId.Value } : Array.Empty<Guid>();
            var isHead = (await HrAccess.HeadsAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
            var isManager = !isHead && (await HrAccess.ManagersAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
            var page = await StaffHrPage.BuildAsync(_context, employee, request.CallerUserId, isHead, isManager, request.Year, request.Month,
                request.Now ?? AttendanceMonth.IndiaNow(), cancellationToken);

            // Why someone took leave can be about their health: only people who handle leave or staff records see it.
            if (!isAdmin && !keys.Contains("hr.manage_leaves") && !keys.Contains("hr.manage_employees"))
                foreach (var r in page.Requests) r.Reason = "";
            return page;
        }
    }

    /// <summary>One person's leave and attendance, the same whether they or HR open it.</summary>
    internal static class StaffHrPage
    {
        private static readonly string[] TypeOrder = { "CASUAL", "SICK", "EARNED", "COMP_OFF", "CME", "MATERNITY" };

        public static async Task<GetMyHrResponseModel> BuildAsync(AppDbContext _context, HrEmployee employee, Guid callerUserId, bool isHead, bool isManager,
            int? askedYear, int? askedMonth, DateTime now, CancellationToken cancellationToken)
        {
            var today = DateOnly.FromDateTime(now);
            var year = askedYear is >= 2000 and <= 2100 ? askedYear.Value : today.Year;
            var month = askedMonth is >= 1 and <= 12 ? askedMonth.Value : today.Month;
            var hospitalId = employee.HospitalId;
            var dept = await _context.Departments.Where(d => d.DepartmentID == employee.DepartmentId).Select(d => d.Name).FirstOrDefaultAsync(cancellationToken);

            // Leave left this year, less what is waiting for a decision.
            var balance = await _context.HrLeaveBalance.AsNoTracking()
                .FirstOrDefaultAsync(b => b.HrEmployeeId == employee.HrEmployeeId && b.Year == year, cancellationToken)
                ?? new HrLeaveBalance { HrEmployeeId = employee.HrEmployeeId, Year = year };
            var pending = await _context.HrLeaveRequest
                .Where(l => l.HrEmployeeId == employee.HrEmployeeId && l.Status == "PENDING" && l.StartDate.Year == year)
                .GroupBy(l => l.LeaveType)
                .Select(g => new { g.Key, Days = g.Sum(x => x.TotalDays) })
                .ToListAsync(cancellationToken);
            var used = new Dictionary<string, decimal>
            {
                ["CASUAL"] = balance.CasualLeaveUsed,
                ["SICK"] = balance.SickLeaveUsed,
                ["EARNED"] = balance.EarnedLeaveUsed,
            };
            var balances = TypeOrder
                .Select(t => new MyLeaveBalanceDto
                {
                    LeaveType = t,
                    Left = ApplyHrLeaveHandler.Available(balance, t),
                    Used = used.TryGetValue(t, out var u) ? u : 0m,
                    Pending = pending.FirstOrDefault(p => p.Key == t)?.Days ?? 0m,
                })
                // Maternity shows only once it has been granted or used.
                .Where(b => b.LeaveType != "MATERNITY" || b.Left != 0 || b.Pending != 0)
                .ToList();

            var requests = await _context.HrLeaveRequest
                .Where(l => l.HrEmployeeId == employee.HrEmployeeId)
                .OrderByDescending(l => l.CreatedAt)
                .Take(30)
                .Select(l => new HrLeaveRequestDto
                {
                    Id = l.HrLeaveRequestId,
                    EmployeeId = l.HrEmployeeId,
                    EmployeeName = l.HrEmployee.FirstName + " " + l.HrEmployee.LastName,
                    EmployeeCode = l.HrEmployee.EmployeeCode,
                    DepartmentName = dept ?? "",
                    LeaveType = l.LeaveType,
                    StartDate = l.StartDate,
                    EndDate = l.EndDate,
                    TotalDays = l.TotalDays,
                    Reason = l.Reason,
                    Status = l.Status,
                    ApprovedById = l.ApprovedByUserId,
                    ApprovedAt = l.ApprovedAt,
                    RejectionReason = l.RejectionReason,
                    CreatedAt = l.CreatedAt,
                    ApplicantUserId = l.HrEmployee.UserId,
                })
                .ToListAsync(cancellationToken);
            await HrLeaveRouting.AnnotateAsync(_context, hospitalId, callerUserId, requests, cancellationToken);

            // The month's calendar: recorded attendance, weekly offs and holidays.
            var first = new DateOnly(year, month, 1);
            var last = first.AddMonths(1).AddDays(-1);
            var record = await AttendanceMonth.LoadAsync(_context, hospitalId, first, last, now, cancellationToken, employee.HrEmployeeId);
            DateOnly? firstPunch = record.FirstRecorded.TryGetValue(employee.HrEmployeeId, out var started) ? started : null;
            var from = first.ToDateTime(TimeOnly.MinValue);
            var to = last.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var punches = (await _context.Set<HrBiometricPunch>().AsNoTracking()
                    .Where(p => p.HospitalId == hospitalId && p.HrEmployeeId == employee.HrEmployeeId && p.PunchTime >= from && p.PunchTime < to)
                    .OrderBy(p => p.PunchTime).Select(p => p.PunchTime).ToListAsync(cancellationToken))
                .Distinct().ToLookup(DateOnly.FromDateTime);
            var days = new List<MyAttendanceDayDto>();
            for (var d = first; d <= last; d = d.AddDays(1))
                days.Add(Day(record, employee, d, firstPunch, punches[d]));

            var duties = await _context.HrDutyRoster.AsNoTracking()
                .Where(r => r.HrEmployeeId == employee.HrEmployeeId && r.RosterDate >= today && r.RosterDate <= today.AddDays(6) && r.Status != "CANCELLED")
                .OrderBy(r => r.RosterDate)
                .Select(r => new MyDutyDto
                {
                    Date = r.RosterDate,
                    ShiftName = r.HrHospitalShift.ShiftName,
                    Start = r.HrHospitalShift.StartTime,
                    End = r.HrHospitalShift.EndTime,
                    IsOnCall = r.IsOnCall,
                })
                .ToListAsync(cancellationToken);

            return new GetMyHrResponseModel
            {
                Success = true,
                Linked = true,
                HrEmployeeId = employee.HrEmployeeId,
                HasLogin = employee.UserId != null
                    || (MyHrLink.Last10(employee.ContactNumber) is { } mobile && (await MyHrLink.LoginMobilesAsync(_context, hospitalId, cancellationToken)).Contains(mobile)),
                HasReaderId = record.WithReaderId.Contains(employee.HrEmployeeId),
                FirstPunch = firstPunch,
                Name = $"{employee.FirstName} {employee.LastName}".Trim(),
                EmployeeCode = employee.EmployeeCode,
                Designation = employee.Designation,
                DepartmentName = dept,
                DateOfJoining = employee.DateOfJoining,
                IsHead = isHead,
                IsManager = isManager,
                ApproverText = await HrLeaveRouting.ApproverTextAsync(_context, hospitalId, isHead, isManager, cancellationToken),
                Year = year,
                Month = month,
                Balances = balances,
                Requests = requests,
                Days = days,
                Duties = duties,
            };
        }

        private static MyAttendanceDayDto Day(AttendanceMonth record, HrEmployee employee, DateOnly date, DateOnly? firstPunch, IEnumerable<DateTime> punches)
        {
            var id = employee.HrEmployeeId;
            var log = record.Log(id, date);
            var duty = record.Duty(id, date);
            var day = new MyAttendanceDayDto
            {
                Date = date,
                Punches = punches.ToList(),
                CorrectedByHr = log?.PunchSource == "MANUAL_OVERRIDE",
                LeaveWaiting = record.Leave(id, date, "PENDING") != null,
            };
            if (duty != null && !AttendanceMonth.IsOnCall(duty)) (day.ShiftStart, day.ShiftEnd) = AttendanceMonth.Times(duty);

            var wrong = record.ToFix(employee, date)?.Kind;
            if (log != null)
            {
                day.Status = wrong == "NO_PUNCH_OUT" ? "MISSED_PUNCH" : log.Status;
                day.PunchIn = log.PunchIn;
                day.PunchOut = log.PunchOut;
                day.Hours = log.TotalHoursWorked;
                day.Note = log.Notes;
            }
            else if (date < employee.DateOfJoining) day.Status = "NONE";
            else if (record.Leave(id, date, "APPROVED") != null) day.Status = "ON_LEAVE";
            else if (wrong == "NO_PUNCH") day.Status = date >= firstPunch ? "NO_PUNCH" : "NONE";
            else if (duty != null) day.Status = "NONE";
            else if (record.IsHoliday(date)) day.Status = "HOLIDAY";
            else if (record.IsOff(id, date)) day.Status = "WEEKLY_OFF";
            return day;
        }
    }

    /// <summary>Withdraws one of the caller's own leave requests while it is still waiting for a decision.</summary>
    public class CancelMyHrLeaveRequestModel : IRequest<SimpleHrResponseModel>
    {
        [JsonIgnore] public Guid LeaveId { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
    }

    public class CancelMyHrLeaveHandler : IRequestHandler<CancelMyHrLeaveRequestModel, SimpleHrResponseModel>
    {
        private readonly AppDbContext _context;
        public CancelMyHrLeaveHandler(AppDbContext context) => _context = context;

        public async Task<SimpleHrResponseModel> Handle(CancelMyHrLeaveRequestModel request, CancellationToken cancellationToken)
        {
            var leave = await _context.HrLeaveRequest.Include(l => l.HrEmployee)
                .FirstOrDefaultAsync(l => l.HrLeaveRequestId == request.LeaveId, cancellationToken);
            if (leave == null || leave.HrEmployee.UserId != request.CallerUserId || request.CallerUserId == Guid.Empty)
                return new SimpleHrResponseModel { Success = false, Message = "Leave request not found." };
            if (leave.Status != "PENDING")
                return new SimpleHrResponseModel { Success = false, Message = $"This request is already {leave.Status.ToLowerInvariant()}. Ask HR to change it." };

            leave.Status = "CANCELLED";
            await _context.SaveChangesAsync(cancellationToken);
            return new SimpleHrResponseModel { Success = true, Message = "Leave request withdrawn." };
        }
    }
}
