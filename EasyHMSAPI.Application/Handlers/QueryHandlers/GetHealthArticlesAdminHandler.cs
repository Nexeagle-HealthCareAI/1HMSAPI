using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>All Health Wiki articles in any status, for the CMS (never exposed publicly).</summary>
    public class GetHealthArticlesAdminHandler : IRequestHandler<GetHealthArticlesAdminRequestModel, GetHealthArticlesAdminResponseModel>
    {
        // The CMS list is for people; a hard cap keeps one call from loading every article body.
        private const int MaxRows = 500;

        private readonly AppDbContext _context;

        public GetHealthArticlesAdminHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<GetHealthArticlesAdminResponseModel> Handle(GetHealthArticlesAdminRequestModel request, CancellationToken cancellationToken)
        {
            var query = _context.HealthArticles.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(request.Slug))
            {
                var slug = request.Slug.Trim().ToLowerInvariant();
                query = query.Where(a => a.Slug == slug);
            }
            var status = HealthArticleRules.NormalizeStatus(request.Status);
            if (status != null) query = query.Where(a => a.Status == status);
            var type = HealthArticleRules.NormalizeType(request.Type);
            if (type != null) query = query.Where(a => a.Type == type);

            var articles = await query.OrderByDescending(a => a.UpdatedAt).ThenBy(a => a.Slug).Take(MaxRows).ToListAsync(cancellationToken);
            var ids = articles.Select(a => a.ArticleId).ToList();
            var open = await _context.HealthArticleRevisions.AsNoTracking()
                .Where(r => ids.Contains(r.ArticleId) && (r.Status == HealthArticleRevision.StatusDraft || r.Status == HealthArticleRevision.StatusInReview))
                .ToListAsync(cancellationToken);
            var byArticle = open.ToDictionary(r => r.ArticleId);
            var suggesters = await HealthArticleOrigin.SuggestersOf(_context, ids, cancellationToken);

            var infos = articles.Select(a => HealthArticleAdminMapper.ToInfo(a, byArticle.GetValueOrDefault(a.ArticleId), suggesters.TryGetValue(a.ArticleId, out var s) ? s : null)).ToList();
            // One article opened in the editor: who else is writing it, and what they said to each other.
            if (!string.IsNullOrWhiteSpace(request.Slug) && articles.Count == 1)
                await AddPeopleAndComments(infos[0], articles[0].ArticleId, cancellationToken);

            return new GetHealthArticlesAdminResponseModel { Articles = infos };
        }

        private const int MaxComments = 200;

        private async Task AddPeopleAndComments(HealthArticleAdminInfo info, Guid articleId, CancellationToken ct)
        {
            var co = await _context.HealthArticleCoAuthors.AsNoTracking().Where(c => c.ArticleId == articleId).OrderBy(c => c.InvitedAt).ToListAsync(ct);
            var comments = await _context.HealthArticleComments.AsNoTracking().Where(c => c.ArticleId == articleId)
                .OrderBy(c => c.ResolvedAt != null).ThenByDescending(c => c.CreatedAt).Take(MaxComments).ToListAsync(ct);
            var ids = co.Select(c => c.ContributorId).Concat(comments.Select(c => c.ContributorId)).Distinct().ToList();
            var names = ids.Count == 0
                ? new Dictionary<Guid, string>()
                : await _context.HealthWikiContributors.AsNoTracking().Where(c => ids.Contains(c.ContributorId)).ToDictionaryAsync(c => c.ContributorId, c => c.FullName, ct);
            string NameOf(Guid id) => names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : "A contributor";

            info.CoAuthors = co.Select(c => new HealthArticleAdminCoAuthor { ContributorId = c.ContributorId, Name = NameOf(c.ContributorId), Status = c.Status }).ToList();
            info.Comments = comments.Select(c => new HealthArticleAdminComment
            {
                AuthorName = NameOf(c.ContributorId), Quote = c.Quote, Body = c.Body, CreatedAt = c.CreatedAt, Resolved = c.ResolvedAt != null,
            }).ToList();
        }
    }
}
