using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    [ExcludeFromCodeCoverage]
    public class SubmitDoctorReviewRequestModel : IRequest<SubmitDoctorReviewResponseModel>
    {
        public Guid DoctorId { get; set; }
        public string? AuthorName { get; set; }
        public int Rating { get; set; }
        // Optional -- a quick "tap a star" rating can be submitted with no comment.
        public string? Comment { get; set; }
        // Optional -- only sent by the post-booking rating flow, which already collects a
        // phone number for booking (NOT OTP-verified). Hashed before storage, used as a soft
        // one-rating-per-doctor guard for that flow only. Never sent by the anonymous
        // doctor-page quick-rate flow, which has no phone number to offer.
        public string? PatientMobile { get; set; }
        // Optional -- sent by the Doctor Dekho visit page after the visit. Checked by VisitReviewRules: the rating is then
        // marked as from a real visit, and the patient's own number (not one typed here) is used for the one-per-doctor guard.
        public Guid? AppointmentId { get; set; }
        // Set server-side by the controller from the connection, never trusted from the body.
        public string? IpAddress { get; set; }
    }
}
