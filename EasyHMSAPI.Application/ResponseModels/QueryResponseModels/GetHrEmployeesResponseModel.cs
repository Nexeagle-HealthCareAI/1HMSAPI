using System;
using System.Collections.Generic;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    public class GetHrEmployeesResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<string>? Errors { get; set; }
        public List<HrEmployeeDto> Employees { get; set; } = new List<HrEmployeeDto>();
        public int TotalCount { get; set; }
        public int PageNumber { get; set; }
        public int PageSize { get; set; }
    }

    public class HrEmployeeDto
    {
        public Guid HrEmployeeId { get; set; }
        /// <summary>Signed link to the staff photo, fresh on every read; null when none is set.</summary>
        public string? PhotoUrl { get; set; }
        public string EmployeeCode { get; set; } = null!;
        public string FirstName { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public string Gender { get; set; } = null!;
        public string ContactNumber { get; set; } = null!;
        public string? Email { get; set; }
        public string EmploymentType { get; set; } = null!;
        public string Designation { get; set; } = null!;
        public string DepartmentName { get; set; } = null!;
        public DateOnly DateOfJoining { get; set; }
        public string Status { get; set; } = null!;
        public Guid HospitalId { get; set; }
        public DateOnly? DateOfBirth { get; set; }
        public string? BloodGroup { get; set; }
        public Guid DepartmentId { get; set; }
        public Guid? ReportingManagerId { get; set; }
        public DateOnly? ProbationEndDate { get; set; }
        public string PayrollTrack { get; set; } = null!;
        public bool IsActive { get; set; }
        /// <summary>Whether this person can sign in to 1HMS.</summary>
        public bool HasLogin { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>Masked (last four shown) unless the detail endpoint shows it to a payroll manager.</summary>
        public string? PanNumber { get; set; }
        public string? UanNumber { get; set; }
        public string? EsiNumber { get; set; }
        public string? BankName { get; set; }
        public string? BankAccountNumber { get; set; }
        public string? BankIfsc { get; set; }
        /// <summary>True when an active salary structure exists (salaried payroll cannot run without one).</summary>
        public bool HasSalaryStructure { get; set; }
        public decimal? MonthlyGross { get; set; }
        public DateOnly? NextLicenceExpiry { get; set; }
    }
}
