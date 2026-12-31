using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.QueryHandlerTests
{
    [TestFixture]
    public class ContributorStatsTests
    {
        private AppDbContext _context = null!;
        private readonly Guid _me = Guid.NewGuid();
        private readonly Guid _other = Guid.NewGuid();

        [SetUp] public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();
        [TearDown] public void TearDown() { InMemoryDbContextFactory.Destroy(_context); _context.Dispose(); }

        private HealthArticle Add(string slug, Guid author, long views, long likes, string status = HealthArticle.StatusPublished, DateTime? scheduledFor = null)
        {
            var a = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = slug, Type = HealthArticle.TypeSectorUpdate, Title = slug, Content = "Text.", Status = status,
                AuthorContributorId = author, ViewCount = views, LikeCount = likes, PublishedAt = status == HealthArticle.StatusPublished ? DateTime.UtcNow.AddDays(-60) : null,
                ScheduledFor = scheduledFor, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(a);
            return a;
        }

        private void Day(HealthArticle a, int daysAgo, int views, int likes = 0) =>
            _context.HealthArticleStatDailies.Add(new HealthArticleStatDaily { ArticleId = a.ArticleId, StatDate = DateTime.UtcNow.Date.AddDays(-daysAgo), Views = views, Likes = likes });

        private async Task<ContributorStatsInfo> Read(int? days = null) =>
            (await new GetContributorStatsHandler(_context).Handle(new GetContributorStatsRequestModel { ContributorId = _me, Days = days }, CancellationToken.None)).Data!;

        [Test]
        public async Task CountsOwnAndCoAuthoredLiveArticles_AndLeavesOutDraftsWaitingAndOtherPeoples()
        {
            var mine = Add("mine", _me, 100, 9);
            var shared = Add("shared", _other, 40, 1);
            var declined = Add("declined", _other, 500, 50);
            Add("draft", _me, 0, 0, HealthArticle.StatusDraft);
            Add("waiting", _me, 0, 0, scheduledFor: DateTime.UtcNow.AddDays(3));
            Add("theirs", _other, 900, 90);
            _context.HealthArticleCoAuthors.Add(new HealthArticleCoAuthor { ArticleId = shared.ArticleId, ContributorId = _me, Status = HealthArticleCoAuthor.StatusAccepted, InvitedAt = DateTime.UtcNow });
            _context.HealthArticleCoAuthors.Add(new HealthArticleCoAuthor { ArticleId = declined.ArticleId, ContributorId = _me, Status = HealthArticleCoAuthor.StatusDeclined, InvitedAt = DateTime.UtcNow });
            Day(mine, 0, 5, 1); Day(mine, 3, 7); Day(mine, 10, 20); Day(shared, 3, 2); Day(declined, 1, 99);
            await _context.SaveChangesAsync();

            var s = await Read(7);

            Assert.That(s.Articles.Select(a => (a.Slug, a.MyRole, a.PeriodViews)), Is.EqualTo(new[] { ("mine", "AUTHOR", 12), ("shared", "COAUTHOR", 2) }));
            Assert.That((s.TotalViews, s.TotalLikes, s.PeriodViews, s.PeriodLikes, s.PreviousViews), Is.EqualTo((140L, 10L, 14, 1, 20)));
            Assert.That(s.Daily, Has.Count.EqualTo(7));
            Assert.That(s.Daily.Select(d => d.Views), Is.EqualTo(new[] { 0, 0, 0, 9, 0, 0, 5 }), "oldest day first, today last");
        }

        [Test]
        public async Task DefaultsToThirtyDays_AndIsEmptyForSomeoneWithNothingLive()
        {
            var s = await Read(12);
            Assert.That((s.Days, s.Daily.Count, s.Articles.Count, s.TotalViews), Is.EqualTo((30, 30, 0, 0L)));
        }
    }
}
