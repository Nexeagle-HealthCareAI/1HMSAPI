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

        /// <summary>
        /// Links a staff record with no login to the hospital member whose login has the same mobile
        /// number, when exactly one does and no other record at the hospital already has that login.
        /// HR adds staff by mobile number, so this needs no extra step. Saves nothing; the caller saves.
        /// </summary>
        public static async Task<bool> LinkByMobileAsync(AppDbContext context, HrEmployee employee, CancellationToken ct)
        {
            if (employee.UserId != null) return false;
            var mobile = Last10(employee.ContactNumber);
            if (mobile == null) return false;

            var members = await context.HospitalUsers
                .Where(h => h.HospitalID == employee.HospitalId)
                .Select(h => new { h.UserID, h.User.MobileNumber })
                .ToListAsync(ct);
            var matches = members.Where(m => Last10(m.MobileNumber) == mobile).Select(m => m.UserID).Distinct().ToList();
            if (matches.Count != 1) return false;

            var taken = await context.HrEmployee.AnyAsync(e => e.HospitalId == employee.HospitalId && e.UserId == matches[0] && e.HrEmployeeId != employee.HrEmployeeId, ct);
            if (taken) return false;

            employee.UserId = matches[0];
            return true;
        }

        /// <summary>
        /// Mobile numbers that sign in at this hospital. A record with one of them has a login even before the two are
        /// linked, which happens the first time the person opens their page.
        /// </summary>
        public static async Task<HashSet<string>> LoginMobilesAsync(AppDbContext context, Guid hospitalId, CancellationToken ct) =>
            (await context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.User.MobileNumber).ToListAsync(ct))
                .Select(Last10).OfType<string>().ToHashSet();

        public static string? Last10(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone)) return null;
            var digits = new string(phone.Where(char.IsDigit).ToArray());
            return digits.Length >= 10 ? digits[^10..] : null;
        }
    }
}
