using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetHospitalGrowthRequestModel : IRequest<GetHospitalGrowthResponseModel>
    {
        public Guid HospitalId { get; set; }
        /// <summary>Optional; defaults to today. Lets a test or a back-dated report run "as of" a past day.</summary>
        public DateTime? AsOf { get; set; }
    }
}
