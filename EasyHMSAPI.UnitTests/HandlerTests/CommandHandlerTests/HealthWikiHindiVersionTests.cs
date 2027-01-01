using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>The Hindi version of an article: a machine draft a person checks, the same approval as the English, and a note when the English moves on.</summary>
    [TestFixture]
    public class HealthWikiHindiVersionTests
    {
        private sealed class FakeTranslator : IHealthWikiTranslator
        {
            public bool Fails { get; set; }
            public int Calls { get; private set; }
            public Task<string?> ToHindiAsync(string text, bool markdown, CancellationToken ct)
            {
                Calls++;
                return Task.FromResult<string?>(Fails ? null : "हिंदी: " + text);
            }
        }

        private AppDbContext _context = null!;
        private FakeTranslator _translator = null!;
        private HealthWikiContributor _writer = null!;
        private HealthWikiContributor _doctor = null!;
        private HealthWikiContributor _friend = null!;
        private HealthArticle _medical = null!;
        private HealthArticle _sector = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _translator = new FakeTranslator();
            _writer = Person("Asha Verma", HealthWikiContributor.TypeWriter);
            _doctor = Person("Dr. Meera Nair", HealthWikiContributor.TypeIndependentDoctor);
            _friend = Person("Rohan Das", HealthWikiContributor.TypeWriter);
            _medical = Article("bp-basics", HealthArticle.TypeMedical, _writer, _doctor);
            _sector = Article("abdm-explained", HealthArticle.TypeSectorUpdate, _writer, null);
            _context.HealthArticleCoAuthors.Add(new HealthArticleCoAuthor { ArticleId = _medical.ArticleId, ContributorId = _friend.ContributorId, Status = HealthArticleCoAuthor.StatusAccepted, InvitedAt = DateTime.UtcNow });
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

        private HealthArticle Article(string slug, string type, HealthWikiContributor author, HealthWikiContributor? reviewer, string status = HealthArticle.StatusPublished)
        {
            var a = new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = slug, Type = type, Title = "Title of " + slug, Description = "About it.", Content = "## Heading\n\nText.",
                Status = status, PublishedAt = DateTime.UtcNow.AddDays(-3), AuthorContributorId = author.ContributorId, ReviewerContributorId = reviewer?.ContributorId,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthArticles.Add(a);
            return a;
        }

        private Task<HindiVersionResponseModel> As(HealthWikiContributor who, string action, string slug = "bp-basics", string? title = null, string? content = null, bool replace = false, bool approve = false, string? note = null) =>
            new HindiVersionHandler(_context, _translator).Handle(new HindiVersionRequestModel
            { ContributorId = who.ContributorId, Action = action, Slug = slug, Title = title, Content = content, Replace = replace, Approve = approve, Note = note }, Ct);

        private async Task<EasyHMSAPI.Application.ResponseModels.QueryResponseModels.PublicArticleHindi?> PublicHindi(string slug) =>
            (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel { PageSize = 100 }, Ct)).Articles.Single(a => a.Id == slug).Hindi;

        [Test]
        public async Task AMachineDraft_FillsTheWorkingCopy_AndReadersSeeNothingUntilAPersonPublishesIt()
        {
            var start = (await As(_writer, HindiVersionRequestModel.Get)).Data!;
            Assert.That((start.Status, start.Hindi, start.CanEdit, start.PublishesDirectly, start.ReviewerName), Is.EqualTo(("NONE", (HindiVersionText?)null, true, false, "Dr. Meera Nair")));

            var drafted = (await As(_writer, HindiVersionRequestModel.MachineDraft)).Data!;
            Assert.That((drafted.Status, drafted.MachineDrafted, drafted.Live, drafted.Hindi!.Title), Is.EqualTo(("DRAFT", true, false, "हिंदी: Title of bp-basics")));
            Assert.That(drafted.Hindi.Content, Does.StartWith("हिंदी: ## Heading"));
            Assert.That(await PublicHindi("bp-basics"), Is.Null);

            Assert.That((await As(_writer, HindiVersionRequestModel.MachineDraft)).StatusCode, Is.EqualTo(409), "it would write over the text");
            Assert.That((await As(_writer, HindiVersionRequestModel.MachineDraft, replace: true)).StatusCode, Is.EqualTo(429), "not again so soon");
        }

        [Test]
        public async Task WhenTheDraftCannotBeMade_ItSaysSo_AndNothingIsSaved()
        {
            _translator.Fails = true;
            var res = await As(_writer, HindiVersionRequestModel.MachineDraft);
            Assert.That(res.StatusCode, Is.EqualTo(503));
            Assert.That(_context.HealthArticleTranslations.Any(), Is.False, "never the English dressed up as Hindi");
        }

        [Test]
        public async Task AMedicalArticle_GoesToItsReviewingDoctor_WhoApprovesOrSendsItBack()
        {
            await As(_friend, HindiVersionRequestModel.Save, title: "ब्लड प्रेशर", content: "सरल जानकारी।");
            Assert.That((await As(_friend, HindiVersionRequestModel.Submit)).StatusCode, Is.EqualTo(403), "a co-author writes, the author sends");
            Assert.That((await As(_doctor, HindiVersionRequestModel.Save, title: "x", content: "y")).StatusCode, Is.EqualTo(403));

            var sent = (await As(_writer, HindiVersionRequestModel.Submit)).Data!;
            Assert.That((sent.Status, sent.Live, sent.CanEdit), Is.EqualTo(("IN_REVIEW", false, false)));
            Assert.That((await As(_writer, HindiVersionRequestModel.Save, title: "बदलाव", content: "नया।")).StatusCode, Is.EqualTo(409));
            Assert.That((await As(_doctor, HindiVersionRequestModel.Waiting)).Waiting!.Single().Slug, Is.EqualTo("bp-basics"));
            Assert.That((await As(_writer, HindiVersionRequestModel.Review, approve: true)).StatusCode, Is.EqualTo(403));

            Assert.That((await As(_doctor, HindiVersionRequestModel.Review, note: " ")).StatusCode, Is.EqualTo(400), "sending back needs a note");
            var back = (await As(_doctor, HindiVersionRequestModel.Review, note: "दवा का नाम गलत है।")).Data!;
            Assert.That((back.Status, back.ReviewerNote), Is.EqualTo(("DRAFT", "दवा का नाम गलत है।")));

            await As(_writer, HindiVersionRequestModel.Save, title: "ब्लड प्रेशर", content: "सही जानकारी।");
            await As(_writer, HindiVersionRequestModel.Submit);
            var live = (await As(_doctor, HindiVersionRequestModel.Review, approve: true)).Data!;
            Assert.That((live.Status, live.Live, live.OutOfDate), Is.EqualTo(("PUBLISHED", true, false)));
            var shown = (await PublicHindi("bp-basics"))!;
            Assert.That((shown.Title, shown.Content, shown.OutOfDate), Is.EqualTo(("ब्लड प्रेशर", "सही जानकारी।", false)));
            Assert.That((await As(_doctor, HindiVersionRequestModel.Waiting)).Waiting, Is.Empty);
        }

        [Test]
        public async Task ASectorUpdate_IsPublishedByItsAuthor_AndMustHaveHindiInIt()
        {
            Assert.That((await As(_writer, HindiVersionRequestModel.Get, "abdm-explained")).Data!.PublishesDirectly, Is.True);
            await As(_writer, HindiVersionRequestModel.Save, "abdm-explained", title: "ABDM", content: "Still English.");
            Assert.That((await As(_writer, HindiVersionRequestModel.Submit, "abdm-explained")).StatusCode, Is.EqualTo(400));
            await As(_writer, HindiVersionRequestModel.Save, "abdm-explained", title: "एबीडीएम क्या है", content: "सरल शब्दों में।");
            var live = (await As(_writer, HindiVersionRequestModel.Submit, "abdm-explained")).Data!;
            Assert.That((live.Status, live.Live), Is.EqualTo(("PUBLISHED", true)));
            Assert.That((await PublicHindi("abdm-explained"))!.Title, Is.EqualTo("एबीडीएम क्या है"));
        }

        [Test]
        public async Task TheLiveVersion_StaysUpWhileANewOneIsWritten_AndIsMarkedOutOfDateWhenTheEnglishChanges()
        {
            await As(_writer, HindiVersionRequestModel.Save, "abdm-explained", title: "पहला", content: "पहला पाठ।");
            await As(_writer, HindiVersionRequestModel.Submit, "abdm-explained");

            var editing = (await As(_writer, HindiVersionRequestModel.Save, "abdm-explained", title: "दूसरा", content: "दूसरा पाठ।")).Data!;
            Assert.That((editing.Status, editing.Live), Is.EqualTo(("DRAFT", true)));
            Assert.That((await PublicHindi("abdm-explained"))!.Title, Is.EqualTo("पहला"), "readers keep the approved one");

            _sector.Content = "## Heading\n\nText, now with a correction.";
            await _context.SaveChangesAsync();
            Assert.That((await PublicHindi("abdm-explained"))!.OutOfDate, Is.True);
            Assert.That((await As(_writer, HindiVersionRequestModel.Get, "abdm-explained")).Data!.OutOfDate, Is.True);

            await As(_writer, HindiVersionRequestModel.Submit, "abdm-explained");
            var shown = (await PublicHindi("abdm-explained"))!;
            Assert.That((shown.Title, shown.OutOfDate), Is.EqualTo(("दूसरा", false)), "publishing again confirms it against the English as it now stands");
        }

        [Test]
        public async Task OnlyTheArticlesPeople_AndOnlyOnceItIsPublished()
        {
            var stranger = Person("Someone Else", HealthWikiContributor.TypeWriter);
            Article("still-a-draft", HealthArticle.TypeSectorUpdate, _writer, null, HealthArticle.StatusDraft);
            await _context.SaveChangesAsync();
            Assert.That((await As(stranger, HindiVersionRequestModel.Get)).StatusCode, Is.EqualTo(404));
            Assert.That((await As(_writer, HindiVersionRequestModel.Get, "still-a-draft")).StatusCode, Is.EqualTo(404));
            Assert.That((await As(_doctor, HindiVersionRequestModel.Get)).Data!.CanEdit, Is.False, "the reviewing doctor reads, and reviews when asked");
        }

        private HealthArticle TeamWritten(string slug, string type, HealthWikiContributor? reviewer)
        {
            var a = Article(slug, type, _writer, reviewer);
            a.AuthorContributorId = null;
            _context.SaveChanges();
            return a;
        }

        private Task<HindiVersionResponseModel> Team(string action, string slug, string? title = null, string? content = null, bool replace = false, string? reason = null) =>
            new TeamHindiVersionHandler(_context, _translator).Handle(new TeamHindiVersionRequestModel
            { Action = action, Slug = slug, ActorName = "Priya (CMS)", Title = title, Content = content, Replace = replace, Reason = reason }, Ct);

        [Test]
        public async Task AnArticleTheTeamWrote_HasItsHindiWrittenAndPublishedByTheDoctorWhoReviewedIt()
        {
            TeamWritten("kidney-stones", HealthArticle.TypeMedical, _doctor);
            var start = (await As(_doctor, HindiVersionRequestModel.Get, "kidney-stones")).Data!;
            Assert.That((start.CanEdit, start.PublishesDirectly, start.CanSubmit), Is.EqualTo((true, true, false)), "nobody else can write it");

            var drafted = (await As(_doctor, HindiVersionRequestModel.MachineDraft, "kidney-stones")).Data!;
            Assert.That((drafted.Status, drafted.CanSubmit), Is.EqualTo(("DRAFT", true)));
            var live = (await As(_doctor, HindiVersionRequestModel.Submit, "kidney-stones")).Data!;
            Assert.That((live.Status, live.Live, live.ApprovedByName), Is.EqualTo(("PUBLISHED", true, "Dr. Meera Nair")));
            Assert.That(await PublicHindi("kidney-stones"), Is.Not.Null);
            Assert.That((await As(_writer, HindiVersionRequestModel.Get, "kidney-stones")).StatusCode, Is.EqualTo(404), "still only the article's people");
        }

        [Test]
        public async Task TheTeam_WritesAMedicalArticlesHindi_AndItsDoctorCorrectsAndPublishesIt()
        {
            TeamWritten("kidney-stones", HealthArticle.TypeMedical, _doctor);
            var start = (await Team(TeamHindiVersionRequestModel.Get, "kidney-stones")).Data!;
            Assert.That((start.Status, start.CanEdit, start.PublishesDirectly, start.ReviewerName), Is.EqualTo(("NONE", true, false, "Dr. Meera Nair")));

            await Team(TeamHindiVersionRequestModel.MachineDraft, "kidney-stones");
            Assert.That((await Team(TeamHindiVersionRequestModel.Save, "kidney-stones", title: "गुर्दे की पथरी", content: "सरल जानकारी।")).Data!.CanSubmit, Is.True);
            var sent = (await Team(TeamHindiVersionRequestModel.Submit, "kidney-stones")).Data!;
            Assert.That((sent.Status, sent.Live, sent.CanEdit), Is.EqualTo(("IN_REVIEW", false, false)), "a medical article's Hindi is never put live by the team");
            Assert.That((await Team(TeamHindiVersionRequestModel.Save, "kidney-stones", title: "x", content: "y")).StatusCode, Is.EqualTo(409));
            Assert.That(await PublicHindi("kidney-stones"), Is.Null);

            Assert.That((await As(_doctor, HindiVersionRequestModel.Waiting)).Waiting!.Single().Slug, Is.EqualTo("kidney-stones"));
            var mine = (await As(_doctor, HindiVersionRequestModel.Get, "kidney-stones")).Data!;
            Assert.That((mine.CanReview, mine.CanEdit, mine.CanSubmit), Is.EqualTo((true, true, true)), "the doctor may approve it as it is, or correct it first");
            await As(_doctor, HindiVersionRequestModel.Save, "kidney-stones", title: "गुर्दे की पथरी", content: "सही जानकारी।");
            var live = (await As(_doctor, HindiVersionRequestModel.Submit, "kidney-stones")).Data!;
            Assert.That((live.Status, live.Live), Is.EqualTo(("PUBLISHED", true)));
            Assert.That((await PublicHindi("kidney-stones"))!.Content, Is.EqualTo("सही जानकारी।"));
        }

        [Test]
        public async Task TheTeam_PublishesASectorUpdatesHindiItself_AndCannotWhenAMedicalArticleHasNoDoctor()
        {
            TeamWritten("abha-news", HealthArticle.TypeSectorUpdate, null);
            await Team(TeamHindiVersionRequestModel.Save, "abha-news", title: "आभा", content: "English only for now.");
            Assert.That((await Team(TeamHindiVersionRequestModel.Submit, "abha-news")).StatusCode, Is.EqualTo(400));
            await Team(TeamHindiVersionRequestModel.Save, "abha-news", title: "आभा", content: "नई जानकारी।");
            var live = (await Team(TeamHindiVersionRequestModel.Submit, "abha-news")).Data!;
            Assert.That((live.Status, live.Live, live.ApprovedByName, live.CanTakeDown), Is.EqualTo(("PUBLISHED", true, "Priya (CMS)", true)));

            TeamWritten("no-doctor", HealthArticle.TypeMedical, null);
            await Team(TeamHindiVersionRequestModel.Save, "no-doctor", title: "शीर्षक", content: "पाठ।");
            var stuck = await Team(TeamHindiVersionRequestModel.Submit, "no-doctor");
            Assert.That(stuck.StatusCode, Is.EqualTo(409));
            Assert.That(_context.HealthArticleTranslations.Single(t => t.Title == "शीर्षक").Status, Is.EqualTo("DRAFT"), "the text is kept");
        }

        [Test]
        public async Task TheTeam_TakesALiveHindiVersionDown_WithAReason_AndTheTextIsKeptToCorrect()
        {
            await As(_writer, HindiVersionRequestModel.Save, "abdm-explained", title: "एबीडीएम", content: "गलत पाठ।");
            await As(_writer, HindiVersionRequestModel.Submit, "abdm-explained");
            Assert.That((await Team(TeamHindiVersionRequestModel.TakeDown, "abdm-explained", reason: " ")).StatusCode, Is.EqualTo(400));

            var down = (await Team(TeamHindiVersionRequestModel.TakeDown, "abdm-explained", reason: "दवा की खुराक गलत लिखी है")).Data!;
            Assert.That((down.Status, down.Live, down.CanTakeDown, down.Hindi!.Content), Is.EqualTo(("DRAFT", false, false, "गलत पाठ।")));
            Assert.That(await PublicHindi("abdm-explained"), Is.Null, "readers are back on the English");
            Assert.That((await Team(TeamHindiVersionRequestModel.TakeDown, "abdm-explained", reason: "again")).StatusCode, Is.EqualTo(409));

            var author = (await As(_writer, HindiVersionRequestModel.Get, "abdm-explained")).Data!;
            Assert.That(author.ReviewerNote, Does.Contain("दवा की खुराक गलत लिखी है"), "the author sees why");
            Assert.That(_context.HealthWikiAudits.Any(a => a.Action == "HINDI_TAKEN_DOWN" && a.ActorName == "Priya (CMS)"), Is.True);
        }

        [Test]
        public async Task TheText_IsTranslatedWithTheTitlesWords_AndTheInstructionsAskForOneTermAndLakhs()
        {
            var seen = new System.Collections.Generic.List<string?>();
            var translator = new TitleAwareTranslator(seen);
            var draft = await HindiVersionSteps.MachineDraftAsync(translator, _medical, Ct);
            Assert.That(draft!.Title, Is.EqualTo("शीर्षक"));
            Assert.That(seen, Is.EqualTo(new string?[] { null, "शीर्षक", "शीर्षक" }), "the summary and the text are told how the title was put");

            var rules = GroqHealthWikiTranslator.Instructions(true, "गुर्दे की पथरी");
            Assert.That(rules, Does.Contain("use that same word every time").And.Contain("2 million = 20 लाख").And.Contain("Never write मिलियन").And.Contain("«गुर्दे की पथरी»").And.Contain("Markdown"));
            Assert.That(GroqHealthWikiTranslator.Instructions(false, null), Does.Not.Contain("«").And.Not.Contain("Markdown"));
        }

        private sealed class TitleAwareTranslator : IHealthWikiTranslator
        {
            private readonly System.Collections.Generic.List<string?> _seen;
            public TitleAwareTranslator(System.Collections.Generic.List<string?> seen) => _seen = seen;
            public Task<string?> ToHindiAsync(string text, bool markdown, CancellationToken ct) => ToHindiAsync(text, markdown, null, ct);
            public Task<string?> ToHindiAsync(string text, bool markdown, string? titleInHindi, CancellationToken ct)
            {
                _seen.Add(titleInHindi);
                return Task.FromResult<string?>(titleInHindi == null ? "शीर्षक" : "पाठ");
            }
        }

        private sealed class Answers : System.Net.Http.HttpMessageHandler
        {
            private readonly System.Collections.Generic.Queue<(string Text, string Finish)> _answers;
            public int Calls;
            public string? LastBody;
            public Answers(params (string Text, string Finish)[] answers) => _answers = new(answers);
            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                LastBody = await request.Content!.ReadAsStringAsync(ct);
                var (text, finish) = _answers.Count > 1 ? _answers.Dequeue() : _answers.Peek();
                var json = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new { content = text } } } });
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(json) };
            }
        }

        private static GroqHealthWikiTranslator Groq(Answers answers) => new(
            new System.Net.Http.HttpClient(answers) { BaseAddress = new Uri("https://translate.example.org/") },
            Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(new Microsoft.Extensions.Configuration.ConfigurationBuilder(), new System.Collections.Generic.Dictionary<string, string> { ["Groq:ApiKey"] = "gsk_test_key" }).Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GroqHealthWikiTranslator>.Instance);

        private const string English = "### Why stones form\n\n- Too little water and too much salt in the food.\n- Read [the study](https://example.org/study) for more.";
        private const string Whole = "### पथरी क्यों बनती है\n\n- बहुत कम पानी और खाने में बहुत अधिक नमक।\n- अधिक जानकारी के लिए [यह अध्ययन](https://example.org/study) पढ़ें।";

        [Test]
        public async Task AnAnswerCutShort_OrWithALinkLost_IsNeverUsed_AndIsAskedForOnceMore()
        {
            var cut = new Answers(("### पथरी क्यों बनती है\n\n- बहुत कम पानी और खाने में", "length"));
            Assert.That(await Groq(cut).ToHindiAsync(English, true, Ct), Is.Null, "half an article is not a draft");
            Assert.That(cut.Calls, Is.EqualTo(2));
            Assert.That(cut.LastBody, Does.Contain("\"max_completion_tokens\":8000"));

            var lostLink = new Answers(("### पथरी क्यों बनती है\n\n- बहुत कम पानी और खाने में बहुत अधिक नमक।\n- अधिक जानकारी के लिए यह अध्ययन पढ़ें।", "stop"));
            Assert.That(await Groq(lostLink).ToHindiAsync(English, true, Ct), Is.Null);

            var secondTime = new Answers(("### पथरी क्यों बनती है", "length"), (Whole, "stop"));
            Assert.That(await Groq(secondTime).ToHindiAsync(English, true, Ct), Is.EqualTo(Whole), "the second try is good");
            Assert.That(await Groq(new Answers((Whole, "stop"))).ToHindiAsync(English, true, Ct), Is.EqualTo(Whole));
        }

        [Test]
        public void SameShape_CountsHeadingsListLinesAndAddresses()
        {
            Assert.That(GroqHealthWikiTranslator.SameShape(English, Whole), Is.True);
            Assert.That(GroqHealthWikiTranslator.SameShape(English, Whole.Replace("https://example.org/study", "https://example.org/stud")), Is.False, "an address cut short");
            Assert.That(GroqHealthWikiTranslator.SameShape(English, Whole.Replace("### ", "")), Is.False);
            Assert.That(GroqHealthWikiTranslator.SameShape("Plain words.", "सादे शब्द।"), Is.True);
        }

        [Test]
        public void LongMarkdown_IsCutAtBlankLines_IntoPiecesThatFit()
        {
            var text = string.Join("\n\n", Enumerable.Range(0, 30).Select(i => $"Paragraph {i} " + new string('x', 180)));
            var pieces = HealthArticleTranslations.Pieces(text, 1000);
            Assert.That(pieces.All(p => p.Length <= 1000), Is.True);
            Assert.That(string.Join("\n\n", pieces), Is.EqualTo(text));
        }
    }
}
