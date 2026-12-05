using System;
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
    /// <summary>
    /// Staff records after the employee exists: profile edits, salary structure, credentials, vaccinations and
    /// needle-stick incidents. Every command is checked against the caller's permission AT the employee's
    /// hospital, because the route carries only the employee id.
    /// </summary>
    internal static class HrStaffRecordGuard
    {
        public const string ManageEmployees = "hr.manage_employees";
        public const string ManagePayroll = "hr.manage_payroll";

        public static readonly string[] Statuses = { "ACTIVE", "ON_NOTICE", "SUSPENDED", "EXITED" };
        public static readonly string[] TaxRegimes = { "NEW", "OLD" };

        public static async Task<(HrEmployee? Employee, HrStaffRecordResponseModel? Refusal)> LoadAsync(
            AppDbContext context, HrStaffRecordCommand command, string permission, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.HasPermissionAtHospitalAsync(context, command.CallerUserId, command.HospitalId, permission, cancellationToken))
                return (null, new HrStaffRecordResponseModel { Success = false, Forbidden = true, Message = "You don't have permission to change staff records at this hospital." });

            var employee = await context.HrEmployee
                .FirstOrDefaultAsync(e => e.HrEmployeeId == command.HrEmployeeId && e.HospitalId == command.HospitalId, cancellationToken);
            if (employee == null)
                return (null, new HrStaffRecordResponseModel { Success = false, NotFound = true, Message = "Staff member not found at this hospital." });
            return (employee, null);
        }

        public static HrStaffRecordResponseModel Invalid(string message) => new() { Success = false, Message = message };

        public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public class UpdateHrEmployeeHandler : IRequestHandler<UpdateHrEmployeeRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public UpdateHrEmployeeHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(UpdateHrEmployeeRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            if (request.DateOfBirth.HasValue && request.DateOfJoining < request.DateOfBirth.Value)
                return HrStaffRecordGuard.Invalid("Date of joining cannot be before date of birth.");
            if (request.ProbationEndDate.HasValue && request.ProbationEndDate.Value < request.DateOfJoining)
                return HrStaffRecordGuard.Invalid("Probation cannot end before the date of joining.");
            var status = HrStaffRecordGuard.Clean(request.Status)?.ToUpperInvariant() ?? employee!.Status;
            if (!HrStaffRecordGuard.Statuses.Contains(status))
                return HrStaffRecordGuard.Invalid("Status must be ACTIVE, ON_NOTICE, SUSPENDED or EXITED.");
            if (request.ReportingManagerId == employee!.HrEmployeeId)
                return HrStaffRecordGuard.Invalid("A staff member cannot report to themselves.");
            if (request.ReportingManagerId.HasValue && !await _context.HrEmployee.AnyAsync(
                    e => e.HrEmployeeId == request.ReportingManagerId && e.HospitalId == request.HospitalId, cancellationToken))
                return HrStaffRecordGuard.Invalid("The reporting manager must be a staff member at this hospital.");
            if (!await _context.Departments.AnyAsync(d => d.DepartmentID == request.DepartmentId, cancellationToken))
                return HrStaffRecordGuard.Invalid("Choose a department.");

            employee.FirstName = request.FirstName.Trim();
            employee.LastName = request.LastName.Trim();
            employee.Gender = request.Gender.Trim();
            employee.DateOfBirth = request.DateOfBirth;
            employee.BloodGroup = HrStaffRecordGuard.Clean(request.BloodGroup);
            employee.ContactNumber = request.ContactNumber.Trim();
            employee.Email = HrStaffRecordGuard.Clean(request.Email);
            employee.EmploymentType = request.EmploymentType.Trim();
            employee.DepartmentId = request.DepartmentId;
            employee.Designation = request.Designation.Trim();
            employee.ReportingManagerId = request.ReportingManagerId;
            employee.DateOfJoining = request.DateOfJoining;
            employee.ProbationEndDate = request.ProbationEndDate;
            if (HrStaffRecordGuard.Clean(request.PanNumber) is { } pan) employee.PanNumber = pan.ToUpperInvariant();
            employee.UanNumber = HrStaffRecordGuard.Clean(request.UanNumber);
            employee.EsiNumber = HrStaffRecordGuard.Clean(request.EsiNumber);
            employee.BankName = HrStaffRecordGuard.Clean(request.BankName);
            if (HrStaffRecordGuard.Clean(request.BankAccountNumber) is { } account) employee.BankAccountNumber = account;
            employee.BankIfsc = HrStaffRecordGuard.Clean(request.BankIfsc)?.ToUpperInvariant();
            if (HrStaffRecordGuard.Clean(request.PayrollTrack) is { } track) employee.PayrollTrack = track;
            employee.Status = status;
            employee.IsActive = status != "EXITED";
            employee.UpdatedAt = DateTime.UtcNow;
            employee.UpdatedBy = request.CallerUserId.ToString();

            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Staff record updated.", Id = employee.HrEmployeeId };
        }
    }

    public class SetHrSalaryStructureHandler : IRequestHandler<SetHrSalaryStructureRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public SetHrSalaryStructureHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(SetHrSalaryStructureRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManagePayroll, cancellationToken);
            if (refusal != null) return refusal;

            if (request.BasicSalary <= 0)
                return HrStaffRecordGuard.Invalid("Basic salary must be more than zero.");
            var regime = (request.TaxRegime ?? "NEW").Trim().ToUpperInvariant();
            if (!HrStaffRecordGuard.TaxRegimes.Contains(regime))
                return HrStaffRecordGuard.Invalid("Tax regime must be NEW or OLD.");

            var gross = request.BasicSalary + request.Hra + request.DearnessAllowance + request.SpecialAllowance
                        + request.MedicalAllowance + request.UniformAllowance;

            // One active structure at a time: payroll reads the latest active one. Older rows stay as history.
            var current = await _context.HrSalaryStructure
                .Where(s => s.HrEmployeeId == employee!.HrEmployeeId && s.IsActive)
                .ToListAsync(cancellationToken);
            foreach (var old in current)
            {
                old.IsActive = false;
                old.UpdatedAt = DateTime.UtcNow;
            }

            var structure = new HrSalaryStructure
            {
                HrSalaryStructureId = Guid.NewGuid(),
                HrEmployeeId = employee!.HrEmployeeId,
                EffectiveFrom = request.EffectiveFrom == default ? DateOnly.FromDateTime(DateTime.UtcNow) : request.EffectiveFrom,
                MonthlyGrossCtc = gross,
                BasicSalary = request.BasicSalary,
                Hra = request.Hra,
                DearnessAllowance = request.DearnessAllowance,
                SpecialAllowance = request.SpecialAllowance,
                MedicalAllowance = request.MedicalAllowance,
                UniformAllowance = request.UniformAllowance,
                NightShiftAllowanceRate = request.NightShiftAllowanceRate,
                IsPfEligible = request.IsPfEligible,
                IsEsiEligible = request.IsEsiEligible,
                ProfessionalTax = request.ProfessionalTax,
                TaxRegime = regime,
                AnnualDeclaredDeductions = regime == "OLD" ? request.AnnualDeclaredDeductions : 0m,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _context.HrSalaryStructure.Add(structure);
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = $"Salary set: gross ₹{gross:N0} a month.", Id = structure.HrSalaryStructureId };
        }
    }

    public class SaveHrCredentialHandler : IRequestHandler<SaveHrCredentialRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public SaveHrCredentialHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(SaveHrCredentialRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;
            if (request.LicenseValidUntil == default)
                return HrStaffRecordGuard.Invalid("Enter the date the licence is valid until.");

            HrEmployeeCredential credential;
            if (request.HrEmployeeCredentialId.HasValue)
            {
                var found = await _context.HrEmployeeCredential.FirstOrDefaultAsync(
                    c => c.HrEmployeeCredentialId == request.HrEmployeeCredentialId && c.HrEmployeeId == employee!.HrEmployeeId, cancellationToken);
                if (found == null)
                    return new HrStaffRecordResponseModel { Success = false, NotFound = true, Message = "Credential not found for this staff member." };
                credential = found;
            }
            else
            {
                credential = new HrEmployeeCredential { HrEmployeeCredentialId = Guid.NewGuid(), HrEmployeeId = employee!.HrEmployeeId, CreatedAt = DateTime.UtcNow };
                _context.HrEmployeeCredential.Add(credential);
            }

            credential.CouncilName = request.CouncilName.Trim();
            credential.RegistrationNumber = request.RegistrationNumber.Trim();
            credential.QualificationDegree = request.QualificationDegree.Trim();
            credential.DegreeCompletionYear = request.DegreeCompletionYear;
            credential.LicenseValidUntil = request.LicenseValidUntil;
            credential.BlsExpiryDate = request.BlsExpiryDate;
            credential.AclsExpiryDate = request.AclsExpiryDate;
            credential.PalsExpiryDate = request.PalsExpiryDate;
            if (request.IsVerified && !credential.IsVerified)
            {
                credential.IsVerified = true;
                credential.VerifiedByUserId = request.CallerUserId;
                credential.VerifiedAt = DateTime.UtcNow;
            }
            else if (!request.IsVerified)
            {
                credential.IsVerified = false;
                credential.VerifiedByUserId = null;
                credential.VerifiedAt = null;
            }
            credential.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Credential saved.", Id = credential.HrEmployeeCredentialId };
        }
    }

    public class AddHrVaccinationHandler : IRequestHandler<AddHrVaccinationRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public AddHrVaccinationHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(AddHrVaccinationRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;
            if (request.AdministeredOn == default || request.AdministeredOn > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5)))
                return HrStaffRecordGuard.Invalid("Enter the date the dose was given; it cannot be in the future.");
            if (request.NextDueDate.HasValue && request.NextDueDate.Value <= request.AdministeredOn)
                return HrStaffRecordGuard.Invalid("The next dose must be due after this one.");

            var record = new HrVaccinationRecord
            {
                HrVaccinationRecordId = Guid.NewGuid(),
                HrEmployeeId = employee!.HrEmployeeId,
                VaccineName = request.VaccineName.Trim(),
                DoseNumber = request.DoseNumber,
                AdministeredOn = request.AdministeredOn,
                NextDueDate = request.NextDueDate,
                BatchNumber = HrStaffRecordGuard.Clean(request.BatchNumber),
                AdministeredBy = HrStaffRecordGuard.Clean(request.AdministeredBy),
                AntibodyTiterResult = HrStaffRecordGuard.Clean(request.AntibodyTiterResult),
                CreatedAt = DateTime.UtcNow
            };
            _context.HrVaccinationRecord.Add(record);
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Vaccination recorded.", Id = record.HrVaccinationRecordId };
        }
    }

    public class AddHrNeedleStickHandler : IRequestHandler<AddHrNeedleStickRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public AddHrNeedleStickHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(AddHrNeedleStickRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;
            if (request.IncidentDateTime == default || request.IncidentDateTime > DateTime.UtcNow.AddMinutes(5))
                return HrStaffRecordGuard.Invalid("Enter when the incident happened; it cannot be in the future.");
            if (request.PepStarted && request.PepStartDate.HasValue && request.PepStartDate.Value.Date < request.IncidentDateTime.Date)
                return HrStaffRecordGuard.Invalid("PEP cannot start before the incident.");

            var log = new HrNeedleStickLog
            {
                HrNeedleStickLogId = Guid.NewGuid(),
                HrEmployeeId = employee!.HrEmployeeId,
                IncidentDateTime = request.IncidentDateTime,
                SourcePatientStatus = HrStaffRecordGuard.Clean(request.SourcePatientStatus),
                PepStarted = request.PepStarted,
                PepStartDate = request.PepStarted ? request.PepStartDate : null,
                ReportedBy = request.ReportedBy.Trim(),
                Notes = HrStaffRecordGuard.Clean(request.Notes),
                CreatedAt = DateTime.UtcNow
            };
            _context.HrNeedleStickLog.Add(log);
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Incident recorded.", Id = log.HrNeedleStickLogId };
        }
    }
}
