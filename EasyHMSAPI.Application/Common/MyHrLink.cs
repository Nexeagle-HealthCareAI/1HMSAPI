using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Common
{
    /// <summary>
    /// Finds the staff record behind a login. A login is linked to a record by HR, or the first time the
    /// person opens their HR page when exactly one unlinked active record at the hospital has the same
    /// mobile number as the login (the login's number is verified by OTP).
    /// </summary>
    public static class MyHrLink
    {
        public const string NotLinkedMessage = "Your login is not linked to a staff record at this hospital yet. Ask HR to add you, with the mobile number you sign in with.";

        public static async Task<HrEmployee?> FindOrLinkAsync(AppDbContext context, Guid userId, Guid hospitalId, CancellationToken ct)
        {
            if (userId == Guid.Empty || hospitalId == Guid.Empty) return null;
            var linked = await context.HrEmployee
                .Where(e => e.HospitalId == hospitalId && e.UserId == userId)
                .OrderByDescending(e => e.IsActive)
                .FirstOrDefaultAsync(ct);
            if (linked != null) return linked;

            if (!await CallerGuards.IsHospitalMemberAsync(context, userId, hospitalId, ct)) return null;
            var mobile = Last10(await context.Users.Where(u => u.UserID == userId).Select(u => u.MobileNumber).FirstOrDefaultAsync(ct));
            if (mobile == null) return null;

            var candidates = (await context.HrEmployee
                    .Where(e => e.HospitalId == hospitalId && e.UserId == null && e.IsActive && e.Status != "EXITED")
                    .ToListAsync(ct))
                .Where(e => Last10(e.ContactNumber) == mobile)
                .ToList();
            if (candidates.Count != 1) return null;

            candidates[0].UserId = userId;
            candidates[0].UpdatedAt = DateTime.UtcNow;
            await context.SaveChangesAsync(ct);
            return candidates[0];
        }

        public static string? Last10(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone)) return null;
            var digits = new string(phone.Where(char.IsDigit).ToArray());
            return digits.Length >= 10 ? digits[^10..] : null;
        }
    }
}
