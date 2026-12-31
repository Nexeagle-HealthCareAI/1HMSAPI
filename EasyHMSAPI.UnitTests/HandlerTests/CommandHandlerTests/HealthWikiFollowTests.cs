using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>A reader follows a writer by email: confirm first, one email per new article, and a link that stops them.</summary>
    [TestFixture]
    public class HealthWikiFollowTests
    {
        private sealed class Inbox : IEmailService
        {
            public List<(string To, string Subject, string Body)> Sent { get; } = new();
            public Task<bool> SendOtpEmailAsync(string recipientEmail, string otp) => Task.FromResult(true);
            public Task<bool> SendInvitationEmailAsync(string recipientEmail, string subject, string htmlBody) { Sent.Add((recipientEmail, subject, htmlBody)); return Task.FromResult(true); }
            public string LastToken() => Uri.UnescapeDataString(Regex.Match(Sent.Last().Body, @"\?t=([^'&]+)'").Groups[1].Value);
        }

        private AppDbContext _context = null!;
        private Inbox _inbox = null!;
        private IConfiguration _config = null!;
        private HealthWikiContributor _writer = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _inbox = new Inbox();
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "unit-test-secret-key-that-is-long-enough-0123456789",
                ["HealthWiki:ContributorBaseUrl"] = "https://doctordekho.example.org",
            }).Build();
            _writer = Person("Asha Verma");
            Article("first-piece", _writer.ContributorId, notified: true);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown() { InMemoryDbContextFactory.Destroy(_context); _context.Dispose(); }

        private HealthWikiContributor Person(string name, string type = HealthWikiContributor.TypeWriter)
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = type, FullName = name, Status = HealthWikiContributor.StatusVerified,
                Mobile = "9" + Random.Shared.Next(100000000, 999999999), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            return c;
        }

        private HealthArticle Article(string slug, Guid author, bool notified = false, DateTime? publishedAt = null, DateTime? scheduledFor = null, string status = HealthArticle.StatusPublished)
        {
            var a = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = slug, Type = HealthArticle.TypeSectorUpdate, Title = "Title of " + slug, Description = "About <it>.", Content = "Text.",
                Status = status, AuthorContributorId = author, PublishedAt = status == HealthArticle.StatusPublished ? publishedAt ?? DateTime.UtcNow : null,
                ScheduledFor = scheduledFor, FollowersNotifiedAt = notified ? DateTime.UtcNow : null, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(a);
            return a;
        }

        private Task<FollowWriterResponseModel> Follow(string action, string? email = null, string? token = null, Guid? writer = null) =>
            new FollowWriterHandler(_context, _config, NullLogger<FollowWriterHandler>.Instance, _inbox).Handle(
                new FollowWriterRequestModel { Action = action, WriterId = (writer ?? _writer.ContributorId).ToString(), Email = email, Token = token }, Ct);

        private Task<SendFollowerMailsResponseModel> RunMail() =>
            new SendFollowerMailsHandler(_context, _config, NullLogger<SendFollowerMailsHandler>.Instance, _inbox).Handle(new SendFollowerMailsRequestModel(), Ct);

        private async Task<string> Confirmed(string email, Guid? writer = null)
        {
            // Each ask in a test comes from a "new" moment: clear the once-in-a-while guard.
            foreach (var f in _context.HealthWikiFollowers) f.LastAskedAt = null;
            await _context.SaveChangesAsync();
            await Follow(FollowWriterRequestModel.Ask, email, writer: writer);
            var token = _inbox.LastToken();
            Assert.That((await Follow(FollowWriterRequestModel.Confirm, token: token)).Success, Is.True);
            return token;
        }

        [Test]
        public async Task Asking_SendsOnlyAConfirmationLink_AndNothingElseUntilItIsOpened()
        {
            var asked = await Follow(FollowWriterRequestModel.Ask, " Reader@Example.org ");
            Assert.That(asked.Success, Is.True);
            Assert.That(_inbox.Sent.Single().To, Is.EqualTo("reader@example.org"));
            Assert.That(_inbox.Sent.Single().Body, Does.Contain("https://doctordekho.example.org/writers/follow/confirm?t="));

            Article("second-piece", _writer.ContributorId);
            await _context.SaveChangesAsync();
            var run = await RunMail();
            Assert.That((run.Articles, run.Sent), Is.EqualTo((1, 0)), "an unconfirmed address is never written to");

            var confirmed = await Follow(FollowWriterRequestModel.Confirm, token: _inbox.LastToken());
            Assert.That((confirmed.Success, confirmed.WriterName), Is.EqualTo((true, "Asha Verma")));
            Assert.That(_context.HealthWikiFollowers.Single().Status, Is.EqualTo(HealthWikiFollower.StatusConfirmed));
        }

        [Test]
        public async Task Asking_SaysTheSameAndSendsNothingMore_ForARepeatAnAlreadyFollowingAddressOrTooManyWaiting()
        {
            var first = await Follow(FollowWriterRequestModel.Ask, "reader@example.org");
            var again = await Follow(FollowWriterRequestModel.Ask, "reader@example.org");
            Assert.That(again.Message, Is.EqualTo(first.Message));
            Assert.That(_inbox.Sent, Has.Count.EqualTo(1), "one address is asked once in a while");

            await Follow(FollowWriterRequestModel.Confirm, token: _inbox.LastToken());
            foreach (var f in _context.HealthWikiFollowers) f.LastAskedAt = null;
            await _context.SaveChangesAsync();
            var following = await Follow(FollowWriterRequestModel.Ask, "reader@example.org");
            Assert.That((following.Message, _inbox.Sent.Count), Is.EqualTo((first.Message, 1)));

            for (var i = 0; i < HealthWikiFollowing.MaxPendingPerEmail + 2; i++)
            {
                var other = Person("Writer " + i);
                Article("piece-" + i, other.ContributorId, notified: true);
                foreach (var f in _context.HealthWikiFollowers) f.LastAskedAt = null;
                await _context.SaveChangesAsync();
                await Follow(FollowWriterRequestModel.Ask, "busy@example.org", writer: other.ContributorId);
            }
            Assert.That(_inbox.Sent.Count(m => m.To == "busy@example.org"), Is.EqualTo(HealthWikiFollowing.MaxPendingPerEmail));
        }

        [Test]
        public async Task Asking_Refuses_ABadAddress_AndAWriterReadersCannotFind()
        {
            Assert.That((await Follow(FollowWriterRequestModel.Ask, "not an address")).StatusCode, Is.EqualTo(400));
            var unpublished = Person("No Articles");
            var team = Person("The Team", HealthWikiContributor.TypeStaff);
            Article("team-piece", team.ContributorId, notified: true);
            await _context.SaveChangesAsync();
            Assert.That((await Follow(FollowWriterRequestModel.Ask, "reader@example.org", writer: unpublished.ContributorId)).StatusCode, Is.EqualTo(404));
            Assert.That((await Follow(FollowWriterRequestModel.Ask, "reader@example.org", writer: team.ContributorId)).StatusCode, Is.EqualTo(404));
            Assert.That(_inbox.Sent, Is.Empty);
        }

        [Test]
        public async Task ANewArticle_IsAnnouncedOnce_ToEachReaderOnce_WithALinkThatStopsTheEmails()
        {
            var friend = Person("Rohan Das");
            Article("rohans-own", friend.ContributorId, notified: true);
            await _context.SaveChangesAsync();
            await Confirmed("reader@example.org");
            await Confirmed("reader@example.org", friend.ContributorId);
            var stop = await Confirmed("other@example.org", friend.ContributorId);
            _inbox.Sent.Clear();

            var article = Article("shared-news", _writer.ContributorId);
            _context.HealthArticleCoAuthors.Add(new HealthArticleCoAuthor { ArticleId = article.ArticleId, ContributorId = friend.ContributorId, Status = HealthArticleCoAuthor.StatusAccepted, InvitedAt = DateTime.UtcNow });
            await _context.SaveChangesAsync();

            var run = await RunMail();
            Assert.That((run.Articles, run.Sent), Is.EqualTo((1, 2)));
            var toReader = _inbox.Sent.Single(m => m.To == "reader@example.org");
            Assert.That(toReader.Subject, Is.EqualTo("New from Asha Verma: Title of shared-news"), "named for the author when the reader follows both");
            Assert.That(toReader.Body, Does.Contain("https://doctordekho.example.org/insights/shared-news").And.Contain("About &lt;it&gt;.").And.Contain("/writers/follow/stop?t="));
            Assert.That(_inbox.Sent.Single(m => m.To == "other@example.org").Subject, Does.StartWith("New from Rohan Das"));

            Assert.That((await RunMail()).Articles, Is.EqualTo(0), "announced once");

            var stopped = await Follow(FollowWriterRequestModel.Stop, token: stop);
            Assert.That((stopped.Success, stopped.WriterName), Is.EqualTo((true, "Rohan Das")));
            Assert.That(_context.HealthWikiFollowers.Any(f => f.Email == "other@example.org"), Is.False);
            Assert.That((await Follow(FollowWriterRequestModel.Stop, token: stop)).Success, Is.True, "stopping twice is fine");
            Assert.That((await Follow(FollowWriterRequestModel.Confirm, token: stop)).StatusCode, Is.EqualTo(410));
        }

        [Test]
        public async Task TheMailJob_WaitsForAPublishingDate_SkipsOldNewsAndDrafts_AndForgetsUnconfirmedAddresses()
        {
            await Confirmed("reader@example.org");
            _inbox.Sent.Clear();
            var waiting = Article("waiting", _writer.ContributorId, scheduledFor: DateTime.UtcNow.AddDays(2));
            var old = Article("old-news", _writer.ContributorId, publishedAt: DateTime.UtcNow.AddDays(-30));
            Article("a-draft", _writer.ContributorId, status: HealthArticle.StatusDraft);
            _context.HealthWikiFollowers.Add(new HealthWikiFollower { FollowerId = Guid.NewGuid(), ContributorId = _writer.ContributorId, Email = "never@example.org", CreatedAt = DateTime.UtcNow.AddDays(-8) });
            await _context.SaveChangesAsync();

            var run = await RunMail();
            Assert.That((run.Articles, run.Sent, run.PendingRemoved), Is.EqualTo((1, 0, 1)), "only the old article is looked at, and it is not announced");
            Assert.That(old.FollowersNotifiedAt, Is.Not.Null);
            Assert.That(waiting.FollowersNotifiedAt, Is.Null);

            waiting.ScheduledFor = DateTime.UtcNow.AddMinutes(-1);
            await _context.SaveChangesAsync();
            Assert.That((await RunMail()).Sent, Is.EqualTo(1), "its date has come");
        }

        [Test]
        public async Task ALinkWeDidNotMake_IsRefused()
        {
            var token = await Confirmed("reader@example.org");
            var forged = token[..^1] + (token[^1] == '0' ? '1' : '0');
            Assert.That((await Follow(FollowWriterRequestModel.Stop, token: forged)).StatusCode, Is.EqualTo(400));
            Assert.That((await Follow(FollowWriterRequestModel.Stop, token: "nonsense")).StatusCode, Is.EqualTo(400));
            Assert.That(_context.HealthWikiFollowers.Count(), Is.EqualTo(1));
        }
    }
}
