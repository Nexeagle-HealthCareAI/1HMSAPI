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
    public class SendWriterNoticesRequestModel : IRequest<SendWriterNoticesResponseModel> { }

    public class SendWriterNoticesResponseModel
    {
        public int CommentEmails { get; set; }
        public int HindiEmails { get; set; }
        public int NotSent { get; set; }
    }

    /// <summary>
    /// Two emails to the people behind an article: the author hears that readers have commented, and the checking doctor hears that
    /// a Hindi version waits for them. Comments are gathered into one email per author, at most one every few hours, and the email
    /// never repeats what a reader wrote. Someone with no email address on file is not told; the page shows them the same thing.
    /// Run every few minutes by HealthWikiFollowerMailBackgroundService.
    /// </summary>
    public class SendWriterNoticesHandler : IRequestHandler<SendWriterNoticesRequestModel, SendWriterNoticesResponseModel>
    {
        // An author gets at most one email about comments in this time, however many readers write.
        public static readonly TimeSpan CommentEmailEvery = TimeSpan.FromHours(3);
        // Something that has waited longer than this (the service was off) is not announced late.
        private static readonly TimeSpan TooOld = TimeSpan.FromDays(3);
        private const int MaxPerRun = 500;

        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<SendWriterNoticesHandler> _logger;
        private readonly IEmailService? _email;

        public SendWriterNoticesHandler(AppDbContext context, IConfiguration configuration, ILogger<SendWriterNoticesHandler> logger, IEmailService? email = null)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
            _email = email;
        }

        public async Task<SendWriterNoticesResponseModel> Handle(SendWriterNoticesRequestModel request, CancellationToken ct)
        {
            var result = new SendWriterNoticesResponseModel();
            var baseUrl = ContributorInvites.BaseUrl(_configuration);
            // Without a way to send or a page to link to, leave everything for a later run.
            if (_email == null || baseUrl == null) return result;
            var now = DateTime.UtcNow;
            await CommentsAsync(result, baseUrl, now, ct);
            await HindiAsync(result, baseUrl, now, ct);
            return result;
        }

        private static string? AddressOf(HealthWikiContributor? c) =>
            c == null ? null : ContributorSecurity.NormalizeEmail(c.LoginEmail) ?? ContributorSecurity.NormalizeEmail(c.Email);

        private async Task CommentsAsync(SendWriterNoticesResponseModel result, string baseUrl, DateTime now, CancellationToken ct)
        {
            // What readers wrote (not the article's own people's replies) that its author has not been told about.
            var fresh = await (from c in _context.HealthArticleReaderComments
                               join a in _context.HealthArticles on c.ArticleId equals a.ArticleId
                               where c.AuthorToldAt == null && c.ParentCommentId == null && c.ContributorId == null
                               orderby c.CreatedAt
                               select new { Comment = c, a.AuthorContributorId, a.Title }).Take(MaxPerRun).ToListAsync(ct);
            if (fresh.Count == 0) return;

            foreach (var mine in fresh.GroupBy(x => x.AuthorContributorId))
            {
                if (ct.IsCancellationRequested) return;
                var author = mine.Key == null ? null : await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == mine.Key, ct);
                var to = AddressOf(author);
                var worthTelling = mine.Where(x => x.Comment.TakenDownAt == null && x.Comment.CreatedAt > now - TooOld).ToList();
                if (to != null && worthTelling.Count > 0)
                {
                    var since = now - CommentEmailEvery;
                    var toldLately = await (from c in _context.HealthArticleReaderComments.AsNoTracking()
                                            join a in _context.HealthArticles.AsNoTracking() on c.ArticleId equals a.ArticleId
                                            where a.AuthorContributorId == mine.Key && c.AuthorToldAt > since
                                            select c.CommentId).AnyAsync(ct);
                    // Wait: these join the next email.
                    if (toldLately) continue;
                }

                // Marked first: an email sent twice is worse than one missed.
                foreach (var x in mine) x.Comment.AuthorToldAt = now;
                await _context.SaveChangesAsync(ct);
                if (to == null || worthTelling.Count == 0) continue;

                var perArticle = worthTelling.GroupBy(x => x.Title).Select(g => (Title: g.Key, Count: g.Count())).OrderByDescending(g => g.Count).ToList();
                var held = worthTelling.Count(x => x.Comment.Status == HealthArticleReaderComment.StatusHeld);
                var (subject, body) = HealthWikiEmail.ReaderComments(author!.FullName, perArticle, held, HealthWikiLinks.Readers(baseUrl)!);
                if (await SendAsync(to, subject, body, "readers' comments")) result.CommentEmails++; else result.NotSent++;
            }
        }

        private async Task HindiAsync(SendWriterNoticesResponseModel result, string baseUrl, DateTime now, CancellationToken ct)
        {
            var waiting = await (from t in _context.HealthArticleTranslations
                                 join a in _context.HealthArticles on t.ArticleId equals a.ArticleId
                                 where t.Status == HealthArticleTranslation.StatusInReview && t.ReviewerToldAt == null
                                 orderby t.SubmittedAt
                                 select new { Row = t, Article = a }).Take(MaxPerRun).ToListAsync(ct);

            foreach (var w in waiting)
            {
                if (ct.IsCancellationRequested) return;
                w.Row.ReviewerToldAt = now;
                await _context.SaveChangesAsync(ct);
                if (w.Article.Status != HealthArticle.StatusPublished || w.Row.SubmittedAt < now - TooOld) continue;

                var author = w.Article.AuthorContributorId == null ? null
                    : await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == w.Article.AuthorContributorId, ct);
                var doctorId = HindiVersionSteps.CheckingDoctor(w.Article, author);
                var doctor = doctorId == null ? null : await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == doctorId, ct);
                var to = AddressOf(doctor);
                if (to == null) continue;

                var (subject, body) = HealthWikiEmail.HindiWaiting(doctor!.FullName, w.Article.Title, HealthWikiLinks.Hindi(baseUrl, w.Article.Slug)!);
                if (await SendAsync(to, subject, body, "a Hindi version to check")) result.HindiEmails++; else result.NotSent++;
            }
        }

        private async Task<bool> SendAsync(string to, string subject, string body, string what)
        {
            try
            {
                return await _email!.SendInvitationEmailAsync(to, subject, body);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A Health Wiki email about {What} failed", what);
                return false;
            }
        }
    }
}
