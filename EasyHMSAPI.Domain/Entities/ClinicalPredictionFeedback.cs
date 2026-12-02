using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>A clinician's verdict on a risk score shown on the clinical board.
    /// Table owned by 1HMSDatabase: create_clinical_prediction_feedback_2026_12.sql.</summary>
    [ExcludeFromCodeCoverage]
    public class ClinicalPredictionFeedback
    {
        public Guid FeedbackId { get; set; }
        public Guid HospitalId { get; set; }
        public Guid AdmissionId { get; set; }
        public string ModelKey { get; set; } = null!;
        public int? Score { get; set; }
        public string? Band { get; set; }
        public string Response { get; set; } = null!;
        public string? Reason { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
    }
}
