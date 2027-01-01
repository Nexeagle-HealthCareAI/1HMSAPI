using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetPublicHealthArticlesResponseModel
    {
        public List<PublicHealthArticleInfo> Articles { get; set; } = new();
    }

    // Public contract shared with Doctor Dekho (docs/health-wiki-api-contract.md there). Id is the article slug
    // (used in /health/conditions/{id}). Contributor mobile and email are never part of it.
    [ExcludeFromCodeCoverage]
    public class PublicHealthArticleInfo
    {
        public string Id { get; set; } = null!;
        // MEDICAL | SECTOR_UPDATE
        public string Type { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string? Description { get; set; }
        // Markdown.
        public string Content { get; set; } = null!;
        public string? CoverImageUrl { get; set; }
        public string? CoverImageAlt { get; set; }
        public string? RelatedConditionSlug { get; set; }
        public string? Disclosure { get; set; }
        // One source per line.
        public string? References { get; set; }
        // What the article is about (topic slugs). Empty when none.
        public List<string> Tags { get; set; } = new();
        // The kind of sector update (ANALYSIS, OPINION, RESEARCH, CASE_STUDY, ENGINEERING). Null for a medical article or when not chosen.
        public string? Kind { get; set; }
        // The other writers, in the order they were invited. Only people who accepted. Empty for most articles.
        public List<PublicArticlePerson> CoAuthors { get; set; } = new();
        public PublicArticlePerson? Author { get; set; }
        // Only on a MEDICAL article. The page shows the badge only when IsRegistrationVerified is true.
        public PublicArticlePerson? Reviewer { get; set; }
        public DateTime? PublishedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        // The approved Hindi version, when there is one.
        public PublicArticleHindi? Hindi { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class PublicArticleHindi
    {
        public string Title { get; set; } = null!;
        public string? Description { get; set; }
        // Markdown, like the English content.
        public string Content { get; set; } = null!;
        // The English was changed after this version was checked against it.
        public bool OutOfDate { get; set; }
    }

    public class PublicArticlePerson
    {
        public Guid Id { get; set; }
        public string FullName { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string? Speciality { get; set; }
        public string? Qualification { get; set; }
        public string? RoleTitle { get; set; }
        public string? Organisation { get; set; }
        // What a writer is (RESEARCHER, ENGINEER, ...). Null for doctors.
        public string? Profession { get; set; }
        public string? PhotoUrl { get; set; }
        // For the writer's public page. Bio is the person's own words. The four links are present only for a verified person.
        public string? Bio { get; set; }
        public string? LinkedInUrl { get; set; }
        public string? OrcidId { get; set; }
        public string? ScholarUrl { get; set; }
        public string? WebsiteUrl { get; set; }
        // The team has verified this person (a hospital doctor: verified in the 1HMS doctor list). The writer's page shows a mark for it.
        public bool IsVerified { get; set; }
        // A hospital doctor's 1HMS doctor id, so the page can link to the doctor's own Doctor Dekho page. Null for everyone else.
        public Guid? DoctorId { get; set; }
        // Reviewer only.
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public bool? IsRegistrationVerified { get; set; }
    }
}
