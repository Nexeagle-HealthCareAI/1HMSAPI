using System.Globalization;
using System.Text.RegularExpressions;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// What happens the moment a patient shares their profile at a counter QR (ABDM M1 scan and
    /// share): the patient is registered, or matched to the record already here, with nothing
    /// typed at the counter, and gets a counter token that goes back to the ABHA app in on-share
    /// (SHARE_PATIENT_PROFILE_701, 702).
    /// </summary>
    public static class AbdmCounterRegistration
    {
        public const int TokenValidSeconds = 3600;
        private static readonly TimeSpan IstOffset = TimeSpan.FromHours(5.5);

        /// <summary>Registers or matches the patient and keeps the ABHA on record. Returns the
        /// patient id, or null when the share carries no name or mobile to register with.</summary>
        public static async Task<string?> RegisterAsync(AppDbContext context, AbdmProfileShare share, CancellationToken cancellationToken)
        {
            var mobile = TenDigitMobile(share.Mobile);
            if (string.IsNullOrWhiteSpace(share.FullName) || mobile == null)
                return null;

            var info = new Patient
            {
                FullName = share.FullName.Trim(),
                Mobile = mobile,
                Sex = Sex(share.Gender),
                Age = Age(share.DateOfBirth, DateTime.UtcNow),
                AgeUnit = "Y",
                AddressLine1 = share.Address,
                AbhaId = share.AbhaNumber
            };

            // ABHA number first, then mobile and name: the same matching every booking uses, so a
            // returning patient keeps one beneficiary id (SHARE_PATIENT_PROFILE_702).
            var patient = await AppointmentBookingHelpers.FindOrCreatePatientAsync(
                context, info, share.HospitalId, null, null, cancellationToken);
            if (patient.DateOfBirth == null && FullDob(share.DateOfBirth) is { } dob)
                patient.DateOfBirth = dob;

            if (!string.IsNullOrWhiteSpace(share.AbhaNumber))
            {
                var account = await context.AbhaAccount.FirstOrDefaultAsync(
                    a => a.HospitalId == share.HospitalId && a.AbhaNumber == share.AbhaNumber, cancellationToken);
                if (account == null)
                {
                    account = new AbhaAccount
                    {
                        AbhaAccountId = Guid.NewGuid(),
                        HospitalId = share.HospitalId,
                        AbhaNumber = share.AbhaNumber!,
                        Source = "FacilityQR",
                        CreatedAt = DateTime.UtcNow,
                        CreatedBy = "ABDM scan and share"
                    };
                    context.AbhaAccount.Add(account);
                }
                // A different ABHA address of the same person replaces the one on record.
                account.AbhaAddress = share.AbhaAddress ?? account.AbhaAddress;
                account.FullName = share.FullName ?? account.FullName;
                account.Gender = share.Gender ?? account.Gender;
                account.DateOfBirth = share.DateOfBirth ?? account.DateOfBirth;
                account.Mobile = share.Mobile ?? account.Mobile;
                account.LinkedPatientId ??= patient.PatientId;
            }

            return patient.PatientId;
        }

        /// <summary>The counter token. The same person scanning the same counter while their token
        /// is still valid keeps that queue entry and token; anyone else gets the next number of the
        /// day for that counter.</summary>
        public static async Task<(string Token, DateTime ExpiresAt)> IssueTokenAsync(
            AppDbContext context, AbdmProfileShare share, DateTime nowUtc, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(share.AbhaAddress))
            {
                var active = await context.AbdmProfileShares.AsNoTracking()
                    .Where(s => s.HospitalId == share.HospitalId
                                && s.CounterId == share.CounterId
                                && s.AbhaAddress == share.AbhaAddress
                                && s.TokenNumber != null
                                && s.TokenExpiresAt > nowUtc)
                    .OrderByDescending(s => s.ReceivedAt)
                    .FirstOrDefaultAsync(cancellationToken);
                if (active != null)
                    return (active.TokenNumber!, active.TokenExpiresAt!.Value);
            }

            // Numbers restart each day, Indian time. Two scans in the same instant could share a
            // number; the counter calls patients by name as well, so that is accepted here.
            var dayStartUtc = (nowUtc + IstOffset).Date - IstOffset;
            var issued = await context.AbdmProfileShares.AsNoTracking()
                .Where(s => s.HospitalId == share.HospitalId
                            && s.CounterId == share.CounterId
                            && s.TokenNumber != null
                            && s.ReceivedAt >= dayStartUtc)
                .Select(s => s.TokenNumber!)
                .ToListAsync(cancellationToken);
            var next = issued.Select(t => int.TryParse(t, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            return (next.ToString(CultureInfo.InvariantCulture), nowUtc.AddSeconds(TokenValidSeconds));
        }

        internal static string? TenDigitMobile(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var digits = new string(raw.Where(char.IsDigit).ToArray());
            return digits.Length >= 10 ? digits[^10..] : null;
        }

        internal static string? Sex(string? gender) => gender?.Trim().ToUpperInvariant() switch
        {
            "M" or "MALE" => "Male",
            "F" or "FEMALE" => "Female",
            "O" or "OTHER" or "T" => "Other",
            _ => null
        };

        // The share gives "dd-MM-yyyy" or the year alone.
        internal static short? Age(string? dob, DateTime nowUtc)
        {
            if (FullDob(dob) is { } date)
            {
                var age = nowUtc.Year - date.Year;
                if (date.Date > nowUtc.Date.AddYears(-age)) age--;
                return (short)Math.Max(age, 0);
            }
            var year = dob == null ? null : Regex.Match(dob, @"\b(19|20)\d{2}\b").Value;
            return int.TryParse(year, out var y) ? (short)Math.Max(nowUtc.Year - y, 0) : null;
        }

        internal static DateTime? FullDob(string? dob) =>
            DateTime.TryParseExact(dob?.Trim(), new[] { "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }
}
