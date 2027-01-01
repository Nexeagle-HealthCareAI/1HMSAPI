using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services.Interfaces;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// Health Wiki contributors (independent doctors, health workers, writers): invitation link, WhatsApp code sign-in.
    /// Called by the Doctor Dekho server on behalf of the contributor pages; the browser never calls it directly.
    /// Mobile numbers are never returned in full. Everything after sign-in sits behind ContributorSessionFilter, and the
    /// contributor id always comes from the session, never from the request.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Route("contributor")]
    [AllowAnonymous]
    [SkipHospitalAccessCheck]
    // Everything after sign-in sits behind the session and gets the normal per-address ceiling. Only the calls anyone can make without a session
    // (the invitation, the codes, the hand-off, opening a session from a patient login) get the strict ContributorAuthPolicy, on the action itself.
    // A page makes several calls at once, and the Doctor Dekho server may be the address the API sees, so the strict ceiling must not cover them.
    [EnableRateLimiting("PerIpPolicy")]
    public class ContributorController : ControllerBase
    {
        private readonly IMediator _mediator;
        private readonly ILogger<ContributorController> _logger;
        private readonly IPatientTokenValidator _patientTokenValidator;

        public ContributorController(IMediator mediator, ILogger<ContributorController> logger, IPatientTokenValidator patientTokenValidator)
        {
            _mediator = mediator;
            _logger = logger;
            _patientTokenValidator = patientTokenValidator;
        }

        public class OtpSendBody
        {
            public string? Mobile { get; set; }
            public string? Email { get; set; }
            public string? InviteToken { get; set; }
        }

        public class OtpVerifyBody
        {
            public string? Mobile { get; set; }
            public string? Email { get; set; }
            public string? Code { get; set; }
            public string? InviteToken { get; set; }
            public string? Role { get; set; }
        }

        [EnableRateLimiting("ContributorAuthPolicy")]
        [HttpGet("invite/{token}")]
        public async Task<IActionResult> Invite(string token)
        {
            try
            {
                var res = await _mediator.Send(new GetContributorInviteRequestModel { Token = token });
                return res.Success ? Ok(res) : StatusCode(res.StatusCode, new { message = res.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading a contributor invitation");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        // "Join as a contributor" without an invitation: the same code step as sign-in.
        [EnableRateLimiting("ContributorAuthPolicy")]
        [HttpPost("enrol")]
        [HttpPost("otp/send")]
        public async Task<IActionResult> SendOtp([FromBody] OtpSendBody body)
        {
            try
            {
                var res = await _mediator.Send(new ContributorOtpSendRequestModel
                {
                    Mobile = body?.Mobile, Email = body?.Email, InviteToken = body?.InviteToken, RequestIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
                });
                if (res.RetryAfterSeconds.HasValue) Response.Headers["Retry-After"] = res.RetryAfterSeconds.Value.ToString();
                return res.Success ? Ok(res) : StatusCode(res.StatusCode, new { message = res.Message, retryAfterSeconds = res.RetryAfterSeconds });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending a contributor code");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        [EnableRateLimiting("ContributorAuthPolicy")]
        [HttpPost("otp/verify")]
        public async Task<IActionResult> VerifyOtp([FromBody] OtpVerifyBody body)
        {
            try
            {
                var res = await _mediator.Send(new ContributorOtpVerifyRequestModel
                {
                    Mobile = body?.Mobile, Email = body?.Email, Code = body?.Code, InviteToken = body?.InviteToken, Role = body?.Role,
                });
                return res.Success ? Ok(res) : StatusCode(res.StatusCode, new { message = res.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error verifying a contributor code");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        public class SsoBody
        {
            public string? Code { get; set; }
        }

        // A hospital doctor arriving from EasyHMS: the one-time code (made by the EasyHMS API for the signed-in doctor) becomes a session.
        [EnableRateLimiting("ContributorAuthPolicy")]
        [HttpPost("sso/exchange")]
        public async Task<IActionResult> SsoExchange([FromBody] SsoBody body)
        {
            try
            {
                var res = await _mediator.Send(new ContributorSsoExchangeRequestModel { Code = body?.Code });
                return res.Success ? Ok(res) : StatusCode(res.StatusCode, new { message = res.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error exchanging a hand-off code");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        // ---- from the patient's profile page on Doctor Dekho -------------------------------------------------------------
        // The patient token (a WhatsApp-verified mobile) is validated here the same way PublicController does it, never through [Authorize], so a
        // patient token can never act as a staff session. The mobile is taken from the token, never from the request.

        // Is this signed-in patient also a contributor? Answers {isContributor:false} for everyone else.
        [HttpGet("profile-tag")]
        public async Task<IActionResult> ProfileTag(CancellationToken ct)
        {
            var auth = await _patientTokenValidator.ValidateAsync(Request.Headers.Authorization.ToString(), ct);
            if (!auth.IsValid || auth.Mobile == null) return Unauthorized(new { message = auth.Reason ?? "Please log in again." });
            try
            {
                var res = await _mediator.Send(new GetContributorProfileTagRequestModel { Mobile = auth.Mobile }, ct);
                return Ok(new { isContributor = res.IsContributor, role = res.Role, status = res.Status, fullName = res.FullName });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading the contributor tag for a profile");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        public class SessionFromPatientBody
        {
            public string? Role { get; set; }
        }

        // Open the contributor area without a second code: the number was just proven by the patient sign-in. Body { role } joins a patient who
        // is not a contributor yet as that role.
        [EnableRateLimiting("ContributorAuthPolicy")]
        [HttpPost("session-from-patient")]
        public async Task<IActionResult> SessionFromPatient([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] SessionFromPatientBody? body, CancellationToken ct)
        {
            var auth = await _patientTokenValidator.ValidateAsync(Request.Headers.Authorization.ToString(), ct);
            if (!auth.IsValid || auth.Mobile == null) return Unauthorized(new { message = auth.Reason ?? "Please log in again." });
            try
            {
                var res = await _mediator.Send(new StartContributorSessionFromPatientRequestModel { Mobile = auth.Mobile, Role = body?.Role }, ct);
                return res.Success ? Ok(res) : StatusCode(res.StatusCode, new { message = res.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error opening the contributor area from a patient profile");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        [HttpPost("logout")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public async Task<IActionResult> Logout()
        {
            try
            {
                var sessionId = ContributorSessionFilter.SessionId(HttpContext);
                if (sessionId.HasValue) await _mediator.Send(new ContributorLogoutRequestModel { SessionId = sessionId.Value });
                return Ok(new { ok = true });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error signing a contributor out");
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        // ---- after sign-in -----------------------------------------------------------------------------------------

        public class RegisterBody
        {
            public string? FullName { get; set; }
            public string? PhotoUrl { get; set; }
            public string? Bio { get; set; }
            public string? Speciality { get; set; }
            public string? Qualification { get; set; }
            public string? RegistrationNumber { get; set; }
            public string? RegistrationCouncil { get; set; }
            public string? RegistrationYear { get; set; }
            public string? RoleTitle { get; set; }
            public string? Organisation { get; set; }
            public string? FieldOfWork { get; set; }
            public string? Profession { get; set; }
            public bool Consent { get; set; }
        }

        public class ProfileBody
        {
            public string? PhotoUrl { get; set; }
            public string? Bio { get; set; }
            public string? LinkedInUrl { get; set; }
            public string? OrcidId { get; set; }
            public string? ScholarUrl { get; set; }
            public string? WebsiteUrl { get; set; }
        }

        public class ArticleBody
        {
            public string? Type { get; set; }
            public string? Title { get; set; }
            public string? Description { get; set; }
            public string? Content { get; set; }
            public string? CoverImageUrl { get; set; }
            public string? CoverImageAlt { get; set; }
            public string? RelatedConditionSlug { get; set; }
            public string? Disclosure { get; set; }
            public string? References { get; set; }
            public List<string>? Tags { get; set; }
            public string? Kind { get; set; }
            public DateTime? IfUpdatedAt { get; set; }
            // A new web address, for an article that has never been live.
            public string? NewSlug { get; set; }
        }

        public class SubmitBody
        {
            public bool Consent { get; set; }
        }

        public class ReviewBody
        {
            public string? Decision { get; set; }
            public string? Comment { get; set; }
            public bool AccuracyConfirmed { get; set; }
        }

        public class TopicBody
        {
            public string? Title { get; set; }
            public string? Type { get; set; }
            public string? Outline { get; set; }
            public string? WhyItMatters { get; set; }
            public string? ConditionSlug { get; set; }
            public string? References { get; set; }
        }

        private Guid Me() => ContributorSessionFilter.ContributorId(HttpContext)!.Value;

        // 200/201 with the data, or the status with {"message"} for the person to read.
        private IActionResult Respond(bool success, int status, string? message, object? data) =>
            success ? StatusCode(status, data) : StatusCode(status, new { message });

        private async Task<IActionResult> Reply<T>(Func<Task<T>> send, Func<T, IActionResult> toResult, string doing)
        {
            try
            {
                return toResult(await send());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while {Doing}", doing);
                return StatusCode(500, new { message = "Something went wrong. Try again." });
            }
        }

        [HttpPost("register")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Register([FromBody] RegisterBody body) => Reply(() => _mediator.Send(new RegisterContributorRequestModel
        {
            ContributorId = Me(), FullName = body?.FullName, PhotoUrl = body?.PhotoUrl, Bio = body?.Bio, Speciality = body?.Speciality,
            Qualification = body?.Qualification, RegistrationNumber = body?.RegistrationNumber, RegistrationCouncil = body?.RegistrationCouncil,
            RegistrationYear = body?.RegistrationYear, RoleTitle = body?.RoleTitle, Organisation = body?.Organisation,
            FieldOfWork = body?.FieldOfWork, Profession = body?.Profession, Consent = body?.Consent ?? false,
        }), r => Respond(r.Success, r.StatusCode, r.Message, r.Profile), "saving a contributor profile");

        // The public profile (photo, bio, links). A field left out is not changed; an empty one is cleared.
        [HttpPatch("me")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> UpdateMe([FromBody] ProfileBody body) => Reply(() => _mediator.Send(new UpdateContributorProfileRequestModel
        {
            ContributorId = Me(), PhotoUrl = body?.PhotoUrl, Bio = body?.Bio, LinkedInUrl = body?.LinkedInUrl, OrcidId = body?.OrcidId,
            ScholarUrl = body?.ScholarUrl, WebsiteUrl = body?.WebsiteUrl,
        }), r => Respond(r.Success, r.StatusCode, r.Message, r.Profile), "saving a contributor's public profile");

        public class LinkEmailBody
        {
            public string? Email { get; set; }
            public string? Code { get; set; }
        }

        // Adds an email to sign in with. The code is one that otp/send sent to that email.
        [HttpPost("me/email")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> LinkEmail([FromBody] LinkEmailBody body) => Reply(() => _mediator.Send(new LinkContributorEmailRequestModel
        {
            ContributorId = Me(), Email = body?.Email, Code = body?.Code,
        }), r => Respond(r.Success, r.StatusCode, r.Message, r.Profile), "adding a contributor's sign-in email");

        [HttpGet("me")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> GetMe() => Reply(() => _mediator.Send(new GetContributorMeRequestModel { ContributorId = Me() }), r => Respond(r.Success, r.StatusCode, r.Message, r.Profile), "reading a contributor profile");

        // ------------------------------------------------------------------------------------------ co-authors

        public class CoAuthorBody { public Guid? ContributorId { get; set; } }
        public class CoAuthorAnswerBody { public bool Accept { get; set; } }

        // Verified contributors by name, for the author to pick a co-author from. Public details only.
        [HttpGet("people")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> People([FromQuery] string? q) => Reply(() => _mediator.Send(new SearchContributorsRequestModel { ContributorId = Me(), Query = q }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "searching contributors");

        [HttpGet("articles/{slug}/coauthors")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> CoAuthors(string slug) => Reply(() => _mediator.Send(new ChangeCoAuthorsRequestModel { ContributorId = Me(), Slug = slug, Action = ChangeCoAuthorsRequestModel.List }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "listing co-authors");

        [HttpPost("articles/{slug}/coauthors")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> InviteCoAuthor(string slug, [FromBody] CoAuthorBody body) => Reply(() => _mediator.Send(new ChangeCoAuthorsRequestModel
        { ContributorId = Me(), Slug = slug, Action = ChangeCoAuthorsRequestModel.Invite, PersonId = body?.ContributorId }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "inviting a co-author");

        [HttpDelete("articles/{slug}/coauthors/{personId:guid}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> RemoveCoAuthor(string slug, Guid personId) => Reply(() => _mediator.Send(new ChangeCoAuthorsRequestModel
        { ContributorId = Me(), Slug = slug, Action = ChangeCoAuthorsRequestModel.Remove, PersonId = personId }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "removing a co-author");

        public class ScheduleBody { public DateTime? ScheduledFor { get; set; } }

        // The date an article goes live. Null clears it: the article is live as soon as it is approved (or now, if it already is).
        [HttpPost("articles/{slug}/schedule")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Schedule(string slug, [FromBody] ScheduleBody body) => Reply(() => _mediator.Send(new ScheduleContributorArticleRequestModel
        { ContributorId = Me(), Slug = slug, ScheduledFor = body?.ScheduledFor }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "scheduling an article");

        public class CommentBody { public string? Quote { get; set; } public string? Body { get; set; } }

        // Working notes on an article, for its author, co-authors and reviewer.
        [HttpGet("articles/{slug}/comments")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Comments(string slug) => Reply(() => _mediator.Send(new ArticleCommentsRequestModel { ContributorId = Me(), Slug = slug }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "listing article comments");

        [HttpPost("articles/{slug}/comments")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> AddComment(string slug, [FromBody] CommentBody body) => Reply(() => _mediator.Send(new ArticleCommentsRequestModel
        { ContributorId = Me(), Slug = slug, Action = ArticleCommentsRequestModel.Add, Quote = body?.Quote, Body = body?.Body }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "adding an article comment");

        [HttpPost("articles/{slug}/comments/{commentId:guid}/resolve")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ResolveComment(string slug, Guid commentId) => Reply(() => _mediator.Send(new ArticleCommentsRequestModel
        { ContributorId = Me(), Slug = slug, Action = ArticleCommentsRequestModel.Resolve, CommentId = commentId }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "resolving an article comment");

        // Invitations waiting for the signed-in person's answer.
        [HttpGet("coauthor-invites")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> CoAuthorInvites() => Reply(() => _mediator.Send(new AnswerCoAuthorInviteRequestModel { ContributorId = Me() }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "listing co-author invitations");

        [HttpPost("coauthor-invites/{slug}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> AnswerCoAuthorInvite(string slug, [FromBody] CoAuthorAnswerBody body) => Reply(() => _mediator.Send(new AnswerCoAuthorInviteRequestModel
        { ContributorId = Me(), Slug = slug, Accept = body?.Accept ?? false }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "answering a co-author invitation");

        public class HindiBody
        {
            public string? Title { get; set; }
            public string? Description { get; set; }
            public string? Content { get; set; }
            public bool Replace { get; set; }
            public bool Approve { get; set; }
            public string? Note { get; set; }
        }

        private Task<IActionResult> Hindi(HindiVersionRequestModel request, string doing) => Reply(() => _mediator.Send(request),
            r => Respond(r.Success, r.StatusCode, r.Message, request.Action == HindiVersionRequestModel.Waiting ? r.Waiting : r.Data), doing);

        // The Hindi version of a live article: the English beside the working copy, where it stands and what the signed-in person may do.
        [HttpGet("articles/{slug}/hindi")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> HindiGet(string slug) => Hindi(new HindiVersionRequestModel { ContributorId = Me(), Slug = slug }, "reading a Hindi version");

        // Saves the working copy { title, description, content }. Readers keep the live version until the new one is approved.
        [HttpPost("articles/{slug}/hindi")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> HindiSave(string slug, [FromBody] HindiBody body) => Hindi(new HindiVersionRequestModel
        { ContributorId = Me(), Action = HindiVersionRequestModel.Save, Slug = slug, Title = body?.Title, Description = body?.Description, Content = body?.Content }, "saving a Hindi version");

        // draft { replace }: a machine translation fills the working copy. submit: publish it, or send it to the reviewing doctor.
        // review { approve, note }: the reviewing doctor approves it or sends it back.
        [HttpPost("articles/{slug}/hindi/{what}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> HindiAction(string slug, string what, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] HindiBody? body) => Hindi(new HindiVersionRequestModel
        {
            ContributorId = Me(), Slug = slug, Replace = body?.Replace ?? false, Approve = body?.Approve ?? false, Note = body?.Note,
            Action = what == "draft" ? HindiVersionRequestModel.MachineDraft : what == "submit" ? HindiVersionRequestModel.Submit : what == "review" ? HindiVersionRequestModel.Review : "UNKNOWN",
        }, "working on a Hindi version");

        // Hindi versions waiting for the signed-in reviewing doctor.
        [HttpGet("hindi-reviews")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> HindiWaiting() => Hindi(new HindiVersionRequestModel { ContributorId = Me(), Action = HindiVersionRequestModel.Waiting }, "listing Hindi versions to review");

        public class ReaderReplyBody { public string? Body { get; set; } }
        public class ReaderCommentsSwitchBody { public bool Off { get; set; } }

        // Readers' comments on the articles the signed-in person wrote, co-wrote or reviewed: held and reported ones first.
        [HttpGet("reader-comments")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ReaderCommentsList() => Reply(() => _mediator.Send(new ModerateReaderCommentsRequestModel { ContributorId = Me() }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "listing readers' comments");

        // allow: show a comment the words check held. seen: the reports on it have been looked at. reply { body }: answer it in public.
        [HttpPost("reader-comments/{commentId:guid}/{what}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ReaderCommentAction(Guid commentId, string what, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ReaderReplyBody? body) =>
            Reply(() => _mediator.Send(new ModerateReaderCommentsRequestModel
            {
                ContributorId = Me(), CommentId = commentId, Body = body?.Body,
                Action = what == "allow" ? ModerateReaderCommentsRequestModel.Allow : what == "seen" ? ModerateReaderCommentsRequestModel.Seen : what == "reply" ? ModerateReaderCommentsRequestModel.Reply : "UNKNOWN",
            }), r => Respond(r.Success, r.StatusCode, r.Message, r.Comment), "acting on a reader's comment");

        // The author switches readers' comments off (or back on) for one article. What is already written stays.
        [HttpPost("articles/{slug}/reader-comments")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ReaderCommentsSwitch(string slug, [FromBody] ReaderCommentsSwitchBody body) => Reply(() => _mediator.Send(new ModerateReaderCommentsRequestModel
        { ContributorId = Me(), Action = ModerateReaderCommentsRequestModel.Switch, Slug = slug, Off = body?.Off ?? false }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "switching readers' comments");

        // How the signed-in writer's live articles are being read. ?days=7|30|90 (default 30).
        [HttpGet("stats")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Stats([FromQuery] int? days) => Reply(() => _mediator.Send(new EasyHMSAPI.Application.Handlers.QueryHandlers.GetContributorStatsRequestModel { ContributorId = Me(), Days = days }),
            r => Respond(r.Success, r.StatusCode, r.Message, r.Data), "reading a contributor's readership");

        [HttpGet("articles")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Articles() => Reply(() => _mediator.Send(new GetContributorArticlesRequestModel { ContributorId = Me() }), r => Respond(r.Success, r.StatusCode, r.Message, r.Articles), "listing a contributor's articles");

        [HttpGet("articles/{slug}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Article(string slug) => Reply(() => _mediator.Send(new GetContributorArticleRequestModel { ContributorId = Me(), Slug = slug }), r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "reading a contributor's article");

        [HttpGet("articles/{slug}/history")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ArticleHistory(string slug) => Reply(() => _mediator.Send(new GetContributorArticleHistoryRequestModel { ContributorId = Me(), Slug = slug }), r => Respond(r.Success, r.StatusCode, r.Message, r.Entries), "reading an article's history");

        [HttpPost("articles")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> CreateArticle([FromBody] ArticleBody body) => Reply(() => _mediator.Send(ToSave(null, body)), r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "creating an article");

        [HttpPatch("articles/{slug}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> UpdateArticle(string slug, [FromBody] ArticleBody body) => Reply(() => _mediator.Send(ToSave(slug, body)), r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "editing an article");

        [HttpPost("articles/{slug}/submit")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> SubmitArticle(string slug, [FromBody] SubmitBody? body) => Reply(() => _mediator.Send(new SubmitContributorArticleRequestModel { ContributorId = Me(), Slug = slug, SubmitConsent = body?.Consent ?? false }), r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "submitting an article");

        [HttpPost("articles/{slug}/review")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> ReviewArticle(string slug, [FromBody] ReviewBody body) => Reply(() => _mediator.Send(new ReviewContributorArticleRequestModel
        {
            ContributorId = Me(), Slug = slug, Decision = body?.Decision, Comment = body?.Comment, AccuracyConfirmed = body?.AccuracyConfirmed ?? false,
        }), r => Respond(r.Success, r.StatusCode, r.Message, r.Article), "reviewing an article");

        // Multipart upload of one image (JPG, PNG or WebP, up to 2 MB). Returns the https address to use in the article.
        [HttpPost("images")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        [RequestSizeLimit(3 * 1024 * 1024)]
        [Consumes("multipart/form-data")]
        public Task<IActionResult> UploadImage(IFormFile? file) => Reply(() => _mediator.Send(new UploadContributorImageRequestModel
        {
            ContributorId = Me(), File = file,
        }), r => r.Success ? StatusCode(r.StatusCode, new { url = r.Url }) : StatusCode(r.StatusCode, new { message = r.Message }), "uploading an image");

        [HttpGet("topics")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> Topics() => Reply(() => _mediator.Send(new GetContributorTopicsRequestModel { ContributorId = Me() }), r => Respond(r.Success, r.StatusCode, r.Message, r.Topics), "listing topics");

        [HttpPost("topics")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> CreateTopic([FromBody] TopicBody body) => Reply(() => _mediator.Send(new CreateContributorTopicRequestModel
        {
            ContributorId = Me(), Title = body?.Title, Type = body?.Type, Outline = body?.Outline, WhyItMatters = body?.WhyItMatters,
            ConditionSlug = body?.ConditionSlug, References = body?.References,
        }), r => Respond(r.Success, r.StatusCode, r.Message, r.Topic), "creating a topic");

        // Only the fields sent are changed.
        [HttpPatch("topics/{id:guid}")]
        [ServiceFilter(typeof(ContributorSessionFilter))]
        public Task<IActionResult> AddTopicDetail(Guid id, [FromBody] JsonElement body) => Reply(() =>
        {
            var provided = body.ValueKind == JsonValueKind.Object ? body.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
            string? Text(string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return _mediator.Send(new AddContributorTopicDetailRequestModel
            {
                ContributorId = Me(), TopicId = id, Outline = Text("outline"), WhyItMatters = Text("whyItMatters"),
                ConditionSlug = Text("conditionSlug"), References = Text("references"), Provided = provided,
            });
        }, r => Respond(r.Success, r.StatusCode, r.Message, r.Topic), "adding topic detail");

        private SaveContributorArticleRequestModel ToSave(string? slug, ArticleBody? b) => new()
        {
            ContributorId = Me(), Slug = slug, Type = b?.Type, Title = b?.Title, Description = b?.Description, Content = b?.Content,
            CoverImageUrl = b?.CoverImageUrl, CoverImageAlt = b?.CoverImageAlt, RelatedConditionSlug = b?.RelatedConditionSlug,
            Disclosure = b?.Disclosure, References = b?.References, Tags = b?.Tags, Kind = b?.Kind, IfUpdatedAt = b?.IfUpdatedAt, NewSlug = b?.NewSlug,
        };
    }
}
