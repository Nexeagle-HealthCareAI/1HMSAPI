namespace EasyHMSAPI.Application.Services.Interfaces
{
    /// <summary>
    /// Ends a user's signed-in sessions from the server. Sign-in tokens are stateless JWTs, so a revocation is a per-user "tokens
    /// issued before this moment are void" timestamp, checked when a token is validated.
    /// </summary>
    public interface ITokenRevocationService
    {
        /// <summary>Unix seconds before which this user's tokens are void, or null when nothing was revoked. Fails open (null) if the lookup fails.</summary>
        Task<long?> GetValidAfterUnixAsync(Guid userId, CancellationToken cancellationToken);

        /// <summary>Forget the cached answer for this user so a new revocation takes effect at once on this server.</summary>
        void Invalidate(Guid userId);
    }
}
