using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    /// <summary>Everyone at the hospital and the HR switches each holds ("Who can do what").</summary>
    public class GetHrAccessRequestModel : IRequest<GetHrAccessResponseModel>
    {
        public Guid HospitalId { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
    }

    /// <summary>
    /// The Admin doctor sets which HR switches one person holds. An empty list takes them off HR
    /// management; they keep their own leave and attendance like everyone else.
    /// </summary>
    public class SetHrAccessRequestModel : IRequest<GetHrAccessResponseModel>
    {
        [JsonIgnore] public Guid HospitalId { get; set; }
        [JsonIgnore] public Guid TargetUserId { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
        public List<string> Keys { get; set; } = new();
    }

    /// <summary>The caller's own HR page: their record, leave left, requests, attendance and duties.</summary>
    public class GetMyHrRequestModel : IRequest<GetMyHrResponseModel>
    {
        public Guid HospitalId { get; set; }
        /// <summary>Month shown in the attendance calendar; defaults to the current month in India.</summary>
        public int? Year { get; set; }
        public int? Month { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
        [JsonIgnore] public DateOnly? Today { get; set; }
    }

    /// <summary>The same page for one staff member, opened by HR.</summary>
    public class GetStaffHrRequestModel : IRequest<GetMyHrResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid HrEmployeeId { get; set; }
        public int? Year { get; set; }
        public int? Month { get; set; }
        [JsonIgnore] public Guid CallerUserId { get; set; }
        [JsonIgnore] public DateTime? Now { get; set; }
    }
}
