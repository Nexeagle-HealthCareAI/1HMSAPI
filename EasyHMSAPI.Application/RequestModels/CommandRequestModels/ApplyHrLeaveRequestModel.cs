using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    /// <summary>
    /// A leave application entered by HR for a staff member (the paper or WhatsApp request a ward
    /// sister hands in). It is saved PENDING and goes through the normal approve / reject step.
    /// </summary>
    public class ApplyHrLeaveRequestModel : IRequest<ApplyHrLeaveResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid HrEmployeeId { get; set; }

        /// <summary>CASUAL | SICK | EARNED | COMP_OFF | MATERNITY | CME</summary>
        [Required, MaxLength(30)]
        public string LeaveType { get; set; } = null!;

        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }

        /// <summary>Half a day; only for a single-day leave.</summary>
        public bool IsHalfDay { get; set; }

        [Required, MaxLength(500)]
        public string Reason { get; set; } = null!;

        [MaxLength(500)]
        public string? MedicalCertificateUrl { get; set; }

        [JsonIgnore]
        public Guid CallerUserId { get; set; }

        /// <summary>Set by the server for "apply for my own leave": the staff record comes from the caller's login.</summary>
        [JsonIgnore]
        public bool SelfService { get; set; }
    }
}
