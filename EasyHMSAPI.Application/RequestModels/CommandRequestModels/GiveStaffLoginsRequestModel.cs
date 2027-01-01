using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    /// <summary>Gives staff a 1HMS login for their own leave and attendance, and nothing else.</summary>
    [ExcludeFromCodeCoverage]
    public class GiveStaffLoginsRequestModel : IRequest<GiveStaffLoginsResponseModel>
    {
        public Guid HospitalId { get; set; }
        public List<Guid> EmployeeIds { get; set; } = new();
        [JsonIgnore] public Guid CallerUserId { get; set; }
    }
}
