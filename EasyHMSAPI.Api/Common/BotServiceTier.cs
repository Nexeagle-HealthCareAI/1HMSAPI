using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace EasyHMSAPI.Api.Common
{
    /// <summary>
    /// Own rate-limit tier for the NexEagle WhatsApp bot. The bot calls /public/* server-to-server
    /// from ONE address, so the per-IP "PublicBookingPolicy" (20/min) turns into "20/min for every
    /// WhatsApp patient together" and would reject most of the bot's traffic at peak. A caller that
    /// sends X-Bot-Service-Key matching Internal:BotServiceKey is counted in its own bucket with a
    /// much higher ceiling instead of the visitor-IP bucket.
    ///
    /// The tier only changes HOW MANY requests are let through — never what a request may do. Every
    /// action still resolves its own hospital from the doctor/appointment it acts on, and
    /// PublicApiKeyFilter is unchanged. A missing or wrong key falls back to the per-IP bucket, so a
    /// guessed key buys nothing beyond what an anonymous caller already has, and when
    /// Internal:BotServiceKey is unset every policy behaves exactly as before.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public static class BotServiceTier
    {
        public const string KeyHeaderName = "X-Bot-Service-Key";
        public const string PartitionKey = "bot-service";

        // Peak is 70 messages/s and a message can make a few calls to this API (specialties, doctors,
        // availability, booking), so the ceiling sits well above ~100 requests/s. It exists as a
        // backstop for a runaway bot, not as the bot's normal limit.
        public const int DefaultPermitPerMinute = 12000;

        /// <summary>
        /// The configured key, or null when it is unset or still the committed "&lt;set-via-env-...&gt;"
        /// placeholder — a placeholder must never act as a real key.
        /// </summary>
        public static string? NormaliseKey(string? configured) =>
            string.IsNullOrWhiteSpace(configured) || configured.StartsWith("<") ? null : configured;

        public static bool IsBotService(HttpContext context, string? expectedKey)
        {
            if (expectedKey == null) return false;
            if (!context.Request.Headers.TryGetValue(KeyHeaderName, out var provided)) return false;
            var value = provided.ToString();
            if (string.IsNullOrEmpty(value)) return false;

            return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(value)),
                SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey)));
        }

        /// <summary>
        /// Partition for "PublicBookingPolicy": the bot's own bucket when it proves itself, otherwise
        /// the visitor-IP bucket with the limit the policy always had.
        /// </summary>
        public static RateLimitPartition<string> PublicBookingPartition(
            HttpContext context, string? botKey, int botPermitPerMinute, string? proxyForwardingSecret, int ipPermitPerMinute)
        {
            if (IsBotService(context, botKey))
            {
                return RateLimitPartition.GetFixedWindowLimiter(PartitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = botPermitPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0
                });
            }

            return RateLimitPartition.GetFixedWindowLimiter(
                TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = ipPermitPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0
                });
        }
    }
}
