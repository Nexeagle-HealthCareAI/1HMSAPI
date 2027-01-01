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
        private static readonly string[] TypeOrder = { "CASUAL", "SICK", "EARNED", "COMP_OFF", "CME", "MATERNITY" };
        private readonly AppDbContext _context;
        public GetMyHrHandler(AppDbContext context) => _context = context;

        public async Task<GetMyHrResponseModel> Handle(GetMyHrRequestModel request, CancellationToken cancellationToken)
        {
            var today = request.Today ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
            var year = request.Year ?? today.Year;
            var month = request.Month is >= 1 and <= 12 ? request.Month.Value : today.Month;

            var employee = await MyHrLink.FindOrLinkAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
            if (employee == null)
                return new GetMyHrResponseModel { Success = true, Linked = false, Message = MyHrLink.NotLinkedMessage, Year = year, Month = month };

            var ids = new[] { request.CallerUserId };
            var isHead = (await HrAccess.HeadsAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
            var isManager = !isHead && (await HrAccess.ManagersAsync(_context, request.HospitalId, ids, cancellationToken)).Count > 0;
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
            await HrLeaveRouting.AnnotateAsync(_context, request.HospitalId, request.CallerUserId, requests, cancellationToken);

            // The month's calendar: recorded attendance, weekly offs and holidays.
            var first = new DateOnly(year, month, 1);
            var last = first.AddMonths(1).AddDays(-1);
            var logs = await _context.HrAttendanceLog.AsNoTracking()
                .Where(a => a.HrEmployeeId == employee.HrEmployeeId && a.AttendanceDate >= first && a.AttendanceDate <= last)
                .ToListAsync(cancellationToken);
            var policy = await PayrollCalendarPolicy.LoadForStaffAsync(_context, request.HospitalId, employee.HrEmployeeId, first, last, cancellationToken);
            var days = new List<MyAttendanceDayDto>();
            for (var d = first; d <= last; d = d.AddDays(1))
            {
                var log = logs.Where(l => l.AttendanceDate == d).OrderByDescending(l => l.CreatedAt).FirstOrDefault();
                var day = new MyAttendanceDayDto { Date = d };
                if (log != null)
                {
                    day.Status = log.Status;
                    day.PunchIn = log.PunchIn;
                    day.PunchOut = log.PunchOut;
                    day.Hours = log.TotalHoursWorked;
                    day.Note = log.Notes;
                }
                else if (d < employee.DateOfJoining) day.Status = "NONE";
                else if (policy.Holidays.Contains(d)) day.Status = "HOLIDAY";
                else if (policy.WeeklyOffDays.Contains(d.DayOfWeek)) day.Status = "WEEKLY_OFF";
                days.Add(day);
            }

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
                Name = $"{employee.FirstName} {employee.LastName}".Trim(),
                EmployeeCode = employee.EmployeeCode,
                Designation = employee.Designation,
                DepartmentName = dept,
                DateOfJoining = employee.DateOfJoining,
                IsHead = isHead,
                IsManager = isManager,
                ApproverText = await HrLeaveRouting.ApproverTextAsync(_context, request.HospitalId, isHead, isManager, cancellationToken),
                Year = year,
                Month = month,
                Balances = balances,
                Requests = requests,
                Days = days,
                Duties = duties,
            };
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
