namespace EasyHMSAPI.Application.Services.Unclaimed
{
    // Shapes for the unclaimed-doctor endpoints. Public ones (Doctor Dekho) carry only what a patient may see; Admin ones (CMS) carry
    // the rest. Request bodies are plain classes so ASP.NET binds them.

    public sealed class ChamberPublic
    {
        public Guid ChamberId { get; set; }
        public bool IsPrimary { get; set; }
        public List<UnclaimedRules.ScheduleDay> Days { get; set; } = new();
        public string? TokenStartTime { get; set; }
        public string WalkInMode { get; set; } = "both";
        public decimal? Fee { get; set; }
        public int? FreeFollowUpDays { get; set; }
        public ClinicPublic Clinic { get; set; } = new();
    }

    public sealed class ClinicPublic
    {
        public Guid ClinicId { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "clinic";
        public string? Address { get; set; }
        public string? Landmark { get; set; }
        public string City { get; set; } = "";
        public string? State { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public string? ReceptionPhone { get; set; }
        public bool Has24x7Emergency { get; set; }
        public bool HasAmbulance { get; set; }
        public bool HasLab { get; set; }
        public bool HasXray { get; set; }
        public bool HasPharmacy { get; set; }
        public bool PmjayEmpanelled { get; set; }
    }

    public sealed class UnclaimedDoctorPublic
    {
        public string Kind { get; set; } = "unclaimed";
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Slug { get; set; } = "";
        public string? Gender { get; set; }
        public string? PhotoUrl { get; set; }
        public string? Specialty { get; set; }
        public string? SpecialtyCategory { get; set; }
        public string? FocusAreas { get; set; }
        public string? Qualifications { get; set; }
        public int? ExperienceYears { get; set; }
        public string? Languages { get; set; }
        public bool RegistrationChecked { get; set; }
        /// <summary>The doctor or clinic confirmed this profile (an approved claim): no "not yet claimed" notice.</summary>
        public bool OwnerVerified { get; set; }
        public DateTime? LastVerifiedAt { get; set; }
        public bool AcceptsRequests { get; set; }
        public List<ChamberPublic> Chambers { get; set; } = new();
        /// <summary>Set (and nothing else) when the doctor has been claimed: Doctor Dekho redirects to the partner page.</summary>
        public Guid? ClaimedDoctorId { get; set; }
    }

    public sealed class UnclaimedListResult
    {
        public List<UnclaimedDoctorPublic> Items { get; set; } = new();
        public int Total { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
    }

    public sealed record SpecialtyOption(Guid Id, string Name, string? PatientFacingName, string? Category);
    public sealed record SpecialtyCount(string Category, string City, int Count);

    public sealed class PartnerAlternative
    {
        public Guid DoctorId { get; set; }
        public string Name { get; set; } = "";
        public string? Specialty { get; set; }
        public string HospitalName { get; set; } = "";
        public string City { get; set; } = "";
    }

    public sealed class CreateRequestBody
    {
        public Guid DoctorId { get; set; }
        public Guid ChamberId { get; set; }
        public DateTime PreferredDate { get; set; }
        public string? PreferredSlot { get; set; }
        public string? PatientName { get; set; }
        public int? PatientAge { get; set; }
        public string? PatientGender { get; set; }
        public string? Reason { get; set; }
        public string? Language { get; set; }
        public bool Consent { get; set; }
        public string? ConsentText { get; set; }
        public string? Source { get; set; }
        /// <summary>The patient's mobile, for a request made without the WhatsApp sign-in (ignored otherwise).</summary>
        public string? Mobile { get; set; }
    }

    public sealed record CreatedRequest(string Reference, Guid RequestId, DateTime DueAt, string Promise, bool Existing);
    public sealed record SavedDoctor(Guid DoctorId, string Status);

    public sealed class Result
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public int Code { get; set; } = 200;
        public object? Data { get; set; }
        public static Result Fine(object? data = null) => new() { Ok = true, Data = data };
        public static Result Bad(string error, int code = 400) => new() { Ok = false, Error = error, Code = code };
    }

    public sealed class RequestPublic
    {
        public Guid Id { get; set; }
        public string Reference { get; set; } = "";
        public Guid DoctorId { get; set; }
        public string DoctorName { get; set; } = "";
        public string ClinicName { get; set; } = "";
        public string? ClinicCity { get; set; }
        public DateTime PreferredDate { get; set; }
        public string PreferredSlot { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime? ConfirmedDate { get; set; }
        public string? ConfirmedTime { get; set; }
        public string? TokenNote { get; set; }
        public DateTime? SuggestedDate { get; set; }
        public string? SuggestedTime { get; set; }
        public DateTime DueAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? VisitOutcome { get; set; }
        public bool FeedbackGiven { get; set; }
        public DateTime? FollowUpDueOn { get; set; }
        /// <summary>What the patient can do from the answer page now: cant_come, accept, other_doctor, went, didnt_go, feedback,
        /// rebook, followup.</summary>
        public List<string> CanAnswer { get; set; } = new();
    }

    public sealed class AnswerBody
    {
        /// <summary>cant_come, accept, other_doctor, went, didnt_go, feedback, rebook, followup_yes, followup_no, cancel.</summary>
        public string? Action { get; set; }
        public string? Overall { get; set; }
        public string? OnTime { get; set; }
        /// <summary>For rebook: same_doctor, other_doctor, no_thanks.</summary>
        public string? Choice { get; set; }
        public DateTime? PreferredDate { get; set; }
        public string? PreferredSlot { get; set; }
    }

    public sealed class ReportBody
    {
        /// <summary>wrong_info or remove_me.</summary>
        public string? Kind { get; set; }
        public string? Note { get; set; }
    }

    public sealed class LeadBody
    {
        public Guid DoctorId { get; set; }
        public Guid? ClinicId { get; set; }
        public string? Action { get; set; }
        public string? SessionId { get; set; }
        public string? Source { get; set; }
    }

    public sealed class HelpCallBody
    {
        public string? PatientName { get; set; }
        public string? Town { get; set; }
        public string? Topic { get; set; }
        public string? Words { get; set; }
        public string? Language { get; set; }
        public string? CallBy { get; set; }
        public string? FromPage { get; set; }
        public bool Consent { get; set; }
        public string? ConsentText { get; set; }
    }

    public sealed class ClinicLinkView
    {
        public string ClinicName { get; set; } = "";
        public string DoctorName { get; set; } = "";
        public string PatientFirstName { get; set; } = "";
        public int? PatientAge { get; set; }
        public string? PatientGender { get; set; }
        public DateTime PreferredDate { get; set; }
        public string PreferredSlot { get; set; } = "";
        public List<UnclaimedRules.ScheduleDay> Days { get; set; } = new();
        public bool Answered { get; set; }
        public string? Status { get; set; }
        /// <summary>Only once the clinic has confirmed.</summary>
        public string? PatientMobile { get; set; }
    }

    public sealed class ClinicAnswerBody
    {
        /// <summary>confirm, suggest, decline.</summary>
        public string? Action { get; set; }
        public DateTime? Date { get; set; }
        public string? Time { get; set; }
        public string? TokenNote { get; set; }
        public string? Note { get; set; }
    }

    // ---- CMS ---------------------------------------------------------------------------------------------------------------------

    public sealed class ClinicWrite
    {
        public Guid? ClinicId { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public string? Address { get; set; }
        public string? Landmark { get; set; }
        public string? City { get; set; }
        public string? State { get; set; }
        public string? Pincode { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public string? ReceptionPhone { get; set; }
        /// <summary>Up to three more numbers for the team; never published. Null leaves them as they are.</summary>
        public List<string>? OtherPhones { get; set; }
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
        public string? Source { get; set; }
        public string? SourceNote { get; set; }
        public string? EvidencePhotoUrl { get; set; }
        public string? ConsentStatus { get; set; }
        public bool Verified { get; set; }
    }

    public sealed class ChamberWrite
    {
        public Guid? ChamberId { get; set; }
        public Guid? ClinicId { get; set; }
        /// <summary>A new clinic to create for this chamber, when ClinicId is not given.</summary>
        public ClinicWrite? NewClinic { get; set; }
        /// <summary>For a listed clinic (ClinicId given): its numbers besides reception, for the team. Null leaves them as they are.</summary>
        public List<string>? ClinicOtherPhones { get; set; }
        public bool IsPrimary { get; set; }
        public List<UnclaimedRules.ScheduleDay> Days { get; set; } = new();
        public string? TokenStartTime { get; set; }
        public string? WalkInMode { get; set; }
        public decimal? Fee { get; set; }
        public int? FreeFollowUpDays { get; set; }
        public string? Notes { get; set; }
    }

    public sealed class DoctorWrite
    {
        public string? FullName { get; set; }
        public string? Gender { get; set; }
        public string? PhotoUrl { get; set; }
        public Guid SpecialityId { get; set; }
        public string? FocusAreas { get; set; }
        public string? Qualifications { get; set; }
        public int? ExperienceYears { get; set; }
        public string? Languages { get; set; }
        /// <summary>Up to three of the doctor's own numbers for the team; never published. Null leaves them as they are.</summary>
        public List<string>? ContactPhones { get; set; }
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public int? RegistrationYear { get; set; }
        public string? Source { get; set; }
        public string? SourceNote { get; set; }
        public string? EvidencePhotoUrl { get; set; }
        public string? ConsentStatus { get; set; }
        /// <summary>The person checked the details now (sets LastVerifiedAt).</summary>
        public bool Verified { get; set; }
        public List<ChamberWrite> Chambers { get; set; } = new();
    }

    public sealed class DoctorAdmin
    {
        public UnclaimedDoctorPublic Profile { get; set; } = new();
        public string Status { get; set; } = "";
        public Guid SpecialityId { get; set; }
        /// <summary>The doctor's own numbers, for the team only.</summary>
        public List<string> ContactPhones { get; set; } = new();
        /// <summary>Each of the doctor's clinics' numbers besides reception, for the team only.</summary>
        public List<ClinicPhones> ClinicPhones { get; set; } = new();
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public int? RegistrationYear { get; set; }
        public DateTime? RegistrationVerifiedAt { get; set; }
        public string? RegistrationVerifiedBy { get; set; }
        public string? DelistReason { get; set; }
        public DateTime? ReviewFlaggedAt { get; set; }
        public string? ReviewFlagReason { get; set; }
        public string Source { get; set; } = "";
        public string? SourceNote { get; set; }
        public string? EvidencePhotoUrl { get; set; }
        public string ConsentStatus { get; set; } = "";
        public string? LastVerifiedBy { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? PublishedAt { get; set; }
        public bool DueForRecheck { get; set; }
        public List<string> PublishProblems { get; set; } = new();
        public int Requests30 { get; set; }
        public int Visits30 { get; set; }
        public int Leads30 { get; set; }
    }

    public sealed record ClinicPhones(Guid ClinicId, List<string> OtherPhones);

    public sealed class DoctorRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Specialty { get; set; }
        public string? City { get; set; }
        public string? ClinicName { get; set; }
        public string Status { get; set; } = "";
        public DateTime? LastVerifiedAt { get; set; }
        public bool DueForRecheck { get; set; }
        public bool Flagged { get; set; }
        /// <summary>Why it was flagged: a patient's report from the site (with their words), or the nightly no-show check.</summary>
        public string? FlagReason { get; set; }
        public int Requests30 { get; set; }
    }

    public sealed class ImportRow
    {
        public int Row { get; set; }
        public string? DoctorName { get; set; }
        public string? Specialty { get; set; }
        public string? Qualifications { get; set; }
        public string? ClinicName { get; set; }
        public string? Address { get; set; }
        public string? City { get; set; }
        public string? ReceptionPhone { get; set; }
        public string? Days { get; set; }
        public string? From { get; set; }
        public string? To { get; set; }
        public decimal? Fee { get; set; }
        public string? Source { get; set; }
        /// <summary>The doctor's numbers and the clinic's numbers besides reception, as typed in one cell each (team only).</summary>
        public string? DoctorPhones { get; set; }
        public string? OtherClinicPhones { get; set; }
    }

    public sealed class ImportRowResult
    {
        public int Row { get; set; }
        public bool Ok { get; set; }
        public List<string> Problems { get; set; } = new();
        public Guid? DoctorId { get; set; }
    }

    public sealed class RequestRow
    {
        public Guid Id { get; set; }
        public string Reference { get; set; } = "";
        public string Patient { get; set; } = "";
        public string Mobile { get; set; } = "";
        public string DoctorName { get; set; } = "";
        public string ClinicName { get; set; } = "";
        public string? ClinicPhone { get; set; }
        public DateTime PreferredDate { get; set; }
        public string PreferredSlot { get; set; } = "";
        public string Status { get; set; } = "";
        public string? Route { get; set; }
        /// <summary>False when the patient gave a number without the WhatsApp code: call the patient first.</summary>
        public bool MobileVerified { get; set; } = true;
        public string? LinkState { get; set; }
        public DateTime DueAt { get; set; }
        public bool Overdue { get; set; }
        public string? AssignedTo { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? ConfirmedDate { get; set; }
        public string? ConfirmedTime { get; set; }
        public string? VisitOutcome { get; set; }
        public string? FeedbackOverall { get; set; }
        public string? FeedbackOnTime { get; set; }
        public DateTime? FollowUpDueOn { get; set; }
        public string? Language { get; set; }
        public string? Reason { get; set; }
        public List<UnclaimedRules.ScheduleDay> Days { get; set; } = new();
    }

    public sealed class RequestDetail
    {
        public RequestRow Request { get; set; } = new();
        public List<AppointmentRequestEventRow> History { get; set; } = new();
        public List<PartnerAlternative> Alternatives { get; set; } = new();
    }

    public sealed record AppointmentRequestEventRow(DateTime At, string ActorType, string? ActorId, string? Status, string? Note, string? MessageSent);

    public sealed class OutcomeBody
    {
        /// <summary>calling, confirmed, suggested, declined, cancelled, visited, no_show, new (back to the queue).</summary>
        public string? Status { get; set; }
        public DateTime? Date { get; set; }
        public string? Time { get; set; }
        public string? TokenNote { get; set; }
        public string? Note { get; set; }
        /// <summary>Send the patient the matching WhatsApp message (default yes).</summary>
        public bool Notify { get; set; } = true;
    }

    public sealed class HelpCallRow
    {
        public Guid Id { get; set; }
        public string Reference { get; set; } = "";
        public string Patient { get; set; } = "";
        public string Mobile { get; set; } = "";
        public string? Town { get; set; }
        public string? Topic { get; set; }
        public string? Words { get; set; }
        public string Language { get; set; } = "";
        public string CallBy { get; set; } = "";
        public string? FromPage { get; set; }
        public string Status { get; set; } = "";
        public DateTime DueAt { get; set; }
        public bool Overdue { get; set; }
        public int Attempts { get; set; }
        public string? AssignedTo { get; set; }
        public DateTime CreatedAt { get; set; }
        public Guid? RequestId { get; set; }
        public Guid? AppointmentId { get; set; }
    }

    public sealed class HelpCallOutcomeBody
    {
        /// <summary>calling, no_answer, booked, requested, visit_details_sent, emergency_advised, closed.</summary>
        public string? Status { get; set; }
        public string? Note { get; set; }
        public Guid? AppointmentId { get; set; }
        /// <summary>visit_details_sent: the unclaimed doctor and chamber whose details to send.</summary>
        public Guid? DoctorId { get; set; }
        public Guid? ChamberId { get; set; }
        /// <summary>requested: make an appointment request for the patient.</summary>
        public CreateRequestBody? Request { get; set; }
    }

    public sealed class FollowUpRow
    {
        public Guid Id { get; set; }
        public string Reference { get; set; } = "";
        public string Patient { get; set; } = "";
        public string Mobile { get; set; } = "";
        public string DoctorName { get; set; } = "";
        public string ClinicName { get; set; } = "";
        public string Visit { get; set; } = "";
        public string Status { get; set; } = "";
        public string What { get; set; } = "";
    }

    public sealed class ClinicSalesRow
    {
        public Guid ClinicId { get; set; }
        public string ClinicName { get; set; } = "";
        public string City { get; set; } = "";
        public int Requests30 { get; set; }
        public int Visits30 { get; set; }
        public bool WhatsAppOptIn { get; set; }
        public DateTime? MonthlySummarySentAt { get; set; }
    }

    public sealed class FollowUpCounts
    {
        public int Today { get; set; }
        public int Waiting { get; set; }
        public int NoShow { get; set; }
        public int Feedback { get; set; }
        public int Due { get; set; }
        public int Sales { get; set; }
    }

    public sealed class UnclaimedSummary
    {
        public int Published { get; set; }
        public int Drafts { get; set; }
        public int DueForRecheck { get; set; }
        public int Flagged { get; set; }
        public int OpenRequests { get; set; }
        public int OverdueRequests { get; set; }
        public int OpenHelpCalls { get; set; }
        /// <summary>Claims verified by code or waiting for a staff call.</summary>
        public int ClaimsToCheck { get; set; }
        public FollowUpCounts FollowUps { get; set; } = new();
        public int Requests30 { get; set; }
        public int Confirmed30 { get; set; }
        public int Visits30 { get; set; }
        public double? MedianMinutesToConfirm30 { get; set; }
        public int Leads30 { get; set; }
    }

    public sealed class JobResult
    {
        public int Sent { get; set; }
        public int NotSent { get; set; }
        public int Skipped { get; set; }
        public int Changed { get; set; }
    }
}
