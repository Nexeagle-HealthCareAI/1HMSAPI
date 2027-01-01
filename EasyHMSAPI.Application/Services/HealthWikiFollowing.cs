using System.Security.Cryptography;
using System.Text;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// The links in follower emails. A link carries the follower's id and a keyed signature of it, so it can be made again for every
    /// email and nothing secret is stored. The same link confirms the address and, later, stops the emails.
    /// </summary>
    public static class HealthWikiFollowing
    {
        // A reader may be waiting to confirm at most this many writers, and is asked at most once in this time.
        public const int MaxPendingPerEmail = 5;
        public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10);
        // An unconfirmed address is forgotten after this long.
        public static readonly TimeSpan PendingLifetime = TimeSpan.FromDays(7);
        // An article that went live longer ago than this is not announced: a late start of the mail job must not send old news.
        public static readonly TimeSpan AnnounceWithin = TimeSpan.FromDays(3);

        private static string Sign(Guid followerId, string secret) =>
            Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("hw-follow:" + followerId.ToString("N")))).ToLowerInvariant()[..40];

        public static string Token(Guid followerId, string secret) => $"{followerId:N}.{Sign(followerId, secret)}";

        /// <summary>The follower a link belongs to, or null when the link was not made by us.</summary>
        public static Guid? Read(string? token, string secret)
        {
            var parts = (token ?? string.Empty).Trim().Split('.');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id)) return null;
            var expected = Encoding.ASCII.GetBytes(Sign(id, secret));
            var given = Encoding.ASCII.GetBytes(parts[1].ToLowerInvariant());
            return CryptographicOperations.FixedTimeEquals(expected, given) ? id : null;
        }

        public static string? ConfirmLink(string? doctorDekho, string token) => HealthWikiLinks.Join(doctorDekho, $"writers/follow/confirm?t={Uri.EscapeDataString(token)}");
        public static string? StopLink(string? doctorDekho, string token) => HealthWikiLinks.Join(doctorDekho, $"writers/follow/stop?t={Uri.EscapeDataString(token)}");
        /// <summary>Where a mail program posts to stop the emails without opening a page (the List-Unsubscribe header).</summary>
        public static string? OneClickStopLink(string? doctorDekho, string token) => HealthWikiLinks.Join(doctorDekho, $"api/public/health-wiki/follow/stop?t={Uri.EscapeDataString(token)}");
    }
}
