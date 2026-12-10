using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    // Sign-up option A (decision B26): the number is proved first, with no account; the account, clinic and password are created together at the end.

    /// <summary>POST auth/signup/otp/send: sends a code to a number that has no account yet.</summary>
    [ExcludeFromCodeCoverage]
    public class SignupOtpSendRequestModel : IRequest<SignupOtpSendResponseModel>
    {
        public string? MobileNumber { get; set; }
    }

    /// <summary>POST auth/signup/otp/verify: checks the code. A right code returns a signup token.</summary>
    [ExcludeFromCodeCoverage]
    public class SignupOtpVerifyRequestModel : IRequest<SignupOtpVerifyResponseModel>
    {
        public string? MobileNumber { get; set; }
        public string? Otp { get; set; }
    }

    /// <summary>
    /// POST auth/signup/complete: creates the account, role, profile, email, password and clinic in one transaction.
    /// The number comes from the signup token, never from this body.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public class SignupCompleteRequestModel : IRequest<SignupCompleteResponseModel>
    {
        public string? SignupToken { get; set; }
        public string? FullName { get; set; }
        /// <summary>Admin or AdminDoctor only.</summary>
        public string? Role { get; set; }
        public string? Email { get; set; }
        public string? Password { get; set; }

        // The clinic (same meaning as POST hospitals/register).
        public string? HospitalName { get; set; }
        public string? HospitalType { get; set; }
        public string? RegistrationNumber { get; set; }
        /// <summary>Clinic contact number. Defaults to the verified mobile number.</summary>
        public string? Contact { get; set; }
        public string? Location { get; set; }
        public string? City { get; set; }
        public string? State { get; set; }
        public string? Country { get; set; }
        public string? Pincode { get; set; }
        public string? TimeZone { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public string? GstIn { get; set; }
        public string? ReferralCode { get; set; }

        // The doctor's practice details from Step 1. Used for AdminDoctor only, ignored for Admin.
        // Optional here so that an older web build still completes; the sign-up screen requires them.
        /// <summary>A standard department. Leave empty to add a department of the clinic's own with <see cref="DepartmentName"/>.</summary>
        public Guid? DepartmentId { get; set; }
        /// <summary>A department of the clinic's own, typed by the person. A name that matches a standard department uses that one.</summary>
        public string? DepartmentName { get; set; }
        /// <summary>One standard speciality (older web builds). Same as a one-item <see cref="SpecializationIds"/>.</summary>
        public Guid? SpecializationId { get; set; }
        /// <summary>The standard specialities chosen, up to 10 with the custom ones.</summary>
        public List<Guid>? SpecializationIds { get; set; }
        /// <summary>Specialities of the doctor's own, typed by the person. A name that matches a standard speciality uses that one.</summary>
        public List<string>? CustomSpecialities { get; set; }
        public string? Degree { get; set; }
        /// <summary>OPD consultation fee in whole rupees.</summary>
        public decimal? ConsultationFee { get; set; }
    }
}
