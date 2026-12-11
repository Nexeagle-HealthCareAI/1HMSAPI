using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Implementations
{
    /// <summary>
    /// Reads UserTokenRevocations with a short cache, because it runs on every authenticated request. The lookup fails open: if the table
    /// is missing (the migration has not run yet) or the database is unreachable, sessions are not refused, so a deploy order mistake cannot
    /// lock everyone out.
    /// </summary>
    public class TokenRevocationService : ITokenRevocationService
    {
        private const long None = -1;
        private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

        private readonly AppDbContext _context;
        private readonly IMemoryCache _cache;
        private readonly ILogger<TokenRevocationService> _logger;

        public TokenRevocationService(AppDbContext context, IMemoryCache cache, ILogger<TokenRevocationService> logger)
        {
            _context = context;
            _cache = cache;
            _logger = logger;
        }

        private static string Key(Guid userId) => $"tokrev:{userId}";

        public async Task<long?> GetValidAfterUnixAsync(Guid userId, CancellationToken cancellationToken)
        {
            if (userId == Guid.Empty) return null;
            if (_cache.TryGetValue(Key(userId), out long cached))
                return cached == None ? null : cached;

            try
            {
                var validAfter = await _context.UserTokenRevocations.AsNoTracking()
                    .Where(r => r.UserId == userId)
                    .Select(r => (DateTime?)r.ValidAfter)
                    .FirstOrDefaultAsync(cancellationToken);
                var unix = validAfter.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(validAfter.Value, DateTimeKind.Utc)).ToUnixTimeSeconds() : None;
                _cache.Set(Key(userId), unix, CacheFor);
                return unix == None ? null : unix;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Token revocation lookup failed; allowing the session");
                return null;
            }
        }

        public void Invalidate(Guid userId) => _cache.Remove(Key(userId));
    }
}
