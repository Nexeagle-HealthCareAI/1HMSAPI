using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetHrEmployeeDetailResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public bool Forbidden { get; set; }
        public bool NotFound { get; set; }
        public HrEmployeeDetailDto? Employee { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HrEmployeeDetailDto : HrEmployeeDto
    {
        /// <summary>False when PAN and bank details are masked (caller lacks hr.manage_payroll here).</summary>
        public bool SensitiveShown { get; set; }
        /// <summary>False when the caller may not see salaries: SalaryStructure and MonthlyGross are then left out.</summary>
        public bool SalaryShown { get; set; }
        public string? ReportingManagerName { get; set; }
        public HrSalaryStructureDto? SalaryStructure { get; set; }
        /// <summary>A revision dated after today, shown beside the current salary.</summary>
        public HrSalaryStructureDto? UpcomingSalaryStructure { get; set; }
        public List<HrCredentialDto> Credentials { get; set; } = new();
        public List<HrVaccinationDto> VaccinationRecords { get; set; } = new();
        public List<HrNeedleStickDto> NeedleStickLogs { get; set; } = new();
        /// <summary>Documents on the record; only filled for callers who manage staff records.</summary>
        public List<HrDocumentDto> Documents { get; set; } = new();
        public bool DocumentsShown { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HrSalaryStructureDto
    {
        public Guid Id { get; set; }
        public DateOnly EffectiveFrom { get; set; }
        public decimal MonthlyGrossCtc { get; set; }
        public decimal BasicSalary { get; set; }
        public decimal Hra { get; set; }
        public decimal DearnessAllowance { get; set; }
        public decimal SpecialAllowance { get; set; }
        public decimal MedicalAllowance { get; set; }
        public decimal UniformAllowance { get; set; }
        public decimal NightShiftAllowanceRate { get; set; }
        public bool IsPfEligible { get; set; }
        public bool IsEsiEligible { get; set; }
        public decimal ProfessionalTax { get; set; }
        public string TaxRegime { get; set; } = "NEW";
        public decimal AnnualDeclaredDeductions { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HrCredentialDto
    {
        public Guid Id { get; set; }
        public string CouncilName { get; set; } = null!;
        public string RegistrationNumber { get; set; } = null!;
        public string QualificationDegree { get; set; } = null!;
        public int DegreeCompletionYear { get; set; }
        public DateOnly LicenseValidUntil { get; set; }
        public DateOnly? BlsExpiryDate { get; set; }
        public DateOnly? AclsExpiryDate { get; set; }
        public DateOnly? PalsExpiryDate { get; set; }
        public bool IsVerified { get; set; }
        public DateTime? VerifiedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HrVaccinationDto
    {
        public Guid Id { get; set; }
        public string VaccineName { get; set; } = null!;
        public int DoseNumber { get; set; }
        public DateOnly AdministeredOn { get; set; }
        public DateOnly? NextDueDate { get; set; }
        public string? BatchNumber { get; set; }
        public string? AdministeredBy { get; set; }
        public string? AntibodyTiterResult { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HrNeedleStickDto
    {
        public Guid Id { get; set; }
        public DateTime IncidentDateTime { get; set; }
        public string? SourcePatientStatus { get; set; }
        public bool PepStarted { get; set; }
        public DateTime? PepStartDate { get; set; }
        public string ReportedBy { get; set; } = null!;
        public string? Notes { get; set; }
    }

    public class HrDocumentDto
    {
        public Guid Id { get; set; }
        public string DocumentType { get; set; } = null!;
        public string? Title { get; set; }
        public string FileName { get; set; } = null!;
        public string? ContentType { get; set; }
        public long SizeBytes { get; set; }
        public DateTime UploadedAt { get; set; }
        public string? Url { get; set; }
    }
}
