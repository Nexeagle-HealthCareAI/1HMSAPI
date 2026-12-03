using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    [ExcludeFromCodeCoverage]
    public class GetClinicalBoardRequestModel : IRequest<GetClinicalBoardResponseModel>
    {
        public Guid HospitalId { get; set; }
        public DateTime? AsOf { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetPatientRiskExplanationRequestModel : IRequest<GetPatientRiskExplanationResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid AdmissionId { get; set; }
        public DateTime? AsOf { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetClinicalTrackRecordRequestModel : IRequest<GetClinicalTrackRecordResponseModel>
    {
        public Guid HospitalId { get; set; }
        public int Days { get; set; } = 90;
        public DateTime? AsOf { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SaveClinicalPredictionFeedbackRequestModel : IRequest<SaveClinicalPredictionFeedbackResponseModel>
    {
        public Guid HospitalId { get; set; }
        public Guid AdmissionId { get; set; }
        public string ModelKey { get; set; } = "deterioration";
        public int? Score { get; set; }
        public string? Band { get; set; }
        /// <summary>AGREE | KNEW | DISAGREE</summary>
        public string Response { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public string? LoggedInUserName { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SaveClinicalPredictionFeedbackResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
