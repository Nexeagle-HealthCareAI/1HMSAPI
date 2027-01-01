using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class FollowWriterRequestModel : IRequest<FollowWriterResponseModel>
    {
        public const string Ask = "ASK";
        public const string Confirm = "CONFIRM";
        public const string Stop = "STOP";

        public string Action { get; set; } = Ask;
        // ASK: the writer's id and the reader's address.
        public string? WriterId { get; set; }
        public string? Email { get; set; }
        // CONFIRM, STOP: the link from the email.
        public string? Token { get; set; }
    }

    public class FollowWriterResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        // CONFIRM, STOP: whose articles this was about, to say so on the page.
        public string? WriterName { get; set; }

        public static FollowWriterResponseModel Fail(int status, string message) => new() { StatusCode = status, Message = message };
        public static FollowWriterResponseModel Ok(string message, string? writerName = null) => new() { Success = true, Message = message, WriterName = writerName };
    }

    /// <summary>
    /// A reader follows a writer by email. Asking only sends a confirmation link to that address; nothing else is ever sent until the
    /// link is opened. The answer to asking is the same whether or not the address already follows, so it tells a stranger nothing.
    /// </summary>
    public class FollowWriterHandler : IRequestHandler<FollowWriterRequestModel, FollowWriterResponseModel>
    {
        private const string Asked = "Check your inbox: we have sent a link to confirm. Nothing is sent until you open it.";

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<FollowWriterHandler> _logger;
        private readonly IEmailService? _email;

        public FollowWriterHandler(AppDbContext context, IConfiguration configuration, ILogger<FollowWriterHandler> logger, IEmailService? email = null)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
            _email = email;
        }

        public async Task<FollowWriterResponseModel> Handle(FollowWriterRequestModel r, CancellationToken ct)
        {
            var secret = _configuration["Jwt:SecretKey"];
            if (string.IsNullOrWhiteSpace(secret) || secret.StartsWith("<")) return FollowWriterResponseModel.Fail(503, "This is not available right now.");
            return r.Action == FollowWriterRequestModel.Ask ? await AskAsync(r, secret, ct) : await AnswerAsync(r, secret, ct);
        }

        private async Task<FollowWriterResponseModel> AskAsync(FollowWriterRequestModel r, string secret, CancellationToken ct)
        {
            var email = ContributorSecurity.NormalizeEmail(r.Email);
            if (email == null) return FollowWriterResponseModel.Fail(400, "Enter a valid email address.");
            if (!Guid.TryParse(r.WriterId, out var writerId)) return FollowWriterResponseModel.Fail(404, "Writer not found.");
            var baseUrl = ContributorInvites.BaseUrl(_configuration);
            if (_email == null || baseUrl == null) return FollowWriterResponseModel.Fail(503, "This is not available right now.");

            var now = DateTime.UtcNow;
            // A person readers can find: named on an article that is live now.
            var writer = await _context.HealthWikiContributors.AsNoTracking()
                .Where(c => c.ContributorId == writerId && c.Type != HealthWikiContributor.TypeStaff && c.Status != HealthWikiContributor.StatusRejected)
                .Select(c => new { c.ContributorId, c.FullName }).FirstOrDefaultAsync(ct);
            var hasLive = writer != null && await _context.HealthArticles.AsNoTracking().AnyAsync(a =>
                a.Status == HealthArticle.StatusPublished && (a.ScheduledFor == null || a.ScheduledFor <= now)
                && (a.AuthorContributorId == writerId || _context.HealthArticleCoAuthors.Any(c => c.ArticleId == a.ArticleId && c.ContributorId == writerId && c.Status == HealthArticleCoAuthor.StatusAccepted)), ct);
            if (writer == null || !hasLive) return FollowWriterResponseModel.Fail(404, "Writer not found.");

            var mine = await _context.HealthWikiFollowers.Where(f => f.Email == email).ToListAsync(ct);
            var row = mine.FirstOrDefault(f => f.ContributorId == writerId);
            if (row?.Status == HealthWikiFollower.StatusConfirmed) return FollowWriterResponseModel.Ok(Asked);
            // One address is asked at most once in a while, whoever is typing it in, and waits on a few writers at most.
            if (mine.Any(f => f.LastAskedAt > now - HealthWikiFollowing.AskAgainAfter)) return FollowWriterResponseModel.Ok(Asked);
            if (row == null && mine.Count(f => f.Status == HealthWikiFollower.StatusPending) >= HealthWikiFollowing.MaxPendingPerEmail) return FollowWriterResponseModel.Ok(Asked);

            if (row == null)
            {
                row = new HealthWikiFollower { FollowerId = Guid.NewGuid(), ContributorId = writerId, Email = email, CreatedAt = now };
                _context.HealthWikiFollowers.Add(row);
            }
            row.LastAskedAt = now;
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // The same address asked twice at once: the other request is sending the link.
                _context.ChangeTracker.Clear();
                return FollowWriterResponseModel.Ok(Asked);
            }

            var (subject, body) = HealthWikiEmail.FollowConfirm(writer.FullName, HealthWikiFollowing.ConfirmLink(baseUrl, HealthWikiFollowing.Token(row.FollowerId, secret))!);
            try
            {
                if (!await _email.SendInvitationEmailAsync(email, subject, body)) _logger.LogWarning("Follow confirmation email was not sent");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Follow confirmation email failed");
            }
            return FollowWriterResponseModel.Ok(Asked);
        }

        private async Task<FollowWriterResponseModel> AnswerAsync(FollowWriterRequestModel r, string secret, CancellationToken ct)
        {
            var id = HealthWikiFollowing.Read(r.Token, secret);
            if (id == null) return FollowWriterResponseModel.Fail(400, "This link is not valid. Open the link from the email again.");
            var row = await _context.HealthWikiFollowers.FirstOrDefaultAsync(f => f.FollowerId == id, ct);
            var stop = r.Action == FollowWriterRequestModel.Stop;
            // Stopping twice is fine: the emails have stopped either way.
            if (row == null)
                return stop ? FollowWriterResponseModel.Ok("You will get no more of these emails.") : FollowWriterResponseModel.Fail(410, "This link has expired. Follow the writer again from their page.");

            var name = await _context.HealthWikiContributors.AsNoTracking().Where(c => c.ContributorId == row.ContributorId).Select(c => c.FullName).FirstOrDefaultAsync(ct);
            if (stop)
            {
                _context.HealthWikiFollowers.Remove(row);
                await _context.SaveChangesAsync(ct);
                return FollowWriterResponseModel.Ok("You will get no more of these emails.", name);
            }
            if (row.Status != HealthWikiFollower.StatusConfirmed)
            {
                row.Status = HealthWikiFollower.StatusConfirmed;
                row.ConfirmedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(ct);
            }
            return FollowWriterResponseModel.Ok("You are following this writer.", name);
        }
    }

    public class SendFollowerMailsRequestModel : IRequest<SendFollowerMailsResponseModel> { }

    public class SendFollowerMailsResponseModel
    {
        public int Articles { get; set; }
        public int Sent { get; set; }
        public int NotSent { get; set; }
        public int PendingRemoved { get; set; }
    }

    /// <summary>
    /// Tells followers about articles that have just gone live, including one whose publishing date has now come. Each article is
    /// announced once, to every confirmed follower of its author and accepted co-authors (one email to a reader who follows several).
    /// Run every few minutes by HealthWikiFollowerMailBackgroundService.
    /// </summary>
    public class SendFollowerMailsHandler : IRequestHandler<SendFollowerMailsRequestModel, SendFollowerMailsResponseModel>
    {
        private const int MaxArticlesPerRun = 10;
        private const int MaxEmailsPerArticle = 2000;

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<SendFollowerMailsHandler> _logger;
        private readonly IEmailService? _email;

        public SendFollowerMailsHandler(AppDbContext context, IConfiguration configuration, ILogger<SendFollowerMailsHandler> logger, IEmailService? email = null)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
            _email = email;
        }

        public async Task<SendFollowerMailsResponseModel> Handle(SendFollowerMailsRequestModel request, CancellationToken ct)
        {
            var result = new SendFollowerMailsResponseModel();
            var now = DateTime.UtcNow;

            var stale = await _context.HealthWikiFollowers.Where(f => f.Status == HealthWikiFollower.StatusPending && f.CreatedAt < now - HealthWikiFollowing.PendingLifetime).ToListAsync(ct);
            if (stale.Count > 0)
            {
                _context.HealthWikiFollowers.RemoveRange(stale);
                await _context.SaveChangesAsync(ct);
                result.PendingRemoved = stale.Count;
            }

            var secret = _configuration["Jwt:SecretKey"];
            var baseUrl = ContributorInvites.BaseUrl(_configuration);
            // Without a way to send or a page to link to, leave the articles for a later run.
            if (_email == null || baseUrl == null || string.IsNullOrWhiteSpace(secret) || secret.StartsWith("<")) return result;

            var articles = await _context.HealthArticles
                .Where(a => a.Status == HealthArticle.StatusPublished && a.FollowersNotifiedAt == null && (a.ScheduledFor == null || a.ScheduledFor <= now))
                .OrderBy(a => a.PublishedAt).Take(MaxArticlesPerRun).ToListAsync(ct);

            foreach (var article in articles)
            {
                // Marked first: an email sent twice is worse than one missed.
                article.FollowersNotifiedAt = now;
                await _context.SaveChangesAsync(ct);
                result.Articles++;

                var wentLive = HealthArticleRules.ShownPublishedAt(article) ?? now;
                if (wentLive < now - HealthWikiFollowing.AnnounceWithin) continue;

                var writerIds = await _context.HealthArticleCoAuthors.AsNoTracking()
                    .Where(c => c.ArticleId == article.ArticleId && c.Status == HealthArticleCoAuthor.StatusAccepted).Select(c => c.ContributorId).ToListAsync(ct);
                if (article.AuthorContributorId != null) writerIds.Insert(0, article.AuthorContributorId.Value);
                if (writerIds.Count == 0) continue;

                var names = await _context.HealthWikiContributors.AsNoTracking().Where(c => writerIds.Contains(c.ContributorId) && c.Type != HealthWikiContributor.TypeStaff)
                    .ToDictionaryAsync(c => c.ContributorId, c => c.FullName, ct);
                var followers = await _context.HealthWikiFollowers.AsNoTracking()
                    .Where(f => writerIds.Contains(f.ContributorId) && f.Status == HealthWikiFollower.StatusConfirmed).ToListAsync(ct);
                // One email per reader, named for the first of the article's writers they follow.
                var perReader = followers.Where(f => names.ContainsKey(f.ContributorId))
                    .GroupBy(f => f.Email).Select(g => g.OrderBy(f => writerIds.IndexOf(f.ContributorId)).First()).Take(MaxEmailsPerArticle);

                var url = HealthWikiLinks.PublicArticle(baseUrl, article.Slug, article.Type == HealthArticle.TypeSectorUpdate)!;
                foreach (var f in perReader)
                {
                    if (ct.IsCancellationRequested) return result;
                    var token = HealthWikiFollowing.Token(f.FollowerId, secret);
                    var (subject, body) = HealthWikiEmail.NewArticle(names[f.ContributorId], article.Title, article.Description, url, HealthWikiFollowing.StopLink(baseUrl, token)!);
                    bool sent;
                    try { sent = await _email.SendSubscribedEmailAsync(f.Email, subject, body, HealthWikiFollowing.OneClickStopLink(baseUrl, token)!); }
                    catch (Exception ex) { _logger.LogWarning(ex, "A follower email for {Slug} failed", article.Slug); sent = false; }
                    if (sent) result.Sent++; else result.NotSent++;
                }
            }
            return result;
        }
    }
}
