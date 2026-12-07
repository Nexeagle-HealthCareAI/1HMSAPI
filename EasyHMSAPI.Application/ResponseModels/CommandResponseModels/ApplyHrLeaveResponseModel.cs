using System;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    public class ApplyHrLeaveResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public Guid? LeaveId { get; set; }
        /// <summary>Leave days counted, after weekly offs and declared holidays are left out.</summary>
        public decimal TotalDays { get; set; }
        /// <summary>What is left of this leave type once this and other pending requests are approved.</summary>
        public decimal? BalanceAfter { get; set; }
        public bool Forbidden { get; set; }
        public bool NotFound { get; set; }
        /// <summary>PENDING, or APPROVED when the Admin doctor records their own leave.</summary>
        public string? Status { get; set; }
        /// <summary>Who will decide the request, in words.</summary>
        public string? ApproverText { get; set; }
    }
}
