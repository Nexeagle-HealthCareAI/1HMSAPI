using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    [ExcludeFromCodeCoverage]
    public class SignupOtpSendResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>
        /// Why a send was refused, for the page to choose its wording: TOO_SOON, TOO_MANY_CODES, DAILY_LIMIT, ALREADY_EXISTS, DEACTIVATED,
        /// INVALID_MOBILE or TRY_AGAIN. Null on success.
        /// </summary>
        public string? ErrorCode { get; set; }
        /// <summary>When a send was refused for the cap or the gap: how long to wait, in seconds.</summary>
        public int? RetryAfterSeconds { get; set; }
        /// <summary>The same wait rounded up to whole minutes (0 when under a minute is not possible: minimum 1).</summary>
        public int? RetryAfterMinutes { get; set; }
        public bool IsWhatsappSent { get; set; }
        /// <summary>The code, for the page to show. Only on a Development server for a tester number (nothing is sent). Null everywhere else.</summary>
        public string? DevCode { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SignupOtpVerifyResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>Proves only "this person controls this number". Works for auth/signup/complete and nothing else.</summary>
        public string? SignupToken { get; set; }
        public int? ExpiresInSeconds { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SignupCompleteResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>True when the token was already used and the account exists: the page sends the person to the login page.</summary>
        public bool AlreadyCreated { get; set; }
        /// <summary>True when the signup token is missing, wrong or expired: the page sends the person back to Step 1 to verify again.</summary>
        public bool TokenInvalid { get; set; }
        public Guid? UserId { get; set; }
        public string? AccessToken { get; set; }
        public Guid? HospitalId { get; set; }
        public bool ReferralCodeApplied { get; set; }
        public string? ReferralCodeMessage { get; set; }
    }
}
