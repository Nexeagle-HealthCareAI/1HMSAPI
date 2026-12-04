using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class RunMonthlyPayrollHandler : IRequestHandler<RunMonthlyPayrollRequestModel, RunMonthlyPayrollResponseModel>
    {
        private readonly AppDbContext _context;

        public RunMonthlyPayrollHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<RunMonthlyPayrollResponseModel> Handle(RunMonthlyPayrollRequestModel request, CancellationToken cancellationToken)
        {
            try
            {
                // Verify no existing payroll run for this month/year
                var existingRun = await _context.HrPayrollRun
                    .FirstOrDefaultAsync(r => r.HospitalId == request.HospitalId && r.Month == request.Month && r.Year == request.Year, cancellationToken);

                var replacedDraft = false;
                if (existingRun != null)
                {
                    // A draft is a working calculation: after fixing a salary, attendance or a fee
                    // config, HR must be able to run the month again. Once a run is approved or
                    // disbursed, or any payslip has gone out to staff, it is final.
                    var oldPayslips = await _context.HrPayslip
                        .Where(p => p.HrPayrollRunId == existingRun.HrPayrollRunId)
                        .ToListAsync(cancellationToken);
                    var anySent = oldPayslips.Any(p => p.IsSentWhatsapp);
                    if (existingRun.Status != "DRAFT" || anySent)
                    {
                        return new RunMonthlyPayrollResponseModel
                        {
                            Success = false,
                            Message = anySent
                                ? "Payroll for this month has already been sent to staff, so it cannot be recalculated."
                                : $"Payroll for this month is {existingRun.Status.ToLowerInvariant()} and cannot be recalculated.",
                            Errors = new List<string> { "Duplicate Payroll Run" }
                        };
                    }

                    _context.HrPayslip.RemoveRange(oldPayslips);
                    _context.HrPayrollRun.Remove(existingRun);
                    // Saved on its own so the new payslips (same numbers) never collide with the old ones.
                    await _context.SaveChangesAsync(cancellationToken);
                    replacedDraft = true;
                }

                var period = new PayrollPeriod(request.Month, request.Year);

                // Staff who join after the month ends have nothing to be paid for it.
                var activeEmployees = await _context.HrEmployee
                    .Where(e => e.HospitalId == request.HospitalId && e.IsActive && e.Status != "INACTIVE"
                             && e.DateOfJoining <= period.LastDay)
                    .ToListAsync(cancellationToken);

                var run = new HrPayrollRun
                {
                    HrPayrollRunId = Guid.NewGuid(),
                    HospitalId = request.HospitalId,
                    Month = request.Month,
                    Year = request.Year,
                    Status = "DRAFT",
                    ProcessedByUserId = request.ProcessedByUserId,
                    ProcessedAt = DateTime.UtcNow
                };

                _context.HrPayrollRun.Add(run);

                decimal totalGross = 0;
                decimal totalNet = 0;
                decimal totalPf = 0;
                decimal totalEsi = 0;
                decimal totalTds = 0;
                var skipped = new List<string>();

                var salariedStrategy = new SalariedPayrollStrategy(_context);
                var consultantStrategy = new ConsultantPayrollStrategy(_context);

                foreach (var employee in activeEmployees)
                {
                    IPayrollStrategy strategy = employee.PayrollTrack == "TRACK_B_CONSULTANT" 
                        ? consultantStrategy 
                        : salariedStrategy;

                    // Some active employees might not have fee config/salary structure set up yet.
                    // We catch exceptions per-employee so one bad record doesn't fail the whole hospital's payroll.
                    try
                    {
                        var result = await strategy.ComputeAsync(employee, period, cancellationToken);

                        var payslipNumber = $"PAY-{request.Year}-{request.Month:D2}-{employee.EmployeeCode}";

                        var payslip = new HrPayslip
                        {
                            HrPayslipId = Guid.NewGuid(),
                            HrPayrollRunId = run.HrPayrollRunId,
                            HrEmployeeId = employee.HrEmployeeId,
                            PayslipNumber = payslipNumber,
                            PayrollTrack = result.PayrollTrack,
                            TotalDaysInMonth = result.TotalDaysInMonth,
                            PayableDays = result.PayableDays,
                            OvertimeDays = result.OvertimeDays,
                            NightShiftCount = result.NightShiftCount,
                            
                            BasicEarned = result.BasicEarned,
                            HraEarned = result.HraEarned,
                            AllowancesEarned = result.AllowancesEarned,
                            OvertimeAmount = result.OvertimeAmount,
                            NightAllowanceAmount = result.NightAllowanceAmount,
                            IncentivesAmount = result.IncentivesAmount,
                            
                            RetainerAmount = result.RetainerAmount,
                            OpdShareAmount = result.OpdShareAmount,
                            IpdVisitAmount = result.IpdVisitAmount,
                            SurgeryShareAmount = result.SurgeryShareAmount,
                            
                            GrossEarnings = result.GrossEarnings,
                            PfEmployee = result.PfEmployee,
                            EsiEmployee = result.EsiEmployee,
                            ProfTax = result.ProfTax,
                            TdsDeducted = result.TdsDeducted,
                            TdsWorkingsJson = result.TdsWorkingsJson,
                            LoanInstallment = result.LoanInstallment,
                            TotalDeductions = result.TotalDeductions,
                            NetSalary = result.NetSalary,
                            
                            PfEmployer = result.PfEmployer,
                            EsiEmployer = result.EsiEmployer,
                            CreatedAt = DateTime.UtcNow
                        };

                        _context.HrPayslip.Add(payslip);

                        totalGross += result.GrossEarnings;
                        totalNet += result.NetSalary;
                        totalPf += result.PfEmployee;
                        totalEsi += result.EsiEmployee;
                        totalTds += result.TdsDeducted;
                    }
                    catch (Exception ex)
                    {
                        // One bad record must not fail the whole hospital's run, but it must never be
                        // silent either: report every skipped employee back to the caller.
                        skipped.Add($"{employee.EmployeeCode}: {ex.Message}");
                    }
                }

                run.TotalGrossDisbursement = totalGross;
                run.TotalNetDisbursement = totalNet;
                run.TotalPfDeducted = totalPf;
                run.TotalEsiDeducted = totalEsi;
                run.TotalTdsDeducted = totalTds;

                await _context.SaveChangesAsync(cancellationToken);

                return new RunMonthlyPayrollResponseModel
                {
                    Success = true,
                    Message = (replacedDraft ? "Draft recalculated. " : "") + (skipped.Count == 0
                        ? "Monthly payroll generated successfully"
                        : $"Payroll generated, but {skipped.Count} employee(s) were skipped and have NO payslip: {string.Join("; ", skipped)}"),
                    SkippedEmployees = skipped,
                    HrPayrollRunId = run.HrPayrollRunId,
                    PayslipsGenerated = _context.ChangeTracker.Entries<HrPayslip>().Count(e => e.State == EntityState.Unchanged || e.State == EntityState.Added),
                    TotalNetDisbursement = totalNet
                };
            }
            catch (Exception ex)
            {
                return new RunMonthlyPayrollResponseModel
                {
                    Success = false,
                    Message = "Error occurred while generating payroll",
                    Errors = new List<string> { ex.Message }
                };
            }
        }
    }
}
