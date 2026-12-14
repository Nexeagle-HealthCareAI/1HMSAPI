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
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// POST user/contact-change/request. A signed-in user starts changing their OWN mobile number or e-mail (both are sign-in
    /// identifiers). Nothing is saved on the user here: the new value waits in PendingContactChanges until
    /// <see cref="ContactChangeConfirmHandler"/> sees the code sent to it. Staff and doctors need only that code. An admin or
    /// admin-doctor must also prove the current identity: the current password, or, for an account with no password, a second
    /// code sent to the current mobile number.
    /// Limits: at least <see cref="MinGapSeconds"/> seconds between sends, at most <see cref="MaxCodesInWindow"/> sends in
    /// <see cref="WindowMinutes"/> minutes, and <see cref="MaxPasswordFailures"/> wrong passwords lock new requests for
    /// <see cref="PasswordLockMinutes"/> minutes. None of the send limits applies to a tester number on Development.
    /// </summary>
    public class ContactChangeRequestHandler : IRequestHandler<ContactChangeRequestRequestModel, ContactChangeRequestResponseModel>
    {
        public const int CodeValidMinutes = 3;
        public const int MinGapSeconds = 30;
        public const int MaxCodesInWindow = 5;
        public const int WindowMinutes = 10;
        public const int MaxPasswordFailures = 5;
        public const int PasswordLockMinutes = 15;

        private static readonly Regex TenDigits = new(@"^[0-9]{10}$", RegexOptions.Compiled);

        private readonly AppDbContext _context;
        private readonly IWhatsAppMessagingService _whatsApp;
        private readonly IEmailService _email;
        private readonly IConfiguration _configuration;
        private readonly IMaskingService _masking;

        public ContactChangeRequestHandler(AppDbContext context, IWhatsAppMessagingService whatsApp, IEmailService email, IConfiguration configuration, IMaskingService masking)
        {
            _context = context;
            _whatsApp = whatsApp;
            _email = email;
            _configuration = configuration;
            _masking = masking;
        }

        public async Task<ContactChangeRequestResponseModel> Handle(ContactChangeRequestRequestModel request, CancellationToken cancellationToken)
        {
            if (request.CallerUserId == Guid.Empty)
                return Fail("NOT_ALLOWED", "Could not resolve the signed-in user.");

            var channel = (request.Channel ?? string.Empty).Trim().ToLowerInvariant();
            if (channel != "mobile" && channel != "email")
                return Fail("INVALID_CHANNEL", "Choose mobile or email.");

            var newValue = (request.NewValue ?? string.Empty).Trim();
            if (channel == "mobile")
            {
                if (!TenDigits.IsMatch(newValue))
                    return Fail("INVALID_MOBILE", "Enter a valid 10-digit mobile number.");
            }
            else if (!IsValidEmail(newValue))
            {
                return Fail("INVALID_EMAIL", "Enter a valid e-mail address.");
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.UserID == request.CallerUserId && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken);
            if (user == null)
                return Fail("NOT_ALLOWED", "User not found.");

            var current = channel == "mobile" ? user.MobileNumber : user.Email;
            if (string.Equals(current, newValue, StringComparison.OrdinalIgnoreCase))
                return Fail("SAME_AS_CURRENT", channel == "mobile" ? "This is already your mobile number." : "This is already your e-mail address.");

            var taken = channel == "mobile"
                ? await _context.Users.AnyAsync(u => u.UserID != user.UserID && u.MobileNumber == newValue && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken)
                : await _context.Users.AnyAsync(u => u.UserID != user.UserID && u.Email == newValue && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken);
            if (taken)
                return Fail("ALREADY_EXISTS", channel == "mobile" ? "This mobile number is already used by another account." : "This e-mail is already used by another account.");

            var now = DateTime.UtcNow;
            var isTester = TesterAccounts.IsTester(_configuration, user.MobileNumber);

            var pending = await _context.PendingContactChanges.FirstOrDefaultAsync(p => p.UserId == user.UserID && p.Channel == channel, cancellationToken);
            if (pending == null)
            {
                pending = new PendingContactChange { UserId = user.UserID, Channel = channel, CreatedAt = now, UpdatedAt = now };
                _context.PendingContactChanges.Add(pending);
            }
            else if (!isTester)
            {
                var limit = CheckSendLimits(pending, now);
                if (limit != null) return limit;
            }

            if (pending.LockedUntil.HasValue && pending.LockedUntil.Value > now && !isTester)
                return Wait("PASSWORD_LOCKED", (int)Math.Ceiling((pending.LockedUntil.Value - now).TotalSeconds), "Too many wrong passwords. Please try again later.");

            // Proof of the current identity. Admins and admin-doctors (whose takeover reaches the whole hospital, with no one above
            // them to recover the account) give the strict proof: the current password, or a code to the current mobile when the
            // account has no password. Staff and doctors need only the code sent to the new value: their admin can recover them.
            var strict = await Common.CallerGuards.IsAdminAnywhereAsync(_context, user.UserID, cancellationToken);
            var auth = await _context.UserAuths.AsNoTracking().FirstOrDefaultAsync(a => a.UserID == user.UserID, cancellationToken);
            var hasPassword = strict && !string.IsNullOrEmpty(auth?.HashedPassword);
            string? currentCode = null;
            pending.CurrentOtpHash = null;
            pending.CurrentOtpExpireAt = null;
            if (!strict)
            {
                // Nothing more to prove here.
            }
            else if (hasPassword)
            {
                if (string.IsNullOrEmpty(request.CurrentPassword))
                    return Fail("PASSWORD_REQUIRED", "Enter your current password.");

                if (!PasswordHasher.Verify(request.CurrentPassword, auth!.HashedPassword, _masking))
                {
                    pending.PasswordFailures += 1;
                    if (pending.PasswordFailures >= MaxPasswordFailures)
                    {
                        pending.LockedUntil = now.AddMinutes(PasswordLockMinutes);
                        pending.PasswordFailures = 0;
                    }
                    pending.UpdatedAt = now;
                    // Keep a row only if it already existed; a first wrong guess leaves nothing behind except through the counter below.
                    if (_context.Entry(pending).State == EntityState.Added)
                        pending.NewValue = newValue;
                    await _context.SaveChangesAsync(cancellationToken);
                    return Fail("WRONG_PASSWORD", "The password is incorrect.");
                }
                pending.PasswordFailures = 0;
                pending.LockedUntil = null;
            }
            else
            {
                currentCode = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
                pending.CurrentOtpHash = _masking.Mask(currentCode);
                pending.CurrentOtpExpireAt = now.AddMinutes(CodeValidMinutes);
            }

            var newCode = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            pending.NewValue = newValue;
            pending.NewOtpHash = _masking.Mask(newCode);
            pending.NewOtpExpireAt = now.AddMinutes(CodeValidMinutes);
            pending.FailedAttempts = 0;
            pending.IsLocked = false;
            pending.LastSentAt = now;
            if (!pending.SendWindowStart.HasValue || pending.SendWindowStart.Value.AddMinutes(WindowMinutes) <= now)
            {
                pending.SendWindowStart = now;
                pending.SendCountInWindow = 0;
            }
            pending.SendCountInWindow += 1;
            pending.UpdatedAt = now;

            try
            {
                // Saved before sending, whether or not delivery works, as OtpSendHandler does.
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _context.ChangeTracker.Clear();
                return Fail("TOO_SOON", "Please try again in a moment.");
            }

            var response = new ContactChangeRequestResponseModel { Success = true, NeedsCurrentOtp = currentCode != null };
            if (isTester)
            {
                response.DevCode = newCode;
                response.DevCurrentCode = currentCode;
                response.Message = "Test number on a development server: the code is shown on the page. It expires in 3 minutes.";
                return response;
            }

            var newSent = channel == "mobile"
                ? await _whatsApp.SendOtpAsync(newValue, newCode)
                : await _email.SendOtpEmailAsync(newValue, newCode);
            var currentSent = currentCode == null || await _whatsApp.SendOtpAsync(user.MobileNumber, currentCode);

            response.Message = newSent && currentSent
                ? "Code sent."
                : "Code generated and saved, but could not be delivered. Please try again.";
            return response;
        }

        private static ContactChangeRequestResponseModel? CheckSendLimits(PendingContactChange pending, DateTime now)
        {
            if (pending.LastSentAt.HasValue)
            {
                var gapLeft = (pending.LastSentAt.Value.AddSeconds(MinGapSeconds) - now).TotalSeconds;
                if (gapLeft > 0)
                    return Wait("TOO_SOON", (int)Math.Ceiling(gapLeft), "Please wait a few seconds before asking for another code.");
            }
            if (pending.SendWindowStart.HasValue && pending.SendWindowStart.Value.AddMinutes(WindowMinutes) > now && pending.SendCountInWindow >= MaxCodesInWindow)
            {
                var wait = (pending.SendWindowStart.Value.AddMinutes(WindowMinutes) - now).TotalSeconds;
                return Wait("TOO_MANY_CODES", (int)Math.Ceiling(wait), "Too many codes were requested. Please try again later.");
            }
            return null;
        }

        private static bool IsValidEmail(string value)
        {
            if (value.Length == 0 || value.Length > 256) return false;
            try
            {
                var addr = new MailAddress(value);
                return addr.Address == value && value.Contains('@') && value.Substring(value.IndexOf('@')).Contains('.');
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static ContactChangeRequestResponseModel Wait(string code, int seconds, string message) =>
            new() { Success = false, ErrorCode = code, Message = message, RetryAfterSeconds = Math.Max(1, seconds) };

        private static ContactChangeRequestResponseModel Fail(string code, string message) =>
            new() { Success = false, ErrorCode = code, Message = message };
    }
}
