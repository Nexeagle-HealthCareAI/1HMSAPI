using System;
using System.Collections.Generic;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    public class GetHrLeaveRequestsResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<HrLeaveRequestDto> LeaveRequests { get; set; } = new List<HrLeaveRequestDto>();
    }

    public class HrLeaveRequestDto
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeName { get; set; } = null!;
        public string EmployeeCode { get; set; } = null!;
        public string DepartmentName { get; set; } = null!;
        public string LeaveType { get; set; } = null!;
        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }
        public decimal TotalDays { get; set; }
        public string Reason { get; set; } = null!;
        public string Status { get; set; } = null!;
        public Guid? ApprovedById { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public string? MedicalCertificateUrl { get; set; }
        public string? RejectionReason { get; set; }
        public DateTime CreatedAt { get; set; }

        /// <summary>The login linked to the staff record, used to route the request.</summary>
        public Guid? ApplicantUserId { get; set; }
        /// <summary>HR (an HR manager or the Admin doctor), ADMIN_DOCTOR (an HR manager's own leave), or RECORDED (the Admin doctor's own).</summary>
        public string DecidedBy { get; set; } = "HR";
        /// <summary>True when the caller may approve or reject this pending request.</summary>
        public bool CanDecide { get; set; }
        public string? ApprovedByName { get; set; }
    }
}
