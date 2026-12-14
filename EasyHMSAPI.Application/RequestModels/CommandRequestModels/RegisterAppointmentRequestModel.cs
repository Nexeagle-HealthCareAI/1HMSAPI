using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    [ExcludeFromCodeCoverage]
    public class RegisterAppointmentRequestModel : IRequest<RegisterAppointmentResponseModel>
    {
        public Guid? AppointmentId { get; set; }
        [JsonIgnore]
        public Guid HospitalId { get; set; }
        [JsonIgnore]
        public bool AllocateToken { get; set; }
        public Patient? Patient { get; set; }
        public Guid DoctorId { get; set; }
        public DateTime ApptDate { get; set; }
        public DateTime? StartAt { get; set; }
        public string? Reason { get; set; }
        public int? SlotTimeInMinutes { get; set; }
        public Guid? UserId { get; set; }
        public Guid? ReferredByReferrerId { get; set; }
        public string? ReferrerRelation { get; set; }

        // Reschedule-only opt-in (RescheduleDialog): void this visit's posted charges/invoice and
        // auto-refund whatever was already collected, since the old charge no longer applies once
        // the visit moves to a new date/doctor. Ignored on new-appointment creation.
        public bool VoidExistingChargesAndRefund { get; set; }

        // Edit only: a correction to the patient's name, age or gender that is outside the plain-correction limits needs a
        // reason (one major change) or an admin's approval with the identity document seen (two or more).
        public string? PatientChangeReason { get; set; }
        public bool PatientChangeIdentityDocumentSeen { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class Patient
    {
        public string? FullName { get; set; }
        public string? Mobile { get; set; }
        public short? Age { get; set; }
        public string? AgeUnit { get; set; }
        public string? Sex { get; set; }
        public string? AddressLine1 { get; set; }
        public string? City { get; set; }
        public string? State { get; set; }
        public string? Country { get; set; }
        public string? Pincode { get; set; }
        public string? InsuranceId { get; set; }
        public string? PaymentMode { get; set; }
        public string? PatientId { get; set; }

        // Optional extra demographics from the booking popup.
        public string? BloodGroup { get; set; }
        public string? Block { get; set; }
        public string? AlternateMobile { get; set; }
        public string? Email { get; set; }
        public string? EmergencyContactName { get; set; }
        public string? EmergencyContactRelation { get; set; }
        public string? EmergencyContactPhone { get; set; }

        // Guardian / relative info (separate from medical referrals on the appointment).
        public string? GuardianName { get; set; }
        public string? GuardianRelation { get; set; }

        // ABHA number, linked/created via the ABDM module at booking time (optional).
        public string? AbhaId { get; set; }

        // Opt-in for future SMS/email/marketing communication (e.g. a checkbox on the public
        // Nexeagle booking form). Null/false is simply "not asked this time" — never downgrades
        // an existing true consent; see AppointmentBookingHelpers.FindOrCreatePatientAsync.
        public bool? MarketingConsent { get; set; }
    }
}
