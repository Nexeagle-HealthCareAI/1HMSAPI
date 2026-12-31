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
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Co-authors: invited by the author, shown to readers only after they accept.</summary>
    [TestFixture]
    public class HealthWikiCoAuthorTests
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

        private HealthWikiContributor Person(string name, string type = "WRITER", string status = "VERIFIED")
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = type, FullName = name, Status = status, RoleTitle = "Engineer", Organisation = "Northfield",
                Mobile = "9" + Random.Shared.Next(100000000, 999999999), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            _context.SaveChanges();
            return c;
        }

        private HealthArticle Article(HealthWikiContributor author, string type = "SECTOR_UPDATE", string status = "PUBLISHED", Guid? reviewer = null)
        {
            var a = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = "a-" + Guid.NewGuid().ToString("N")[..8], Type = type, Title = "Off paper", Content = "Text.", Status = status,
                AuthorContributorId = author.ContributorId, ReviewerContributorId = reviewer, PublishedAt = status == "PUBLISHED" ? DateTime.UtcNow : null,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(a);
            _context.SaveChanges();
            return a;
        }

        private Task<CoAuthorResponseModel> Change(HealthWikiContributor who, HealthArticle a, string action, Guid? person = null) =>
            new ChangeCoAuthorsHandler(_context).Handle(new ChangeCoAuthorsRequestModel { ContributorId = who.ContributorId, Slug = a.Slug, Action = action, PersonId = person }, Ct);

        private Task<CoAuthorResponseModel> Answer(HealthWikiContributor who, string? slug = null, bool accept = false) =>
            new AnswerCoAuthorInviteHandler(_context).Handle(new AnswerCoAuthorInviteRequestModel { ContributorId = who.ContributorId, Slug = slug, Accept = accept }, Ct);

        private async Task<List<string>> PublicCoAuthors(HealthArticle a) =>
            (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel { Slug = a.Slug }, Ct)).Articles.Single().CoAuthors.Select(p => p.FullName).ToList();

        [Test]
        public async Task A_co_author_is_shown_to_readers_only_after_accepting()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var article = Article(author);

            var invited = await Change(author, article, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);
            Assert.That(invited.Success, Is.True, invited.Message);
            Assert.That(((List<CoAuthorPerson>)invited.Data!).Single().Status, Is.EqualTo("INVITED"));
            Assert.That(await PublicCoAuthors(article), Is.Empty);

            var waiting = (List<CoAuthorInvite>)(await Answer(other)).Data!;
            Assert.That(waiting.Single().AuthorName, Is.EqualTo("Neha Verma"));

            var after = await Answer(other, article.Slug, accept: true);
            Assert.That((List<CoAuthorInvite>)after.Data!, Is.Empty);
            Assert.That(await PublicCoAuthors(article), Is.EqualTo(new[] { "Rohan Mehta" }));
        }

        [Test]
        public async Task Someone_who_declines_is_never_shown_and_cannot_be_asked_again()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var article = Article(author);
            await Change(author, article, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);

            await Answer(other, article.Slug, accept: false);

            Assert.That(await PublicCoAuthors(article), Is.Empty);
            Assert.That((await Change(author, article, ChangeCoAuthorsRequestModel.Invite, other.ContributorId)).StatusCode, Is.EqualTo(409));
            Assert.That((await Answer(other, article.Slug, accept: true)).StatusCode, Is.EqualTo(404));
        }

        [Test]
        public async Task Only_the_author_invites_and_only_an_approved_person_who_may_write_that_kind_of_article()
        {
            var author = Person("Dr. Meera Nair", "INDEPENDENT_DOCTOR");
            var reviewer = Person("Dr. Imran Qureshi", "INDEPENDENT_DOCTOR");
            var writer = Person("Rohan Mehta");
            var pending = Person("Dr. New Person", "INDEPENDENT_DOCTOR", status: "PENDING");
            var stranger = Person("Someone Else");
            var medical = Article(author, type: "MEDICAL", reviewer: reviewer.ContributorId);

            Assert.That((await Change(stranger, medical, ChangeCoAuthorsRequestModel.List)).StatusCode, Is.EqualTo(404));
            Assert.That((await Change(reviewer, medical, ChangeCoAuthorsRequestModel.Invite, writer.ContributorId)).StatusCode, Is.EqualTo(403));
            Assert.That((await Change(author, medical, ChangeCoAuthorsRequestModel.Invite, author.ContributorId)).StatusCode, Is.EqualTo(400));
            Assert.That((await Change(author, medical, ChangeCoAuthorsRequestModel.Invite, reviewer.ContributorId)).StatusCode, Is.EqualTo(400));
            Assert.That((await Change(author, medical, ChangeCoAuthorsRequestModel.Invite, pending.ContributorId)).StatusCode, Is.EqualTo(400));
            Assert.That((await Change(author, medical, ChangeCoAuthorsRequestModel.Invite, writer.ContributorId)).Message, Does.Contain("Only doctors"));
            Assert.That(_context.HealthArticleCoAuthors.Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task The_author_can_remove_a_co_author_and_a_co_author_can_take_their_own_name_off()
        {
            var author = Person("Neha Verma");
            var one = Person("Rohan Mehta");
            var two = Person("Asha Rao");
            var article = Article(author);
            foreach (var p in new[] { one, two })
            {
                await Change(author, article, ChangeCoAuthorsRequestModel.Invite, p.ContributorId);
                await Answer(p, article.Slug, accept: true);
            }

            Assert.That((await Change(one, article, ChangeCoAuthorsRequestModel.Remove, two.ContributorId)).StatusCode, Is.EqualTo(403));
            await Change(one, article, ChangeCoAuthorsRequestModel.Remove, one.ContributorId);
            Assert.That(await PublicCoAuthors(article), Is.EqualTo(new[] { "Asha Rao" }));
            await Change(author, article, ChangeCoAuthorsRequestModel.Remove, two.ContributorId);
            Assert.That(await PublicCoAuthors(article), Is.Empty);
        }

        private Task<ContributorArticleResponseModel> Save(HealthWikiContributor who, HealthArticle a, string content, DateTime? ifUpdatedAt = null, string? type = null) =>
            new SaveContributorArticleHandler(_context, new Application.Services.Implementations.HealthArticleService(_context, new RecordingNotifier()))
                .Handle(new SaveContributorArticleRequestModel { ContributorId = who.ContributorId, Slug = a.Slug, Title = a.Title, Content = content, IfUpdatedAt = ifUpdatedAt, Type = type }, Ct);

        [Test]
        public async Task A_co_author_who_accepted_can_edit_the_draft_but_not_before_accepting_and_not_its_type()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var draft = Article(author, status: "DRAFT");
            await Change(author, draft, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);

            Assert.That((await Save(other, draft, "Not yet.")).StatusCode, Is.EqualTo(404));
            await Answer(other, draft.Slug, accept: true);

            var saved = await Save(other, draft, "Rohan's paragraph.");
            Assert.That(saved.Success, Is.True, saved.Message);
            Assert.That(saved.Article!.MyRole, Is.EqualTo("COAUTHOR"));
            Assert.That(saved.Article.CanChangeSlug, Is.False);
            Assert.That(_context.HealthArticles.AsNoTracking().Single(x => x.Slug == draft.Slug).Content, Is.EqualTo("Rohan's paragraph."));
            Assert.That(_context.HealthArticles.AsNoTracking().Single(x => x.Slug == draft.Slug).AuthorContributorId, Is.EqualTo(author.ContributorId));
            Assert.That((await Save(other, draft, "x", type: "MEDICAL")).StatusCode, Is.EqualTo(403));

            // It is in the co-author's own list of drafts.
            var list = await new GetContributorArticlesHandler(_context).Handle(new GetContributorArticlesRequestModel { ContributorId = other.ContributorId }, Ct);
            Assert.That(list.Articles!.Drafts.Single().MyRole, Is.EqualTo("COAUTHOR"));
        }

        [Test]
        public async Task A_co_author_cannot_edit_a_live_article_or_send_the_draft_for_review()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var live = Article(author);
            var draft = Article(author, status: "DRAFT");
            foreach (var a in new[] { live, draft })
            {
                await Change(author, a, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);
                await Answer(other, a.Slug, accept: true);
            }

            Assert.That((await Save(other, live, "Changed.")).StatusCode, Is.EqualTo(404));
            var submit = await new SubmitContributorArticleHandler(_context, new RecordingNotifier())
                .Handle(new SubmitContributorArticleRequestModel { ContributorId = other.ContributorId, Slug = draft.Slug }, Ct);
            Assert.That(submit.Success, Is.False);
        }

        [Test]
        public async Task A_save_on_top_of_text_the_writer_has_not_seen_is_refused()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var draft = Article(author, status: "DRAFT");
            await Change(author, draft, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);
            await Answer(other, draft.Slug, accept: true);

            var first = await Save(author, draft, "Neha's version.");
            var seen = first.Article!.UpdatedAt;
            var second = await Save(other, draft, "Rohan's version.", ifUpdatedAt: seen);
            Assert.That(second.Success, Is.True, second.Message);

            // Neha still has the old version open and saves again.
            await Task.Delay(20);
            var stale = await Save(author, draft, "Neha, on top of the old text.", ifUpdatedAt: seen);
            Assert.That(stale.StatusCode, Is.EqualTo(409));
            Assert.That(_context.HealthArticles.AsNoTracking().Single(x => x.Slug == draft.Slug).Content, Is.EqualTo("Rohan's version."));

            // With the latest version in hand it goes through.
            Assert.That((await Save(author, draft, "Merged.", ifUpdatedAt: second.Article!.UpdatedAt)).Success, Is.True);
        }

        private Task<CoAuthorResponseModel> Comments(HealthWikiContributor who, HealthArticle a, string action = ArticleCommentsRequestModel.List, string? body = null, string? quote = null, Guid? id = null) =>
            new ArticleCommentsHandler(_context).Handle(new ArticleCommentsRequestModel { ContributorId = who.ContributorId, Slug = a.Slug, Action = action, Body = body, Quote = quote, CommentId = id }, Ct);

        [Test]
        public async Task The_reviewer_comments_on_a_sentence_and_the_author_marks_it_done()
        {
            var author = Person("Dr. Meera Nair", "INDEPENDENT_DOCTOR");
            var reviewer = Person("Dr. Imran Qureshi", "INDEPENDENT_DOCTOR");
            var stranger = Person("Someone Else");
            var a = Article(author, type: "MEDICAL", status: "IN_REVIEW", reviewer: reviewer.ContributorId);

            var added = await Comments(reviewer, a, ArticleCommentsRequestModel.Add, body: " Give the normal range here. ", quote: "blood   pressure\nis high");
            Assert.That(added.Success, Is.True, added.Message);
            var forAuthor = ((List<ArticleCommentInfo>)(await Comments(author, a)).Data!).Single();
            Assert.That(forAuthor.Quote, Is.EqualTo("blood pressure is high"));
            Assert.That(forAuthor.Body, Is.EqualTo("Give the normal range here."));
            Assert.That(forAuthor.ByName, Is.EqualTo("Dr. Imran Qureshi"));
            Assert.That(forAuthor.ByRole, Is.EqualTo("REVIEWER"));
            Assert.That(forAuthor.Mine, Is.False);

            var done = (List<ArticleCommentInfo>)(await Comments(author, a, ArticleCommentsRequestModel.Resolve, id: forAuthor.CommentId)).Data!;
            Assert.That(done.Single().Resolved, Is.True);

            Assert.That((await Comments(stranger, a)).StatusCode, Is.EqualTo(404));
            Assert.That((await Comments(stranger, a, ArticleCommentsRequestModel.Add, body: "Hello")).StatusCode, Is.EqualTo(404));
            Assert.That((await Comments(author, a, ArticleCommentsRequestModel.Add, body: "  ")).StatusCode, Is.EqualTo(400));
            Assert.That((await Comments(author, a, ArticleCommentsRequestModel.Add, body: new string('x', 2001))).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task A_co_author_takes_part_only_after_accepting_and_open_comments_come_first()
        {
            var author = Person("Neha Verma");
            var other = Person("Rohan Mehta");
            var a = Article(author, status: "DRAFT");
            await Change(author, a, ChangeCoAuthorsRequestModel.Invite, other.ContributorId);
            Assert.That((await Comments(other, a)).StatusCode, Is.EqualTo(404));
            await Answer(other, a.Slug, accept: true);

            await Comments(author, a, ArticleCommentsRequestModel.Add, body: "First");
            var first = ((List<ArticleCommentInfo>)(await Comments(author, a)).Data!).Single().CommentId;
            await Comments(other, a, ArticleCommentsRequestModel.Add, body: "Second");
            var list = (List<ArticleCommentInfo>)(await Comments(other, a, ArticleCommentsRequestModel.Resolve, id: first)).Data!;

            Assert.That(list.Select(c => c.Body), Is.EqualTo(new[] { "Second", "First" }));
            Assert.That(list[0].ByRole, Is.EqualTo("COAUTHOR"));
            Assert.That(list[0].Mine, Is.True);
        }

        [Test]
        public async Task An_article_takes_at_most_five_co_authors()
        {
            var author = Person("Neha Verma");
            var article = Article(author);
            for (var i = 0; i < 5; i++)
                Assert.That((await Change(author, article, ChangeCoAuthorsRequestModel.Invite, Person($"Person {i}").ContributorId)).Success, Is.True);
            Assert.That((await Change(author, article, ChangeCoAuthorsRequestModel.Invite, Person("One Too Many").ContributorId)).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task Search_finds_only_approved_people_by_name_and_never_the_person_searching()
        {
            var me = Person("Neha Verma");
            Person("Nehal Shah");
            Person("Neha Pending", status: "PENDING");
            Task<CoAuthorResponseModel> Search(string q) => new SearchContributorsHandler(_context).Handle(new SearchContributorsRequestModel { ContributorId = me.ContributorId, Query = q }, Ct);

            Assert.That(((List<CoAuthorPerson>)(await Search("Neh")).Data!).Select(p => p.Name), Is.EqualTo(new[] { "Nehal Shah" }));
            Assert.That((List<CoAuthorPerson>)(await Search("Ne")).Data!, Is.Empty);
            Assert.That(((List<CoAuthorPerson>)(await Search("Nehal")).Data!).Single().Line, Is.EqualTo("Engineer, Northfield"));
        }
    }
}
