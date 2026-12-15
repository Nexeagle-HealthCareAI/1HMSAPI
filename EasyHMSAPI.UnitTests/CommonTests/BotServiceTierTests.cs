using System.Net;
using System.Threading.RateLimiting;
using EasyHMSAPI.Api.Common;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.CommonTests
{
    [TestFixture]
    public class BotServiceTierTests
    {
        private const string Key = "a-long-random-bot-key";

        private static DefaultHttpContext Request(string? botKey, string ip = "10.0.0.1")
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            if (botKey != null) ctx.Request.Headers[BotServiceTier.KeyHeaderName] = botKey;
            return ctx;
        }

        // How many requests the partition lets through before it refuses one.
        private static int Allowed(RateLimitPartition<string> partition, int tries)
        {
            using var limiter = partition.Factory(partition.PartitionKey);
            var allowed = 0;
            for (var i = 0; i < tries; i++)
            {
                using var lease = limiter.AttemptAcquire();
                if (lease.IsAcquired) allowed++;
            }
            return allowed;
        }

        [Test]
        public void CorrectKey_IsTheBotService()
        {
            Assert.That(BotServiceTier.IsBotService(Request(Key), Key), Is.True);
        }

        [TestCase("wrong-key")]
        [TestCase("")]
        [TestCase(null)]
        public void WrongOrMissingKey_IsNotTheBotService(string? sent)
        {
            Assert.That(BotServiceTier.IsBotService(Request(sent), Key), Is.False);
        }

        [Test]
        public void WhenNoKeyIsConfigured_NobodyIsTheBotService_EvenWithAnEmptyOrAnyHeader()
        {
            Assert.That(BotServiceTier.IsBotService(Request(Key), null), Is.False);
            Assert.That(BotServiceTier.IsBotService(Request(""), null), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("<set-via-env-Internal-BotServiceKey>")]
        public void AnUnsetOrPlaceholderKey_IsNeverARealKey(string? configured)
        {
            Assert.That(BotServiceTier.NormaliseKey(configured), Is.Null);
        }

        [Test]
        public void ARealKey_IsKept()
        {
            Assert.That(BotServiceTier.NormaliseKey(Key), Is.EqualTo(Key));
        }

        [Test]
        public void TheBot_GetsItsOwnBucket_WithTheHigherLimit()
        {
            var partition = BotServiceTier.PublicBookingPartition(Request(Key), Key, 500, null, 20);

            Assert.That(partition.PartitionKey, Is.EqualTo(BotServiceTier.PartitionKey));
            Assert.That(Allowed(partition, 600), Is.EqualTo(500));
        }

        [Test]
        public void TheBot_IsNotCountedAgainstTheVisitorIpBucket()
        {
            var bot = BotServiceTier.PublicBookingPartition(Request(Key, "10.0.0.7"), Key, 500, null, 20);
            var visitor = BotServiceTier.PublicBookingPartition(Request(null, "10.0.0.7"), Key, 500, null, 20);

            Assert.That(bot.PartitionKey, Is.Not.EqualTo(visitor.PartitionKey));
        }

        [Test]
        public void AnAnonymousVisitor_KeepsThePerIpLimitOf20()
        {
            var partition = BotServiceTier.PublicBookingPartition(Request(null, "203.0.113.5"), Key, 500, null, 20);

            Assert.That(partition.PartitionKey, Is.EqualTo("203.0.113.5"));
            Assert.That(Allowed(partition, 40), Is.EqualTo(20));
        }

        [Test]
        public void AWrongKey_BuysNothing_ItStaysOnThePerIpLimit()
        {
            var partition = BotServiceTier.PublicBookingPartition(Request("guess", "203.0.113.9"), Key, 500, null, 20);

            Assert.That(partition.PartitionKey, Is.EqualTo("203.0.113.9"));
            Assert.That(Allowed(partition, 40), Is.EqualTo(20));
        }

        [Test]
        public void WhenNoKeyIsConfigured_EveryCallerStaysOnThePerIpLimit_EvenIfItSendsTheHeader()
        {
            var partition = BotServiceTier.PublicBookingPartition(Request(Key, "198.51.100.2"), null, 500, null, 20);

            Assert.That(partition.PartitionKey, Is.EqualTo("198.51.100.2"));
            Assert.That(Allowed(partition, 40), Is.EqualTo(20));
        }
    }
}
