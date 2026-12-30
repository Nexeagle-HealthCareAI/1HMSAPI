using System.Security.Cryptography;
using System.Text;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// Mobile, code and token handling for Health Wiki contributors, kept pure so it can be unit-tested.
    /// Tokens (invite link, session) are 256-bit random, so a plain SHA-256 of them is enough to store.
    /// A 6-digit code is NOT: it has only a million values, so it is stored as an HMAC keyed with a server secret,
    /// which a leaked table alone cannot brute-force.
    /// </summary>
    public static class ContributorSecurity
    {
        public const int OtpLength = 6;
        public static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(10);
        public const int MaxOtpAttempts = 5;
        public static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(60);
        public const int MaxOtpPerDay = 5;
        public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);
        public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(7);
        // A hospital doctor passed from EasyHMS to Doctor Dekho: the code is used within seconds.
        public static readonly TimeSpan HandoffLifetime = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The 10-digit Indian mobile number, or "+" + country code + number for any other country, or null.
        /// Accepts +91 / 91 / 0 prefixes and separators for Indian numbers. A number from another country must
        /// start with "+" (E.164, 8-15 digits); it is stored with that "+" so it can never be mistaken for a
        /// 10-digit Indian number that happens to start with the same digits.
        /// </summary>
        public static string? NormalizeMobile(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var digits = new string(input.Where(char.IsDigit).ToArray());
            if (input.TrimStart().StartsWith('+') && !digits.StartsWith("91"))
                return digits.Length is >= 8 and <= 15 && digits[0] != '0' ? "+" + digits : null;
            if (digits.Length == 12 && digits.StartsWith("91")) digits = digits[2..];
            else if (digits.Length == 11 && digits.StartsWith('0')) digits = digits[1..];
            return digits.Length == 10 && digits[0] >= '6' ? digits : null;
        }

        /// <summary>"+91 98••• ••127": enough for the owner to recognise it, never the whole number.</summary>
        /// <summary>A sign-in email as stored: trimmed and lower case. Null when it is not a plain address (one @, a dot after it, no spaces, at most 200 characters).</summary>
        public static string? NormalizeEmail(string? input)
        {
            var e = input?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(e) || e.Length > 200 || e.Any(char.IsWhiteSpace) || e.Any(c => c is '<' or '>' or ',' or ';' or '"')) return null;
            var at = e.IndexOf('@');
            if (at < 1 || at != e.LastIndexOf('@')) return null;
            var domain = e[(at + 1)..];
            return domain.Length >= 3 && domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..") ? e : null;
        }

        /// <summary>An email with most of the name hidden, for the profile page: ne•••@example.org.</summary>
        public static string MaskEmail(string email)
        {
            var at = email.IndexOf('@');
            return at < 1 ? "•••" : email[..Math.Min(2, at)] + "•••" + email[at..];
        }

        public static string MaskMobile(string mobile) =>
            mobile.Length == 10 ? $"+91 {mobile[..2]}••• ••{mobile[^3..]}"
            : mobile.StartsWith('+') && mobile.Length >= 9 ? $"+{mobile[1..3]}••• ••{mobile[^3..]}"
            : "••••••••••";

        public static string NewOtpCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        public static string HashOtp(string mobile, string code, string secret)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{mobile}:{code}")));
        }

        public static bool OtpMatches(string expectedHash, string mobile, string code, string secret) =>
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedHash), Encoding.UTF8.GetBytes(HashOtp(mobile, code, secret)));

        /// <summary>A URL-safe random token (about 43 characters).</summary>
        public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}
