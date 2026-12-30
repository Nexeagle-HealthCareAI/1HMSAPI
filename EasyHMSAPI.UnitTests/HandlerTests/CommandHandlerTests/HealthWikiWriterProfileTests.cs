using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>The writer's public profile: the bio and links a contributor saves, and what readers are shown of them.</summary>
    [TestFixture]
    public class HealthWikiWriterProfileTests
    {
        private AppDbContext _context = null!;
        private CancellationToken Ct => CancellationToken.None;
        private long _mobileSeed = 9000000500;

        [SetUp]
        public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private HealthWikiContributor Person(string type = "WRITER", string status = "VERIFIED", string name = "Neha Verma")
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = type, FullName = name, Mobile = (_mobileSeed++).ToString(), Status = status,
                RoleTitle = "Product engineer", Organisation = "Northfield Health Systems", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            _context.SaveChanges();
            return c;
        }

        private void Publish(HealthWikiContributor author, string slug = "off-paper-in-30-days", string type = "SECTOR_UPDATE")
        {
            _context.HealthArticles.Add(new HealthArticle
            {
                ArticleId = Guid.NewGuid(), Slug = slug, Title = "Off paper in 30 days", Content = "Text.", Type = type, Status = HealthArticle.StatusPublished,
                AuthorContributorId = author.ContributorId, PublishedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            _context.SaveChanges();
        }

        private Task<Application.ResponseModels.CommandResponseModels.RegisterContributorResponseModel> Save(UpdateContributorProfileRequestModel r) =>
            new UpdateContributorProfileHandler(_context).Handle(r, Ct);

        [Test]
        public void An_ORCID_iD_is_accepted_bare_or_as_its_address_and_refused_when_the_check_digit_is_wrong()
        {
            Assert.That(ContributorPortalRules.NormalizeOrcid("0000-0002-1825-0097"), Is.EqualTo("0000-0002-1825-0097"));
            Assert.That(ContributorPortalRules.NormalizeOrcid(" https://orcid.org/0000-0002-1694-233x/ "), Is.EqualTo("0000-0002-1694-233X"));
            Assert.That(ContributorPortalRules.NormalizeOrcid("0000-0002-1825-0098"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeOrcid("0000000218250097"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeOrcid(""), Is.Null);
        }

        [Test]
        public void A_profile_link_must_be_https_and_on_the_site_it_names()
        {
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("www.linkedin.com/in/neha-verma", "linkedin.com"), Is.EqualTo("https://www.linkedin.com/in/neha-verma"));
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("https://in.linkedin.com/in/neha-verma", "linkedin.com"), Is.Not.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("https://notlinkedin.com/in/neha", "linkedin.com"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("https://linkedin.com.evil.example/in/neha", "linkedin.com"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("http://www.linkedin.com/in/neha", "linkedin.com"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("javascript:alert(1)"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("https://user:pw@example.com/"), Is.Null);
            Assert.That(ContributorPortalRules.NormalizeProfileUrl("https://northfield.example"), Is.EqualTo("https://northfield.example/"));
            Assert.That(ContributorPortalRules.NormalizeScholarUrl("https://scholar.google.co.in/citations?user=abc"), Is.Not.Null);
            Assert.That(ContributorPortalRules.NormalizeScholarUrl("https://google.com/citations?user=abc"), Is.Null);
        }

        [Test]
        public async Task A_contributor_saves_bio_and_links_and_reads_them_back()
        {
            var c = Person();
            var res = await Save(new UpdateContributorProfileRequestModel
            {
                ContributorId = c.ContributorId, Bio = "  Builds hospital software.  ", LinkedInUrl = "linkedin.com/in/neha-verma",
                OrcidId = "https://orcid.org/0000-0002-1825-0097", ScholarUrl = "https://scholar.google.com/citations?user=abc", WebsiteUrl = "https://northfield.example/neha",
            });
            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Profile!.Bio, Is.EqualTo("Builds hospital software."));
            Assert.That(res.Profile.LinkedInUrl, Is.EqualTo("https://linkedin.com/in/neha-verma"));
            Assert.That(res.Profile.OrcidId, Is.EqualTo("0000-0002-1825-0097"));

            var me = await new GetContributorMeHandler(_context).Handle(new GetContributorMeRequestModel { ContributorId = c.ContributorId }, Ct);
            Assert.That(me.Profile!.WebsiteUrl, Is.EqualTo("https://northfield.example/neha"));
            Assert.That(me.Profile.ScholarUrl, Does.StartWith("https://scholar.google.com/"));
        }

        [Test]
        public async Task A_field_left_out_is_kept_and_an_empty_one_is_cleared()
        {
            var c = Person();
            await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, Bio = "First.", WebsiteUrl = "https://northfield.example" });
            var res = await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, WebsiteUrl = "" });
            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Profile!.Bio, Is.EqualTo("First."));
            Assert.That(res.Profile.WebsiteUrl, Is.Null);
        }

        [Test]
        public async Task A_wrong_link_is_refused_with_words_the_person_can_act_on_and_nothing_is_saved()
        {
            var c = Person();
            var res = await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, Bio = "New bio.", LinkedInUrl = "https://example.com/me" });
            Assert.That(res.Success, Is.False);
            Assert.That(res.StatusCode, Is.EqualTo(400));
            Assert.That(res.Message, Does.Contain("LinkedIn"));
            _context.ChangeTracker.Clear();
            Assert.That(_context.HealthWikiContributors.Single().Bio, Is.Null);

            Assert.That((await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, OrcidId = "1234" })).Message, Does.Contain("ORCID"));
            Assert.That((await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, Bio = new string('a', 1001) })).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task Saving_the_public_profile_never_changes_who_is_verified()
        {
            var c = Person("INDEPENDENT_DOCTOR");
            c.RegistrationNumber = "48213"; c.RegistrationCouncil = "Delhi Medical Council"; c.VerifiedAt = DateTime.UtcNow; c.VerifiedBy = "team";
            _context.SaveChanges();
            var res = await Save(new UpdateContributorProfileRequestModel { ContributorId = c.ContributorId, Bio = "Urologist in Purnea." });
            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Profile!.Status, Is.EqualTo("VERIFIED"));
            Assert.That(res.Profile.RegistrationNumber, Is.EqualTo("48213"));
        }

        [Test]
        public async Task A_rejected_profile_cannot_be_changed_and_an_invited_one_finishes_registering_first()
        {
            Assert.That((await Save(new UpdateContributorProfileRequestModel { ContributorId = Person(status: "REJECTED").ContributorId, Bio = "x" })).StatusCode, Is.EqualTo(403));
            Assert.That((await Save(new UpdateContributorProfileRequestModel { ContributorId = Person(status: "INVITED").ContributorId, Bio = "x" })).StatusCode, Is.EqualTo(409));
            Assert.That((await Save(new UpdateContributorProfileRequestModel { ContributorId = Guid.NewGuid(), Bio = "x" })).StatusCode, Is.EqualTo(404));
        }

        [Test]
        public async Task Readers_see_the_bio_of_any_writer_but_links_only_of_a_verified_one()
        {
            var verified = Person(name: "Neha Verma");
            var waiting = Person(status: "PENDING", name: "Rohit Sinha");
            foreach (var p in new[] { verified, waiting })
                await Save(new UpdateContributorProfileRequestModel { ContributorId = p.ContributorId, Bio = "About me.", LinkedInUrl = "https://www.linkedin.com/in/someone", OrcidId = "0000-0002-1825-0097" });
            Publish(verified, "one");
            Publish(waiting, "two");

            var articles = (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel(), Ct)).Articles;
            var a = articles.Single(x => x.Id == "one").Author!;
            Assert.That(a.Bio, Is.EqualTo("About me."));
            Assert.That(a.LinkedInUrl, Is.EqualTo("https://www.linkedin.com/in/someone"));
            Assert.That(a.OrcidId, Is.EqualTo("0000-0002-1825-0097"));
            Assert.That(a.DoctorId, Is.Null);
            Assert.That(a.IsVerified, Is.True);

            var b = articles.Single(x => x.Id == "two").Author!;
            Assert.That(b.Bio, Is.EqualTo("About me."));
            Assert.That(b.IsVerified, Is.False);
            Assert.That(b.LinkedInUrl, Is.Null);
            Assert.That(b.OrcidId, Is.Null);
        }

        [Test]
        public async Task A_hospital_doctor_is_named_with_their_1HMS_doctor_id_so_the_page_can_link_to_their_doctor_page()
        {
            var doctorId = Guid.NewGuid();
            var c = Person("HOSPITAL_DOCTOR", name: "Dr. Arif Rahman");
            c.DoctorId = doctorId;
            _context.SaveChanges();
            Publish(c, "kidney-stones", "MEDICAL");

            var author = (await new GetPublicHealthArticlesHandler(_context).Handle(new GetPublicHealthArticlesRequestModel(), Ct)).Articles.Single().Author!;
            Assert.That(author.DoctorId, Is.EqualTo(doctorId));
        }
    }
}
