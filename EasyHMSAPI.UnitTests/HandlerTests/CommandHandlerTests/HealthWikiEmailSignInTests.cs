using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Signing in to the Health Wiki with a code sent by email, and the notices such a person gets by email.</summary>
    [TestFixture]
    public class HealthWikiEmailSignInTests
    {
        private sealed class Inbox : IEmailService
        {
            public List<(string To, string Subject, string Body)> Sent { get; } = new();
            public bool Works { get; set; } = true;
            public Task<bool> SendOtpEmailAsync(string recipientEmail, string otp) => Task.FromResult(Works);
            public Task<bool> SendInvitationEmailAsync(string recipientEmail, string subject, string htmlBody)
            {
                if (Works) Sent.Add((recipientEmail, subject, htmlBody));
                return Task.FromResult(Works);
            }
            public string LastCode() => Regex.Match(Sent.Last().Body, @">(\d{6})<").Groups[1].Value;
        }

        private AppDbContext _context = null!;
        private Mock<IWhatsAppMessagingService> _whatsApp = null!;
        private Inbox _inbox = null!;
        private IConfiguration _config = null!;
        private CancellationToken Ct => CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _whatsApp = new Mock<IWhatsAppMessagingService>();
            _inbox = new Inbox();
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "unit-test-secret-key-that-is-long-enough-0123456789",
                ["HealthWiki:ContributorBaseUrl"] = "https://doctordekho.example.org",
            }).Build();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Task<Application.ResponseModels.CommandResponseModels.ContributorOtpSendResponseModel> Send(string? email, string? mobile = null, string? invite = null) =>
            new ContributorOtpSendHandler(_context, _whatsApp.Object, _config, _inbox).Handle(new ContributorOtpSendRequestModel { Email = email, Mobile = mobile, InviteToken = invite }, Ct);

        private Task<Application.ResponseModels.CommandResponseModels.ContributorOtpVerifyResponseModel> Verify(string email, string code, string? role = "WRITER") =>
            new ContributorOtpVerifyHandler(_context, _config).Handle(new ContributorOtpVerifyRequestModel { Email = email, Code = code, Role = role }, Ct);

        [Test]
        public void An_email_is_stored_lower_case_and_a_malformed_one_is_refused()
        {
            Assert.That(ContributorSecurity.NormalizeEmail("  Neha.Verma@Example.ORG "), Is.EqualTo("neha.verma@example.org"));
            foreach (var bad in new[] { null, "", "neha", "neha@", "@example.org", "neha@example", "ne ha@example.org", "a@b@example.org", "neha@example..org", "<neha@example.org>" })
                Assert.That(ContributorSecurity.NormalizeEmail(bad), Is.Null, bad);
            Assert.That(ContributorSecurity.MaskEmail("neha.verma@example.org"), Is.EqualTo("ne•••@example.org"));
        }

        [Test]
        public async Task A_new_person_joins_with_a_code_sent_to_their_email_and_has_no_mobile_number()
        {
            var send = await Send("Neha@Example.org");
            Assert.That(send.Success, Is.True, send.Message);
            Assert.That(_inbox.Sent.Single().To, Is.EqualTo("neha@example.org"));
            _whatsApp.Verify(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            var res = await Verify("neha@example.org", _inbox.LastCode());

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.NeedsRegistration, Is.True);
            var c = _context.HealthWikiContributors.Single();
            Assert.That(c.LoginEmail, Is.EqualTo("neha@example.org"));
            Assert.That(c.Mobile, Is.Null);
            Assert.That(c.Type, Is.EqualTo("WRITER"));
            Assert.That(ContributorPortalMapper.ToMe(c).SignsInByEmail, Is.True);
        }

        [Test]
        public async Task The_same_email_signs_in_to_the_same_account_the_next_time()
        {
            await Send("neha@example.org");
            await Verify("neha@example.org", _inbox.LastCode());
            foreach (var o in _context.ContributorOtps) o.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
            _context.SaveChanges();

            await Send("neha@example.org");
            var res = await Verify("NEHA@example.org", _inbox.LastCode(), role: null);

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(_context.HealthWikiContributors.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task A_wrong_code_a_second_code_within_a_minute_and_a_code_for_another_email_are_refused()
        {
            await Send("neha@example.org");
            var code = _inbox.LastCode();
            Assert.That((await Verify("neha@example.org", code == "000000" ? "111111" : "000000")).StatusCode, Is.EqualTo(401));
            Assert.That((await Verify("other@example.org", code)).StatusCode, Is.EqualTo(401));
            Assert.That((await Send("neha@example.org")).StatusCode, Is.EqualTo(429));
            Assert.That((await Send("not-an-email")).StatusCode, Is.EqualTo(400));
            Assert.That((await Send("neha@example.org", mobile: "9876543210")).StatusCode, Is.EqualTo(400));
        }

        [Test]
        public async Task A_contact_email_the_team_typed_in_does_not_open_that_persons_account()
        {
            var doctor = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = "INDEPENDENT_DOCTOR", FullName = "Dr. Meera Nair", Mobile = "9000000901", Email = "meera@example.org",
                Status = "VERIFIED", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(doctor);
            _context.SaveChanges();

            await Send("meera@example.org");
            var res = await Verify("meera@example.org", _inbox.LastCode());

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.NeedsRegistration, Is.True);
            Assert.That(_context.HealthWikiContributors.Count(), Is.EqualTo(2));
            Assert.That(_context.ContributorSessions.Single().ContributorId, Is.Not.EqualTo(doctor.ContributorId));
        }

        [Test]
        public async Task When_the_email_cannot_be_sent_the_person_is_told_and_an_invitation_link_cannot_be_used_by_email()
        {
            _inbox.Works = false;
            Assert.That((await Send("neha@example.org")).StatusCode, Is.EqualTo(502));
            Assert.That((await Send("neha2@example.org", invite: "some-token")).StatusCode, Is.EqualTo(403));
        }

        [Test]
        public async Task A_person_with_no_mobile_number_gets_notices_by_email_with_user_text_made_safe()
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = "WRITER", FullName = "Neha <b>Verma</b>", LoginEmail = "neha@example.org", Status = "PENDING",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            _context.SaveChanges();
            var notifier = new HealthWikiNotifier(_context, _whatsApp.Object, _config, NullLogger<HealthWikiNotifier>.Instance, _inbox);

            await notifier.ProfileApprovedAsync(c, Ct);

            var mail = _inbox.Sent.Single();
            Assert.That(mail.To, Is.EqualTo("neha@example.org"));
            Assert.That(mail.Subject, Is.EqualTo("Your Health Wiki profile is approved"));
            Assert.That(mail.Body, Does.Contain("Neha &lt;b&gt;Verma&lt;/b&gt;").And.Not.Contain("<b>Verma"));
            Assert.That(mail.Body, Does.Contain("https://doctordekho.example.org"));
            Assert.That(_context.HealthWikiNotifications.Single().Status, Is.EqualTo(HealthWikiNotification.StatusSent));
        }

        private HealthWikiContributor Doctor(string mobile = "9000000911")
        {
            var c = new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = "INDEPENDENT_DOCTOR", FullName = "Dr. Meera Nair", Mobile = mobile, Status = "VERIFIED",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.HealthWikiContributors.Add(c);
            _context.SaveChanges();
            return c;
        }

        private Task<Application.ResponseModels.CommandResponseModels.RegisterContributorResponseModel> Link(HealthWikiContributor c, string email, string code) =>
            new LinkContributorEmailHandler(_context, _config).Handle(new LinkContributorEmailRequestModel { ContributorId = c.ContributorId, Email = email, Code = code }, Ct);

        [Test]
        public async Task A_signed_in_contributor_adds_an_email_and_can_then_sign_in_with_it()
        {
            var doctor = Doctor();
            await Send("Meera@Example.org");

            var res = await Link(doctor, "meera@example.org", _inbox.LastCode());

            Assert.That(res.Success, Is.True, res.Message);
            Assert.That(res.Profile!.LoginEmailMasked, Is.EqualTo("me•••@example.org"));
            Assert.That(res.Profile.SignsInByEmail, Is.False, "they still have a mobile number, so notices stay on WhatsApp");
            Assert.That(_context.HealthWikiContributors.Single().Mobile, Is.EqualTo("9000000911"));

            foreach (var o in _context.ContributorOtps) o.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
            _context.SaveChanges();
            await Send("meera@example.org");
            var signIn = await Verify("meera@example.org", _inbox.LastCode(), role: null);
            Assert.That(signIn.Success, Is.True, signIn.Message);
            Assert.That(signIn.NeedsRegistration, Is.False);
            Assert.That(_context.HealthWikiContributors.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task Adding_an_email_needs_the_right_code_and_an_email_no_other_account_signs_in_with()
        {
            var doctor = Doctor();
            await Send("meera@example.org");
            var code = _inbox.LastCode();
            Assert.That((await Link(doctor, "meera@example.org", code == "000000" ? "111111" : "000000")).StatusCode, Is.EqualTo(400));
            Assert.That((await Link(doctor, "other@example.org", code)).StatusCode, Is.EqualTo(400));
            Assert.That((await Link(doctor, "not-an-email", code)).StatusCode, Is.EqualTo(400));
            Assert.That(_context.HealthWikiContributors.Single().LoginEmail, Is.Null);

            // Someone else already signs in with the address.
            _context.HealthWikiContributors.Add(new HealthWikiContributor
            {
                ContributorId = Guid.NewGuid(), Type = "WRITER", FullName = "Neha Verma", LoginEmail = "taken@example.org", Status = "PENDING",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            _context.SaveChanges();
            await Send("taken@example.org");
            var taken = await Link(doctor, "taken@example.org", _inbox.LastCode());
            Assert.That(taken.StatusCode, Is.EqualTo(409));
            Assert.That(_context.HealthWikiContributors.Single(c => c.ContributorId == doctor.ContributorId).LoginEmail, Is.Null);
        }

        [Test]
        public void The_published_link_goes_to_insights_for_a_sector_update()
        {
            Assert.That(HealthWikiLinks.PublicArticle("https://dd.example.org", "off-paper", sectorUpdate: true), Is.EqualTo("https://dd.example.org/insights/off-paper"));
            Assert.That(HealthWikiLinks.PublicArticle("https://dd.example.org", "heart"), Is.EqualTo("https://dd.example.org/health/conditions/heart"));
        }

        [Test]
        public void A_notice_email_names_the_article_and_leaves_out_a_link_that_is_not_https()
        {
            var (subject, body) = HealthWikiEmail.Notice("changes requested", new[]
            {
                new KeyValuePair<string, string>("author_name", "Neha"), new KeyValuePair<string, string>("article_title", "Off paper\nin 30 days"),
                new KeyValuePair<string, string>("comment", "Add <sources>."), new KeyValuePair<string, string>("url", "javascript:alert(1)"),
            });
            Assert.That(subject, Does.StartWith("Changes requested on").And.Not.Contain("\n"));
            Assert.That(body, Does.Contain("Add &lt;sources&gt;.").And.Not.Contain("javascript:").And.Not.Contain("href="));
        }
    }
}
