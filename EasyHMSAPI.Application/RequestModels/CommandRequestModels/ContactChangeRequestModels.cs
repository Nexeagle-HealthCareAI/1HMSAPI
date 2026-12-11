using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    // A signed-in user changing their OWN mobile number or e-mail. The new value is saved only after the code sent to it is entered,
    // and after proof of the current identity (the current password, or a code sent to the current mobile for an account with no password).

    /// <summary>POST user/contact-change/request: starts the change and sends the code(s).</summary>
    [ExcludeFromCodeCoverage]
    public class ContactChangeRequestRequestModel : IRequest<ContactChangeRequestResponseModel>
    {
        /// <summary>Stamped by the controller from the verified JWT; any client-supplied value is overwritten.</summary>
        public Guid CallerUserId { get; set; }
        /// <summary>"mobile" or "email".</summary>
        public string? Channel { get; set; }
        public string? NewValue { get; set; }
        /// <summary>Required when the account has a password.</summary>
        public string? CurrentPassword { get; set; }
    }

    /// <summary>POST user/contact-change/confirm: checks the code(s) and saves the new value.</summary>
    [ExcludeFromCodeCoverage]
    public class ContactChangeConfirmRequestModel : IRequest<ContactChangeConfirmResponseModel>
    {
        /// <summary>Stamped by the controller from the verified JWT; any client-supplied value is overwritten.</summary>
        public Guid CallerUserId { get; set; }
        public string? Channel { get; set; }
        /// <summary>The code sent to the new mobile number or e-mail.</summary>
        public string? Otp { get; set; }
        /// <summary>The code sent to the current mobile number. Only when the request answered NeedsCurrentOtp.</summary>
        public string? CurrentOtp { get; set; }
    }
}
