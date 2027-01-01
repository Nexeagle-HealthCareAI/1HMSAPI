using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    /// <summary>What is still unsettled in the attendance behind a payroll run, asked before it is approved.</summary>
    [ExcludeFromCodeCoverage]
    public class GetPayrollCheckRequestModel : IRequest<GetPayrollCheckResponseModel>
    {
        public Guid HrPayrollRunId { get; set; }
        public Guid LoggedInUserId { get; set; }
        /// <summary>Hospital wall-clock time; tests set it, otherwise it is now in India.</summary>
        [JsonIgnore] public DateTime? Now { get; set; }
    }
}
