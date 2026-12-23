using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetCatchmentShapesRequestModel : IRequest<GetCatchmentShapesResponseModel>
    {
        public Guid HospitalId { get; set; }
    }
}
