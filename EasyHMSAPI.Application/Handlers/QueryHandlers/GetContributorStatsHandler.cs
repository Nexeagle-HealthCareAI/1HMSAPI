using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    public class GetContributorStatsRequestModel : IRequest<GetContributorStatsResponseModel>
    {
        public Guid ContributorId { get; set; }
        public int? Days { get; set; }
    }

    public class ContributorStatsDay
    {
        public DateTime Date { get; set; }
        public int Views { get; set; }
        public int Likes { get; set; }
    }

    public class ContributorStatsArticle
    {
        public string Slug { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string Title { get; set; } = null!;
        public DateTime? PublishedAt { get; set; }
        // AUTHOR | COAUTHOR
        public string MyRole { get; set; } = null!;
        public long Views { get; set; }
        public long Likes { get; set; }
        public int PeriodViews { get; set; }
        public int PeriodLikes { get; set; }
    }

    public class ContributorStatsInfo
    {
        public int Days { get; set; }
        public long TotalViews { get; set; }
        public long TotalLikes { get; set; }
        public int PeriodViews { get; set; }
        public int PeriodLikes { get; set; }
        // The same number of days just before this period, to say whether readership is growing.
        public int PreviousViews { get; set; }
        // Readers who confirmed that they want this writer's new articles by email.
        public int Followers { get; set; }
        public List<ContributorStatsDay> Daily { get; set; } = new();
        public List<ContributorStatsArticle> Articles { get; set; } = new();
    }

    public class GetContributorStatsResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public ContributorStatsInfo? Data { get; set; }
    }

    /// <summary>
    /// How a writer's live articles are being read: totals, a day-by-day line for the last 7, 30 or 90 days, and each article's share.
    /// Counts the articles they wrote and the ones they are an accepted co-author of. Days are UTC, as the counters are kept.
    /// </summary>
    public class GetContributorStatsHandler : IRequestHandler<GetContributorStatsRequestModel, GetContributorStatsResponseModel>
    {
        public static readonly int[] AllowedDays = { 7, 30, 90 };
        private const int MaxArticles = 500;

        private readonly AppDbContext _context;
        public GetContributorStatsHandler(AppDbContext context) { _context = context; }

        public async Task<GetContributorStatsResponseModel> Handle(GetContributorStatsRequestModel r, CancellationToken ct)
        {
            var days = AllowedDays.Contains(r.Days ?? 0) ? r.Days!.Value : 30;
            var now = DateTime.UtcNow;
            var today = now.Date;
            var from = today.AddDays(-(days - 1));
            var previousFrom = from.AddDays(-days);

            var coIds = await _context.HealthArticleCoAuthors.AsNoTracking()
                .Where(c => c.ContributorId == r.ContributorId && c.Status == HealthArticleCoAuthor.StatusAccepted)
                .Select(c => c.ArticleId).ToListAsync(ct);
            var articles = await _context.HealthArticles.AsNoTracking()
                .Where(a => a.Status == HealthArticle.StatusPublished && (a.ScheduledFor == null || a.ScheduledFor <= now)
                    && (a.AuthorContributorId == r.ContributorId || coIds.Contains(a.ArticleId)))
                .OrderByDescending(a => a.ViewCount).ThenBy(a => a.Slug).Take(MaxArticles)
                .Select(a => new { a.ArticleId, a.Slug, a.Type, a.Title, a.PublishedAt, a.ScheduledFor, a.AuthorContributorId, a.ViewCount, a.LikeCount })
                .ToListAsync(ct);

            var ids = articles.Select(a => a.ArticleId).ToList();
            var rows = ids.Count == 0
                ? new List<HealthArticleStatDaily>()
                : await _context.HealthArticleStatDailies.AsNoTracking().Where(d => ids.Contains(d.ArticleId) && d.StatDate >= previousFrom).ToListAsync(ct);
            var inPeriod = rows.Where(d => d.StatDate.Date >= from).ToList();
            var byArticle = inPeriod.GroupBy(d => d.ArticleId).ToDictionary(g => g.Key, g => (Views: g.Sum(d => d.Views), Likes: g.Sum(d => d.Likes)));
            var byDay = inPeriod.GroupBy(d => d.StatDate.Date).ToDictionary(g => g.Key, g => (Views: g.Sum(d => d.Views), Likes: g.Sum(d => d.Likes)));

            var info = new ContributorStatsInfo
            {
                Days = days,
                Followers = await _context.HealthWikiFollowers.AsNoTracking().CountAsync(f => f.ContributorId == r.ContributorId && f.Status == HealthWikiFollower.StatusConfirmed, ct),
                TotalViews = articles.Sum(a => a.ViewCount),
                TotalLikes = articles.Sum(a => a.LikeCount),
                PeriodViews = inPeriod.Sum(d => d.Views),
                PeriodLikes = inPeriod.Sum(d => d.Likes),
                PreviousViews = rows.Where(d => d.StatDate.Date < from).Sum(d => d.Views),
                Daily = Enumerable.Range(0, days).Select(i => from.AddDays(i)).Select(d => new ContributorStatsDay
                {
                    Date = DateTime.SpecifyKind(d, DateTimeKind.Utc),
                    Views = byDay.TryGetValue(d, out var v) ? v.Views : 0,
                    Likes = byDay.TryGetValue(d, out var l) ? l.Likes : 0,
                }).ToList(),
                Articles = articles.Select(a => new ContributorStatsArticle
                {
                    Slug = a.Slug, Type = a.Type, Title = a.Title,
                    PublishedAt = a.PublishedAt != null && a.ScheduledFor != null && a.ScheduledFor > a.PublishedAt ? a.ScheduledFor : a.PublishedAt,
                    MyRole = a.AuthorContributorId == r.ContributorId ? ContributorPortalMapper.RoleAuthor : ContributorPortalMapper.RoleCoAuthor,
                    Views = a.ViewCount, Likes = a.LikeCount,
                    PeriodViews = byArticle.TryGetValue(a.ArticleId, out var p) ? p.Views : 0,
                    PeriodLikes = byArticle.TryGetValue(a.ArticleId, out var q) ? q.Likes : 0,
                }).ToList(),
            };
            return new GetContributorStatsResponseModel { Success = true, Data = info };
        }
    }
}
