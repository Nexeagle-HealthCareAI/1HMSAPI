using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// Published Health Wiki articles only. DRAFT / IN_REVIEW rows and pending edits never leave the database through
    /// this handler: the text returned is always the live text. Newest first. The table is small, so no cache layer
    /// (Doctor Dekho caches itself). Contributor mobile and email are never selected.
    /// </summary>
    public class GetPublicHealthArticlesHandler : IRequestHandler<GetPublicHealthArticlesRequestModel, GetPublicHealthArticlesResponseModel>
    {
        private const int MaxPageSize = 500;

        private readonly AppDbContext _context;

        public GetPublicHealthArticlesHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<GetPublicHealthArticlesResponseModel> Handle(GetPublicHealthArticlesRequestModel request, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            var query = _context.HealthArticles
                .AsNoTracking()
                // Published, and not held back for a date the author chose.
                .Where(a => a.Status == HealthArticle.StatusPublished && (a.ScheduledFor == null || a.ScheduledFor <= now));

            if (!string.IsNullOrWhiteSpace(request.Slug))
            {
                var slug = request.Slug.Trim().ToLowerInvariant();
                query = query.Where(a => a.Slug == slug);
            }

            var pageSize = request.PageSize < 1 ? 100 : Math.Min(request.PageSize, MaxPageSize);

            var articles = await query
                .OrderByDescending(a => a.ScheduledFor != null && a.ScheduledFor > a.PublishedAt ? a.ScheduledFor : a.PublishedAt)
                .ThenBy(a => a.Slug)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            var articleIds = articles.Select(a => a.ArticleId).ToList();
            var coAuthors = (await _context.HealthArticleCoAuthors.AsNoTracking()
                    .Where(c => articleIds.Contains(c.ArticleId) && c.Status == HealthArticleCoAuthor.StatusAccepted)
                    .OrderBy(c => c.InvitedAt).ToListAsync(cancellationToken))
                .GroupBy(c => c.ArticleId).ToDictionary(g => g.Key, g => g.Select(c => c.ContributorId).ToList());

            var ids = articles.SelectMany(a => new[] { a.AuthorContributorId, a.ReviewerContributorId })
                .Where(i => i.HasValue).Select(i => i!.Value).Concat(coAuthors.Values.SelectMany(v => v)).Distinct().ToList();
            var people = ids.Count == 0
                ? new Dictionary<Guid, PersonRow>()
                : (await _context.HealthWikiContributors.AsNoTracking()
                    .Where(c => ids.Contains(c.ContributorId))
                    .Select(c => new PersonRow
                    {
                        Id = c.ContributorId, FullName = c.FullName, Type = c.Type, Status = c.Status, Speciality = c.Speciality,
                        Qualification = c.Qualification, RoleTitle = c.RoleTitle, Organisation = c.Organisation, Profession = c.Profession, PhotoUrl = c.PhotoUrl,
                        RegistrationNumber = c.RegistrationNumber, RegistrationCouncil = c.RegistrationCouncil,
                        Bio = c.Bio, LinkedInUrl = c.LinkedInUrl, OrcidId = c.OrcidId, ScholarUrl = c.ScholarUrl, WebsiteUrl = c.WebsiteUrl, DoctorId = c.DoctorId,
                        // A hospital doctor is verified in the CMS doctor list; read that flag live so the badge disappears the moment it is unmarked.
                        DoctorRegistrationVerified = c.DoctorId != null && _context.Doctors.Any(d => d.DoctorID == c.DoctorId && d.IsRegistrationVerified),
                    })
                    .ToListAsync(cancellationToken)).ToDictionary(p => p.Id);

            var shownIds = articles.Select(a => a.ArticleId).ToList();
            var hindi = shownIds.Count == 0
                ? new Dictionary<Guid, HealthArticleTranslation>()
                : (await _context.HealthArticleTranslations.AsNoTracking()
                    .Where(t => shownIds.Contains(t.ArticleId) && t.Lang == HealthArticleTranslation.Hindi && t.LiveContent != null && t.LiveTitle != null)
                    .ToListAsync(cancellationToken)).Where(HealthArticleTranslations.IsLive).ToDictionary(t => t.ArticleId);

            return new GetPublicHealthArticlesResponseModel
            {
                Articles = articles.Select(a => new PublicHealthArticleInfo
                {
                    Id = a.Slug,
                    Type = a.Type,
                    Title = a.Title,
                    Description = a.Description,
                    Content = a.Content,
                    CoverImageUrl = a.CoverImageUrl,
                    CoverImageAlt = a.CoverImageAlt,
                    RelatedConditionSlug = a.RelatedConditionSlug,
                    Disclosure = a.Disclosure,
                    References = a.References,
                    Tags = HealthArticleRules.SplitTags(a.Tags),
                    CoAuthors = coAuthors.TryGetValue(a.ArticleId, out var others)
                        ? others.Where(id => id != a.AuthorContributorId).Select(id => ToAuthor(id, people)).Where(p => p != null).Select(p => p!).ToList()
                        : new List<PublicArticlePerson>(),
                    Kind = a.Type == HealthArticle.TypeSectorUpdate ? a.Kind : null,
                    Author = ToAuthor(a.AuthorContributorId, people),
                    // A sector update never exposes a reviewer, whatever is stored.
                    Reviewer = a.Type == HealthArticle.TypeMedical ? ToReviewer(a.ReviewerContributorId, people) : null,
                    PublishedAt = HealthArticleRules.ShownPublishedAt(a),
                    UpdatedAt = a.UpdatedAt,
                    Hindi = hindi.TryGetValue(a.ArticleId, out var h)
                        ? new PublicArticleHindi { Title = h.LiveTitle!, Description = h.LiveDescription, Content = h.LiveContent!, OutOfDate = HealthArticleTranslations.IsOutOfDate(h, a) }
                        : null,
                }).ToList(),
            };
        }

        private static PublicArticlePerson? ToAuthor(Guid? id, Dictionary<Guid, PersonRow> people)
        {
            if (!id.HasValue || !people.TryGetValue(id.Value, out var p)) return null;
            return WithProfile(new PublicArticlePerson
            {
                Id = p.Id, FullName = p.FullName, Type = p.Type, Speciality = p.Speciality, Qualification = p.Qualification,
                RoleTitle = p.RoleTitle, Organisation = p.Organisation, Profession = p.Profession, PhotoUrl = p.PhotoUrl,
            }, p);
        }

        private static PublicArticlePerson? ToReviewer(Guid? id, Dictionary<Guid, PersonRow> people)
        {
            if (!id.HasValue || !people.TryGetValue(id.Value, out var p)) return null;
            return WithProfile(new PublicArticlePerson
            {
                Id = p.Id, FullName = p.FullName, Type = p.Type, Speciality = p.Speciality, Qualification = p.Qualification,
                RoleTitle = p.RoleTitle, Organisation = p.Organisation, Profession = p.Profession, PhotoUrl = p.PhotoUrl,
                RegistrationNumber = p.RegistrationNumber, RegistrationCouncil = p.RegistrationCouncil,
                IsRegistrationVerified = HealthArticleRules.ShowsReviewerBadge(HealthArticle.TypeMedical, p.Type,
                    p.Type == HealthWikiContributor.TypeHospitalDoctor
                        ? (p.DoctorRegistrationVerified && !string.IsNullOrWhiteSpace(p.RegistrationNumber) && !string.IsNullOrWhiteSpace(p.RegistrationCouncil)
                            ? HealthWikiContributor.StatusVerified : HealthWikiContributor.StatusPending)
                        : p.Status),
            }, p);
        }

        /// <summary>
        /// What the writer's public page shows beyond the byline: the bio, the doctor id of a hospital doctor, and, for a verified
        /// person only, their links.
        /// </summary>
        private static PublicArticlePerson WithProfile(PublicArticlePerson person, PersonRow p)
        {
            person.Bio = p.Bio;
            person.DoctorId = p.Type == HealthWikiContributor.TypeHospitalDoctor ? p.DoctorId : null;
            person.IsVerified = ContributorPortalRules.ShowsProfileLinks(p.Type, p.Status, p.DoctorRegistrationVerified);
            if (person.IsVerified)
            {
                person.LinkedInUrl = p.LinkedInUrl;
                person.OrcidId = p.OrcidId;
                person.ScholarUrl = p.ScholarUrl;
                person.WebsiteUrl = p.WebsiteUrl;
            }
            return person;
        }

        private sealed class PersonRow
        {
            public string? Bio { get; set; }
            public string? LinkedInUrl { get; set; }
            public string? OrcidId { get; set; }
            public string? ScholarUrl { get; set; }
            public string? WebsiteUrl { get; set; }
            public Guid? DoctorId { get; set; }
            public Guid Id { get; set; }
            public string FullName { get; set; } = null!;
            public string Type { get; set; } = null!;
            public string Status { get; set; } = null!;
            public string? Speciality { get; set; }
            public string? Qualification { get; set; }
            public string? RoleTitle { get; set; }
            public string? Profession { get; set; }
            public string? Organisation { get; set; }
            public string? PhotoUrl { get; set; }
            public string? RegistrationNumber { get; set; }
            public string? RegistrationCouncil { get; set; }
            public bool DoctorRegistrationVerified { get; set; }
        }
    }
}
