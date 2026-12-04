using System;
using System.Diagnostics.CodeAnalysis;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetHrEmployeeDetailRequestModel : IRequest<GetHrEmployeeDetailResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid HrEmployeeId { get; set; }
        public Guid CallerUserId { get; set; }
    }
}
