using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    /// <summary>Every working staff member on one day: shift, punches, hours and where they stand.</summary>
    [ExcludeFromCodeCoverage]
    public class GetAttendanceDayRequestModel : IRequest<GetAttendanceDayResponseModel>
    {
        public Guid HospitalId { get; set; }
        public DateOnly Date { get; set; }
        /// <summary>Hospital wall-clock time; tests set it, otherwise it is now in India.</summary>
        [JsonIgnore] public DateTime? Now { get; set; }
    }

    /// <summary>The days of one month HR must settle before payroll.</summary>
    [ExcludeFromCodeCoverage]
    public class GetAttendanceToFixRequestModel : IRequest<GetAttendanceToFixResponseModel>
    {
        public Guid HospitalId { get; set; }
        public int Year { get; set; }
        public int Month { get; set; }
        [JsonIgnore] public DateTime? Now { get; set; }
    }

    /// <summary>The hospital's weekly off days and the staff who have their own.</summary>
    [ExcludeFromCodeCoverage]
    public class GetHrWeeklyOffsRequestModel : IRequest<GetHrWeeklyOffsResponseModel>
    {
        public Guid HospitalId { get; set; }
    }

    /// <summary>Sets one staff member's weekly off; a blank day goes back to the hospital's.</summary>
    [ExcludeFromCodeCoverage]
    public class SetHrWeeklyOffRequestModel : HrStaffRecordCommand
    {
        [MaxLength(3)] public string? Day { get; set; }
    }
}
