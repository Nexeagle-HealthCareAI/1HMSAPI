using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>PAN and bank account are shown masked except to payroll managers (PRD HR-6).</summary>
    public static class HrMasking
    {
        public static string? Mask(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            var v = value.Trim();
            return v.Length <= 4 ? new string('•', v.Length) : new string('•', v.Length - 4) + v[^4..];
        }
    }

    /// <summary>One staff member's full record for the drawer: profile, active salary, credentials, vaccinations, incidents.</summary>
    public class GetHrEmployeeDetailHandler : IRequestHandler<GetHrEmployeeDetailRequestModel, GetHrEmployeeDetailResponseModel>
    {
        private readonly AppDbContext _context;
        public GetHrEmployeeDetailHandler(AppDbContext context) => _context = context;

        public async Task<GetHrEmployeeDetailResponseModel> Handle(GetHrEmployeeDetailRequestModel request, CancellationToken cancellationToken)
        {
            var canView = await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_employees", cancellationToken)
                          || await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.view_dashboard", cancellationToken);
            if (!canView)
                return new GetHrEmployeeDetailResponseModel { Success = false, Forbidden = true, Message = "You don't have permission to view staff records at this hospital." };
            var showSensitive = await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, "hr.manage_payroll", cancellationToken);

            var e = await _context.HrEmployee.AsNoTracking()
                .Include(x => x.Department)
                .FirstOrDefaultAsync(x => x.HrEmployeeId == request.HrEmployeeId && x.HospitalId == request.HospitalId, cancellationToken);
            if (e == null)
                return new GetHrEmployeeDetailResponseModel { Success = false, NotFound = true, Message = "Staff member not found at this hospital." };

            var dto = new HrEmployeeDetailDto
            {
                HrEmployeeId = e.HrEmployeeId,
                EmployeeCode = e.EmployeeCode,
                FirstName = e.FirstName,
                LastName = e.LastName,
                Gender = e.Gender,
                ContactNumber = e.ContactNumber,
                Email = e.Email,
                EmploymentType = e.EmploymentType,
                Designation = e.Designation,
                DepartmentName = e.Department != null ? e.Department.Name : "N/A",
                DateOfJoining = e.DateOfJoining,
                Status = e.Status,
                HospitalId = e.HospitalId,
                DateOfBirth = e.DateOfBirth,
                BloodGroup = e.BloodGroup,
                DepartmentId = e.DepartmentId,
                ReportingManagerId = e.ReportingManagerId,
                ProbationEndDate = e.ProbationEndDate,
                PayrollTrack = e.PayrollTrack,
                IsActive = e.IsActive,
                CreatedAt = e.CreatedAt,
                PanNumber = showSensitive ? e.PanNumber : HrMasking.Mask(e.PanNumber),
                UanNumber = e.UanNumber,
                EsiNumber = e.EsiNumber,
                BankName = e.BankName,
                BankAccountNumber = showSensitive ? e.BankAccountNumber : HrMasking.Mask(e.BankAccountNumber),
                BankIfsc = e.BankIfsc,
                SensitiveShown = showSensitive
            };

            if (e.ReportingManagerId.HasValue)
                dto.ReportingManagerName = await _context.HrEmployee.AsNoTracking()
                    .Where(m => m.HrEmployeeId == e.ReportingManagerId && m.HospitalId == e.HospitalId)
                    .Select(m => m.FirstName + " " + m.LastName).FirstOrDefaultAsync(cancellationToken);

            // The salary in force today (hospital time) is the one shown; a revision dated later is
            // shown separately as upcoming, so a raise booked for next month does not read as today's pay.
            var todayIst = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
            var structures = await _context.HrSalaryStructure.AsNoTracking()
                .Where(s => s.HrEmployeeId == e.HrEmployeeId)
                .OrderByDescending(s => s.EffectiveFrom).ThenByDescending(s => s.CreatedAt)
                .ToListAsync(cancellationToken);
            var current = structures.FirstOrDefault(s => s.EffectiveFrom <= todayIst);
            var upcoming = structures.Where(s => s.EffectiveFrom > todayIst).OrderBy(s => s.EffectiveFrom).FirstOrDefault();
            // Someone whose only salary starts in the future (a new joiner) shows that one as theirs.
            dto.SalaryStructure = ToDto(current ?? upcoming);
            dto.UpcomingSalaryStructure = current != null ? ToDto(upcoming) : null;
            dto.HasSalaryStructure = dto.SalaryStructure != null;
            dto.MonthlyGross = dto.SalaryStructure?.MonthlyGrossCtc;

            dto.Credentials = await _context.HrEmployeeCredential.AsNoTracking()
                .Where(c => c.HrEmployeeId == e.HrEmployeeId)
                .OrderBy(c => c.LicenseValidUntil)
                .Select(c => new HrCredentialDto
                {
                    Id = c.HrEmployeeCredentialId, CouncilName = c.CouncilName, RegistrationNumber = c.RegistrationNumber,
                    QualificationDegree = c.QualificationDegree, DegreeCompletionYear = c.DegreeCompletionYear,
                    LicenseValidUntil = c.LicenseValidUntil, BlsExpiryDate = c.BlsExpiryDate, AclsExpiryDate = c.AclsExpiryDate,
                    PalsExpiryDate = c.PalsExpiryDate, IsVerified = c.IsVerified, VerifiedAt = c.VerifiedAt
                })
                .ToListAsync(cancellationToken);
            dto.NextLicenceExpiry = dto.Credentials.Count > 0 ? dto.Credentials[0].LicenseValidUntil : null;

            dto.VaccinationRecords = await _context.HrVaccinationRecord.AsNoTracking()
                .Where(v => v.HrEmployeeId == e.HrEmployeeId)
                .OrderByDescending(v => v.AdministeredOn)
                .Select(v => new HrVaccinationDto
                {
                    Id = v.HrVaccinationRecordId, VaccineName = v.VaccineName, DoseNumber = v.DoseNumber,
                    AdministeredOn = v.AdministeredOn, NextDueDate = v.NextDueDate, BatchNumber = v.BatchNumber,
                    AdministeredBy = v.AdministeredBy, AntibodyTiterResult = v.AntibodyTiterResult
                })
                .ToListAsync(cancellationToken);

            dto.NeedleStickLogs = await _context.HrNeedleStickLog.AsNoTracking()
                .Where(n => n.HrEmployeeId == e.HrEmployeeId)
                .OrderByDescending(n => n.IncidentDateTime)
                .Select(n => new HrNeedleStickDto
                {
                    Id = n.HrNeedleStickLogId, IncidentDateTime = n.IncidentDateTime, SourcePatientStatus = n.SourcePatientStatus,
                    PepStarted = n.PepStarted, PepStartDate = n.PepStartDate, ReportedBy = n.ReportedBy, Notes = n.Notes
                })
                .ToListAsync(cancellationToken);

            return new GetHrEmployeeDetailResponseModel { Success = true, Employee = dto };
        }

        private static HrSalaryStructureDto? ToDto(EasyHMSAPI.Domain.Entities.HrSalaryStructure? s) => s == null ? null : new HrSalaryStructureDto
        {
            Id = s.HrSalaryStructureId, EffectiveFrom = s.EffectiveFrom, MonthlyGrossCtc = s.MonthlyGrossCtc,
            BasicSalary = s.BasicSalary, Hra = s.Hra, DearnessAllowance = s.DearnessAllowance,
            SpecialAllowance = s.SpecialAllowance, MedicalAllowance = s.MedicalAllowance, UniformAllowance = s.UniformAllowance,
            NightShiftAllowanceRate = s.NightShiftAllowanceRate, IsPfEligible = s.IsPfEligible, IsEsiEligible = s.IsEsiEligible,
            ProfessionalTax = s.ProfessionalTax, TaxRegime = s.TaxRegime, AnnualDeclaredDeductions = s.AnnualDeclaredDeductions
        };
    }
}
