using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

// NHCX claim tables (NHA nhcx-full skill, specs D1, D9, D10, D13, D18 to D21, D23, D24, D29, D30). One case per
// row of NhcxClaim, with one row per leg in the tables beside it. Only the NHCX services and callbacks write them;
// screens read them. Every row carries the hospital, as every 1HMS query filters by HospitalId. JSON columns hold
// the bundles as sent and received, for audit. Schema is owned by 1HMSDatabase (create_nhcx_claims_2026_12.sql).
namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>D1 for 1HMS: the hospital's NHCX identity and the desk's start-of-claim choices. Name and address come from the hospital.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxFacility")]
    public class NhcxFacility
    {
        [Key] public Guid HospitalId { get; set; }
        /// <summary>The facility's NHCX participant code; x-hcx-sender_code on every send.</summary>
        public string? ParticipantCode { get; set; }
        /// <summary>The HFR id sent as providerId; blank uses the ABDM facility's HIP id.</summary>
        public string? HfrId { get; set; }
        public string IdentifierTypeCode { get; set; } = "NHRR";
        public bool RegistrationRequired { get; set; } = true;
        public bool CaptureMemberId { get; set; } = true;
        /// <summary>Claim number prefix (D30): every desk sharing a participant code mints under its own.</summary>
        public string ClaimPrefix { get; set; } = "NM";
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    /// <summary>D30: a named number series and the last value handed out.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxCounter")]
    public class NhcxCounter
    {
        [Key] public string Name { get; set; } = string.Empty;
        public long Value { get; set; }
    }

    /// <summary>D9: one claim case, from the policy pick to payment. Stage and sub-stage are worked out from the legs.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaim")]
    public class NhcxClaim
    {
        [Key] public int Id { get; set; }
        public Guid ExternalId { get; set; }
        public Guid HospitalId { get; set; }
        public string ClaimNo { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        /// <summary>Eligibility status: draft, checking, eligible, not-eligible, error.</summary>
        public string Status { get; set; } = "draft";
        /// <summary>True from the policy pick until the validation answers in force; hidden from the lists.</summary>
        public bool Provisional { get; set; }
        public string CorrelationIdsJson { get; set; } = "[]";
        public string DismissedDocumentsJson { get; set; } = "[]";
        public DateTimeOffset? MemberChosenAt { get; set; }
        public string? SearchIdType { get; set; }
        public string? SearchIdValue { get; set; }
        public string? BenefitItemsJson { get; set; }
        public string MemberId { get; set; } = string.Empty;
        public string? BeneficiaryMemberId { get; set; }
        public string? BeneficiariesJson { get; set; }
        public string? PolicyCode { get; set; }
        public string? BeneficiaryName { get; set; }
        public string? AbhaNumber { get; set; }
        public string? MobileNumber { get; set; }
        /// <summary>The policy's processing participant: x-hcx-recipient_code of every exchange, else PayerId.</summary>
        public string? ProcessingId { get; set; }
        public string? PayerId { get; set; }
        public string? PayerName { get; set; }
        public string? ProductId { get; set; }
        public string? ProductName { get; set; }
        public string? PolicyJson { get; set; }
        public string? Purpose { get; set; }
        public string? BenefitsCodes { get; set; }
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset? CheckedAt { get; set; }
        public string? ErrorMessage { get; set; }
        public bool? Inforce { get; set; }
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public bool? AuthRequired { get; set; }
        public decimal? AllowedAmount { get; set; }
        public decimal? UsedAmount { get; set; }
        public string? PlanName { get; set; }
        public DateTime? PlanPeriodStart { get; set; }
        public DateTime? PlanPeriodEnd { get; set; }
        public string? Relationship { get; set; }
        public string? PatientGender { get; set; }
        public string? PatientDob { get; set; }
        public string? PatientAddress { get; set; }
        public string? PatientPhoto { get; set; }
        public string? ResponseJson { get; set; }
        /// <summary>The 1HMS patient (PatientRegistration) the case is for, when registered.</summary>
        public Guid? PatientId { get; set; }
        /// <summary>The linked IPD admission, found by ABHA on the Claim tab.</summary>
        public Guid? AdmissionId { get; set; }
        public DateTime? AdmissionDate { get; set; }
        public DateTime? ExpectedDischargeDate { get; set; }
        public string? CaseType { get; set; }
        public string? PackageCode { get; set; }
        public string? PackageName { get; set; }
        public decimal? PreauthTotal { get; set; }
        public DateTimeOffset? PreauthSavedAt { get; set; }
        /// <summary>eligibility, preauth, enhancement, discharge, claim, payment.</summary>
        public string? Stage { get; set; }
        public string? SubStage { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>D10: the payer's insurance plan (package master) fetched for the case.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPlan")]
    public class NhcxClaimPlan
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Status { get; set; } = "fetching";
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset? RequestedAt { get; set; }
        public DateTimeOffset? FetchedAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? PolicyCode { get; set; }
        public string? ProviderId { get; set; }
        public string? PlanIdentifier { get; set; }
        public string? PlanTitle { get; set; }
        public string? PlanType { get; set; }
        public decimal? SumInsured { get; set; }
        public string? PolicyDocumentsJson { get; set; }
        /// <summary>The plan's period, aliases, owner and exclusions (JSON), kept on copies too.</summary>
        public string? DetailsJson { get; set; }
        public string? ResponseJson { get; set; }
    }

    /// <summary>D11: one package (or cover benefit) under one category of the plan.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPlanBenefit")]
    public class NhcxClaimPlanBenefit
    {
        [Key] public int Id { get; set; }
        public int PlanId { get; set; }
        public int Seq { get; set; } = 1;
        public string? CategoryCode { get; set; }
        public string? CategoryDisplay { get; set; }
        public string Code { get; set; } = string.Empty;
        public string? Display { get; set; }
        /// <summary>Procedure or Implant (quotable), Benefit (a cover benefit, never a line), or null.</summary>
        public string? Kind { get; set; }
        public decimal? Rate { get; set; }
        public string? Currency { get; set; }
        public string? CostType { get; set; }
        public string? Requirement { get; set; }
        public string? ConditionsJson { get; set; }
        public string? ExtrasJson { get; set; }
        public string? SupportingInfoJson { get; set; }
    }

    /// <summary>D12: one payer questionnaire shipped with the plan.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPlanForm")]
    public class NhcxClaimPlanForm
    {
        [Key] public int Id { get; set; }
        public int PlanId { get; set; }
        public string Url { get; set; } = string.Empty;
        public string? FormId { get; set; }
        public string? Title { get; set; }
        public string? Kind { get; set; }
        /// <summary>pre (the pre-authorisation) or post (the claim).</summary>
        public string Stage { get; set; } = "pre";
        public string ItemsJson { get; set; } = "[]";
    }

    /// <summary>D16: one line the pre-authorisation quotes (a procedure, an implant or a ward tier), or a custom line.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimLine")]
    public class NhcxClaimLine
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public int Seq { get; set; } = 1;
        /// <summary>Procedure, Implant or Stratification.</summary>
        public string Kind { get; set; } = "Procedure";
        public string Code { get; set; } = string.Empty;
        public string? Display { get; set; }
        public string? CategoryCode { get; set; }
        public string? CategoryDisplay { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Quantity { get; set; } = 1;
        public decimal Amount { get; set; }
        public string? ParentCode { get; set; }
        public int Cycle { get; set; } = 1;
        public bool Custom { get; set; }
    }

    /// <summary>D25: one ICD-10 diagnosis the pre-authorisation quotes.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimDiagnosis")]
    public class NhcxClaimDiagnosis
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public int Seq { get; set; } = 1;
        public string Icd10Code { get; set; } = string.Empty;
        public string? Icd10Display { get; set; }
        public string? SnomedCode { get; set; }
        public string? SnomedDisplay { get; set; }
        /// <summary>provisional or final.</summary>
        public string DxType { get; set; } = "provisional";
    }

    /// <summary>D26: one doctor on the pre-authorisation's care team.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimCareTeam")]
    public class NhcxClaimCareTeam
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public int Seq { get; set; } = 1;
        public Guid DoctorId { get; set; }
        /// <summary>admitting, treating, surgeon, anaesthetist or nurse.</summary>
        public string Role { get; set; } = "treating";
    }

    /// <summary>D17: one answer to one question of an insurer's form.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimFormAnswer")]
    public class NhcxClaimFormAnswer
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string FormUrl { get; set; } = string.Empty;
        public string LinkId { get; set; } = string.Empty;
        public string? Answer { get; set; }
        /// <summary>preauth or claim; null reads as preauth.</summary>
        public string? Stage { get; set; }
    }

    /// <summary>D28: one file attached to the case for the insurer.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimDocument")]
    public class NhcxClaimDocument
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Filename { get; set; } = "document";
        public string ContentType { get; set; } = "application/pdf";
        public string? Label { get; set; }
        public string? Code { get; set; }
        public string? Category { get; set; }
        /// <summary>preauth or claim.</summary>
        public string Stage { get; set; } = "preauth";
        public int Size { get; set; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public DateTimeOffset UploadedAt { get; set; }
        /// <summary>upload or record.</summary>
        public string Source { get; set; } = "upload";
        public string? RecordRef { get; set; }
        public DateTimeOffset? SentAt { get; set; }
        public string? SentKind { get; set; }
        public string? SentCorrelationId { get; set; }
    }

    /// <summary>D13: the authorisation-requirements ruling on the quoted lines.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimAuth")]
    public class NhcxClaimAuth
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Status { get; set; } = "checking";
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset? RequestedAt { get; set; }
        public DateTimeOffset? SettledAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public bool? Inforce { get; set; }
        public string? ResponseJson { get; set; }
        public string? AskedCodes { get; set; }
    }

    /// <summary>D14: the payer's ruling on one quoted line.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimAuthItem")]
    public class NhcxClaimAuthItem
    {
        [Key] public int Id { get; set; }
        public int AuthId { get; set; }
        public int Seq { get; set; } = 1;
        public string Code { get; set; } = string.Empty;
        public string? Display { get; set; }
        public string? CategoryCode { get; set; }
        public bool? AuthRequired { get; set; }
        public bool? Excluded { get; set; }
        public string? BenefitType { get; set; }
        public decimal? AllowedAmount { get; set; }
    }

    /// <summary>D15: one document or form the ruling says the procedure set needs.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimAuthRequirement")]
    public class NhcxClaimAuthRequirement
    {
        [Key] public int Id { get; set; }
        public int AuthId { get; set; }
        public int Seq { get; set; } = 1;
        /// <summary>document or form.</summary>
        public string Kind { get; set; } = "document";
        public string? Code { get; set; }
        public string? Display { get; set; }
        public string? FormUrl { get; set; }
        public string? Stage { get; set; }
        public string? ForCode { get; set; }
        public bool AtPreauth { get; set; } = true;
    }

    /// <summary>D18: the pre-authorisation leg, one per case, with its cancellation.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPreauth")]
    public class NhcxClaimPreauth
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        /// <summary>submitting, approved, partial, queried, rejected, cancelling, cancelled, error.</summary>
        public string Status { get; set; } = "submitting";
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public DateTimeOffset? SettledAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ClaimRef { get; set; }
        public string? PreauthRef { get; set; }
        public string? ApiCallId { get; set; }
        public string? CancelledPreauthRef { get; set; }
        public string? Adjudication { get; set; }
        public string? QueryNote { get; set; }
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public decimal? ApprovedAmount { get; set; }
        public decimal? EligibleAmount { get; set; }
        public decimal? SubmittedAmount { get; set; }
        public decimal? RequestedAmount { get; set; }
        public string? ItemsJson { get; set; }
        public string? SubmissionKind { get; set; }
        public string? WorkflowId { get; set; }
        public string? RequestJson { get; set; }
        public string? ResponseJson { get; set; }
        public string? CancelTxnId { get; set; }
        public string? CancelCorrelationId { get; set; }
        public DateTimeOffset? CancelRequestedAt { get; set; }
        public string? CancelReason { get; set; }
        public string? CancelNote { get; set; }
        public string? PreCancelStatus { get; set; }
        public int? EnhancementNo { get; set; }
        public string? ThreadCorrelationId { get; set; }
        public string? ReplyText { get; set; }
    }

    /// <summary>D19: a predetermination ask (kept for replies only; the desk quotes from the plan instead).</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPredetermination")]
    public class NhcxClaimPredetermination
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Status { get; set; } = "asking";
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset RequestedAt { get; set; }
        public DateTimeOffset? AnsweredAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? Outcome { get; set; }
        public string? Adjudication { get; set; }
        public string? Disposition { get; set; }
        public decimal? AllowedAmount { get; set; }
        public decimal? RequestedAmount { get; set; }
        public string? RequestJson { get; set; }
        public string? ResponseJson { get; set; }
    }

    /// <summary>D20: the claim leg, one per case, with its discharge step.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimSubmission")]
    public class NhcxClaimSubmission
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        /// <summary>draft, submitting, approved, partial, queried, rejected, error.</summary>
        public string Status { get; set; } = "draft";
        public string? DischargeMode { get; set; }
        public string? DischargeStage { get; set; }
        public DateTime? DischargeDate { get; set; }
        public DateTime? SurgeryDate { get; set; }
        public DateTimeOffset? DeathDate { get; set; }
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public DateTimeOffset? SettledAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ClaimRef { get; set; }
        public string? PreauthRef { get; set; }
        public string? ApiCallId { get; set; }
        public string? Adjudication { get; set; }
        public string? QueryNote { get; set; }
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public decimal? ApprovedAmount { get; set; }
        public decimal? EligibleAmount { get; set; }
        public decimal? SubmittedAmount { get; set; }
        public decimal? RequestedAmount { get; set; }
        public string? ItemsJson { get; set; }
        public string? SubmissionKind { get; set; }
        public string? WorkflowId { get; set; }
        public string? RequestJson { get; set; }
        public string? ResponseJson { get; set; }
        public string? ThreadCorrelationId { get; set; }
        public string? ReplyText { get; set; }
        public string? DischargeStatus { get; set; }
        public string? DischargeCorrelationId { get; set; }
        public DateTimeOffset? DischargeSubmittedAt { get; set; }
        public DateTimeOffset? DischargeSettledAt { get; set; }
        public string? DischargeDisposition { get; set; }
        public decimal? DischargeApprovedAmount { get; set; }
        public string? DischargeItemsJson { get; set; }
    }

    /// <summary>D21: a payment notice from the payer and its acknowledgement and posting to the bill.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimPayment")]
    public class NhcxClaimPayment
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string? ClaimRef { get; set; }
        public string? CorrelationId { get; set; }
        public string? SenderCode { get; set; }
        public string? WorkflowId { get; set; }
        public DateTimeOffset ReceivedAt { get; set; }
        public string? Disposition { get; set; }
        public string? PaymentStatus { get; set; }
        public DateTime? PaymentDate { get; set; }
        public decimal? Amount { get; set; }
        public string? Currency { get; set; }
        public string? Utr { get; set; }
        public string? NoticeJson { get; set; }
        /// <summary>pending, sent, error.</summary>
        public string AckStatus { get; set; } = "pending";
        public string? AckTxnId { get; set; }
        public string? AckCorrelationId { get; set; }
        public DateTimeOffset? AcknowledgedAt { get; set; }
        public string? AckError { get; set; }
        public string? NoticeId { get; set; }
        /// <summary>empty, posted, failed.</summary>
        public string? BillingStatus { get; set; }
        public string? BillingRef { get; set; }
        public string? BillingError { get; set; }
        public DateTimeOffset? BillingPostedAt { get; set; }
    }

    /// <summary>D23: a payer query, notification or note, and the desk's reply.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimQuery")]
    public class NhcxClaimQuery
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Stage { get; set; } = "preauth";
        public string? CorrelationId { get; set; }
        public string? RequestId { get; set; }
        public string? ClaimRef { get; set; }
        public string? SenderCode { get; set; }
        public string? WorkflowId { get; set; }
        public DateTimeOffset ReceivedAt { get; set; }
        public string Status { get; set; } = "open";
        /// <summary>query, notification, note.</summary>
        public string Kind { get; set; } = "query";
        public string? ReasonCode { get; set; }
        public string? Remarks { get; set; }
        public string? QuestionsJson { get; set; }
        public string? RequestJson { get; set; }
        public string? ReplyText { get; set; }
        public string? ReplyDocumentsJson { get; set; }
        public string? ReplyTxnId { get; set; }
        public string? ReplyCorrelationId { get; set; }
        public DateTimeOffset? AnsweredAt { get; set; }
        public DateTimeOffset? AcknowledgedAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ReplyJson { get; set; }
        public string? ReplyItemsJson { get; set; }
        public string? ReplyWorkflowId { get; set; }
    }

    /// <summary>D24: an action taken on the sandbox payer's adjudication desk.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimAdjudication")]
    public class NhcxClaimAdjudication
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Stage { get; set; } = "preauth";
        public string? CaseNumber { get; set; }
        public string? Role { get; set; }
        public string? Action { get; set; }
        public string? Usecase { get; set; }
        public string? CorrelationId { get; set; }
        public string? Remarks { get; set; }
        public bool Success { get; set; }
        public int? HttpStatus { get; set; }
        public string? ResponseJson { get; set; }
        public string? Desk { get; set; }
        public string? CycleId { get; set; }
        public DateTimeOffset TakenAt { get; set; }
    }

    /// <summary>D29: a status, reprocess, release, search or position enquiry on a leg.</summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxClaimEnquiry")]
    public class NhcxClaimEnquiry
    {
        [Key] public int Id { get; set; }
        public int ClaimId { get; set; }
        public string Kind { get; set; } = "status";
        public string? Stage { get; set; }
        public string? TxnId { get; set; }
        public string? CorrelationId { get; set; }
        public DateTimeOffset RequestedAt { get; set; }
        public string Status { get; set; } = "asking";
        public string? Answer { get; set; }
        public string? Detail { get; set; }
        public decimal? Amount { get; set; }
        public string? Reason { get; set; }
        public string? ReasonCode { get; set; }
        public string? DocumentIdsJson { get; set; }
        public string? ErrorMessage { get; set; }
        public string? RequestJson { get; set; }
        public string? ResponseJson { get; set; }
        public DateTimeOffset? AnsweredAt { get; set; }
    }

    /// <summary>D31: one attempt to authenticate a beneficiary against their ABHA (fingerprint, iris or face), and its tokens.</summary>
    public class NhcxBiometricAuth
    {
        [Key] public int Id { get; set; }
        public Guid? PatientId { get; set; }
        public int? ClaimId { get; set; }
        public string PayerCode { get; set; } = string.Empty;
        /// <summary>Preauth or Discharge.</summary>
        public string Stage { get; set; } = "Preauth";
        /// <summary>FINGERPRINT, IRIS or FACE_AUTH.</summary>
        public string Method { get; set; } = "FINGERPRINT";
        /// <summary>initiated, captured, verified, failed.</summary>
        public string Status { get; set; } = "initiated";
        public string? TxnId { get; set; }
        public string? AbhaNumber { get; set; }
        public string? UserToken { get; set; }
        public DateTimeOffset? TokenExpiresAt { get; set; }
        public string? RefreshToken { get; set; }
        public DateTimeOffset? RefreshExpiresAt { get; set; }
        public string? Message { get; set; }
        public string? RequestedBy { get; set; }
        public DateTimeOffset? VerifiedAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>D22: one line of a payment notice's reconciliation breakdown, an amount paid or withheld.</summary>
    public class NhcxClaimPaymentDetail
    {
        [Key] public int Id { get; set; }
        public int PaymentId { get; set; }
        public int Seq { get; set; } = 1;
        public string? Reference { get; set; }
        public string? TypeCode { get; set; }
        public string? TypeDisplay { get; set; }
        public string? Date { get; set; }
        public decimal? Amount { get; set; }
    }
}
