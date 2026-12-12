using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// POST user/contact-change/confirm. Checks the code sent to the new mobile number or e-mail (and, for an account with no
    /// password, the code sent to the current mobile number) and only then saves the new value on the user. Same code rules as
    /// SignupOtpVerifyHandler: 3-minute expiry, five wrong codes lock the request until a new one is made. The saved change is
    /// written to UserContactChangeLog.
    /// </summary>
    public class ContactChangeConfirmHandler : IRequestHandler<ContactChangeConfirmRequestModel, ContactChangeConfirmResponseModel>
    {
        public const int MaxFailedAttempts = 5;

        private readonly AppDbContext _context;
        private readonly IMaskingService _masking;

        public ContactChangeConfirmHandler(AppDbContext context, IMaskingService masking)
        {
            _context = context;
            _masking = masking;
        }

        public async Task<ContactChangeConfirmResponseModel> Handle(ContactChangeConfirmRequestModel request, CancellationToken cancellationToken)
        {
            if (request.CallerUserId == Guid.Empty)
                return Fail("NOT_ALLOWED", "Could not resolve the signed-in user.");

            var channel = (request.Channel ?? string.Empty).Trim().ToLowerInvariant();
            if (channel != "mobile" && channel != "email")
                return Fail("INVALID_CHANNEL", "Choose mobile or email.");
            if (string.IsNullOrWhiteSpace(request.Otp))
                return Fail("INVALID_OTP", "Enter the code.");

            var pending = await _context.PendingContactChanges.FirstOrDefaultAsync(p => p.UserId == request.CallerUserId && p.Channel == channel, cancellationToken);
            if (pending == null || string.IsNullOrEmpty(pending.NewOtpHash))
                return Fail("NO_REQUEST", "Please request a new code.");
            if (pending.IsLocked)
                return Fail("LOCKED", "Too many incorrect attempts. Please request a new code.");

            var now = DateTime.UtcNow;
            var needsCurrent = !string.IsNullOrEmpty(pending.CurrentOtpHash);
            var expired = !pending.NewOtpExpireAt.HasValue || pending.NewOtpExpireAt.Value < now
                          || (needsCurrent && (!pending.CurrentOtpExpireAt.HasValue || pending.CurrentOtpExpireAt.Value < now));
            if (expired)
                return Fail("EXPIRED", "The code has expired. Please request a new one.");

            var ok = Matches(pending.NewOtpHash, request.Otp)
                     && (!needsCurrent || (!string.IsNullOrWhiteSpace(request.CurrentOtp) && Matches(pending.CurrentOtpHash, request.CurrentOtp)));
            if (!ok)
            {
                pending.FailedAttempts += 1;
                if (pending.FailedAttempts >= MaxFailedAttempts) pending.IsLocked = true;
                pending.UpdatedAt = now;
                await TrySaveAsync(cancellationToken);
                return Fail(pending.IsLocked ? "LOCKED" : "INVALID_OTP",
                    pending.IsLocked ? "Too many incorrect attempts. Please request a new code." : "The code is incorrect.");
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.UserID == request.CallerUserId && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken);
            if (user == null)
                return Fail("NOT_ALLOWED", "User not found.");

            var newValue = pending.NewValue;
            var taken = channel == "mobile"
                ? await _context.Users.AnyAsync(u => u.UserID != user.UserID && u.MobileNumber == newValue && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken)
                : await _context.Users.AnyAsync(u => u.UserID != user.UserID && u.Email == newValue && u.UserStatusId != (int)UserStatusEnum.Revoked, cancellationToken);
            if (taken)
                return Fail("ALREADY_EXISTS", channel == "mobile" ? "This mobile number is already used by another account." : "This e-mail is already used by another account.");

            var old = channel == "mobile" ? user.MobileNumber : user.Email;
            if (channel == "mobile") user.MobileNumber = newValue; else user.Email = newValue;

            _context.UserContactChangeLogs.Add(new UserContactChangeLog
            {
                UserId = user.UserID,
                Channel = channel,
                OldValue = old,
                NewValue = newValue,
                ChangedBy = request.CallerUserId,
                Method = "self-otp",
                ChangedAt = now,
            });
            _context.PendingContactChanges.Remove(pending);

            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A parallel confirm for the same request saved first; the single-use request is gone.
                _context.ChangeTracker.Clear();
                return Fail("INVALID_OTP", "The code is incorrect.");
            }

            return new ContactChangeConfirmResponseModel
            {
                Success = true,
                Message = channel == "mobile" ? "Mobile number updated." : "E-mail updated.",
                NewValue = newValue,
            };
        }

        private bool Matches(string? stored, string? otp)
        {
            if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(otp)) return false;
            try
            {
                return _masking.IsMaskingEnabled() ? stored == _masking.Mask(otp) : stored == otp;
            }
            catch
            {
                return false;
            }
        }

        private async Task TrySaveAsync(CancellationToken cancellationToken)
        {
            try { await _context.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateConcurrencyException) { _context.ChangeTracker.Clear(); }
        }

        private static ContactChangeConfirmResponseModel Fail(string code, string message) =>
            new() { Success = false, ErrorCode = code, Message = message };
    }
}
