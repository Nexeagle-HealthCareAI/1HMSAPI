using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// Records a leave application for a staff member. The days counted leave out the hospital's
    /// weekly offs and declared holidays (the same calendar payroll uses), and the request is refused
    /// when it overlaps another pending or approved leave or when the balance, less what is already
    /// pending, would not cover it.
    /// </summary>
    public class ApplyHrLeaveHandler : IRequestHandler<ApplyHrLeaveRequestModel, ApplyHrLeaveResponseModel>
    {
        public static readonly HashSet<string> LeaveTypes = new() { "CASUAL", "SICK", "EARNED", "COMP_OFF", "MATERNITY", "CME" };

        private readonly AppDbContext _context;

        public ApplyHrLeaveHandler(AppDbContext context) => _context = context;

        public async Task<ApplyHrLeaveResponseModel> Handle(ApplyHrLeaveRequestModel request, CancellationToken cancellationToken)
        {
            HrEmployee? employee;
            if (request.SelfService)
            {
                // Anyone applies for their own leave; the staff record is found from their login.
                employee = await MyHrLink.FindOrLinkAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
                if (employee == null)
                    return new ApplyHrLeaveResponseModel { NotFound = true, Message = MyHrLink.NotLinkedMessage };
            }
            else
            {
                var allowed = await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_leaves", cancellationToken)
                           || await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_employees", cancellationToken);
                if (!allowed)
                    return new ApplyHrLeaveResponseModel { Forbidden = true, Message = "You do not have permission to enter leave at this hospital." };

                employee = await _context.HrEmployee
                    .FirstOrDefaultAsync(e => e.HrEmployeeId == request.HrEmployeeId && e.HospitalId == request.HospitalId, cancellationToken);
                if (employee == null)
                    return new ApplyHrLeaveResponseModel { NotFound = true, Message = "Staff member not found at this hospital." };
                // So an HR manager's leave entered by HR still goes to the Admin doctor.
                await MyHrLink.LinkByMobileAsync(_context, employee, cancellationToken);
            }
            if (!employee.IsActive || employee.Status == "EXITED")
                return Fail("This staff member has exited; leave cannot be entered for them.");

            var type = request.LeaveType?.Trim().ToUpperInvariant() ?? string.Empty;
            if (!LeaveTypes.Contains(type))
                return Fail("Leave type must be CASUAL, SICK, EARNED, COMP_OFF, MATERNITY or CME.");
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Fail("Enter the reason for the leave.");
            if (request.EndDate < request.StartDate)
                return Fail("The leave cannot end before it starts.");
            if (request.StartDate < employee.DateOfJoining)
                return Fail($"Leave cannot start before the joining date ({employee.DateOfJoining:dd MMM yyyy}).");
            if (request.StartDate.Year != request.EndDate.Year)
                return Fail("Balances are kept per year; enter a leave that crosses 31 December as two requests.");
            if (request.IsHalfDay && request.StartDate != request.EndDate)
                return Fail("A half day must start and end on the same date.");

            var overlapping = await _context.HrLeaveRequest.AnyAsync(l =>
                l.HrEmployeeId == employee.HrEmployeeId
                && (l.Status == "PENDING" || l.Status == "APPROVED")
                && l.StartDate <= request.EndDate && l.EndDate >= request.StartDate, cancellationToken);
            if (overlapping)
                return Fail("These dates overlap a leave that is already pending or approved.");

            // Count working days only, using the same weekly offs and holidays as payroll.
            var policy = await LoadPolicyAsync(employee.HospitalId, request.StartDate, request.EndDate, cancellationToken);
            decimal days = 0;
            for (var d = request.StartDate; d <= request.EndDate; d = d.AddDays(1))
            {
                if (policy.WeeklyOffDays.Contains(d.DayOfWeek) || policy.Holidays.Contains(d)) continue;
                days += 1;
            }
            if (request.IsHalfDay && days > 0) days = 0.5m;
            if (days == 0)
                return Fail("Every day in that range is a weekly off or a holiday, so there is no leave to take.");

            var year = request.StartDate.Year;
            var balanceRow = await _context.HrLeaveBalance.AsNoTracking()
                .FirstOrDefaultAsync(b => b.HrEmployeeId == employee.HrEmployeeId && b.Year == year, cancellationToken)
                ?? new HrLeaveBalance { HrEmployeeId = employee.HrEmployeeId, Year = year };
            var available = Available(balanceRow, type);
            var pending = await _context.HrLeaveRequest
                .Where(l => l.HrEmployeeId == employee.HrEmployeeId && l.Status == "PENDING" && l.LeaveType == type && l.StartDate.Year == year)
                .SumAsync(l => (decimal?)l.TotalDays, cancellationToken) ?? 0m;
            var after = available - pending - days;
            // Maternity leave is a statutory entitlement (Maternity Benefit Act), not an annual quota,
            // so it is never refused for want of a balance.
            if (after < 0 && type != "MATERNITY")
                return Fail($"Not enough {type.Replace('_', ' ').ToLowerInvariant()} leave: {available - pending:0.#} day(s) left after pending requests, {days:0.#} asked.");

            var leave = new HrLeaveRequest
            {
                HrLeaveRequestId = Guid.NewGuid(),
                HrEmployeeId = employee.HrEmployeeId,
                LeaveType = type,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                TotalDays = days,
                Reason = request.Reason.Trim(),
                MedicalCertificateUrl = string.IsNullOrWhiteSpace(request.MedicalCertificateUrl) ? null : request.MedicalCertificateUrl.Trim(),
                Status = "PENDING",
                CreatedAt = DateTime.UtcNow,
            };
            _context.HrLeaveRequest.Add(leave);
            await _context.SaveChangesAsync(cancellationToken);

            var applicantIds = employee.UserId.HasValue ? new[] { employee.UserId.Value } : Array.Empty<Guid>();
            var applicantIsHead = (await HrAccess.HeadsAsync(_context, employee.HospitalId, applicantIds, cancellationToken)).Count > 0;
            var applicantIsManager = !applicantIsHead && (await HrAccess.ManagersAsync(_context, employee.HospitalId, applicantIds, cancellationToken)).Count > 0;

            if (applicantIsHead && request.SelfService)
            {
                // The Admin doctor is head of HR: their own leave is recorded, not sent for approval.
                var recorded = await new DecideHrLeaveHandler(_context).Handle(new DecideHrLeaveRequestModel
                {
                    LeaveId = leave.HrLeaveRequestId,
                    Status = "APPROVED",
                    ApprovedByUserId = request.CallerUserId,
                    RecordedByHead = true,
                }, cancellationToken);
                if (recorded.Success)
                    return new ApplyHrLeaveResponseModel
                    {
                        Success = true,
                        Message = $"Leave recorded for {days:0.#} day(s).",
                        LeaveId = leave.HrLeaveRequestId,
                        TotalDays = days,
                        BalanceAfter = type == "MATERNITY" ? null : after,
                        Status = "APPROVED",
                        ApproverText = "Recorded straight away.",
                    };
            }

            var approverText = await HrLeaveRouting.ApproverTextAsync(_context, employee.HospitalId, applicantIsHead, applicantIsManager, cancellationToken);
            return new ApplyHrLeaveResponseModel
            {
                Success = true,
                Message = $"Leave entered for {days:0.#} day(s); it is waiting for approval.",
                LeaveId = leave.HrLeaveRequestId,
                TotalDays = days,
                BalanceAfter = type == "MATERNITY" ? null : after,
                Status = "PENDING",
                ApproverText = approverText,
            };
        }

        public static decimal Available(HrLeaveBalance b, string type) => type switch
        {
            "CASUAL" => b.CasualLeaveBalance,
            "SICK" => b.SickLeaveBalance,
            "EARNED" => b.EarnedLeaveBalance,
            "COMP_OFF" => b.CompOffBalance,
            "MATERNITY" => b.MaternityLeaveBalance,
            "CME" => b.CmeLeaveBalance,
            _ => 0m,
        };

        private async Task<PayrollCalendarPolicy> LoadPolicyAsync(Guid hospitalId, DateOnly from, DateOnly to, CancellationToken ct)
        {
            var settings = await _context.Set<HrPayrollSettings>().AsNoTracking().FirstOrDefaultAsync(s => s.HospitalId == hospitalId, ct);
            var holidays = await _context.Set<HrHoliday>().AsNoTracking()
                .Where(h => h.HospitalId == hospitalId && h.HolidayDate >= from && h.HolidayDate <= to)
                .Select(h => h.HolidayDate).ToListAsync(ct);
            return settings == null
                ? PayrollCalendarPolicy.Default with { Holidays = holidays.ToHashSet() }
                : new PayrollCalendarPolicy(PayrollCalendarPolicy.ParseWeeklyOffDays(settings.WeeklyOffDays), settings.WeeklyOffPayable, settings.HolidayPayable, holidays.ToHashSet());
        }

        private static ApplyHrLeaveResponseModel Fail(string message) => new() { Success = false, Message = message };
    }
}
