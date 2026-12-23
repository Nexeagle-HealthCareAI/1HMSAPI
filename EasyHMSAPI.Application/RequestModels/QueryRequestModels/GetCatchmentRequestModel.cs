using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetCatchmentRequestModel : IRequest<GetCatchmentResponseModel>
    {
        public Guid HospitalId { get; set; }
        /// <summary>First day of the period; defaults to 89 days before To.</summary>
        public DateTime? From { get; set; }
        /// <summary>Last day of the period; defaults to today in India.</summary>
        public DateTime? To { get; set; }
    }
}
