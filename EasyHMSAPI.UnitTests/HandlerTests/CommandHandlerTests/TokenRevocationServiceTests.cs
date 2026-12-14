using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Ending a user's sessions: the per-user "tokens issued before this are void" timestamp and its short cache.</summary>
    [TestFixture]
    public class TokenRevocationServiceTests
    {
        private AppDbContext _context = null!;
        private MemoryCache _cache = null!;
        private TokenRevocationService _service = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _cache = new MemoryCache(new MemoryCacheOptions());
            _service = new TokenRevocationService(_context, _cache, NullLogger<TokenRevocationService>.Instance);
        }

        [TearDown]
        public void TearDown()
        {
            _cache.Dispose();
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        [Test]
        public async Task NoRow_MeansNothingRevoked()
        {
            Assert.That(await _service.GetValidAfterUnixAsync(Guid.NewGuid(), CancellationToken.None), Is.Null);
            Assert.That(await _service.GetValidAfterUnixAsync(Guid.Empty, CancellationToken.None), Is.Null);
        }

        [Test]
        public async Task ARow_ReturnsItsMoment_AsUnixSeconds()
        {
            var userId = Guid.NewGuid();
            var moment = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
            _context.UserTokenRevocations.Add(new UserTokenRevocation { UserId = userId, ValidAfter = moment });
            await _context.SaveChangesAsync();

            var unix = await _service.GetValidAfterUnixAsync(userId, CancellationToken.None);

            Assert.That(unix, Is.EqualTo(new DateTimeOffset(moment).ToUnixTimeSeconds()));
        }

        [Test]
        public async Task ANewRevocation_IsSeenAtOnce_AfterInvalidate_ButNotBefore()
        {
            var userId = Guid.NewGuid();
            Assert.That(await _service.GetValidAfterUnixAsync(userId, CancellationToken.None), Is.Null); // cached as "none"

            _context.UserTokenRevocations.Add(new UserTokenRevocation { UserId = userId, ValidAfter = DateTime.UtcNow });
            await _context.SaveChangesAsync();
            Assert.That(await _service.GetValidAfterUnixAsync(userId, CancellationToken.None), Is.Null, "still the cached answer");

            _service.Invalidate(userId);
            Assert.That(await _service.GetValidAfterUnixAsync(userId, CancellationToken.None), Is.Not.Null);
        }
    }
}
