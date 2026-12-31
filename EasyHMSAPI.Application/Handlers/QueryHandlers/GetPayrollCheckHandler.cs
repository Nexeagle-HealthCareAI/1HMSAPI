using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// Only salaried staff with a payslip in the run are checked: consultants are paid by fees, not days,
    /// and someone without a payslip is not being paid by it.
    /// </summary>
    public class GetPayrollCheckHandler : IRequestHandler<GetPayrollCheckRequestModel, GetPayrollCheckResponseModel>
    {
        private readonly AppDbContext _context;
        public GetPayrollCheckHandler(AppDbContext context) => _context = context;

        public async Task<GetPayrollCheckResponseModel> Handle(GetPayrollCheckRequestModel request, CancellationToken cancellationToken)
        {
            var run = await _context.HrPayrollRun.AsNoTracking()
                .FirstOrDefaultAsync(r => r.HrPayrollRunId == request.HrPayrollRunId, cancellationToken);
            // Looked up by ID alone, so authorize against the run's own hospital (see ExportBankFileHandler).
            if (run == null || !await CallerGuards.HasPermissionAtHospitalAsync(_context, request.LoggedInUserId, run.HospitalId, "hr.manage_payroll", cancellationToken))
                return new GetPayrollCheckResponseModel { Success = false, Message = "Payroll run not found." };

            var payslips = await _context.HrPayslip.AsNoTracking()
                .Where(p => p.HrPayrollRunId == run.HrPayrollRunId && p.PayrollTrack != "TRACK_B_CONSULTANT")
                .Select(p => new { p.HrEmployeeId, p.PayableDays, p.OvertimeDays })
                .ToListAsync(cancellationToken);
            var paid = payslips.GroupBy(p => p.HrEmployeeId).ToDictionary(g => g.Key, g => g.First());

            var period = new PayrollPeriod(run.Month, run.Year);
            var month = await AttendanceMonth.LoadAsync(_context, run.HospitalId, period.FirstDay, period.LastDay, request.Now, cancellationToken);
            var today = DateOnly.FromDateTime(month.Now);
            var result = new GetPayrollCheckResponseModel { Success = true, Year = run.Year, Month = run.Month, MonthOver = today > period.LastDay };

            foreach (var e in month.Staff)
            {
                if (!paid.TryGetValue(e.HrEmployeeId, out var payslip)) continue;
                var calendar = month.PayCalendar(e.HrEmployeeId);
                var logs = month.Logs(e.HrEmployeeId).ToList();

                var days = PayableDayCalculator.Compute(period, e.DateOfJoining, logs.Select(l => (l.AttendanceDate, l.Status)), calendar);
                var overtime = Math.Round(logs.Where(l => l.Status != "ABSENT").Sum(l => l.OvertimeHours) / 8m, 1);
                if (days != payslip.PayableDays || overtime != payslip.OvertimeDays) result.OutOfDate = true;

                AddDays(result, month, e, calendar, period, today);
            }
            result.NoPunchOut = result.NoPunchOut.OrderByDescending(d => d.Date).ThenBy(d => d.Name).ToList();
            return result;
        }

        private static void AddDays(GetPayrollCheckResponseModel result, AttendanceMonth month, HrEmployee e, PayrollCalendarPolicy calendar, PayrollPeriod period, DateOnly today)
        {
            var name = $"{e.FirstName} {e.LastName}".Trim();
            DateOnly? started = month.FirstRecorded.TryGetValue(e.HrEmployeeId, out var first) ? first : null;
            var unpaid = new PayrollCheckStaffDto { EmployeeId = e.HrEmployeeId, Name = name };
            var before = new PayrollCheckStaffDto { EmployeeId = e.HrEmployeeId, Name = name, FirstPunch = started };

            var from = e.DateOfJoining > period.FirstDay ? e.DateOfJoining : period.FirstDay;
            var to = today < period.LastDay ? today : period.LastDay;
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (month.ToFix(e, d) is not { } item) continue;
                if (item.Kind == "NO_PUNCH_OUT")
                {
                    result.NoPunchOut.Add(new PayrollCheckDayDto { EmployeeId = e.HrEmployeeId, Name = name, Date = d, PunchIn = item.PunchIn });
                    continue;
                }
                // Planned on what the calendar pays as a day off: missed, but paid all the same.
                if (PayableDayCalculator.IsPaidOff(d, calendar)) continue;
                var list = started == null || d < started ? before : unpaid;
                list.Dates.Add(d);
                list.LeaveWaiting |= item.LeaveWaiting;
            }
            if (unpaid.Dates.Count > 0) result.Unpaid.Add(unpaid);
            if (before.Dates.Count > 0) result.NotRecorded.Add(before);
        }
    }
}
