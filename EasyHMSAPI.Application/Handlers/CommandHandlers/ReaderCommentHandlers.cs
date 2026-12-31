using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class ReaderCommentReply
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        // AUTHOR | COAUTHOR | REVIEWER: who the person is to this article.
        public string Role { get; set; } = null!;
        public string Body { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        // Taken down by the team. Readers never get such a reply; the article's people and the team see it marked.
        public bool TakenDown { get; set; }
        public string? TakenDownReason { get; set; }
    }

    public class ReaderCommentInfo
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
        public string Body { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        // Stopped by the words check until a moderator allows it. Readers never get a held comment; its writer is told once.
        public bool Held { get; set; }
        public List<ReaderCommentReply> Replies { get; set; } = new();

        // For the article's people only.
        public string? ArticleSlug { get; set; }
        public string? ArticleTitle { get; set; }
        public string? ArticleType { get; set; }
        // Reports nobody has looked at yet.
        public int? NewReports { get; set; }
        // Taken down by the team: readers no longer see it. Who and why are kept.
        public bool TakenDown { get; set; }
        public string? TakenDownReason { get; set; }
        public string? TakenDownBy { get; set; }
        public DateTime? TakenDownAt { get; set; }
    }

    public class ReaderCommentsData
    {
        // False when the author switched comments off: what is there stays, nothing new is taken.
        public bool Open { get; set; }
        public List<ReaderCommentInfo> Comments { get; set; } = new();
        // The article's people: held comments and comments with new reports.
        public int Waiting { get; set; }
    }

    public class ReaderCommentsResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public ReaderCommentsData? Data { get; set; }
        public ReaderCommentInfo? Comment { get; set; }

        public static ReaderCommentsResponseModel Fail(int status, string message) => new() { StatusCode = status, Message = message };
    }

    internal static class ReaderComments
    {
        public const string RoleAuthor = "AUTHOR";
        public const string RoleCoAuthor = "COAUTHOR";
        public const string RoleReviewer = "REVIEWER";

        public static string? Secret(IConfiguration configuration)
        {
            var secret = configuration["Jwt:SecretKey"];
            return string.IsNullOrWhiteSpace(secret) || secret.StartsWith("<") ? null : secret;
        }

        /// <summary>One id for a visitor across every article, for the posting limits.</summary>
        public static string VisitorHash(string visitorKey, string secret) => HealthArticleRules.HashVisitorKey(visitorKey, Guid.Empty, secret);

        public static string? VisitorKey(string? input)
        {
            var key = input?.Trim();
            return string.IsNullOrEmpty(key) || key.Length > HealthArticleRules.MaxVisitorKeyLength ? null : key;
        }

        /// <summary>The comments with the replies under each, oldest reply first. <paramref name="parents"/> keeps its order.</summary>
        public static async Task<List<ReaderCommentInfo>> WithReplies(AppDbContext context, List<HealthArticleReaderComment> parents, Dictionary<Guid, HealthArticle> articles, bool forModerators, CancellationToken ct)
        {
            var ids = parents.Select(p => p.CommentId).ToList();
            var replies = ids.Count == 0
                ? new List<HealthArticleReaderComment>()
                : await context.HealthArticleReaderComments.AsNoTracking().Where(c => c.ParentCommentId != null && ids.Contains(c.ParentCommentId.Value) && (forModerators || c.TakenDownAt == null)).OrderBy(c => c.CreatedAt).ToListAsync(ct);
            var coAuthors = await context.HealthArticleCoAuthors.AsNoTracking()
                .Where(c => articles.Keys.Contains(c.ArticleId) && c.Status == HealthArticleCoAuthor.StatusAccepted).Select(c => new { c.ArticleId, c.ContributorId }).ToListAsync(ct);

            string RoleOf(HealthArticleReaderComment reply)
            {
                var a = articles[reply.ArticleId];
                if (reply.ContributorId == a.AuthorContributorId) return RoleAuthor;
                return coAuthors.Any(c => c.ArticleId == a.ArticleId && c.ContributorId == reply.ContributorId) ? RoleCoAuthor : RoleReviewer;
            }

            return parents.Select(p => new ReaderCommentInfo
            {
                Id = p.CommentId, Name = p.AuthorName, Body = p.Body, CreatedAt = p.CreatedAt, Held = p.Status == HealthArticleReaderComment.StatusHeld,
                Replies = replies.Where(r => r.ParentCommentId == p.CommentId)
                    .Select(r => new ReaderCommentReply { Id = r.CommentId, Name = r.AuthorName, Role = RoleOf(r), Body = r.Body, CreatedAt = r.CreatedAt, TakenDown = r.TakenDownAt != null, TakenDownReason = r.TakenDownReason }).ToList(),
                ArticleSlug = forModerators ? articles[p.ArticleId].Slug : null,
                ArticleTitle = forModerators ? articles[p.ArticleId].Title : null,
                ArticleType = forModerators ? articles[p.ArticleId].Type : null,
                NewReports = forModerators ? Math.Max(0, p.ReportCount - p.ReportsSeen) : null,
                TakenDown = p.TakenDownAt != null, TakenDownReason = forModerators ? p.TakenDownReason : null, TakenDownBy = forModerators ? p.TakenDownBy : null, TakenDownAt = forModerators ? p.TakenDownAt : null,
            }).ToList();
        }
    }

    public class ReaderCommentsRequestModel : IRequest<ReaderCommentsResponseModel>
    {
        public const string List = "LIST";
        public const string Add = "ADD";
        public const string Report = "REPORT";

        public string Action { get; set; } = List;
        public string? Slug { get; set; }
        public string? VisitorKey { get; set; }
        public string? Name { get; set; }
        public string? Body { get; set; }
        public Guid? CommentId { get; set; }
    }

    /// <summary>
    /// Readers' comments under a live article. Anyone may comment with a name; a comment shows at once unless the words check holds
    /// it. Nothing is ever removed: a reader can only report a comment, which puts it in front of the article's people.
    /// </summary>
    public class ReaderCommentsHandler : IRequestHandler<ReaderCommentsRequestModel, ReaderCommentsResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;

        public ReaderCommentsHandler(AppDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        public async Task<ReaderCommentsResponseModel> Handle(ReaderCommentsRequestModel r, CancellationToken ct)
        {
            var slug = (r.Slug ?? string.Empty).Trim().ToLowerInvariant();
            var now = DateTime.UtcNow;
            var article = await _context.HealthArticles.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Slug == slug && a.Status == HealthArticle.StatusPublished && (a.ScheduledFor == null || a.ScheduledFor <= now), ct);
            if (article == null) return ReaderCommentsResponseModel.Fail(404, "Article not found.");

            return r.Action switch
            {
                ReaderCommentsRequestModel.Add => await AddAsync(r, article, now, ct),
                ReaderCommentsRequestModel.Report => await ReportAsync(r, article, now, ct),
                _ => await ListAsync(article, ct),
            };
        }

        private async Task<ReaderCommentsResponseModel> ListAsync(HealthArticle article, CancellationToken ct)
        {
            var parents = await _context.HealthArticleReaderComments.AsNoTracking()
                .Where(c => c.ArticleId == article.ArticleId && c.ParentCommentId == null && c.Status == HealthArticleReaderComment.StatusVisible && c.TakenDownAt == null)
                .OrderByDescending(c => c.CreatedAt).Take(ReaderCommentRules.MaxShown).ToListAsync(ct);
            var comments = await ReaderComments.WithReplies(_context, parents, new() { [article.ArticleId] = article }, forModerators: false, ct);
            return new ReaderCommentsResponseModel { Success = true, Data = new ReaderCommentsData { Open = !article.CommentsOff, Comments = comments } };
        }

        private async Task<ReaderCommentsResponseModel> AddAsync(ReaderCommentsRequestModel r, HealthArticle article, DateTime now, CancellationToken ct)
        {
            if (article.CommentsOff) return ReaderCommentsResponseModel.Fail(403, "Comments are closed on this article.");
            var secret = ReaderComments.Secret(_configuration);
            if (secret == null) return ReaderCommentsResponseModel.Fail(503, "This is not available right now.");
            var key = ReaderComments.VisitorKey(r.VisitorKey);
            if (key == null) return ReaderCommentsResponseModel.Fail(400, "visitorKey is required (max 128 characters).");

            var name = ReaderCommentRules.NormalizeName(r.Name);
            if (name == null) return ReaderCommentsResponseModel.Fail(400, $"Enter your name ({ReaderCommentRules.MinName} to {ReaderCommentRules.MaxName} letters, no web addresses or numbers to call).");
            var body = ReaderCommentRules.NormalizeBody(r.Body);
            if (body == null) return ReaderCommentsResponseModel.Fail(400, $"Write a comment of {ReaderCommentRules.MinBody} to {ReaderCommentRules.MaxBody} characters.");
            if (ReaderCommentRules.HasContactDetail(body)) return ReaderCommentsResponseModel.Fail(400, ReaderCommentRules.NoContactDetails);

            var visitor = ReaderComments.VisitorHash(key, secret);
            var recent = await _context.HealthArticleReaderComments.AsNoTracking()
                .Where(c => c.VisitorKeyHash == visitor && c.CreatedAt > now.AddHours(-1)).Select(c => new { c.CommentId, c.ArticleId, c.Body, c.CreatedAt }).ToListAsync(ct);
            // Pressing the button twice: the comment is already there.
            var same = recent.FirstOrDefault(c => c.ArticleId == article.ArticleId && c.Body == body);
            if (same != null)
            {
                var existing = await _context.HealthArticleReaderComments.AsNoTracking().FirstAsync(c => c.CommentId == same.CommentId, ct);
                return Posted(existing);
            }
            if (recent.Any(c => c.CreatedAt > now - ReaderCommentRules.OneEvery)) return ReaderCommentsResponseModel.Fail(429, "Please wait a minute before commenting again.");
            if (recent.Count >= ReaderCommentRules.MaxPerHour) return ReaderCommentsResponseModel.Fail(429, "You have commented a lot in the last hour. Please try again later.");

            var held = ReaderCommentRules.NeedsALook(name + " " + body, _configuration["HealthWiki:BlockedWords"]);
            var row = new HealthArticleReaderComment
            {
                CommentId = Guid.NewGuid(), ArticleId = article.ArticleId, AuthorName = name, Body = body, VisitorKeyHash = visitor, CreatedAt = now,
                Status = held ? HealthArticleReaderComment.StatusHeld : HealthArticleReaderComment.StatusVisible,
            };
            _context.HealthArticleReaderComments.Add(row);
            await _context.SaveChangesAsync(ct);
            return Posted(row);
        }

        private static ReaderCommentsResponseModel Posted(HealthArticleReaderComment c)
        {
            var held = c.Status == HealthArticleReaderComment.StatusHeld;
            return new ReaderCommentsResponseModel
            {
                Success = true,
                Message = held ? "Thank you. Your comment will show once it has been checked." : "Your comment is posted.",
                Comment = new ReaderCommentInfo { Id = c.CommentId, Name = c.AuthorName, Body = c.Body, CreatedAt = c.CreatedAt, Held = held },
            };
        }

        private async Task<ReaderCommentsResponseModel> ReportAsync(ReaderCommentsRequestModel r, HealthArticle article, DateTime now, CancellationToken ct)
        {
            const string thanks = "Thank you. The people who look after this article have been told.";
            var secret = ReaderComments.Secret(_configuration);
            if (secret == null) return ReaderCommentsResponseModel.Fail(503, "This is not available right now.");
            var key = ReaderComments.VisitorKey(r.VisitorKey);
            if (key == null) return ReaderCommentsResponseModel.Fail(400, "visitorKey is required (max 128 characters).");

            var comment = await _context.HealthArticleReaderComments.AsNoTracking()
                .FirstOrDefaultAsync(c => c.CommentId == r.CommentId && c.ArticleId == article.ArticleId && c.Status == HealthArticleReaderComment.StatusVisible && c.TakenDownAt == null, ct);
            if (comment == null) return ReaderCommentsResponseModel.Fail(404, "Comment not found.");

            var visitor = ReaderComments.VisitorHash(key, secret);
            if (await _context.HealthArticleReaderCommentReports.AsNoTracking().AnyAsync(x => x.CommentId == comment.CommentId && x.VisitorKeyHash == visitor, ct))
                return new ReaderCommentsResponseModel { Success = true, Message = thanks };
            if (await _context.HealthArticleReaderCommentReports.AsNoTracking().CountAsync(x => x.VisitorKeyHash == visitor && x.CreatedAt > now.AddHours(-1), ct) >= ReaderCommentRules.MaxReportsPerHour)
                return ReaderCommentsResponseModel.Fail(429, "You have reported a lot in the last hour. Please try again later.");

            _context.HealthArticleReaderCommentReports.Add(new HealthArticleReaderCommentReport { CommentId = comment.CommentId, VisitorKeyHash = visitor, CreatedAt = now });
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Two taps at once: the first one counted.
                _context.ChangeTracker.Clear();
                return new ReaderCommentsResponseModel { Success = true, Message = thanks };
            }
            // A reply is reported through the comment it sits under, which is what the article's people see in their list.
            var target = comment.ParentCommentId ?? comment.CommentId;
            var row = await _context.HealthArticleReaderComments.FirstAsync(c => c.CommentId == target, ct);
            row.ReportCount++;
            await _context.SaveChangesAsync(ct);
            return new ReaderCommentsResponseModel { Success = true, Message = thanks };
        }
    }

    public class ModerateReaderCommentsRequestModel : IRequest<ReaderCommentsResponseModel>
    {
        public const string List = "LIST";
        public const string Allow = "ALLOW";
        public const string Reply = "REPLY";
        public const string Seen = "SEEN";
        public const string Switch = "SWITCH";

        public Guid ContributorId { get; set; }
        public string Action { get; set; } = List;
        public Guid? CommentId { get; set; }
        public string? Body { get; set; }
        // SWITCH: the article, and whether comments are off.
        public string? Slug { get; set; }
        public bool Off { get; set; }
    }

    /// <summary>
    /// What an article's people do with readers' comments: its author, accepted co-authors and its reviewing doctor read them all,
    /// allow one the words check held, reply, and mark reports as looked at. None of them can remove a comment. Only the author
    /// switches comments off for an article, and that only stops new ones.
    /// </summary>
    public class ModerateReaderCommentsHandler : IRequestHandler<ModerateReaderCommentsRequestModel, ReaderCommentsResponseModel>
    {
        public const int MaxReplyLength = 1500;

        private readonly AppDbContext _context;
        public ModerateReaderCommentsHandler(AppDbContext context) { _context = context; }

        public async Task<ReaderCommentsResponseModel> Handle(ModerateReaderCommentsRequestModel r, CancellationToken ct)
        {
            var me = await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == r.ContributorId, ct);
            if (me == null || me.Status == HealthWikiContributor.StatusRejected) return ReaderCommentsResponseModel.Fail(403, "You cannot do this.");

            if (r.Action == ModerateReaderCommentsRequestModel.Switch) return await SwitchAsync(r, ct);

            var coIds = await _context.HealthArticleCoAuthors.AsNoTracking()
                .Where(c => c.ContributorId == r.ContributorId && c.Status == HealthArticleCoAuthor.StatusAccepted).Select(c => c.ArticleId).ToListAsync(ct);
            var mine = _context.HealthArticles.AsNoTracking().Where(a => a.AuthorContributorId == r.ContributorId || coIds.Contains(a.ArticleId)
                || (a.Type == HealthArticle.TypeMedical && a.ReviewerContributorId == r.ContributorId));

            if (r.Action == ModerateReaderCommentsRequestModel.List)
            {
                var articles = await mine.Where(a => a.PublishedAt != null).ToDictionaryAsync(a => a.ArticleId, ct);
                var ids = articles.Keys.ToList();
                var parents = await _context.HealthArticleReaderComments.AsNoTracking()
                    .Where(c => ids.Contains(c.ArticleId) && c.ParentCommentId == null)
                    // What needs a person first: held, then newly reported, then the newest.
                    .OrderByDescending(c => c.TakenDownAt == null && c.Status == HealthArticleReaderComment.StatusHeld).ThenByDescending(c => c.TakenDownAt == null && c.ReportCount > c.ReportsSeen).ThenByDescending(c => c.CreatedAt)
                    .Take(ReaderCommentRules.MaxShown).ToListAsync(ct);
                var waiting = await _context.HealthArticleReaderComments.AsNoTracking()
                    .CountAsync(c => ids.Contains(c.ArticleId) && c.ParentCommentId == null && c.TakenDownAt == null && (c.Status == HealthArticleReaderComment.StatusHeld || c.ReportCount > c.ReportsSeen), ct);
                return new ReaderCommentsResponseModel
                {
                    Success = true,
                    Data = new ReaderCommentsData { Open = true, Waiting = waiting, Comments = await ReaderComments.WithReplies(_context, parents, articles, forModerators: true, ct) },
                };
            }

            var comment = await _context.HealthArticleReaderComments.FirstOrDefaultAsync(c => c.CommentId == r.CommentId && c.ParentCommentId == null, ct);
            var article = comment == null ? null : await mine.FirstOrDefaultAsync(a => a.ArticleId == comment.ArticleId, ct);
            if (comment == null || article == null) return ReaderCommentsResponseModel.Fail(404, "Comment not found.");
            if (comment.TakenDownAt != null) return ReaderCommentsResponseModel.Fail(409, "The NexEagle team has taken this comment down.");

            switch (r.Action)
            {
                case ModerateReaderCommentsRequestModel.Allow:
                    if (comment.Status == HealthArticleReaderComment.StatusHeld)
                    {
                        comment.Status = HealthArticleReaderComment.StatusVisible;
                        comment.AllowedAt = DateTime.UtcNow;
                        comment.AllowedBy = me.FullName.Length > 120 ? me.FullName[..120] : me.FullName;
                    }
                    break;
                case ModerateReaderCommentsRequestModel.Seen:
                    comment.ReportsSeen = comment.ReportCount;
                    break;
                case ModerateReaderCommentsRequestModel.Reply:
                    if (comment.Status != HealthArticleReaderComment.StatusVisible) return ReaderCommentsResponseModel.Fail(409, "Allow the comment first, then reply to it.");
                    var body = (r.Body ?? string.Empty).Trim();
                    if (body.Length < ReaderCommentRules.MinBody || body.Length > MaxReplyLength) return ReaderCommentsResponseModel.Fail(400, $"Write a reply of {ReaderCommentRules.MinBody} to {MaxReplyLength} characters.");
                    _context.HealthArticleReaderComments.Add(new HealthArticleReaderComment
                    {
                        CommentId = Guid.NewGuid(), ArticleId = comment.ArticleId, ParentCommentId = comment.CommentId, ContributorId = me.ContributorId,
                        AuthorName = me.FullName.Length > ReaderCommentRules.MaxName ? me.FullName[..ReaderCommentRules.MaxName] : me.FullName, Body = body.Length > ReaderCommentRules.MaxBody ? body[..ReaderCommentRules.MaxBody] : body,
                        CreatedAt = DateTime.UtcNow,
                    });
                    break;
                default:
                    return ReaderCommentsResponseModel.Fail(400, "Unknown action.");
            }
            await _context.SaveChangesAsync(ct);
            var info = (await ReaderComments.WithReplies(_context, new() { comment }, new() { [article.ArticleId] = article }, forModerators: true, ct)).Single();
            return new ReaderCommentsResponseModel { Success = true, Comment = info };
        }

        private async Task<ReaderCommentsResponseModel> SwitchAsync(ModerateReaderCommentsRequestModel r, CancellationToken ct)
        {
            var slug = (r.Slug ?? string.Empty).Trim().ToLowerInvariant();
            var article = await _context.HealthArticles.FirstOrDefaultAsync(a => a.Slug == slug && a.AuthorContributorId == r.ContributorId, ct);
            if (article == null) return ReaderCommentsResponseModel.Fail(404, "Article not found.");
            if (article.CommentsOff != r.Off)
            {
                article.CommentsOff = r.Off;
                HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, r.Off ? "COMMENTS_OFF" : "COMMENTS_ON", HealthWikiAudit.ActorContributor, null,
                    r.Off ? "The author switched readers' comments off." : "The author switched readers' comments on.");
                await _context.SaveChangesAsync(ct);
            }
            return new ReaderCommentsResponseModel { Success = true, Data = new ReaderCommentsData { Open = !article.CommentsOff } };
        }
    }

    public class TeamReaderCommentsRequestModel : IRequest<ReaderCommentsResponseModel>
    {
        public const string List = "LIST";
        public const string Allow = "ALLOW";
        public const string Seen = "SEEN";
        public const string TakeDown = "TAKE_DOWN";
        public const string PutBack = "PUT_BACK";

        public string Action { get; set; } = List;
        // LIST: waiting (held or newly reported, the default) | all | taken-down.
        public string? Filter { get; set; }
        public Guid? CommentId { get; set; }
        public string? Reason { get; set; }
        public string? ActorName { get; set; }
    }

    /// <summary>
    /// The NexEagle team's view of readers' comments, from the CMS: every article's, with what needs a person first. The team alone
    /// can take a comment or a reply down, always with a reason; the row, who did it and why are kept, and it can be put back.
    /// </summary>
    public class TeamReaderCommentsHandler : IRequestHandler<TeamReaderCommentsRequestModel, ReaderCommentsResponseModel>
    {
        public const int MinReason = 5;
        public const int MaxReason = 300;

        private readonly AppDbContext _context;
        public TeamReaderCommentsHandler(AppDbContext context) { _context = context; }

        public static IQueryable<HealthArticleReaderComment> Waiting(IQueryable<HealthArticleReaderComment> q) =>
            q.Where(c => c.ParentCommentId == null && c.TakenDownAt == null && (c.Status == HealthArticleReaderComment.StatusHeld || c.ReportCount > c.ReportsSeen));

        public async Task<ReaderCommentsResponseModel> Handle(TeamReaderCommentsRequestModel r, CancellationToken ct)
        {
            if (r.Action == TeamReaderCommentsRequestModel.List)
            {
                var all = _context.HealthArticleReaderComments.AsNoTracking();
                var filter = (r.Filter ?? string.Empty).Trim().ToLowerInvariant();
                var query = filter switch
                {
                    "all" => all.Where(c => c.ParentCommentId == null),
                    // A reply that was taken down is found through the comment it sits under.
                    "taken-down" => all.Where(c => c.ParentCommentId == null && (c.TakenDownAt != null || all.Any(x => x.ParentCommentId == c.CommentId && x.TakenDownAt != null))),
                    _ => Waiting(all),
                };
                var parents = await query.OrderByDescending(c => c.TakenDownAt == null && c.Status == HealthArticleReaderComment.StatusHeld)
                    .ThenByDescending(c => c.TakenDownAt == null && c.ReportCount > c.ReportsSeen).ThenByDescending(c => c.CreatedAt).Take(ReaderCommentRules.MaxShown).ToListAsync(ct);
                var articleIds = parents.Select(p => p.ArticleId).Distinct().ToList();
                var articles = await _context.HealthArticles.AsNoTracking().Where(a => articleIds.Contains(a.ArticleId)).ToDictionaryAsync(a => a.ArticleId, ct);
                return new ReaderCommentsResponseModel
                {
                    Success = true,
                    Data = new ReaderCommentsData { Open = true, Waiting = await Waiting(all).CountAsync(ct), Comments = await ReaderComments.WithReplies(_context, parents, articles, forModerators: true, ct) },
                };
            }

            var row = await _context.HealthArticleReaderComments.FirstOrDefaultAsync(c => c.CommentId == r.CommentId, ct);
            if (row == null) return ReaderCommentsResponseModel.Fail(404, "Comment not found.");
            var actor = string.IsNullOrWhiteSpace(r.ActorName) ? "CMS" : r.ActorName.Trim();
            if (actor.Length > 120) actor = actor[..120];
            var who = row.ParentCommentId == null ? $"the comment by {row.AuthorName}" : $"the reply by {row.AuthorName}";

            switch (r.Action)
            {
                case TeamReaderCommentsRequestModel.TakeDown:
                    var reason = (r.Reason ?? string.Empty).Trim();
                    if (reason.Length < MinReason) return ReaderCommentsResponseModel.Fail(400, "Say why the comment is being taken down.");
                    if (reason.Length > MaxReason) return ReaderCommentsResponseModel.Fail(400, $"Keep the reason under {MaxReason} characters.");
                    if (row.TakenDownAt == null)
                    {
                        row.TakenDownAt = DateTime.UtcNow;
                        row.TakenDownBy = actor;
                        row.TakenDownReason = reason;
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, row.ArticleId, "READER_COMMENT_TAKEN_DOWN", HealthWikiAudit.ActorCmsUser, actor, $"Took down {who}: {reason}");
                    }
                    break;
                case TeamReaderCommentsRequestModel.PutBack:
                    if (row.TakenDownAt != null)
                    {
                        row.TakenDownAt = null;
                        row.TakenDownBy = null;
                        row.TakenDownReason = null;
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, row.ArticleId, "READER_COMMENT_PUT_BACK", HealthWikiAudit.ActorCmsUser, actor, $"Put back {who}.");
                    }
                    break;
                case TeamReaderCommentsRequestModel.Allow:
                    if (row.ParentCommentId != null) return ReaderCommentsResponseModel.Fail(400, "A reply is never held.");
                    if (row.Status == HealthArticleReaderComment.StatusHeld)
                    {
                        row.Status = HealthArticleReaderComment.StatusVisible;
                        row.AllowedAt = DateTime.UtcNow;
                        row.AllowedBy = actor;
                    }
                    break;
                case TeamReaderCommentsRequestModel.Seen:
                    if (row.ParentCommentId != null) return ReaderCommentsResponseModel.Fail(400, "Reports are kept on the comment, not on a reply.");
                    row.ReportsSeen = row.ReportCount;
                    break;
                default:
                    return ReaderCommentsResponseModel.Fail(400, "Unknown action.");
            }
            await _context.SaveChangesAsync(ct);

            // Answer with the whole comment, also when a reply under it was the one acted on.
            var parentId = row.ParentCommentId ?? row.CommentId;
            var parent = await _context.HealthArticleReaderComments.AsNoTracking().FirstAsync(c => c.CommentId == parentId, ct);
            var article = await _context.HealthArticles.AsNoTracking().FirstAsync(a => a.ArticleId == parent.ArticleId, ct);
            var info = (await ReaderComments.WithReplies(_context, new() { parent }, new() { [article.ArticleId] = article }, forModerators: true, ct)).Single();
            return new ReaderCommentsResponseModel { Success = true, Comment = info };
        }
    }
}
