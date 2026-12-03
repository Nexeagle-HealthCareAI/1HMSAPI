using System.Security.Cryptography;
using System.Text;
using EasyHMSAPI.Domain.Entities;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>
    /// Claiming an unclaimed profile (step 1 of "claim and join 1HMS"). The code goes only to a clinic mobile number we already have
    /// (its WhatsApp number, else a reception number that is a mobile), never to a number the person types, so nobody can take over a
    /// doctor's page with their own phone. With only a landline on file, staff call the clinic instead.
    /// </summary>
    public static class ClaimRules
    {
        public const string CodeSent = "code_sent", NeedsCall = "needs_call", Verified = "verified", Approved = "approved",
            Rejected = "rejected", Expired = "expired";
        public const string RoleDoctor = "doctor", RoleClinicStaff = "clinic_staff";
        public static readonly IReadOnlyList<string> OneHmsStatuses = new[] { "interested", "demo_booked", "joined", "not_now" };

        public static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan ClaimLife = TimeSpan.FromHours(24);
        public const int MaxAttempts = 5, MaxSends = 3, MaxClaimsPerDoctorPerDay = 3;

        public const string ConsentText = "The clinic agrees to receive patients' appointment requests from Doctor Dekho on this WhatsApp number.";

        /// <summary>The number the code goes to: a clinic's WhatsApp number on file (not opted out), else a reception number that is a
        /// mobile. Null when we only have landlines (staff call instead).</summary>
        public static string? CodeNumber(IEnumerable<UnclaimedClinic> clinics)
        {
            var list = clinics.Where(c => c.Status == "active").ToList();
            var wa = list.Where(c => c.WhatsAppOptedOutAt == null).Select(c => UnclaimedRules.CleanMobile(c.WhatsAppNumber)).FirstOrDefault(n => n != null);
            return wa ?? list.Select(c => UnclaimedRules.CleanMobile(c.ReceptionPhone)).FirstOrDefault(n => n != null);
        }

        /// <summary>"BMC/41207", "bmc 41207" and "41207" compare equal on their letters and digits; when one side has no letters,
        /// only the digits are compared.</summary>
        public static string Normalise(string? reg) => new string((reg ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

        /// <summary>True or false when we have a registration number to compare with; null when we don't (staff check the register).</summary>
        public static bool? RegistrationMatches(string? ours, string? theirs)
        {
            var a = Normalise(ours);
            var b = Normalise(theirs);
            if (a.Length == 0) return null;
            if (b.Length == 0) return false;
            if (a == b) return true;
            string Digits(string x) => new string(x.Where(char.IsDigit).ToArray());
            var onlyDigits = !a.Any(char.IsLetter) || !b.Any(char.IsLetter);
            return onlyDigits && Digits(a).Length > 0 && Digits(a) == Digits(b);
        }

        public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        /// <summary>The code is stored only as a hash tied to its claim.</summary>
        public static string HashCode(Guid claimId, string code) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(claimId.ToString("N") + ":" + code.Trim()))).ToLowerInvariant();

        /// <summary>Checks a code: "ok", "wrong", "expired", "locked" (too many tries) or "not_waiting".</summary>
        public static string CheckCode(DoctorClaim c, string? code, DateTime nowUtc)
        {
            if (c.Status != CodeSent || c.CodeHash == null) return "not_waiting";
            if (c.CodeAttempts >= MaxAttempts) return "locked";
            if (c.CodeExpiresAt == null || nowUtc > c.CodeExpiresAt.Value) return "expired";
            c.CodeAttempts++;
            var given = HashCode(c.ClaimId, (code ?? "").Trim());
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(c.CodeHash)) ? "ok" : "wrong";
        }

        public static bool CanResend(DoctorClaim c, DateTime nowUtc) =>
            c.Status == CodeSent && c.CodeSends < MaxSends && c.CodeAttempts < MaxAttempts
            && (c.CodeExpiresAt == null || nowUtc >= c.CodeExpiresAt.Value - CodeLife + ResendAfter);

        public static bool ShouldExpire(DoctorClaim c, DateTime nowUtc) =>
            c.Status == CodeSent && nowUtc - c.CreatedAt >= ClaimLife;

        /// <summary>How sure a suggested 1HMS doctor is the same person: registration match first, then name similarity.</summary>
        public static double LinkScore(string? ourName, string? ourReg, string? theirName, string? theirReg)
        {
            var reg = RegistrationMatches(ourReg, theirReg) == true ? 1.0 : 0;
            var name = DoctorNameMatcher.Score(ourName, theirName);
            return Math.Round(reg + name, 3);
        }
    }
}
