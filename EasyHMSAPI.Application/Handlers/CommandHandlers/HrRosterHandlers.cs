using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    internal static class HrRosterRules
    {
        /// <summary>Minimum rest between the end of one duty and the start of the next.</summary>
        public const int MinimumRestHours = 8;

        public static bool TryParseTime(string? value, out TimeOnly time) =>
            TimeOnly.TryParseExact(value?.Trim(), new[] { "HH:mm", "H:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

        public static DateTime Starts(DateOnly date, HrHospitalShift s) => date.ToDateTime(s.StartTime);

        public static DateTime Ends(DateOnly date, HrHospitalShift s)
        {
            var end = date.ToDateTime(s.EndTime);
            return s.EndTime <= s.StartTime ? end.AddDays(1) : end;
        }

        public static HrRosterResponseModel Forbidden() => new() { Forbidden = true, Message = "You do not have permission to manage the roster at this hospital." };
        public static HrRosterResponseModel Fail(string message) => new() { Success = false, Message = message };
    }

    public class SaveHrShiftHandler : IRequestHandler<SaveHrShiftRequestModel, HrRosterResponseModel>
    {
        private readonly AppDbContext _context;
        public SaveHrShiftHandler(AppDbContext context) => _context = context;

        public async Task<HrRosterResponseModel> Handle(SaveHrShiftRequestModel request, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_employees", cancellationToken))
                return HrRosterRules.Forbidden();

            var code = request.ShiftCode?.Trim().ToUpperInvariant() ?? string.Empty;
            if (code.Length == 0 || string.IsNullOrWhiteSpace(request.ShiftName))
                return HrRosterRules.Fail("Enter a shift code and a name.");
            if (!HrRosterRules.TryParseTime(request.StartTime, out var start) || !HrRosterRules.TryParseTime(request.EndTime, out var end))
                return HrRosterRules.Fail("Enter the start and end as HH:mm, e.g. 08:00 and 14:00.");
            if (start == end)
                return HrRosterRules.Fail("A shift cannot start and end at the same time.");
            if (request.GracePeriodMinutes is < 0 or > 120 || request.HandoverBufferMinutes is < 0 or > 120)
                return HrRosterRules.Fail("Grace and handover periods must be between 0 and 120 minutes.");
            if (request.NightAllowanceAmount < 0 || request.CalloutFeeAmount < 0)
                return HrRosterRules.Fail("Allowances cannot be negative.");

            var clash = await _context.HrHospitalShift.AnyAsync(s => s.HospitalId == request.HospitalId && s.ShiftCode == code
                && (request.HrHospitalShiftId == null || s.HrHospitalShiftId != request.HrHospitalShiftId), cancellationToken);
            if (clash)
                return HrRosterRules.Fail($"This hospital already has a shift with the code {code}.");

            HrHospitalShift shift;
            if (request.HrHospitalShiftId is Guid id)
            {
                shift = await _context.HrHospitalShift.FirstOrDefaultAsync(s => s.HrHospitalShiftId == id && s.HospitalId == request.HospitalId, cancellationToken)
                        ?? null!;
                if (shift == null) return new HrRosterResponseModel { NotFound = true, Message = "Shift not found at this hospital." };
            }
            else
            {
                shift = new HrHospitalShift { HrHospitalShiftId = Guid.NewGuid(), HospitalId = request.HospitalId, CreatedAt = DateTime.UtcNow };
                _context.HrHospitalShift.Add(shift);
            }

            shift.ShiftCode = code;
            shift.ShiftName = request.ShiftName.Trim();
            shift.StartTime = start;
            shift.EndTime = end;
            shift.GracePeriodMinutes = request.GracePeriodMinutes;
            shift.HandoverBufferMinutes = request.HandoverBufferMinutes;
            shift.NightAllowanceAmount = request.NightAllowanceAmount;
            shift.CalloutFeeAmount = request.CalloutFeeAmount;
            shift.IsActive = request.IsActive;
            await _context.SaveChangesAsync(cancellationToken);

            return new HrRosterResponseModel
            {
                Success = true,
                Id = shift.HrHospitalShiftId,
                Count = 1,
                Message = $"Shift {code} saved ({start:HH\\:mm}–{end:HH\\:mm}{(end <= start ? ", overnight" : "")}).",
            };
        }
    }

    public class AssignHrRosterHandler : IRequestHandler<AssignHrRosterRequestModel, HrRosterResponseModel>
    {
        private readonly AppDbContext _context;
        public AssignHrRosterHandler(AppDbContext context) => _context = context;

        public async Task<HrRosterResponseModel> Handle(AssignHrRosterRequestModel request, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_employees", cancellationToken))
                return HrRosterRules.Forbidden();

            var dates = (request.Dates ?? new List<DateOnly>()).Distinct().OrderBy(d => d).ToList();
            if (dates.Count == 0) return HrRosterRules.Fail("Pick at least one date.");
            if (dates.Count > 62) return HrRosterRules.Fail("Roster at most two months at a time.");

            var employee = await _context.HrEmployee.FirstOrDefaultAsync(e => e.HrEmployeeId == request.HrEmployeeId && e.HospitalId == request.HospitalId, cancellationToken);
            if (employee == null) return new HrRosterResponseModel { NotFound = true, Message = "Staff member not found at this hospital." };
            if (!employee.IsActive || employee.Status == "EXITED") return HrRosterRules.Fail("This staff member has exited and cannot be rostered.");
            if (dates[0] < employee.DateOfJoining) return HrRosterRules.Fail($"Cannot roster before the joining date ({employee.DateOfJoining:dd MMM yyyy}).");

            var shift = await _context.HrHospitalShift.FirstOrDefaultAsync(s => s.HrHospitalShiftId == request.HrHospitalShiftId && s.HospitalId == request.HospitalId, cancellationToken);
            if (shift == null) return new HrRosterResponseModel { NotFound = true, Message = "Shift not found at this hospital." };
            if (!shift.IsActive) return HrRosterRules.Fail($"Shift {shift.ShiftCode} is switched off.");

            // Existing duties around the range, so rest gaps can be checked against the day before and after.
            var from = dates[0].AddDays(-1);
            var to = dates[^1].AddDays(1);
            var existing = await _context.HrDutyRoster.Include(r => r.HrHospitalShift)
                .Where(r => r.HrEmployeeId == employee.HrEmployeeId && r.RosterDate >= from && r.RosterDate <= to)
                .ToListAsync(cancellationToken);

            var locked = existing.Where(r => dates.Contains(r.RosterDate) && r.Status != "SCHEDULED").Select(r => r.RosterDate).ToList();
            if (locked.Count > 0)
                return HrRosterRules.Fail($"Already worked or changed on {string.Join(", ", locked.Select(d => d.ToString("dd MMM")))}; those duties cannot be replaced.");

            // One duty per person per day: a new assignment replaces the scheduled one on that date.
            var replaced = existing.Where(r => dates.Contains(r.RosterDate)).ToList();
            _context.HrDutyRoster.RemoveRange(replaced);
            var keep = existing.Except(replaced).ToList();

            var created = new List<HrDutyRoster>();
            foreach (var date in dates)
            {
                var duty = new HrDutyRoster
                {
                    HrDutyRosterId = Guid.NewGuid(),
                    HospitalId = request.HospitalId,
                    HrEmployeeId = employee.HrEmployeeId,
                    HrHospitalShiftId = shift.HrHospitalShiftId,
                    HrHospitalShift = shift,
                    RosterDate = date,
                    IsOnCall = request.IsOnCall,
                    Status = "SCHEDULED",
                    CreatedAt = DateTime.UtcNow,
                    CreatedBy = request.CallerName,
                };
                created.Add(duty);
            }

            // Rest check across the whole sequence (kept + new), flagging the later duty of a short gap.
            var warnings = new List<string>();
            var sequence = keep.Concat(created).OrderBy(r => HrRosterRules.Starts(r.RosterDate, r.HrHospitalShift)).ToList();
            for (var i = 1; i < sequence.Count; i++)
            {
                var prev = sequence[i - 1];
                var cur = sequence[i];
                if (!created.Contains(cur) && !created.Contains(prev)) continue;
                var rest = HrRosterRules.Starts(cur.RosterDate, cur.HrHospitalShift) - HrRosterRules.Ends(prev.RosterDate, prev.HrHospitalShift);
                if (rest.TotalHours < HrRosterRules.MinimumRestHours)
                {
                    cur.RestPeriodViolation = true;
                    cur.ViolationMessage = $"Only {Math.Max(0, rest.TotalHours):0.#} h rest after the {prev.HrHospitalShift.ShiftCode} duty of {prev.RosterDate:dd MMM}.";
                    warnings.Add($"{cur.RosterDate:dd MMM}: {cur.ViolationMessage}");
                }
            }

            _context.HrDutyRoster.AddRange(created);
            await _context.SaveChangesAsync(cancellationToken);

            return new HrRosterResponseModel
            {
                Success = true,
                Count = created.Count,
                Warnings = warnings,
                Message = $"{employee.FirstName} {employee.LastName} rostered on {shift.ShiftCode} for {created.Count} day(s)"
                          + (replaced.Count > 0 ? $", replacing {replaced.Count} earlier duty(ies)" : "")
                          + (warnings.Count > 0 ? $"; {warnings.Count} with less than {HrRosterRules.MinimumRestHours} h rest." : "."),
            };
        }
    }

    public class RemoveHrRosterHandler : IRequestHandler<RemoveHrRosterRequestModel, HrRosterResponseModel>
    {
        private readonly AppDbContext _context;
        public RemoveHrRosterHandler(AppDbContext context) => _context = context;

        public async Task<HrRosterResponseModel> Handle(RemoveHrRosterRequestModel request, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_employees", cancellationToken))
                return HrRosterRules.Forbidden();

            var duty = await _context.HrDutyRoster.FirstOrDefaultAsync(r => r.HrDutyRosterId == request.HrDutyRosterId && r.HospitalId == request.HospitalId, cancellationToken);
            if (duty == null) return new HrRosterResponseModel { NotFound = true, Message = "Duty not found at this hospital." };
            if (duty.Status != "SCHEDULED") return HrRosterRules.Fail("This duty has been worked or changed and cannot be removed.");

            _context.HrDutyRoster.Remove(duty);
            await _context.SaveChangesAsync(cancellationToken);
            return new HrRosterResponseModel { Success = true, Count = 1, Message = "Duty removed." };
        }
    }
}
