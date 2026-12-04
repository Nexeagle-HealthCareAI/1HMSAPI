using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    /// <summary>Creates a shift, or updates one when <see cref="HrHospitalShiftId"/> is set.</summary>
    public class SaveHrShiftRequestModel : IRequest<HrRosterResponseModel>
    {
        public Guid HospitalId { get; set; }
        [JsonIgnore] public Guid? HrHospitalShiftId { get; set; }

        /// <summary>Short code, e.g. SFT_M, SFT_E, SFT_N. Unique within the hospital.</summary>
        [Required, MaxLength(20)] public string ShiftCode { get; set; } = null!;
        [Required, MaxLength(100)] public string ShiftName { get; set; } = null!;

        /// <summary>"HH:mm". A shift whose end is at or before its start runs overnight.</summary>
        [Required] public string StartTime { get; set; } = null!;
        [Required] public string EndTime { get; set; } = null!;

        public int GracePeriodMinutes { get; set; } = 15;
        public int HandoverBufferMinutes { get; set; } = 15;
        public decimal NightAllowanceAmount { get; set; }
        public decimal CalloutFeeAmount { get; set; }
        public bool IsActive { get; set; } = true;

        [JsonIgnore] public Guid CallerUserId { get; set; }
    }

    /// <summary>Puts one staff member on one shift for each of the given dates.</summary>
    public class AssignHrRosterRequestModel : IRequest<HrRosterResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid HrEmployeeId { get; set; }
        public Guid HrHospitalShiftId { get; set; }
        public List<DateOnly> Dates { get; set; } = new();
        public bool IsOnCall { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
        [JsonIgnore] public string? CallerName { get; set; }
    }

    /// <summary>Takes a staff member off a rostered duty that has not been worked yet.</summary>
    public class RemoveHrRosterRequestModel : IRequest<HrRosterResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid HrDutyRosterId { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
    }
}
