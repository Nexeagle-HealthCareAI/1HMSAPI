using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Readers' comments: anyone posts with a name, they show at once, nothing is removed, and the article's people look after them.</summary>
    [TestFixture]
    public class HealthWikiReaderCommentTests
    {
        private AppDbContext _context = null!;
        private IConfiguration _config = null!;
        private HealthWikiContributor _author = null!;
        private HealthWikiContributor _doctor = null!;
        private HealthWikiContributor _stranger = null!;
        private HealthArticle _article = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "unit-test-secret-key-that-is-long-enough-0123456789",
                ["HealthWiki:BlockedWords"] = "miracle, guaranteed",
            }).Build();
            _author = Person("Asha Verma", HealthWikiContributor.TypeWriter);
            _doctor = Person("Dr. Meera Nair", HealthWikiContributor.TypeIndependentDoctor);
            _stranger = Person("Someone Else", HealthWikiContributor.TypeWriter);
            _article = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = "bp-basics", Type = HealthArticle.TypeMedical, Title = "Blood pressure basics", Content = "Text.",
                Status = HealthArticle.StatusPublished, PublishedAt = DateTime.UtcNow.AddDays(-2), AuthorContributorId = _author.ContributorId,
                ReviewerContributorId = _doctor.ContributorId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(_article);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown() { InMemoryDbContextFactory.Destroy(_context); _context.Dispose(); }

        private HealthWikiContributor Person(string name, string type)
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = type, FullName = name, Status = HealthWikiContributor.StatusVerified,
                Mobile = "9" + Random.Shared.Next(100000000, 999999999), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            return c;
        }

        private Task<ReaderCommentsResponseModel> Reader(string action, string visitor = "visitor-1", string? name = null, string? body = null, Guid? comment = null, string slug = "bp-basics") =>
            new ReaderCommentsHandler(_context, _config).Handle(new ReaderCommentsRequestModel { Action = action, Slug = slug, VisitorKey = visitor, Name = name, Body = body, CommentId = comment }, Ct);

        private Task<ReaderCommentsResponseModel> Post(string body, string visitor = "visitor-1", string name = "Ravi") => Reader(ReaderCommentsRequestModel.Add, visitor, name, body);

        private async Task<List<ReaderCommentInfo>> Shown() => (await Reader(ReaderCommentsRequestModel.List)).Data!.Comments;

        private Task<ReaderCommentsResponseModel> As(HealthWikiContributor who, string action = ModerateReaderCommentsRequestModel.List, Guid? comment = null, string? body = null, string? slug = null, bool off = false) =>
            new ModerateReaderCommentsHandler(_context).Handle(new ModerateReaderCommentsRequestModel { ContributorId = who.ContributorId, Action = action, CommentId = comment, Body = body, Slug = slug, Off = off }, Ct);

        [Test]
        public async Task AComment_ShowsAtOnce_WithTheNameGiven_AndKeepsNothingElseAboutTheReader()
        {
            var posted = await Post("  Very clear,   thank you.  ", name: "  Ravi   Kumar ");
            Assert.That((posted.Success, posted.Comment!.Held), Is.EqualTo((true, false)));

            var shown = (await Shown()).Single();
            Assert.That((shown.Name, shown.Body), Is.EqualTo(("Ravi Kumar", "Very clear, thank you.")));
            Assert.That(shown.ArticleSlug, Is.Null, "readers get no moderator fields");
            var row = _context.HealthArticleReaderComments.Single();
            Assert.That(row.VisitorKeyHash, Has.Length.EqualTo(64).And.Not.Contain("visitor-1"));
        }

        [TestCase("Visit www.cheap-pills.example for more")]
        [TestCase("see https://x.example/a")]
        [TestCase("buy at cheappills . com")]
        [TestCase("mail me ravi@example.org")]
        [TestCase("call 98765 43210 now")]
        public async Task AComment_WithAWebAddressEmailOrPhoneNumber_IsRefused(string body)
        {
            var res = await Post(body);
            Assert.That((res.StatusCode, res.Message), Is.EqualTo((400, ReaderCommentRules.NoContactDetails)));
            Assert.That(_context.HealthArticleReaderComments.Any(), Is.False);
        }

        [Test]
        public async Task AReadingOrADose_IsNotMistakenForAPhoneNumber()
        {
            Assert.That((await Post("My reading was 140/90 between 2020-2025, and I take 500 mg twice a day.")).Success, Is.True);
        }

        [Test]
        public async Task TheWordsCheck_HoldsAComment_UntilOneOfTheArticlesPeopleAllowsIt()
        {
            var held = await Post("This doctor is a FRAUD.");
            Assert.That((held.Success, held.Comment!.Held), Is.EqualTo((true, true)));
            Assert.That(held.Message, Does.Contain("once it has been checked"));
            Assert.That((await Post("A guaranteed cure!", "visitor-2")).Comment!.Held, Is.True, "words from configuration count too");
            Assert.That(await Shown(), Is.Empty);

            var list = (await As(_doctor)).Data!;
            Assert.That((list.Waiting, list.Comments.Count, list.Comments[0].Held, list.Comments[0].ArticleSlug), Is.EqualTo((2, 2, true, "bp-basics")));
            var id = _context.HealthArticleReaderComments.Single(c => c.Body.Contains("FRAUD")).CommentId;
            Assert.That((await As(_stranger, ModerateReaderCommentsRequestModel.Allow, id)).StatusCode, Is.EqualTo(404), "not one of the article's people");
            Assert.That((await As(_doctor, ModerateReaderCommentsRequestModel.Reply, id, "Sorry to hear that.")).StatusCode, Is.EqualTo(409));

            Assert.That((await As(_doctor, ModerateReaderCommentsRequestModel.Allow, id)).Comment!.Held, Is.False);
            Assert.That((await Shown()).Single().Body, Is.EqualTo("This doctor is a FRAUD."));
            Assert.That(_context.HealthArticleReaderComments.Single(c => c.CommentId == id).AllowedBy, Is.EqualTo("Dr. Meera Nair"));
        }

        [Test]
        public async Task OneVisitor_IsSlowedDown_AndAPressTwiceIsOneComment()
        {
            Assert.That((await Post("First thought.")).Success, Is.True);
            Assert.That((await Post("First thought.")).Success, Is.True, "the same words again are the same comment");
            Assert.That(_context.HealthArticleReaderComments.Count(), Is.EqualTo(1));
            Assert.That((await Post("Second thought.")).StatusCode, Is.EqualTo(429), "one a minute");
            Assert.That((await Post("Another reader.", "visitor-2")).Success, Is.True);

            foreach (var c in _context.HealthArticleReaderComments) c.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
            for (var i = 0; i < ReaderCommentRules.MaxPerHour - 1; i++)
                _context.HealthArticleReaderComments.Add(new HealthArticleReaderComment { CommentId = Guid.NewGuid(), ArticleId = _article.ArticleId, AuthorName = "Ravi", Body = "Older " + i, CreatedAt = DateTime.UtcNow.AddMinutes(-10 - i), VisitorKeyHash = _context.HealthArticleReaderComments.Local.First(c => c.Body == "First thought.").VisitorKeyHash });
            await _context.SaveChangesAsync();
            Assert.That((await Post("One too many.")).StatusCode, Is.EqualTo(429), "five an hour");
        }

        [Test]
        public async Task AReport_CountsOncePerReader_AndPutsTheCommentInFrontOfTheArticlesPeople_WhoCannotRemoveIt()
        {
            var id = (await Post("Is this right for children?")).Comment!.Id;
            Assert.That((await Reader(ReaderCommentsRequestModel.Report, "visitor-2", comment: id)).Success, Is.True);
            Assert.That((await Reader(ReaderCommentsRequestModel.Report, "visitor-2", comment: id)).Success, Is.True);
            Assert.That((await Reader(ReaderCommentsRequestModel.Report, "visitor-3", comment: id)).Success, Is.True);
            Assert.That((await Reader(ReaderCommentsRequestModel.Report, "visitor-3", comment: Guid.NewGuid())).StatusCode, Is.EqualTo(404));

            var list = (await As(_author)).Data!;
            Assert.That((list.Waiting, list.Comments.Single().NewReports), Is.EqualTo((1, 2)));
            Assert.That((await Shown()).Single().Id, Is.EqualTo(id), "a reported comment stays where it is");

            await As(_author, ModerateReaderCommentsRequestModel.Seen, id);
            list = (await As(_author)).Data!;
            Assert.That((list.Waiting, list.Comments.Single().NewReports), Is.EqualTo((0, 0)));
            Assert.That((await As(_author, "REMOVE", id)).StatusCode, Is.EqualTo(400), "there is no way to remove a comment");
            Assert.That((await Shown()).Single().Id, Is.EqualTo(id));
        }

        [Test]
        public async Task TheArticlesPeople_Reply_AndReadersSeeWhoTheyAre()
        {
            var id = (await Post("Is this right for children?")).Comment!.Id;
            Assert.That((await As(_stranger, ModerateReaderCommentsRequestModel.Reply, id, "Yes.")).StatusCode, Is.EqualTo(404));
            Assert.That((await As(_doctor, ModerateReaderCommentsRequestModel.Reply, id, "x")).StatusCode, Is.EqualTo(400));
            await As(_doctor, ModerateReaderCommentsRequestModel.Reply, id, "Please ask your child's doctor; doses differ.");
            await As(_author, ModerateReaderCommentsRequestModel.Reply, id, "We will add a section on children.");

            var replies = (await Shown()).Single().Replies;
            Assert.That(replies.Select(r => (r.Name, r.Role)), Is.EqualTo(new[] { ("Dr. Meera Nair", "REVIEWER"), ("Asha Verma", "AUTHOR") }));
            Assert.That((await As(_stranger)).Data!.Comments, Is.Empty, "someone else sees none of it in their list");
        }

        [Test]
        public async Task OnlyTheAuthor_SwitchesCommentsOff_WhichStopsNewOnesAndKeepsTheOld()
        {
            await Post("Before the switch.");
            Assert.That((await As(_doctor, ModerateReaderCommentsRequestModel.Switch, slug: "bp-basics", off: true)).StatusCode, Is.EqualTo(404));
            Assert.That((await As(_author, ModerateReaderCommentsRequestModel.Switch, slug: "bp-basics", off: true)).Data!.Open, Is.False);

            Assert.That((await Post("After the switch.", "visitor-2")).StatusCode, Is.EqualTo(403));
            var list = (await Reader(ReaderCommentsRequestModel.List)).Data!;
            Assert.That((list.Open, list.Comments.Single().Body), Is.EqualTo((false, "Before the switch.")));
        }

        [Test]
        public async Task AnArticleThatIsNotLive_TakesNoComments()
        {
            _article.ScheduledFor = DateTime.UtcNow.AddDays(1);
            await _context.SaveChangesAsync();
            Assert.That((await Post("Too early.")).StatusCode, Is.EqualTo(404));
            Assert.That((await Reader(ReaderCommentsRequestModel.List, slug: "no-such")).StatusCode, Is.EqualTo(404));
        }

        [TestCase(null), TestCase("R"), TestCase("call 9876543210"), TestCase("<b>Ravi</b>")]
        public async Task AName_IsNeeded_AndIsNotAPlaceForContactDetails(string? name)
        {
            Assert.That((await Reader(ReaderCommentsRequestModel.Add, name: name, body: "A fair comment.")).StatusCode, Is.EqualTo(400));
        }

        private Task<ReaderCommentsResponseModel> Team(string action = TeamReaderCommentsRequestModel.List, Guid? comment = null, string? reason = null, string? filter = null) =>
            new TeamReaderCommentsHandler(_context).Handle(new TeamReaderCommentsRequestModel { Action = action, CommentId = comment, Reason = reason, Filter = filter, ActorName = "Priya (CMS)" }, Ct);

        [Test]
        public async Task TheTeam_TakesACommentDown_WithAReason_KeepsTheRecord_AndCanPutItBack()
        {
            var id = (await Post("He treated my neighbour Sunil for TB at home.")).Comment!.Id;
            await As(_doctor, ModerateReaderCommentsRequestModel.Reply, id, "Please do not share other people's details.");

            Assert.That((await Team(TeamReaderCommentsRequestModel.TakeDown, id, " ")).StatusCode, Is.EqualTo(400), "a reason is needed");
            var down = await Team(TeamReaderCommentsRequestModel.TakeDown, id, "Names another person's illness.");
            Assert.That((down.Comment!.TakenDown, down.Comment.TakenDownBy, down.Comment.TakenDownReason), Is.EqualTo((true, "Priya (CMS)", "Names another person's illness.")));

            Assert.That(await Shown(), Is.Empty, "readers see neither the comment nor the reply under it");
            Assert.That((await Reader(ReaderCommentsRequestModel.Report, "visitor-2", comment: id)).StatusCode, Is.EqualTo(404));
            Assert.That(_context.HealthArticleReaderComments.Count(), Is.EqualTo(2), "nothing is deleted");
            Assert.That(_context.HealthWikiAudits.Any(a => a.Action == "READER_COMMENT_TAKEN_DOWN"), Is.True);

            var mine = (await As(_author)).Data!;
            Assert.That((mine.Waiting, mine.Comments.Single().TakenDown, mine.Comments.Single().TakenDownReason), Is.EqualTo((0, true, "Names another person's illness.")));
            Assert.That((await As(_author, ModerateReaderCommentsRequestModel.Reply, id, "A late reply.")).StatusCode, Is.EqualTo(409));
            Assert.That((await Team(filter: "taken-down")).Data!.Comments.Single().Id, Is.EqualTo(id));

            await Team(TeamReaderCommentsRequestModel.PutBack, id);
            Assert.That((await Shown()).Single().Replies, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task TheTeam_SeesWhatIsWaitingOnEveryArticle_AllowsAHeldComment_AndTakesDownOneReply()
        {
            var held = (await Post("This is a scam.")).Comment!.Id;
            var fine = (await Post("Helpful, thanks.", "visitor-2")).Comment!.Id;
            await Reader(ReaderCommentsRequestModel.Report, "visitor-3", comment: fine);
            await Post("Nothing to see.", "visitor-4");

            var waiting = (await Team()).Data!;
            Assert.That((waiting.Waiting, waiting.Comments.Select(c => c.Id)), Is.EqualTo((2, new[] { held, fine })), "held first, then reported; the rest is under All");
            Assert.That((await Team(filter: "all")).Data!.Comments, Has.Count.EqualTo(3));

            await Team(TeamReaderCommentsRequestModel.Allow, held);
            await Team(TeamReaderCommentsRequestModel.Seen, fine);
            Assert.That((await Team()).Data!.Waiting, Is.EqualTo(0));
            Assert.That(_context.HealthArticleReaderComments.Single(c => c.CommentId == held).AllowedBy, Is.EqualTo("Priya (CMS)"));

            await As(_author, ModerateReaderCommentsRequestModel.Reply, fine, "Buy my book instead.");
            var reply = _context.HealthArticleReaderComments.Single(c => c.ParentCommentId == fine).CommentId;
            var res = await Team(TeamReaderCommentsRequestModel.TakeDown, reply, "Advertising.");
            Assert.That((res.Comment!.Id, res.Comment.TakenDown, res.Comment.Replies.Single().TakenDown), Is.EqualTo((fine, false, true)), "answers the whole comment");
            var shown = (await Shown()).Single(c => c.Id == fine);
            Assert.That(shown.Replies, Is.Empty, "the comment stays, the reply is gone for readers");
            Assert.That((await Team(filter: "taken-down")).Data!.Comments.Single().Id, Is.EqualTo(fine));
            Assert.That((await Team("NONSENSE", fine)).StatusCode, Is.EqualTo(400));
        }
    }
}
