using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// POST auth/signup/otp/send (decision B26). Sends a sign-up code to a number that has no account, keeping the code in
    /// PendingSignups instead of on a user. Three limits per number, none of which applies to a tester number on Development:
    /// at most <see cref="MaxCodesInWindow"/> codes in any <see cref="WindowMinutes"/> minutes, at least <see cref="MinGapSeconds"/> seconds
    /// between sends, and at most <see cref="MaxCodesPerDay"/> codes in any 24 hours. A number that already has an account is answered
    /// with the same words the register call uses today.
    /// </summary>
    public class SignupOtpSendHandler : IRequestHandler<SignupOtpSendRequestModel, SignupOtpSendResponseModel>
    {
        public const int MaxCodesInWindow = 5;
        public const int WindowMinutes = 10;
        public const int MinGapSeconds = 30;
        public const int MaxCodesPerDay = 20;
        public const int CodeValidMinutes = 3;

        private static readonly Regex TenDigits = new(@"^[0-9]{10}$", RegexOptions.Compiled); // ASCII digits only: \d would also match other scripts' digits, each a "different" number

        private readonly AppDbContext _context;
        private readonly IWhatsAppMessagingService _whatsAppMessagingService;
        private readonly IConfiguration _configuration;
        private readonly IMaskingService _maskingService;

        public SignupOtpSendHandler(AppDbContext context, IWhatsAppMessagingService whatsAppMessagingService, IConfiguration configuration, IMaskingService maskingService)
        {
            _context = context;
            _whatsAppMessagingService = whatsAppMessagingService;
            _configuration = configuration;
            _maskingService = maskingService;
        }

        public async Task<SignupOtpSendResponseModel> Handle(SignupOtpSendRequestModel request, CancellationToken cancellationToken)
        {
            var mobile = request.MobileNumber?.Trim() ?? string.Empty;
            if (!TenDigits.IsMatch(mobile))
                return Fail("INVALID_MOBILE", "Enter a valid 10-digit mobile number.");

            // The number already has an account: same words as auth/user/register.
            var existing = await _context.Users.AsNoTracking()
                .Where(u => u.MobileNumber == mobile)
                .Select(u => new { u.UserStatusId })
                .FirstOrDefaultAsync(cancellationToken);
            if (existing != null)
            {
                return existing.UserStatusId == (int)UserStatusEnum.Revoked
                    ? Fail("DEACTIVATED", "This mobile number belongs to a deactivated account. Contact your hospital admin to reactivate it.")
                    : Fail("ALREADY_EXISTS", "User with this mobile number already exists.");
            }

            var isTester = TesterAccounts.IsTester(_configuration, mobile);
            var now = DateTime.UtcNow;

            var pending = await _context.PendingSignups.FirstOrDefaultAsync(p => p.MobileNumber == mobile, cancellationToken);
            if (pending == null)
            {
                pending = new PendingSignup { MobileNumber = mobile, CreatedAt = now, UpdatedAt = now };
                _context.PendingSignups.Add(pending);
            }
            else if (!isTester)
            {
                var limit = await CheckLimitsAsync(mobile, now, cancellationToken);
                if (limit != null) return limit;
            }

            // A fresh code replaces the old one and clears any lock. A signup token already issued stays valid until a newer code is
            // verified: the send call is anonymous, so anyone who knows the number must not be able to cancel a sign-up in progress.
            var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            pending.OtpHash = _maskingService.Mask(code);
            pending.OtpExpireAt = now.AddMinutes(CodeValidMinutes);
            pending.IsOtpUsed = false;
            pending.FailedAttempts = 0;
            pending.IsLocked = false;
            pending.UpdatedAt = now;
            _context.PendingSignupSends.Add(new PendingSignupSend { MobileNumber = mobile, SentAt = now });

            try
            {
                // Saved before sending, whether or not delivery works, as OtpSendHandler does.
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Two first requests for the same number at the same moment: the other one created the row.
                _context.ChangeTracker.Clear();
                return Fail("TRY_AGAIN", "Please try again in a moment.");
            }

            var response = new SignupOtpSendResponseModel { Success = true };
            if (isTester)
            {
                response.DevCode = code;
                response.Message = "Test number on a development server: the code is shown on the page. It expires in 3 minutes.";
                return response;
            }

            response.IsWhatsappSent = await _whatsAppMessagingService.SendOtpAsync(mobile, code);
            response.Message = response.IsWhatsappSent
                ? "OTP sent successfully via WhatsApp."
                : "OTP generated and saved, but could not be delivered via WhatsApp.";
            return response;
        }

        /// <summary>Null when another code may be sent; otherwise the refusal, with how long to wait.</summary>
        private async Task<SignupOtpSendResponseModel?> CheckLimitsAsync(string mobile, DateTime now, CancellationToken cancellationToken)
        {
            var dayStart = now.AddHours(-24);
            var sends = await _context.PendingSignupSends.AsNoTracking()
                .Where(s => s.MobileNumber == mobile && s.SentAt > dayStart)
                .Select(s => s.SentAt)
                .OrderBy(t => t)
                .ToListAsync(cancellationToken);
            if (sends.Count == 0) return null;

            var last = sends[^1];
            var gapLeft = (last.AddSeconds(MinGapSeconds) - now).TotalSeconds;
            if (gapLeft > 0)
                return Wait("TOO_SOON", (int)Math.Ceiling(gapLeft), "Please wait a few seconds before asking for another code.");

            var windowStart = now.AddMinutes(-WindowMinutes);
            var inWindow = sends.Where(t => t > windowStart).ToList();
            if (inWindow.Count >= MaxCodesInWindow)
            {
                // The code that frees a place is the one that falls out of the window first.
                var frees = inWindow[inWindow.Count - MaxCodesInWindow].AddMinutes(WindowMinutes);
                return Wait("TOO_MANY_CODES", (int)Math.Ceiling((frees - now).TotalSeconds), "Too many codes were requested for this number. Please try again later.");
            }

            if (sends.Count >= MaxCodesPerDay)
            {
                var frees = sends[sends.Count - MaxCodesPerDay].AddHours(24);
                return Wait("DAILY_LIMIT", (int)Math.Ceiling((frees - now).TotalSeconds), "The daily limit of codes for this number is reached. Please try again later.");
            }
            return null;
        }

        private static SignupOtpSendResponseModel Wait(string code, int seconds, string message)
        {
            seconds = Math.Max(1, seconds);
            return new SignupOtpSendResponseModel
            {
                Success = false,
                ErrorCode = code,
                Message = message,
                RetryAfterSeconds = seconds,
                RetryAfterMinutes = (int)Math.Ceiling(seconds / 60.0),
            };
        }

        private static SignupOtpSendResponseModel Fail(string code, string message) =>
            new() { Success = false, ErrorCode = code, Message = message };
    }
}
