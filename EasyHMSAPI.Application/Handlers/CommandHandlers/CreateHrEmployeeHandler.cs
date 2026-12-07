using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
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
    public class CreateHrEmployeeHandler : IRequestHandler<CreateHrEmployeeRequestModel, CreateHrEmployeeResponseModel>
    {
        private readonly AppDbContext _context;

        public CreateHrEmployeeHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<CreateHrEmployeeResponseModel> Handle(CreateHrEmployeeRequestModel request, CancellationToken cancellationToken)
        {
            try
            {
                // Verify hospital exists
                var hospitalExists = await _context.Hospitals.AnyAsync(h => h.HospitalID == request.HospitalId, cancellationToken);
                if (!hospitalExists)
                {
                    return new CreateHrEmployeeResponseModel
                    {
                        Success = false,
                        Message = "Hospital not found",
                        Errors = new List<string> { "Invalid Hospital ID" }
                    };
                }

                // Verify user exists (the user performing the creation)
                var userExists = await _context.Users.AnyAsync(u => u.UserID == request.UserId, cancellationToken);
                if (!userExists)
                {
                    return new CreateHrEmployeeResponseModel
                    {
                        Success = false,
                        Message = "User not found",
                        Errors = new List<string> { "Invalid User ID" }
                    };
                }

                if (request.DepartmentId == Guid.Empty || !await _context.Departments.AnyAsync(d => d.DepartmentID == request.DepartmentId, cancellationToken))
                {
                    return new CreateHrEmployeeResponseModel { Success = false, Message = "Choose a department.", Errors = new List<string> { "Choose a department." } };
                }
                if (request.DateOfBirth.HasValue && request.DateOfJoining < request.DateOfBirth.Value)
                {
                    return new CreateHrEmployeeResponseModel { Success = false, Message = "Date of joining cannot be before date of birth.", Errors = new List<string> { "Date of joining cannot be before date of birth." } };
                }
                if (request.Salary != null && !await EasyHMSAPI.Application.Common.CallerGuards.HasPermissionAtHospitalAsync(_context, request.UserId, request.HospitalId, "hr.manage_payroll", cancellationToken))
                {
                    return new CreateHrEmployeeResponseModel { Success = false, Message = "Setting a salary needs payroll permission. Add the staff member without one, and ask a payroll manager to set it.", Errors = new List<string> { "Missing hr.manage_payroll." } };
                }
                if (request.Salary != null && request.Salary.BasicSalary <= 0)
                {
                    return new CreateHrEmployeeResponseModel { Success = false, Message = "Basic salary must be more than zero.", Errors = new List<string> { "Basic salary must be more than zero." } };
                }
                var credentialGiven = request.Credential != null && !string.IsNullOrWhiteSpace(request.Credential.RegistrationNumber);
                if (credentialGiven && (string.IsNullOrWhiteSpace(request.Credential!.CouncilName) || string.IsNullOrWhiteSpace(request.Credential.QualificationDegree) || request.Credential.LicenseValidUntil == default))
                {
                    return new CreateHrEmployeeResponseModel { Success = false, Message = "Complete the credential: council, degree and licence validity.", Errors = new List<string> { "Incomplete credential." } };
                }

                // Generate Employee Code (e.g., EMP-2026-0042)
                var currentYear = DateTime.UtcNow.Year;
                var latestEmployee = await _context.HrEmployee
                    .Where(e => e.HospitalId == request.HospitalId && e.EmployeeCode.StartsWith($"EMP-{currentYear}-"))
                    .OrderByDescending(e => e.EmployeeCode)
                    .FirstOrDefaultAsync(cancellationToken);

                int nextSeq = 1;
                if (latestEmployee != null)
                {
                    var parts = latestEmployee.EmployeeCode.Split('-');
                    if (parts.Length == 3 && int.TryParse(parts[2], out int lastSeq))
                    {
                        nextSeq = lastSeq + 1;
                    }
                }

                var employeeCode = $"EMP-{currentYear}-{nextSeq:D4}";

                var newEmployee = new HrEmployee
                {
                    HrEmployeeId = Guid.NewGuid(),
                    HospitalId = request.HospitalId,
                    EmployeeCode = employeeCode,
                    FirstName = request.FirstName,
                    LastName = request.LastName,
                    Gender = request.Gender,
                    DateOfBirth = request.DateOfBirth,
                    ContactNumber = request.ContactNumber,
                    Email = request.Email,
                    EmploymentType = request.EmploymentType,
                    DepartmentId = request.DepartmentId,
                    Designation = request.Designation,
                    DateOfJoining = request.DateOfJoining,
                    PanNumber = (request.PanNumber ?? string.Empty).Trim().ToUpperInvariant(),
                    PayrollTrack = request.PayrollTrack,
                    BankName = request.BankName,
                    BankAccountNumber = request.BankAccountNumber,
                    BankIfsc = string.IsNullOrWhiteSpace(request.BankIfsc) ? null : request.BankIfsc.Trim().ToUpperInvariant(),
                    BloodGroup = string.IsNullOrWhiteSpace(request.BloodGroup) ? null : request.BloodGroup.Trim(),
                    ReportingManagerId = request.ReportingManagerId,
                    ProbationEndDate = request.ProbationEndDate,
                    UanNumber = string.IsNullOrWhiteSpace(request.UanNumber) ? null : request.UanNumber.Trim(),
                    EsiNumber = string.IsNullOrWhiteSpace(request.EsiNumber) ? null : request.EsiNumber.Trim(),
                    IsActive = true,
                    Status = "ACTIVE",
                    CreatedAt = DateTime.UtcNow,
                    CreatedBy = request.UserId.ToString(),
                    UpdatedAt = DateTime.UtcNow,
                    UpdatedBy = request.UserId.ToString()
                };

                _context.HrEmployee.Add(newEmployee);
                // The new person's own login, found by the mobile number they sign in with.
                await EasyHMSAPI.Application.Common.MyHrLink.LinkByMobileAsync(_context, newEmployee, cancellationToken);

                if (request.Salary != null)
                {
                    var sal = request.Salary;
                    var regime = string.Equals(sal.TaxRegime, "OLD", StringComparison.OrdinalIgnoreCase) ? "OLD" : "NEW";
                    _context.HrSalaryStructure.Add(new HrSalaryStructure
                    {
                        HrSalaryStructureId = Guid.NewGuid(),
                        HrEmployeeId = newEmployee.HrEmployeeId,
                        EffectiveFrom = sal.EffectiveFrom == default ? request.DateOfJoining : sal.EffectiveFrom,
                        MonthlyGrossCtc = sal.BasicSalary + sal.Hra + sal.DearnessAllowance + sal.SpecialAllowance + sal.MedicalAllowance + sal.UniformAllowance,
                        BasicSalary = sal.BasicSalary,
                        Hra = sal.Hra,
                        DearnessAllowance = sal.DearnessAllowance,
                        SpecialAllowance = sal.SpecialAllowance,
                        MedicalAllowance = sal.MedicalAllowance,
                        UniformAllowance = sal.UniformAllowance,
                        NightShiftAllowanceRate = sal.NightShiftAllowanceRate,
                        IsPfEligible = sal.IsPfEligible,
                        IsEsiEligible = sal.IsEsiEligible,
                        ProfessionalTax = sal.ProfessionalTax,
                        TaxRegime = regime,
                        AnnualDeclaredDeductions = regime == "OLD" ? sal.AnnualDeclaredDeductions : 0m,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
                }

                if (credentialGiven)
                {
                    var c = request.Credential!;
                    _context.HrEmployeeCredential.Add(new HrEmployeeCredential
                    {
                        HrEmployeeCredentialId = Guid.NewGuid(),
                        HrEmployeeId = newEmployee.HrEmployeeId,
                        CouncilName = c.CouncilName.Trim(),
                        RegistrationNumber = c.RegistrationNumber.Trim(),
                        QualificationDegree = c.QualificationDegree.Trim(),
                        DegreeCompletionYear = c.DegreeCompletionYear,
                        LicenseValidUntil = c.LicenseValidUntil,
                        BlsExpiryDate = c.BlsExpiryDate,
                        AclsExpiryDate = c.AclsExpiryDate,
                        PalsExpiryDate = c.PalsExpiryDate,
                        IsVerified = c.IsVerified,
                        VerifiedByUserId = c.IsVerified ? request.UserId : null,
                        VerifiedAt = c.IsVerified ? DateTime.UtcNow : null,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
                }

                await _context.SaveChangesAsync(cancellationToken);

                return new CreateHrEmployeeResponseModel
                {
                    Success = true,
                    Message = "HR Employee created successfully",
                    HrEmployeeId = newEmployee.HrEmployeeId,
                    EmployeeCode = newEmployee.EmployeeCode
                };
            }
            catch (Exception ex)
            {
                return new CreateHrEmployeeResponseModel
                {
                    Success = false,
                    Message = "Error occurred while creating HR Employee",
                    Errors = new List<string> { ex.Message }
                };
            }
        }
    }
}
