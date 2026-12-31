using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>What co-author screens show about a person: only what their articles already show.</summary>
    internal static class CoAuthorView
    {
        public const int MaxCoAuthors = 5;

        public static CoAuthorPerson Of(HealthWikiContributor c, string? status = null) => new()
        {
            ContributorId = c.ContributorId,
            Name = c.FullName,
            Line = string.Join(", ", new[] { HealthArticleRules.IsDoctorType(c.Type) ? c.Qualification : c.RoleTitle, HealthArticleRules.IsDoctorType(c.Type) ? c.Speciality : c.Organisation }
                .Where(s => !string.IsNullOrWhiteSpace(s))),
            Status = status,
        };

        public static async Task<List<CoAuthorPerson>> ListAsync(AppDbContext context, Guid articleId, CancellationToken ct)
        {
            var rows = await context.HealthArticleCoAuthors.AsNoTracking().Where(x => x.ArticleId == articleId).OrderBy(x => x.InvitedAt).ToListAsync(ct);
            var ids = rows.Select(r => r.ContributorId).ToList();
            var people = await context.HealthWikiContributors.AsNoTracking().Where(c => ids.Contains(c.ContributorId)).ToDictionaryAsync(c => c.ContributorId, ct);
            return rows.Where(r => people.ContainsKey(r.ContributorId)).Select(r => Of(people[r.ContributorId], r.Status)).ToList();
        }
    }

    /// <summary>Verified contributors by name, so an author can pick a co-author. At least three letters; at most eight answers.</summary>
    public class SearchContributorsHandler : IRequestHandler<SearchContributorsRequestModel, CoAuthorResponseModel>
    {
        private readonly AppDbContext _context;
        public SearchContributorsHandler(AppDbContext context) { _context = context; }

        public async Task<CoAuthorResponseModel> Handle(SearchContributorsRequestModel r, CancellationToken ct)
        {
            var q = (r.Query ?? string.Empty).Trim();
            if (q.Length < 3) return CoAuthorResponseModel.Ok(new List<CoAuthorPerson>());
            if (q.Length > 60) q = q[..60];
            var found = await _context.HealthWikiContributors.AsNoTracking()
                .Where(c => c.Status == HealthWikiContributor.StatusVerified && c.ContributorId != r.ContributorId && c.FullName.Contains(q))
                .OrderBy(c => c.FullName).Take(8).ToListAsync(ct);
            return CoAuthorResponseModel.Ok(found.Select(c => CoAuthorView.Of(c)).ToList());
        }
    }

    /// <summary>
    /// The author lists, invites and removes co-authors; an invited person can take themself off. Only a verified contributor can be
    /// invited, never the author or the reviewer, and at most five. An invitation is not shown to readers until it is accepted.
    /// </summary>
    public class ChangeCoAuthorsHandler : IRequestHandler<ChangeCoAuthorsRequestModel, CoAuthorResponseModel>
    {
        private readonly AppDbContext _context;
        public ChangeCoAuthorsHandler(AppDbContext context) { _context = context; }

        public async Task<CoAuthorResponseModel> Handle(ChangeCoAuthorsRequestModel r, CancellationToken ct)
        {
            var slug = (r.Slug ?? string.Empty).Trim().ToLowerInvariant();
            var article = await _context.HealthArticles.AsNoTracking().FirstOrDefaultAsync(a => a.Slug == slug, ct);
            if (article == null) return CoAuthorResponseModel.Fail(404, "Article not found.");
            var isAuthor = article.AuthorContributorId == r.ContributorId;
            var mine = await _context.HealthArticleCoAuthors.FirstOrDefaultAsync(x => x.ArticleId == article.ArticleId && x.ContributorId == r.ContributorId, ct);
            // Only the people on the article may see who else is on it.
            if (!isAuthor && mine == null && article.ReviewerContributorId != r.ContributorId) return CoAuthorResponseModel.Fail(404, "Article not found.");

            if (r.Action == ChangeCoAuthorsRequestModel.Invite)
            {
                if (!isAuthor) return CoAuthorResponseModel.Fail(403, "Only the article's author can invite co-authors.");
                if (r.PersonId == null) return CoAuthorResponseModel.Fail(400, "Choose a person.");
                if (r.PersonId == article.AuthorContributorId) return CoAuthorResponseModel.Fail(400, "You are already the author.");
                if (r.PersonId == article.ReviewerContributorId) return CoAuthorResponseModel.Fail(400, "The reviewer of an article cannot also be one of its writers.");
                var person = await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(c => c.ContributorId == r.PersonId, ct);
                if (person == null || person.Status != HealthWikiContributor.StatusVerified) return CoAuthorResponseModel.Fail(400, "Only a contributor whose profile is approved can be a co-author.");
                // A medical article is written by doctors only, the same rule as for its author.
                if (!HealthArticleRules.CanAuthor(article.Type, person.Type)) return CoAuthorResponseModel.Fail(400, "Only doctors can be co-authors of a medical article.");

                var existing = await _context.HealthArticleCoAuthors.FirstOrDefaultAsync(x => x.ArticleId == article.ArticleId && x.ContributorId == person.ContributorId, ct);
                if (existing == null)
                {
                    if (await _context.HealthArticleCoAuthors.CountAsync(x => x.ArticleId == article.ArticleId, ct) >= CoAuthorView.MaxCoAuthors)
                        return CoAuthorResponseModel.Fail(400, $"An article can have up to {CoAuthorView.MaxCoAuthors} co-authors.");
                    _context.HealthArticleCoAuthors.Add(new HealthArticleCoAuthor { ArticleId = article.ArticleId, ContributorId = person.ContributorId, InvitedAt = DateTime.UtcNow });
                    HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "COAUTHOR_INVITED", HealthWikiAudit.ActorContributor, null, $"Invited {person.FullName} as a co-author.");
                }
                // Someone who said no is not asked again by the same article.
                else if (existing.Status == HealthArticleCoAuthor.StatusDeclined)
                    return CoAuthorResponseModel.Fail(409, $"{person.FullName} declined to be a co-author of this article.");
                await _context.SaveChangesAsync(ct);
            }
            else if (r.Action == ChangeCoAuthorsRequestModel.Remove)
            {
                if (!isAuthor && r.PersonId != r.ContributorId) return CoAuthorResponseModel.Fail(403, "Only the article's author can remove a co-author.");
                var row = await _context.HealthArticleCoAuthors.FirstOrDefaultAsync(x => x.ArticleId == article.ArticleId && x.ContributorId == r.PersonId, ct);
                if (row != null)
                {
                    _context.HealthArticleCoAuthors.Remove(row);
                    HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, article.ArticleId, "COAUTHOR_REMOVED", HealthWikiAudit.ActorContributor, null, isAuthor ? "The author removed a co-author." : "A co-author took their name off.");
                    await _context.SaveChangesAsync(ct);
                }
            }
            return CoAuthorResponseModel.Ok(await CoAuthorView.ListAsync(_context, article.ArticleId, ct));
        }
    }

    /// <summary>The invitations waiting for a person, and their yes or no to one. Either way the answer is the list still waiting.</summary>
    public class AnswerCoAuthorInviteHandler : IRequestHandler<AnswerCoAuthorInviteRequestModel, CoAuthorResponseModel>
    {
        private readonly AppDbContext _context;
        public AnswerCoAuthorInviteHandler(AppDbContext context) { _context = context; }

        public async Task<CoAuthorResponseModel> Handle(AnswerCoAuthorInviteRequestModel r, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(r.Slug))
            {
                var slug = r.Slug.Trim().ToLowerInvariant();
                var row = await (from c in _context.HealthArticleCoAuthors
                                 join a in _context.HealthArticles on c.ArticleId equals a.ArticleId
                                 where a.Slug == slug && c.ContributorId == r.ContributorId && c.Status == HealthArticleCoAuthor.StatusInvited
                                 select c).FirstOrDefaultAsync(ct);
                if (row == null) return CoAuthorResponseModel.Fail(404, "This invitation is no longer open.");
                row.Status = r.Accept ? HealthArticleCoAuthor.StatusAccepted : HealthArticleCoAuthor.StatusDeclined;
                row.RespondedAt = DateTime.UtcNow;
                HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityArticle, row.ArticleId, r.Accept ? "COAUTHOR_ACCEPTED" : "COAUTHOR_DECLINED", HealthWikiAudit.ActorContributor, null,
                    r.Accept ? "A co-author accepted." : "A co-author declined.");
                await _context.SaveChangesAsync(ct);
            }

            var waiting = await (from c in _context.HealthArticleCoAuthors.AsNoTracking()
                                 join a in _context.HealthArticles.AsNoTracking() on c.ArticleId equals a.ArticleId
                                 where c.ContributorId == r.ContributorId && c.Status == HealthArticleCoAuthor.StatusInvited
                                 orderby c.InvitedAt descending
                                 select new { a.Slug, a.Title, a.Type, a.AuthorContributorId, c.InvitedAt }).Take(50).ToListAsync(ct);
            var authorIds = waiting.Where(w => w.AuthorContributorId.HasValue).Select(w => w.AuthorContributorId!.Value).Distinct().ToList();
            var names = await _context.HealthWikiContributors.AsNoTracking().Where(c => authorIds.Contains(c.ContributorId)).ToDictionaryAsync(c => c.ContributorId, c => c.FullName, ct);
            return CoAuthorResponseModel.Ok(waiting.Select(w => new CoAuthorInvite
            {
                Slug = w.Slug, Title = w.Title, Type = w.Type, InvitedAt = w.InvitedAt,
                AuthorName = w.AuthorContributorId.HasValue && names.TryGetValue(w.AuthorContributorId.Value, out var n) ? n : null,
            }).ToList());
        }
    }

    /// <summary>
    /// Working notes on an article: its author, accepted co-authors and its reviewer read and add them, and any of them marks one done.
    /// A note may quote the words it is about. Readers never see them.
    /// </summary>
    public class ArticleCommentsHandler : IRequestHandler<ArticleCommentsRequestModel, CoAuthorResponseModel>
    {
        public const int MaxBody = 2000;
        public const int MaxQuote = 500;
        public const int MaxOpen = 100;
        private readonly AppDbContext _context;
        public ArticleCommentsHandler(AppDbContext context) { _context = context; }

        public async Task<CoAuthorResponseModel> Handle(ArticleCommentsRequestModel r, CancellationToken ct)
        {
            var slug = (r.Slug ?? string.Empty).Trim().ToLowerInvariant();
            var article = await _context.HealthArticles.AsNoTracking().FirstOrDefaultAsync(a => a.Slug == slug, ct);
            if (article == null) return CoAuthorResponseModel.Fail(404, "Article not found.");
            var coAuthors = await _context.HealthArticleCoAuthors.AsNoTracking()
                .Where(c => c.ArticleId == article.ArticleId && c.Status == HealthArticleCoAuthor.StatusAccepted).Select(c => c.ContributorId).ToListAsync(ct);
            string? RoleOf(Guid id) => id == article.AuthorContributorId ? ContributorPortalMapper.RoleAuthor
                : id == article.ReviewerContributorId ? ContributorPortalMapper.RoleReviewer
                : coAuthors.Contains(id) ? ContributorPortalMapper.RoleCoAuthor : null;
            if (RoleOf(r.ContributorId) == null) return CoAuthorResponseModel.Fail(404, "Article not found.");

            if (r.Action == ArticleCommentsRequestModel.Add)
            {
                var body = (r.Body ?? string.Empty).Trim();
                var quote = string.IsNullOrWhiteSpace(r.Quote) ? null : string.Join(" ", r.Quote.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (body.Length == 0) return CoAuthorResponseModel.Fail(400, "Write your comment first.");
                if (body.Length > MaxBody) return CoAuthorResponseModel.Fail(400, $"Keep a comment under {MaxBody} characters.");
                if (quote != null && quote.Length > MaxQuote) quote = quote[..MaxQuote];
                if (await _context.HealthArticleComments.CountAsync(c => c.ArticleId == article.ArticleId && c.ResolvedAt == null, ct) >= MaxOpen)
                    return CoAuthorResponseModel.Fail(400, "This article has many open comments. Mark some as done first.");
                _context.HealthArticleComments.Add(new HealthArticleComment
                {
                    CommentId = Guid.NewGuid(), ArticleId = article.ArticleId, ContributorId = r.ContributorId, Quote = quote, Body = body, CreatedAt = DateTime.UtcNow,
                });
                await _context.SaveChangesAsync(ct);
            }
            else if (r.Action == ArticleCommentsRequestModel.Resolve)
            {
                var row = await _context.HealthArticleComments.FirstOrDefaultAsync(c => c.CommentId == r.CommentId && c.ArticleId == article.ArticleId, ct);
                if (row == null) return CoAuthorResponseModel.Fail(404, "Comment not found.");
                if (row.ResolvedAt == null)
                {
                    row.ResolvedAt = DateTime.UtcNow;
                    row.ResolvedByContributorId = r.ContributorId;
                    await _context.SaveChangesAsync(ct);
                }
            }

            var rows = await _context.HealthArticleComments.AsNoTracking().Where(c => c.ArticleId == article.ArticleId)
                .OrderBy(c => c.ResolvedAt != null).ThenByDescending(c => c.CreatedAt).Take(300).ToListAsync(ct);
            var ids = rows.Select(c => c.ContributorId).Distinct().ToList();
            var names = await _context.HealthWikiContributors.AsNoTracking().Where(c => ids.Contains(c.ContributorId)).ToDictionaryAsync(c => c.ContributorId, c => c.FullName, ct);
            return CoAuthorResponseModel.Ok(rows.Select(c => new ArticleCommentInfo
            {
                CommentId = c.CommentId, Quote = c.Quote, Body = c.Body, CreatedAt = c.CreatedAt, Resolved = c.ResolvedAt != null, Mine = c.ContributorId == r.ContributorId,
                ByName = names.TryGetValue(c.ContributorId, out var n) && !string.IsNullOrWhiteSpace(n) ? n : "A contributor",
                // Someone since taken off the article is shown by what they were closest to: a co-author.
                ByRole = RoleOf(c.ContributorId) ?? ContributorPortalMapper.RoleCoAuthor,
            }).ToList());
        }
    }
}
