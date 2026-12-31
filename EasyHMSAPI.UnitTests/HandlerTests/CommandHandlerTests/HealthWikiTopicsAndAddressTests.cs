using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>An article's topics, and the web address its author may choose before it has ever been live.</summary>
    [TestFixture]
    public class HealthWikiTopicsAndAddressTests
    {
        private AppDbContext _context = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private HealthWikiContributor Writer(string mobile = "9000000701")
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = "WRITER", FullName = "Neha Verma", Mobile = mobile, Status = "VERIFIED",
                RoleTitle = "Product engineer", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            _context.SaveChanges();
            return c;
        }

        private Task<ContributorArticleResponseModel> Save(SaveContributorArticleRequestModel r) =>
            new SaveContributorArticleHandler(_context, new HealthArticleService(_context, new RecordingNotifier())).Handle(r, Ct);

        private async Task<string> NewDraft(HealthWikiContributor me, string title = "Off paper in 30 days", List<string>? tags = null)
        {
            var res = await Save(new SaveContributorArticleRequestModel { ContributorId = me.ContributorId, Type = "SECTOR_UPDATE", Title = title, Content = "Text.", Tags = tags });
            Assert.That(res.Success, Is.True, res.Message);
            return res.Article!.Slug;
        }

        private static SaveContributorArticleRequestModel Edit(HealthWikiContributor me, string slug) => new()
        {
            ContributorId = me.ContributorId, Slug = slug, Title = "Off paper in 30 days", Content = "Text.",
        };

        [Test]
        public void Topics_are_stored_as_clean_slugs_and_refused_when_too_many_or_not_slugs()
        {
            Assert.That(HealthArticleRules.NormalizeTags(new[] { " Digital-Health ", "abdm", "abdm", "" }), Is.EqualTo(("digital-health,abdm", (string?)null)));
            Assert.That(HealthArticleRules.NormalizeTags(new List<string>()).Stored, Is.Null);
            Assert.That(HealthArticleRules.NormalizeTags(new[] { "a", "b", "c", "d" }).Problem, Is.Not.Null);
            Assert.That(HealthArticleRules.NormalizeTags(new[] { "digital health" }).Problem, Is.Not.Null);
            Assert.That(HealthArticleRules.SplitTags("digital-health,abdm"), Is.EqualTo(new[] { "digital-health", "abdm" }));
            Assert.That(HealthArticleRules.SplitTags(null), Is.Empty);
        }

        [Test]
        public async Task Topics_are_saved_kept_when_not_sent_and_cleared_by_an_empty_list()
        {
            var me = Writer();
            var slug = await NewDraft(me, tags: new List<string> { "digital-health", "abdm" });
            Assert.That((await Save(Edit(me, slug))).Article!.Tags, Is.EqualTo(new[] { "digital-health", "abdm" }));

            var cleared = Edit(me, slug);
            cleared.Tags = new List<string>();
            Assert.That((await Save(cleared)).Article!.Tags, Is.Empty);

            var bad = Edit(me, slug);
            bad.Tags = new List<string> { "not a slug" };
            Assert.That((await Save(bad)).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task Readers_get_the_topics_of_a_live_article()
        {
            var me = Writer();
            var slug = await NewDraft(me, tags: new List<string> { "abdm" });
            var row = _context.HealthArticles.Single(a => a.Slug == slug);
            row.Status = HealthArticle.StatusPublished;
            row.PublishedAt = DateTime.UtcNow;
            _context.SaveChanges();

            var res = await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel(), Ct);
            Assert.That(res.Articles.Single().Tags, Is.EqualTo(new[] { "abdm" }));
        }

        [Test]
        public async Task A_sector_update_keeps_its_kind_and_an_unknown_kind_is_refused()
        {
            var me = Writer();
            var slug = await NewDraft(me);

            var set = Edit(me, slug);
            set.Kind = "research";
            Assert.That((await Save(set)).Article!.Kind, Is.EqualTo("RESEARCH"));
            Assert.That((await Save(Edit(me, slug))).Article!.Kind, Is.EqualTo("RESEARCH"));

            var cleared = Edit(me, slug);
            cleared.Kind = "";
            Assert.That((await Save(cleared)).Article!.Kind, Is.Null);

            var bad = Edit(me, slug);
            bad.Kind = "GOSSIP";
            Assert.That((await Save(bad)).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task An_editor_in_the_CMS_can_set_topics_and_kind_and_sees_them_back()
        {
            var me = Writer();
            var slug = await NewDraft(me, tags: new List<string> { "abdm" });
            var cms = new SaveHealthArticleHandler(new HealthArticleService(_context, new RecordingNotifier()), _context);

            var res = await cms.Handle(new SaveHealthArticleRequestModel { Slug = slug, Tags = new List<string> { "Digital-Health", "abdm" }, Kind = "opinion", Provided = new HashSet<string> { "tags", "kind" } }, Ct);

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Article!.Tags, Is.EqualTo(new[] { "digital-health", "abdm" }));
            Assert.That(res.Article.Kind, Is.EqualTo("OPINION"));

            // A save that does not name them leaves them alone.
            var title = await cms.Handle(new SaveHealthArticleRequestModel { Slug = slug, Title = "A new title", Provided = new HashSet<string> { "title" } }, Ct);
            Assert.That(title.Article!.Tags, Has.Count.EqualTo(2));
            Assert.That(title.Article.Kind, Is.EqualTo("OPINION"));

            // A bad value is refused and changes nothing.
            var bad = await cms.Handle(new SaveHealthArticleRequestModel { Slug = slug, Title = "Should not save", Tags = new List<string> { "not a slug" }, Provided = new HashSet<string> { "title", "tags" } }, Ct);
            Assert.That(bad.StatusCode, Is.EqualTo(400));
            Assert.That(_context.HealthArticles.Single(x => x.Slug == slug).Title, Is.EqualTo("A new title"));
        }

        private Task<ContributorArticleResponseModel> Schedule(HealthWikiContributor me, string slug, DateTime? when) =>
            new ScheduleContributorArticleHandler(_context).Handle(new ScheduleContributorArticleRequestModel { ContributorId = me.ContributorId, Slug = slug, ScheduledFor = when }, Ct);

        private async Task<List<string>> LiveSlugs() =>
            (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel(), Ct)).Articles.Select(a => a.Id).ToList();

        [Test]
        public async Task An_approved_article_with_a_date_ahead_is_hidden_from_readers_until_then()
        {
            var me = Writer();
            var slug = await NewDraft(me);
            var when = DateTime.UtcNow.AddDays(3);

            var set = await Schedule(me, slug, when);
            Assert.That(set.Success, Is.True, set.Message);
            Assert.That(set.Article!.CanSchedule, Is.True);
            Assert.That(set.Article.WaitingForDate, Is.False, "a draft is not waiting for its date; it is not approved yet");

            // The review happens as usual and approves it.
            var row = _context.HealthArticles.Single(a => a.Slug == slug);
            row.Status = HealthArticle.StatusPublished;
            row.PublishedAt = DateTime.UtcNow;
            _context.SaveChanges();
            Assert.That(await LiveSlugs(), Is.Empty);
            var mine = (await Schedule(me, slug, when)).Article!;
            Assert.That(mine.WaitingForDate, Is.True);

            // The date arrives.
            row.ScheduledFor = DateTime.UtcNow.AddMinutes(-1);
            row.PublishedAt = DateTime.UtcNow.AddDays(-3);
            _context.SaveChanges();
            Assert.That(await LiveSlugs(), Is.EqualTo(new[] { slug }));
            var shown = (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel(), Ct)).Articles.Single().PublishedAt;
            Assert.That(shown, Is.EqualTo(row.ScheduledFor), "readers see the day it became visible, not the day it was approved");
        }

        [Test]
        public async Task The_date_must_be_ahead_and_within_a_year_and_cannot_change_once_readers_have_the_article()
        {
            var me = Writer();
            var other = Writer("9000000702");
            var slug = await NewDraft(me);

            Assert.That((await Schedule(me, slug, DateTime.UtcNow.AddMinutes(-5))).StatusCode, Is.EqualTo(400));
            Assert.That((await Schedule(me, slug, DateTime.UtcNow.AddDays(400))).StatusCode, Is.EqualTo(400));
            Assert.That((await Schedule(other, slug, DateTime.UtcNow.AddDays(1))).StatusCode, Is.EqualTo(404));

            // Approved and waiting: the author can still clear the date, which puts it live.
            await Schedule(me, slug, DateTime.UtcNow.AddDays(2));
            var row = _context.HealthArticles.Single(a => a.Slug == slug);
            row.Status = HealthArticle.StatusPublished;
            row.PublishedAt = DateTime.UtcNow;
            _context.SaveChanges();
            Assert.That(await LiveSlugs(), Is.Empty);
            Assert.That((await Schedule(me, slug, null)).Success, Is.True);
            Assert.That(await LiveSlugs(), Is.EqualTo(new[] { slug }));

            // Now it is live: no more dates.
            var late = await Schedule(me, slug, DateTime.UtcNow.AddDays(1));
            Assert.That(late.StatusCode, Is.EqualTo(409));
            Assert.That((await Schedule(me, slug, null)).StatusCode, Is.EqualTo(409));
        }

        [Test]
        public void A_profession_is_stored_only_when_it_is_one_of_the_list()
        {
            Assert.That(ContributorPortalRules.NormalizeProfession(" researcher "), Is.EqualTo("RESEARCHER"));
            Assert.That(ContributorPortalRules.NormalizeProfession("WIZARD"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfession(null), Is.Null);
        }

        [Test]
        public async Task The_author_can_choose_the_address_of_a_draft_that_was_never_live()
        {
            var me = Writer();
            var slug = await NewDraft(me);
            var change = Edit(me, slug);
            change.NewSlug = " Hospital-Off-Paper ";

            var res = await Save(change);

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Article!.Slug, Is.EqualTo("hospital-off-paper"));
            Assert.That(res.Article.CanChangeSlug, Is.True);
            Assert.That(_context.HealthArticles.Any(a => a.Slug == slug), Is.False);
        }

        [Test]
        public async Task A_taken_or_badly_formed_address_is_refused()
        {
            var me = Writer();
            var first = await NewDraft(me, "First article");
            var second = await NewDraft(me, "Second article");

            var taken = Edit(me, second);
            taken.NewSlug = first;
            Assert.That((await Save(taken)).StatusCode, Is.EqualTo(409));

            var bad = Edit(me, second);
            bad.NewSlug = "has spaces";
            Assert.That((await Save(bad)).StatusCode, Is.EqualTo(400));

            var tooLong = Edit(me, second);
            tooLong.NewSlug = new string('a', 81);
            Assert.That((await Save(tooLong)).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task The_address_cannot_change_once_the_article_has_been_live()
        {
            var me = Writer();
            var slug = await NewDraft(me);
            var row = _context.HealthArticles.Single(a => a.Slug == slug);
            row.Status = HealthArticle.StatusPublished;
            row.PublishedAt = DateTime.UtcNow;
            _context.SaveChanges();
            _context.ChangeTracker.Clear();

            var change = Edit(me, slug);
            change.NewSlug = "a-new-address";
            var res = await Save(change);

            Assert.That(res.StatusCode, Is.EqualTo(409));
            Assert.That(_context.HealthArticles.Any(a => a.Slug == slug), Is.True);

            var same = Edit(me, slug);
            same.NewSlug = slug;
            Assert.That((await Save(same)).Success, Is.True);
        }
    }
}
