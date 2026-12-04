using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// POST auth/signup/otp/verify (decision B26). Checks the code kept in PendingSignups, with the same rules as OtpVerifyHandler
    /// (3-minute expiry, 5 wrong guesses lock the code until a new one is sent). A right code returns a signup token: proof of
    /// the number, valid for auth/signup/complete only. No account is created or changed.
    /// </summary>
    public class SignupOtpVerifyHandler : IRequestHandler<SignupOtpVerifyRequestModel, SignupOtpVerifyResponseModel>
    {
        public const int MaxFailedAttempts = 5;

        private readonly AppDbContext _context;
        private readonly IMaskingService _maskingService;
        private readonly ISignupTokenService _signupTokens;

        public SignupOtpVerifyHandler(AppDbContext context, IMaskingService maskingService, ISignupTokenService signupTokens)
        {
            _context = context;
            _maskingService = maskingService;
            _signupTokens = signupTokens;
        }

        public async Task<SignupOtpVerifyResponseModel> Handle(SignupOtpVerifyRequestModel request, CancellationToken cancellationToken)
        {
            var mobile = request.MobileNumber?.Trim() ?? string.Empty;
            if (mobile.Length == 0 || string.IsNullOrEmpty(request.Otp))
                return Fail("Mobile number and OTP are required.");

            var pending = await _context.PendingSignups.FirstOrDefaultAsync(p => p.MobileNumber == mobile, cancellationToken);
            if (pending == null)
                return Fail("Please request a new OTP.");

            if (pending.IsLocked)
                return Fail("Too many incorrect attempts. Please request a new OTP.");

            var now = DateTime.UtcNow;
            var isMatch = false;
            if (!string.IsNullOrEmpty(pending.OtpHash))
            {
                try
                {
                    isMatch = _maskingService.IsMaskingEnabled()
                        ? pending.OtpHash == _maskingService.Mask(request.Otp)
                        : pending.OtpHash == request.Otp;
                }
                catch
                {
                    isMatch = false;
                }
            }

            var isExpired = !pending.OtpExpireAt.HasValue || pending.OtpExpireAt.Value < now;
            if (isMatch && !pending.IsOtpUsed && !isExpired)
            {
                var tokenId = Guid.NewGuid();
                pending.IsOtpUsed = true;
                pending.FailedAttempts = 0;
                pending.VerifiedAt = now;
                pending.TokenId = tokenId;
                pending.UpdatedAt = now;
                if (!await TrySaveAsync(cancellationToken)) return Fail("Invalid or already used OTP.");

                return new SignupOtpVerifyResponseModel
                {
                    Success = true,
                    Message = "OTP verified successfully.",
                    SignupToken = _signupTokens.Issue(mobile, tokenId),
                    ExpiresInSeconds = (int)_signupTokens.Lifetime.TotalSeconds,
                };
            }

            if (isExpired)
                return Fail("OTP has expired.");

            // A wrong (or replayed) code inside its validity window counts; the fifth locks it.
            pending.FailedAttempts += 1;
            if (pending.FailedAttempts >= MaxFailedAttempts) pending.IsLocked = true;
            pending.UpdatedAt = now;
            if (!await TrySaveAsync(cancellationToken)) return Fail("Invalid or already used OTP.");

            return Fail(pending.IsLocked
                ? "Too many incorrect attempts. Please request a new OTP."
                : "Invalid or already used OTP.");
        }

        /// <summary>
        /// Saves the row. PendingSignups.UpdatedAt is a concurrency token and every change here sets it, so of several requests that read the
        /// same row at once only one can save: the others get a conflict and are answered with the same plain "invalid" message, right code or
        /// not. That keeps the 5-guess lock real against parallel guessing, and tells a parallel guesser nothing about a guess.
        /// </summary>
        private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                _context.ChangeTracker.Clear();
                return false;
            }
        }

        private static SignupOtpVerifyResponseModel Fail(string message) => new() { Success = false, Message = message };
    }
}
