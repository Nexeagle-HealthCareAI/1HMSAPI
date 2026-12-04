namespace EasyHMSAPI.Application.Services.Interfaces
{
    /// <summary>The proof, issued after a right sign-up code, that a person controls one mobile number. See SignupTokenService.</summary>
    public interface ISignupTokenService
    {
        /// <summary>How long a signup token works.</summary>
        TimeSpan Lifetime { get; }

        /// <summary>Issues a token for this number. <paramref name="tokenId"/> is stored on the PendingSignups row and makes the token single-use.</summary>
        string Issue(string mobileNumber, Guid tokenId);

        /// <summary>Returns the number and token id when the token is genuine, unexpired and a signup token; otherwise null.</summary>
        (string MobileNumber, Guid TokenId)? Validate(string? token);
    }
}
