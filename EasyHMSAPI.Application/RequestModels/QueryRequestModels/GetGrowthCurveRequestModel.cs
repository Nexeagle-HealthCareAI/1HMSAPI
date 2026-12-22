using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetGrowthCurveRequestModel : IRequest<GetGrowthCurveResponseModel>
    {
        public Guid HospitalId { get; set; }
        /// <summary>visits, patients, admissions or revenue.</summary>
        public string Measure { get; set; } = "visits";
        /// <summary>day, week, month or year.</summary>
        public string Period { get; set; } = "month";
        /// <summary>Optional; defaults to today in India. Lets a test run "as of" a fixed day.</summary>
        public DateTime? Today { get; set; }
    }
}
