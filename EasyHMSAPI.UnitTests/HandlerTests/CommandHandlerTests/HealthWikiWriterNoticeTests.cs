using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>The author hears that readers commented, the checking doctor hears that a Hindi version waits: once each, by email.</summary>
    [TestFixture]
    public class HealthWikiWriterNoticeTests
    {
        private sealed class Inbox : IEmailService
        {
            public List<(string To, string Subject, string Body)> Sent { get; } = new();
            public Task<bool> SendOtpEmailAsync(string recipientEmail, string otp) => Task.FromResult(true);
            public Task<bool> SendInvitationEmailAsync(string recipientEmail, string subject, string htmlBody) { Sent.Add((recipientEmail, subject, htmlBody)); return Task.FromResult(true); }
        }

        private AppDbContext _context = null!;
        private Inbox _inbox = null!;
        private IConfiguration _config = null!;
        private HealthWikiContributor _writer = null!;
        private HealthWikiContributor _doctor = null!;
        private HealthArticle _article = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _inbox = new Inbox();
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HealthWiki:ContributorBaseUrl"] = "https://doctordekho.example.org" }).Build();
            _writer = Person("Asha Verma", HealthWikiContributor.TypeWriter, "asha@example.org");
            _doctor = Person("Dr. Meera Nair", HealthWikiContributor.TypeIndependentDoctor, "meera@example.org");
            _article = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = "bp-basics", Type = HealthArticle.TypeMedical, Title = "Blood pressure <basics>", Content = "Text.", Status = HealthArticle.StatusPublished,
                PublishedAt = DateTime.UtcNow.AddDays(-5), AuthorContributorId = _writer.ContributorId, ReviewerContributorId = _doctor.ContributorId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(_article);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown() { InMemoryDbContextFactory.Destroy(_context); _context.Dispose(); }

        private HealthWikiContributor Person(string name, string type, string? email)
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = type, FullName = name, Status = HealthWikiContributor.StatusVerified, LoginEmail = email,
                Mobile = "9" + Random.Shared.Next(100000000, 999999999), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            return c;
        }

        private HealthArticleReaderComment Comment(string body, string status = HealthArticleReaderComment.StatusVisible, Guid? by = null, DateTime? at = null)
        {
            var c = new HealthArticleReaderComment
            { CommentId = Guid.NewGuid(), ArticleId = _article.ArticleId, AuthorName = "Reader", Body = body, Status = status, ContributorId = by, CreatedAt = at ?? DateTime.UtcNow };
            _context.HealthArticleReaderComments.Add(c);
            _context.SaveChanges();
            return c;
        }

        private Task<SendWriterNoticesResponseModel> Run() =>
            new SendWriterNoticesHandler(_context, _config, NullLogger<SendWriterNoticesHandler>.Instance, _inbox).Handle(new SendWriterNoticesRequestModel(), Ct);

        [Test]
        public async Task TheAuthor_GetsOneEmailForSeveralComments_ThatCountsThemAndNeverRepeatsThem()
        {
            Comment("My private worry about my mother.");
            Comment("Held for its words.", HealthArticleReaderComment.StatusHeld);
            Comment("The author's own reply.", by: _writer.ContributorId);

            var r = await Run();
            Assert.That((r.CommentEmails, _inbox.Sent.Count), Is.EqualTo((1, 1)));
            var mail = _inbox.Sent.Single();
            Assert.That(mail.To, Is.EqualTo("asha@example.org"));
            Assert.That(mail.Subject, Does.Contain("2 readers' comments"));
            Assert.That(mail.Body, Does.Contain("Blood pressure &lt;basics&gt; (2)").And.Contain("One of them is held back").And.Contain("https://doctordekho.example.org/contribute/readers"));
            Assert.That(mail.Body, Does.Not.Contain("private worry"), "what a reader wrote stays on the page");

            await Run();
            Assert.That(_inbox.Sent.Count, Is.EqualTo(1), "told once");
        }

        [Test]
        public async Task MoreCommentsSoonAfter_WaitForTheNextEmail()
        {
            Comment("First.");
            await Run();
            var second = Comment("Second, ten minutes later.");
            await Run();
            Assert.That(_inbox.Sent.Count, Is.EqualTo(1), "not an email for every comment");
            Assert.That(_context.HealthArticleReaderComments.Single(c => c.CommentId == second.CommentId).AuthorToldAt, Is.Null, "it is kept for the next one");

            foreach (var c in _context.HealthArticleReaderComments.Where(c => c.AuthorToldAt != null)) c.AuthorToldAt = DateTime.UtcNow - SendWriterNoticesHandler.CommentEmailEvery - TimeSpan.FromMinutes(1);
            await _context.SaveChangesAsync();
            await Run();
            Assert.That(_inbox.Sent.Count, Is.EqualTo(2));
            Assert.That(_inbox.Sent.Last().Subject, Does.StartWith("A reader has commented on"));
        }

        [Test]
        public async Task NoAddress_OldComments_AndTakenDownOnes_AreNotAnnounced()
        {
            _writer.LoginEmail = null;
            await _context.SaveChangesAsync();
            Comment("Nobody to tell.");
            await Run();
            Assert.That(_inbox.Sent, Is.Empty);
            Assert.That(_context.HealthArticleReaderComments.All(c => c.AuthorToldAt != null), Is.True, "and it does not pile up");

            _writer.LoginEmail = "asha@example.org";
            foreach (var c in _context.HealthArticleReaderComments) c.AuthorToldAt = DateTime.UtcNow.AddDays(-1);
            await _context.SaveChangesAsync();
            Comment("From last week.", at: DateTime.UtcNow.AddDays(-7));
            var gone = Comment("Taken down.");
            gone.TakenDownAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await Run();
            Assert.That(_inbox.Sent, Is.Empty);
        }

        [Test]
        public async Task TheCheckingDoctor_IsToldOnce_ThatAHindiVersionWaits_AndAgainWhenItIsSentAgain()
        {
            var row = new HealthArticleTranslation { ArticleId = _article.ArticleId, Title = "ब्लड प्रेशर", Content = "पाठ।", UpdatedAt = DateTime.UtcNow };
            _context.HealthArticleTranslations.Add(row);
            await _context.SaveChangesAsync();
            await Run();
            Assert.That(_inbox.Sent, Is.Empty, "a draft is nobody's business yet");

            HindiVersionSteps.SendToDoctor(row, DateTime.UtcNow);
            await _context.SaveChangesAsync();
            var r = await Run();
            Assert.That(r.HindiEmails, Is.EqualTo(1));
            var mail = _inbox.Sent.Single();
            Assert.That((mail.To, mail.Subject), Is.EqualTo(("meera@example.org", "Hindi version to check: Blood pressure <basics>")));
            Assert.That(mail.Body, Does.Contain("https://doctordekho.example.org/contribute/hindi/bp-basics"));
            await Run();
            Assert.That(_inbox.Sent.Count, Is.EqualTo(1));

            row.Status = HealthArticleTranslation.StatusDraft;
            HindiVersionSteps.SendToDoctor(row, DateTime.UtcNow);
            await _context.SaveChangesAsync();
            await Run();
            Assert.That(_inbox.Sent.Count, Is.EqualTo(2), "sent back, corrected and sent again");
        }

        [Test]
        public void FollowerEmails_CarryAOneClickStopAddress_ThatIsNotThePage()
        {
            var link = HealthWikiFollowing.OneClickStopLink("https://doctordekho.example.org", "a.b+c");
            Assert.That(link, Is.EqualTo("https://doctordekho.example.org/api/public/health-wiki/follow/stop?t=a.b%2Bc"));
        }
    }
}
