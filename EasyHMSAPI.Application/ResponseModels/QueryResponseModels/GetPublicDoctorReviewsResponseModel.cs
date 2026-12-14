using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetPublicDoctorReviewsResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<PublicReviewItem> Reviews { get; set; } = new();
        public double AverageRating { get; set; }
        public int ReviewCount { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class PublicReviewItem
    {
        public Guid ReviewId { get; set; }
        public string? AuthorName { get; set; }
        public int Rating { get; set; }
        public string? Comment { get; set; }
        public int HelpfulCount { get; set; }
        public bool IsHospitalResponse { get; set; }
        /// <summary>Rated from a finished Doctor Dekho visit with this doctor ("Visited through Doctor Dekho").</summary>
        public bool IsVisitVerified { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
