using System;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    /// <summary>Common to every staff-record command: the hospital the caller works at and who the caller is.</summary>
    [ExcludeFromCodeCoverage]
    public abstract class HrStaffRecordCommand : IRequest<HrStaffRecordResponseModel>
    {
        [Required]
        public Guid HospitalId { get; set; }

        /// <summary>Set by the controller from the token, never from the body.</summary>
        [JsonIgnore]
        public Guid HrEmployeeId { get; set; }

        /// <summary>Set by the controller from the token, never from the body.</summary>
        [JsonIgnore]
        public Guid CallerUserId { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class UpdateHrEmployeeRequestModel : HrStaffRecordCommand
    {
        [Required, MaxLength(100)] public string FirstName { get; set; } = null!;
        [Required, MaxLength(100)] public string LastName { get; set; } = null!;
        [Required, MaxLength(20)] public string Gender { get; set; } = null!;
        public DateOnly? DateOfBirth { get; set; }
        [MaxLength(5)] public string? BloodGroup { get; set; }
        [Required, MaxLength(20)] public string ContactNumber { get; set; } = null!;
        [MaxLength(150)] public string? Email { get; set; }
        [Required, MaxLength(50)] public string EmploymentType { get; set; } = null!;
        public Guid DepartmentId { get; set; }
        [Required, MaxLength(100)] public string Designation { get; set; } = null!;
        public Guid? ReportingManagerId { get; set; }
        public DateOnly DateOfJoining { get; set; }
        public DateOnly? ProbationEndDate { get; set; }
        [MaxLength(20)] public string? PanNumber { get; set; }
        [MaxLength(20)] public string? UanNumber { get; set; }
        [MaxLength(20)] public string? EsiNumber { get; set; }
        [MaxLength(100)] public string? BankName { get; set; }
        /// <summary>Left empty, the stored account number is kept (the drawer only ever sees it masked).</summary>
        [MaxLength(50)] public string? BankAccountNumber { get; set; }
        [MaxLength(20)] public string? BankIfsc { get; set; }
        [MaxLength(30)] public string? PayrollTrack { get; set; }
        /// <summary>ACTIVE, ON_NOTICE, SUSPENDED or EXITED. EXITED also makes the employee inactive.</summary>
        [MaxLength(30)] public string? Status { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SetHrSalaryStructureRequestModel : HrStaffRecordCommand
    {
        public DateOnly EffectiveFrom { get; set; }
        [Range(0, 100_000_000)] public decimal BasicSalary { get; set; }
        [Range(0, 100_000_000)] public decimal Hra { get; set; }
        [Range(0, 100_000_000)] public decimal DearnessAllowance { get; set; }
        [Range(0, 100_000_000)] public decimal SpecialAllowance { get; set; }
        [Range(0, 100_000_000)] public decimal MedicalAllowance { get; set; }
        [Range(0, 100_000_000)] public decimal UniformAllowance { get; set; }
        [Range(0, 1_000_000)] public decimal NightShiftAllowanceRate { get; set; }
        public bool IsPfEligible { get; set; } = true;
        public bool IsEsiEligible { get; set; } = true;
        [Range(0, 2_500)] public decimal ProfessionalTax { get; set; } = 200m;
        /// <summary>NEW or OLD (Section 192 TDS).</summary>
        [MaxLength(10)] public string TaxRegime { get; set; } = "NEW";
        [Range(0, 100_000_000)] public decimal AnnualDeclaredDeductions { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SaveHrCredentialRequestModel : HrStaffRecordCommand
    {
        /// <summary>Set by the controller for an update; empty adds a new credential.</summary>
        [JsonIgnore] public Guid? HrEmployeeCredentialId { get; set; }
        [Required, MaxLength(150)] public string CouncilName { get; set; } = null!;
        [Required, MaxLength(100)] public string RegistrationNumber { get; set; } = null!;
        [Required, MaxLength(100)] public string QualificationDegree { get; set; } = null!;
        [Range(1950, 2100)] public int DegreeCompletionYear { get; set; }
        public DateOnly LicenseValidUntil { get; set; }
        public DateOnly? BlsExpiryDate { get; set; }
        public DateOnly? AclsExpiryDate { get; set; }
        public DateOnly? PalsExpiryDate { get; set; }
        public bool IsVerified { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class AddHrVaccinationRequestModel : HrStaffRecordCommand
    {
        [Required, MaxLength(100)] public string VaccineName { get; set; } = null!;
        [Range(1, 10)] public int DoseNumber { get; set; } = 1;
        public DateOnly AdministeredOn { get; set; }
        public DateOnly? NextDueDate { get; set; }
        [MaxLength(100)] public string? BatchNumber { get; set; }
        [MaxLength(100)] public string? AdministeredBy { get; set; }
        [MaxLength(50)] public string? AntibodyTiterResult { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class AddHrNeedleStickRequestModel : HrStaffRecordCommand
    {
        public DateTime IncidentDateTime { get; set; }
        /// <summary>For example HIV+, HBsAg+, HCV+, NEGATIVE or UNKNOWN.</summary>
        [MaxLength(50)] public string? SourcePatientStatus { get; set; }
        public bool PepStarted { get; set; }
        public DateTime? PepStartDate { get; set; }
        [Required, MaxLength(100)] public string ReportedBy { get; set; } = null!;
        [MaxLength(500)] public string? Notes { get; set; }
    }
}
