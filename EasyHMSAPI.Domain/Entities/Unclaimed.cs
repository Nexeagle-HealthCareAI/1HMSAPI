using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // Unclaimed doctors on Doctor Dekho (1HMSDatabase unclaimed_doctors_2026_11.sql): doctors whose hospital is not on 1HMS,
    // listed by the NexEagle team. Patients send appointment requests that staff, or the clinic through a WhatsApp link,
    // confirm. Never read by /public/doctors or partner booking. Statuses and the rules between them: UnclaimedRules.

    [ExcludeFromCodeCoverage]
    [Table("UnclaimedClinics")]
    public class UnclaimedClinic
    {
        [Key]
        public Guid ClinicId { get; set; }
        public string Name { get; set; } = null!;
        public string Kind { get; set; } = "clinic";
        public string? Address { get; set; }
        public string? Landmark { get; set; }
        public string City { get; set; } = null!;
        public string? State { get; set; }
        public string? Pincode { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public string? ReceptionPhone { get; set; }
        /// <summary>Up to three more numbers for the team, separated by "; ". Never shown on Doctor Dekho or used for claim codes.</summary>
        public string? OtherPhones { get; set; }
        public string? Website { get; set; }

        public bool Has24x7Emergency { get; set; }
        public bool HasAmbulance { get; set; }
        public bool HasLab { get; set; }
        public bool HasXray { get; set; }
        public bool HasPharmacy { get; set; }
        public bool PmjayEmpanelled { get; set; }
        public string? NabhStatus { get; set; }
        public string? PaymentModes { get; set; }

        public bool AcceptsRequests { get; set; }
        public string? RequestPhone { get; set; }

        public bool WhatsAppOptIn { get; set; }
        public string? WhatsAppNumber { get; set; }
        public DateTime? WhatsAppOptInAt { get; set; }
        public string? WhatsAppOptInBy { get; set; }
        public DateTime? WhatsAppOptedOutAt { get; set; }
        public DateTime? MonthlySummarySentAt { get; set; }

        public string Source { get; set; } = "field_visit";
        public string? SourceNote { get; set; }
        public string? EvidencePhotoUrl { get; set; }
        public string ConsentStatus { get; set; } = "none";
        public DateTime? ConsentAt { get; set; }
        public string? ConsentBy { get; set; }

        public Guid? LinkedHospitalId { get; set; }
        public string Status { get; set; } = "active";

        public string? CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? LastVerifiedAt { get; set; }
        public string? LastVerifiedBy { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("UnclaimedDoctors")]
    public class UnclaimedDoctor
    {
        [Key]
        public Guid DoctorId { get; set; }
        public string FullName { get; set; } = null!;
        public string Slug { get; set; } = null!;
        public string? Gender { get; set; }
        public string? PhotoUrl { get; set; }
        public Guid SpecialityId { get; set; }
        public string? FocusAreas { get; set; }
        public string? Qualifications { get; set; }
        public int? ExperienceYears { get; set; }
        public string? Languages { get; set; }
        /// <summary>Up to three of the doctor's own numbers for the team, separated by "; ". Never shown on Doctor Dekho.</summary>
        public string? ContactPhones { get; set; }

        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public int? RegistrationYear { get; set; }
        public DateTime? RegistrationVerifiedAt { get; set; }
        public string? RegistrationVerifiedBy { get; set; }

        public string Status { get; set; } = "draft";
        public string? DelistReason { get; set; }
        public DateTime? ReviewFlaggedAt { get; set; }
        public string? ReviewFlagReason { get; set; }

        public string Source { get; set; } = "field_visit";
        public string? SourceNote { get; set; }
        public string? EvidencePhotoUrl { get; set; }
        public string ConsentStatus { get; set; } = "none";
        public DateTime? ConsentAt { get; set; }
        public string? ConsentBy { get; set; }

        public Guid? ClaimedDoctorId { get; set; }
        public DateTime? ClaimedAt { get; set; }

        public string? CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? LastVerifiedAt { get; set; }
        public string? LastVerifiedBy { get; set; }
        public DateTime? PublishedAt { get; set; }
        /// <summary>The doctor or clinic confirmed the profile (an approved claim): the "not yet claimed" notice comes off.</summary>
        public DateTime? OwnerVerifiedAt { get; set; }
        public Guid? OwnerClaimId { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("UnclaimedChambers")]
    public class UnclaimedChamber
    {
        [Key]
        public Guid ChamberId { get; set; }
        public Guid DoctorId { get; set; }
        public Guid ClinicId { get; set; }
        public bool IsPrimary { get; set; }
        /// <summary>[{"day":"Mon","from":"10:00","to":"14:00"}], India time.</summary>
        public string ScheduleJson { get; set; } = "[]";
        public string? TokenStartTime { get; set; }
        public string WalkInMode { get; set; } = "both";
        public decimal? Fee { get; set; }
        public int? FreeFollowUpDays { get; set; }
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("AppointmentRequests")]
    public class AppointmentRequest
    {
        [Key]
        public Guid RequestId { get; set; }
        public string Reference { get; set; } = null!;
        public Guid DoctorId { get; set; }
        public Guid ChamberId { get; set; }

        public string? PatientName { get; set; }
        public string? PatientMobile { get; set; }
        public int? PatientAge { get; set; }
        public string? PatientGender { get; set; }
        public string? Reason { get; set; }

        /// <summary>India date.</summary>
        public DateTime PreferredDate { get; set; }
        public string PreferredSlot { get; set; } = "morning";
        public string Language { get; set; } = "hi";
        public string ConsentText { get; set; } = null!;
        public DateTime ConsentAt { get; set; }

        public string Status { get; set; } = "new";
        /// <summary>India date and wall-clock time ("17:30") the clinic agreed.</summary>
        public DateTime? ConfirmedDate { get; set; }
        public string? ConfirmedTime { get; set; }
        public string? TokenNote { get; set; }
        public string? ClinicResponseNote { get; set; }
        public DateTime? SuggestedDate { get; set; }
        public string? SuggestedTime { get; set; }

        public string? Route { get; set; }
        public DateTime? LinkSentAt { get; set; }
        public DateTime? LinkAnsweredAt { get; set; }
        public DateTime? MovedToCallAt { get; set; }
        public DateTime? DelayNoticeSentAt { get; set; }

        public DateTime? ReminderSentAt { get; set; }
        public DateTime? VisitCheckSentAt { get; set; }
        public DateTime? VisitCheckRetriedAt { get; set; }
        public string? VisitOutcome { get; set; }
        public DateTime? VisitAnsweredAt { get; set; }
        /// <summary>False when the patient booked with a number but no WhatsApp code: the team calls before anything else happens.</summary>
        public bool MobileVerified { get; set; } = true;
        public string? FeedbackOverall { get; set; }
        public string? FeedbackOnTime { get; set; }
        public DateTime? FeedbackAt { get; set; }
        public DateTime? FollowUpDueOn { get; set; }
        public DateTime? FollowUpReminderSentAt { get; set; }
        public Guid? RebookOfRequestId { get; set; }
        public DateTime? FollowUpHandledAt { get; set; }
        public string? FollowUpHandledBy { get; set; }

        public string? AssignedTo { get; set; }
        public DateTime DueAt { get; set; }
        public string Source { get; set; } = "web";
        public Guid? HelpCallId { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public DateTime? AnonymisedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("AppointmentRequestEvents")]
    public class AppointmentRequestEvent
    {
        [Key]
        public Guid EventId { get; set; }
        public Guid RequestId { get; set; }
        public DateTime At { get; set; }
        public string ActorType { get; set; } = "system";
        public string? ActorId { get; set; }
        public string? Status { get; set; }
        public string? Note { get; set; }
        public string? MessageSent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("ClinicRequestLinks")]
    public class ClinicRequestLink
    {
        [Key]
        public Guid LinkId { get; set; }
        public Guid RequestId { get; set; }
        public string TokenHash { get; set; } = null!;
        public DateTime ExpiresAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? OpenedAt { get; set; }
        public DateTime? UsedAt { get; set; }
        public string? UsedAction { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("UnclaimedLeads")]
    public class UnclaimedLead
    {
        [Key]
        public Guid LeadId { get; set; }
        public Guid DoctorId { get; set; }
        public Guid? ClinicId { get; set; }
        public string Action { get; set; } = null!;
        public string? SessionId { get; set; }
        public DateTime At { get; set; }
        public string Source { get; set; } = "web";
    }

    [ExcludeFromCodeCoverage]
    [Table("HelpCalls")]
    public class HelpCall
    {
        [Key]
        public Guid CallId { get; set; }
        public string Reference { get; set; } = null!;
        public string? PatientMobile { get; set; }
        public string? PatientName { get; set; }
        public string? Town { get; set; }
        public string? Topic { get; set; }
        public string? Words { get; set; }
        public string Language { get; set; } = "hi";
        public string CallBy { get; set; } = "within_hour";
        public string? FromPage { get; set; }
        public string ConsentText { get; set; } = null!;
        public DateTime ConsentAt { get; set; }
        public string Status { get; set; } = "new";
        public Guid? AppointmentId { get; set; }
        public Guid? RequestId { get; set; }
        public string? AssignedTo { get; set; }
        public DateTime DueAt { get; set; }
        public int Attempts { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public DateTime? AnonymisedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("HelpCallEvents")]
    public class HelpCallEvent
    {
        [Key]
        public Guid EventId { get; set; }
        public Guid CallId { get; set; }
        public DateTime At { get; set; }
        public string ActorType { get; set; } = "system";
        public string? ActorId { get; set; }
        public string? Status { get; set; }
        public string? Note { get; set; }
        public string? MessageSent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("DoctorClaims")]
    public class DoctorClaim
    {
        [Key]
        public Guid ClaimId { get; set; }
        public Guid DoctorId { get; set; }
        public string ClaimantName { get; set; } = null!;
        public string ClaimantRole { get; set; } = "doctor";
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public bool? RegistrationMatches { get; set; }
        public string? Corrections { get; set; }
        public bool WantsOneHms { get; set; }
        public string? CodeSentTo { get; set; }
        public string? CodeHash { get; set; }
        public DateTime? CodeExpiresAt { get; set; }
        public int CodeAttempts { get; set; }
        public int CodeSends { get; set; }
        public DateTime? CodeVerifiedAt { get; set; }
        public bool RequestLinksConsent { get; set; }
        public string? ConsentText { get; set; }
        public string Status { get; set; } = "code_sent";
        public string? ReviewedBy { get; set; }
        public DateTime? ReviewedAt { get; set; }
        public string? ReviewNote { get; set; }
        public string? OneHmsStatus { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
