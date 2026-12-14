using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    [ExcludeFromCodeCoverage]
    public class ContactChangeRequestResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>
        /// Why the request was refused, for the page to choose its wording: INVALID_CHANNEL, INVALID_MOBILE, INVALID_EMAIL, SAME_AS_CURRENT,
        /// ALREADY_EXISTS, PASSWORD_REQUIRED, WRONG_PASSWORD, PASSWORD_LOCKED, TOO_SOON, TOO_MANY_CODES or NOT_ALLOWED. Null on success.
        /// </summary>
        public string? ErrorCode { get; set; }
        /// <summary>True when the account has no password: a second code went to the current mobile number and confirm needs it.</summary>
        public bool NeedsCurrentOtp { get; set; }
        public int? RetryAfterSeconds { get; set; }
        /// <summary>The code for the new value, shown only on a Development server for a tester number (nothing is sent). Null everywhere else.</summary>
        public string? DevCode { get; set; }
        /// <summary>The code for the current mobile number, same rule as <see cref="DevCode"/>.</summary>
        public string? DevCurrentCode { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ContactChangeConfirmResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>INVALID_CHANNEL, NO_REQUEST, LOCKED, EXPIRED, INVALID_OTP, ALREADY_EXISTS or NOT_ALLOWED. Null on success.</summary>
        public string? ErrorCode { get; set; }
        /// <summary>The value now saved on the account.</summary>
        public string? NewValue { get; set; }
    }
}
