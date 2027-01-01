using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class HindiVersionText
    {
        public string Title { get; set; } = null!;
        public string? Description { get; set; }
        public string Content { get; set; } = null!;
    }

    public class HindiVersionInfo
    {
        public string Slug { get; set; } = null!;
        public string ArticleType { get; set; } = null!;
        // The English the Hindi is made from, to read side by side.
        public HindiVersionText English { get; set; } = null!;
        // The working copy, or null when nobody has started.
        public HindiVersionText? Hindi { get; set; }
        // NONE | DRAFT | IN_REVIEW | PUBLISHED: where the working copy stands.
        public string Status { get; set; } = "NONE";
        // Readers see a Hindi version now (which may be older than the working copy).
        public bool Live { get; set; }
        // The English changed after the live Hindi version was checked against it.
        public bool OutOfDate { get; set; }
        public bool MachineDrafted { get; set; }
        public string? ReviewerNote { get; set; }
        public DateTime? UpdatedAt { get; set; }
        // What the signed-in person may do.
        public bool CanEdit { get; set; }
        // The author's own check puts it live (a sector update, or a verified doctor's own article); otherwise the reviewing doctor approves.
        public bool PublishesDirectly { get; set; }
        public bool CanSubmit { get; set; }
        public bool CanReview { get; set; }
        public string? ReviewerName { get; set; }
    }

    public class HindiReviewItem
    {
        public string Slug { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string HindiTitle { get; set; } = null!;
        public DateTime? SubmittedAt { get; set; }
    }

    public class HindiVersionResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public HindiVersionInfo? Data { get; set; }
        public List<HindiReviewItem>? Waiting { get; set; }

        public static HindiVersionResponseModel Fail(int status, string message) => new() { StatusCode = status, Message = message };
    }

    public class HindiVersionRequestModel : IRequest<HindiVersionResponseModel>
    {
        public const string Get = "GET";
        public const string MachineDraft = "MACHINE_DRAFT";
        public const string Save = "SAVE";
        public const string Submit = "SUBMIT";
        public const string Review = "REVIEW";
        public const string Waiting = "WAITING";

        public Guid ContributorId { get; set; }
        public string Action { get; set; } = Get;
        public string? Slug { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Content { get; set; }
        // MACHINE_DRAFT: write over a working copy that already has text.
        public bool Replace { get; set; }
        // REVIEW
        public bool Approve { get; set; }
        public string? Note { get; set; }
    }

    /// <summary>
    /// The Hindi version of a live article. Its author and accepted co-authors write it, starting from a machine draft if they wish;
    /// a person always reads it before readers do. The author's own check publishes it for a sector update or a verified doctor's
    /// own article; a medical article that had a reviewing doctor goes to that doctor, as the English did. The live version stays
    /// up while a new one is written, and is marked out of date when the English has changed since.
    /// </summary>
    public class HindiVersionHandler : IRequestHandler<HindiVersionRequestModel, HindiVersionResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IHealthWikiTranslator? _translator;

        public HindiVersionHandler(AppDbContext context, IHealthWikiTranslator? translator = null)
        {
            _context = context;
            _translator = translator;
        }

        public async Task<HindiVersionResponseModel> Handle(HindiVersionRequestModel r, CancellationToken ct)
        {
            var me = await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == r.ContributorId, ct);
            if (me == null || !ContributorPortalRules.IsProfileAccepted(me.Status)) return HindiVersionResponseModel.Fail(403, "You cannot do this.");

            if (r.Action == HindiVersionRequestModel.Waiting)
            {
                var waiting = await (from t in _context.HealthArticleTranslations.AsNoTracking()
                                     join a in _context.HealthArticles.AsNoTracking() on t.ArticleId equals a.ArticleId
                                     where t.Status == HealthArticleTranslation.StatusInReview && a.ReviewerContributorId == me.ContributorId && a.Status == HealthArticle.StatusPublished
                                     orderby t.SubmittedAt
                                     select new HindiReviewItem { Slug = a.Slug, Title = a.Title, HindiTitle = t.Title, SubmittedAt = t.SubmittedAt }).Take(100).ToListAsync(ct);
                return new HindiVersionResponseModel { Success = true, Waiting = waiting };
            }

            var slug = (r.Slug ?? string.Empty).Trim().ToLowerInvariant();
            var article = await _context.HealthArticles.FirstOrDefaultAsync(a => a.Slug == slug && a.Status == HealthArticle.StatusPublished, ct);
            if (article == null) return HindiVersionResponseModel.Fail(404, "Article not found. A Hindi version can be written once the article is published.");

            var isAuthor = article.AuthorContributorId == me.ContributorId;
            var isCoAuthor = !isAuthor && await _context.HealthArticleCoAuthors.AsNoTracking()
                .AnyAsync(c => c.ArticleId == article.ArticleId && c.ContributorId == me.ContributorId && c.Status == HealthArticleCoAuthor.StatusAccepted, ct);
            // The doctor who reviewed the English, when that was someone other than the author.
            var reviewerId = article.Type == HealthArticle.TypeMedical && article.ReviewerContributorId != null && article.ReviewerContributorId != article.AuthorContributorId
                ? article.ReviewerContributorId : null;
            var isReviewer = reviewerId == me.ContributorId;
            if (!isAuthor && !isCoAuthor && !isReviewer) return HindiVersionResponseModel.Fail(404, "Article not found.");

            var author = article.AuthorContributorId == null ? null
                : await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == article.AuthorContributorId, ct);
            // Whose check is enough: a sector update is the author's own; a medical article with no separate reviewer was a verified doctor's own.
            var direct = article.Type == HealthArticle.TypeSectorUpdate
                || (reviewerId == null && author != null && HealthArticleRules.CanSelfPublish(author.Type, author.Status));
            var row = await _context.HealthArticleTranslations.FirstOrDefaultAsync(t => t.ArticleId == article.ArticleId && t.Lang == HealthArticleTranslation.Hindi, ct);
            var writers = isAuthor || isCoAuthor;
            var now = DateTime.UtcNow;

            switch (r.Action)
            {
                case HindiVersionRequestModel.Get:
                    break;

                case HindiVersionRequestModel.MachineDraft:
                {
                    if (!writers) return HindiVersionResponseModel.Fail(403, "Only the article's writers can do this.");
                    if (row?.Status == HealthArticleTranslation.StatusInReview) return HindiVersionResponseModel.Fail(409, "The Hindi version is with the reviewing doctor. It can be changed once they have answered.");
                    if (row != null && !string.IsNullOrWhiteSpace(row.Content) && !r.Replace)
                        return HindiVersionResponseModel.Fail(409, "There is already Hindi text. A new draft would replace it.");
                    if (row?.MachineDraftedAt > now - HealthArticleTranslations.MachineDraftEvery)
                        return HindiVersionResponseModel.Fail(429, "A draft was made a moment ago. Please wait two minutes before asking for another.");
                    if (article.Content.Length > HealthArticleTranslations.MaxSourceLength)
                        return HindiVersionResponseModel.Fail(413, "This article is too long for an automatic draft. Please write the Hindi by hand.");
                    const string failed = "The automatic draft could not be made just now. Try again in a while, or write the Hindi by hand.";
                    if (_translator == null) return HindiVersionResponseModel.Fail(503, failed);

                    var title = await _translator.ToHindiAsync(article.Title, false, ct);
                    var description = string.IsNullOrWhiteSpace(article.Description) ? null : await _translator.ToHindiAsync(article.Description, false, ct);
                    var content = await _translator.ToHindiAsync(article.Content, true, ct);
                    if (title == null || content == null || (description == null && !string.IsNullOrWhiteSpace(article.Description)))
                        return HindiVersionResponseModel.Fail(503, failed);

                    row ??= Add(article.ArticleId);
                    row.Title = Cut(title.Replace('\n', ' ').Trim(), HealthArticleRules.MaxTitleLength);
                    row.Description = description == null ? null : Cut(description.Trim(), HealthArticleRules.MaxDescriptionLength);
                    row.Content = content;
                    row.Status = HealthArticleTranslation.StatusDraft;
                    row.MachineDraftedAt = now;
                    row.ReviewerNote = null;
                    Touch(row, me, now);
                    await _context.SaveChangesAsync(ct);
                    break;
                }

                case HindiVersionRequestModel.Save:
                {
                    if (!writers) return HindiVersionResponseModel.Fail(403, "Only the article's writers can do this.");
                    if (row?.Status == HealthArticleTranslation.StatusInReview) return HindiVersionResponseModel.Fail(409, "The Hindi version is with the reviewing doctor. It can be changed once they have answered.");
                    var problem = Problem(r.Title, r.Description, r.Content, requireContent: false);
                    if (problem != null) return HindiVersionResponseModel.Fail(400, problem);
                    row ??= Add(article.ArticleId);
                    row.Title = r.Title!.Trim();
                    row.Description = string.IsNullOrWhiteSpace(r.Description) ? null : r.Description.Trim();
                    row.Content = r.Content ?? string.Empty;
                    // Any change after it went live is a new working copy: readers keep the live one until this is approved.
                    row.Status = HealthArticleTranslation.StatusDraft;
                    Touch(row, me, now);
                    await _context.SaveChangesAsync(ct);
                    break;
                }

                case HindiVersionRequestModel.Submit:
                {
                    if (!isAuthor) return HindiVersionResponseModel.Fail(403, "Only the article's author can publish the Hindi version.");
                    if (row == null) return HindiVersionResponseModel.Fail(409, "Write the Hindi version first.");
                    if (row.Status != HealthArticleTranslation.StatusDraft) return HindiVersionResponseModel.Fail(409, row.Status == HealthArticleTranslation.StatusInReview ? "It is already with the reviewing doctor." : "There is nothing new to publish.");
                    var problem = Problem(row.Title, row.Description, row.Content, requireContent: true);
                    if (problem != null) return HindiVersionResponseModel.Fail(400, problem);
                    if (!row.Content.Any(c => c >= '\u0900' && c <= '\u097F')) return HindiVersionResponseModel.Fail(400, "The text has no Hindi in it yet.");
                    if (direct)
                    {
                        GoLive(row, article, me.FullName, now);
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "HINDI_PUBLISHED", HealthWikiAudit.ActorContributor, me.FullName, "Published the Hindi version.");
                    }
                    else if (reviewerId != null)
                    {
                        row.Status = HealthArticleTranslation.StatusInReview;
                        row.SubmittedAt = now;
                        row.ReviewerNote = null;
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "HINDI_SUBMITTED", HealthWikiAudit.ActorContributor, me.FullName, "Sent the Hindi version to the reviewing doctor.");
                    }
                    else
                    {
                        return HindiVersionResponseModel.Fail(409, "This article has no reviewing doctor to check the Hindi version. Ask the NexEagle team to name one.");
                    }
                    await _context.SaveChangesAsync(ct);
                    break;
                }

                case HindiVersionRequestModel.Review:
                {
                    if (!isReviewer) return HindiVersionResponseModel.Fail(403, "Only the doctor who reviewed this article can do this.");
                    if (row?.Status != HealthArticleTranslation.StatusInReview) return HindiVersionResponseModel.Fail(409, "There is no Hindi version waiting for you on this article.");
                    var note = (r.Note ?? string.Empty).Trim();
                    if (note.Length > HealthArticleTranslations.MaxNoteLength) return HindiVersionResponseModel.Fail(400, $"Keep the note under {HealthArticleTranslations.MaxNoteLength} characters.");
                    if (r.Approve)
                    {
                        GoLive(row, article, me.FullName, now);
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "HINDI_APPROVED", HealthWikiAudit.ActorContributor, me.FullName, "Approved the Hindi version.");
                    }
                    else
                    {
                        if (note.Length < 3) return HindiVersionResponseModel.Fail(400, "Say what needs to change.");
                        row.Status = HealthArticleTranslation.StatusDraft;
                        row.ReviewerNote = note;
                        HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "HINDI_RETURNED", HealthWikiAudit.ActorContributor, me.FullName, "Sent the Hindi version back: " + note);
                    }
                    await _context.SaveChangesAsync(ct);
                    break;
                }

                default:
                    return HindiVersionResponseModel.Fail(400, "Unknown action.");
            }

            var reviewerName = reviewerId == null ? null
                : await _context.HealthWikiContributors.AsNoTracking().Where(c => c.ContributorId == reviewerId).Select(c => c.FullName).FirstOrDefaultAsync(ct);
            var waitingOnReviewer = row?.Status == HealthArticleTranslation.StatusInReview;
            return new HindiVersionResponseModel
            {
                Success = true,
                Data = new HindiVersionInfo
                {
                    Slug = article.Slug, ArticleType = article.Type,
                    English = new HindiVersionText { Title = article.Title, Description = article.Description, Content = article.Content },
                    Hindi = row == null ? null : new HindiVersionText { Title = row.Title, Description = row.Description, Content = row.Content },
                    Status = row?.Status ?? "NONE",
                    Live = row != null && HealthArticleTranslations.IsLive(row),
                    OutOfDate = row != null && HealthArticleTranslations.IsOutOfDate(row, article),
                    MachineDrafted = row?.MachineDraftedAt != null,
                    ReviewerNote = row?.ReviewerNote,
                    UpdatedAt = row?.UpdatedAt,
                    CanEdit = writers && !waitingOnReviewer,
                    PublishesDirectly = direct,
                    CanSubmit = isAuthor && row?.Status == HealthArticleTranslation.StatusDraft && (direct || reviewerId != null),
                    CanReview = isReviewer && waitingOnReviewer,
                    ReviewerName = reviewerName,
                },
            };
        }

        private HealthArticleTranslation Add(Guid articleId)
        {
            var row = new HealthArticleTranslation { ArticleId = articleId, Lang = HealthArticleTranslation.Hindi, Title = string.Empty, Content = string.Empty };
            _context.HealthArticleTranslations.Add(row);
            return row;
        }

        private static void Touch(HealthArticleTranslation row, HealthWikiContributor me, DateTime now)
        {
            row.UpdatedAt = now;
            row.UpdatedByContributorId = me.ContributorId;
        }

        /// <summary>The working copy becomes what readers see, checked against the English as it stands now.</summary>
        private static void GoLive(HealthArticleTranslation row, HealthArticle article, string approvedBy, DateTime now)
        {
            row.LiveTitle = row.Title;
            row.LiveDescription = row.Description;
            row.LiveContent = row.Content;
            row.LiveSourceHash = HealthArticleTranslations.SourceHash(article);
            row.Status = HealthArticleTranslation.StatusPublished;
            row.PublishedAt = now;
            row.ApprovedByName = Cut(approvedBy, 200);
            row.ReviewerNote = null;
        }

        private static string? Problem(string? title, string? description, string? content, bool requireContent)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > HealthArticleRules.MaxTitleLength) return $"Give the Hindi version a title (up to {HealthArticleRules.MaxTitleLength} characters).";
            if (description != null && description.Trim().Length > HealthArticleRules.MaxDescriptionLength) return $"Keep the summary under {HealthArticleRules.MaxDescriptionLength} characters.";
            if (requireContent && string.IsNullOrWhiteSpace(content)) return "The Hindi version has no text yet.";
            if ((content?.Length ?? 0) > HealthArticleTranslations.MaxSourceLength * 2) return "The text is too long.";
            return null;
        }

        private static string Cut(string s, int max) => s.Length > max ? s[..max] : s;
    }
}
