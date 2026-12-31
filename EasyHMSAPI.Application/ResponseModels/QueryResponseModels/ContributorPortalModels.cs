using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    // The signed-in contributor. The mobile number is masked.
    [ExcludeFromCodeCoverage]
    public class ContributorMeInfo
    {
        public Guid Id { get; set; }
        // INDEPENDENT_DOCTOR | HEALTH_WORKER | WRITER
        public string Role { get; set; } = null!;
        public string FullName { get; set; } = null!;
        // The masked WhatsApp number, or for someone who signs in by email, the masked email.
        public string MobileMasked { get; set; } = null!;
        public bool SignsInByEmail { get; set; }
        // The email this person can sign in with, masked. Null when they have not added one.
        public string? LoginEmailMasked { get; set; }
        public string Status { get; set; } = null!;
        public string? Speciality { get; set; }
        public string? Qualification { get; set; }
        public string? RoleTitle { get; set; }
        public string? Organisation { get; set; }
        public string? Profession { get; set; }
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public string? RejectReason { get; set; }
        // The public profile: what readers see on the writer's page.
        public string? PhotoUrl { get; set; }
        public string? Bio { get; set; }
        public string? LinkedInUrl { get; set; }
        public string? OrcidId { get; set; }
        public string? ScholarUrl { get; set; }
        public string? WebsiteUrl { get; set; }
    }

    // An article as the contributor sees it: one they wrote, or one they must review.
    [ExcludeFromCodeCoverage]
    public class MyArticleInfo
    {
        public string Slug { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string Description { get; set; } = string.Empty;
        public string Content { get; set; } = null!;
        public string? CoverImageUrl { get; set; }
        public string? CoverImageAlt { get; set; }
        public string? RelatedConditionSlug { get; set; }
        public string? Disclosure { get; set; }
        public string? References { get; set; }
        public List<string> Tags { get; set; } = new();
        // The date the author chose for it to go live (UTC), and whether it is approved and still waiting for that date.
        public DateTime? ScheduledFor { get; set; }
        public bool WaitingForDate { get; set; }
        // The author may still set or change that date: readers have not seen the article yet.
        public bool CanSchedule { get; set; }
        // The author switched readers' comments off for this article.
        public bool CommentsOff { get; set; }
        public string? Kind { get; set; }
        // The author may still change the web address: the article has never been live, so no link to it exists yet.
        public bool CanChangeSlug { get; set; }
        public string Status { get; set; } = null!;
        // AUTHOR | REVIEWER
        public string MyRole { get; set; } = null!;
        public string AuthorName { get; set; } = string.Empty;
        public string? ReviewerName { get; set; }
        public string? ReturnedComment { get; set; }
        public int? WaitingDays { get; set; }
        // The reviewer approved, but their registration is not verified yet, so the article is not live.
        public bool AwaitingVerification { get; set; }
        // Set for the reviewer when the article was written for a topic someone else suggested: "this topic was suggested by Dr. X".
        public string? SuggestedBy { get; set; }
        // The reviewer is the person who suggested the topic.
        public bool SuggestedByMe { get; set; }
        public long? Views { get; set; }
        public long? Likes { get; set; }
        public DateTime? PublishedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        // A live article with an edit waiting. Readers still see the live text.
        public bool HasPendingRevision { get; set; }
        // Pulled back to review by the team: the author cannot publish it again on their own.
        public bool HoldForReview { get; set; }
        public string? RevisionStatus { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class MyArticleListInfo
    {
        public List<MyArticleInfo> Pending { get; set; } = new();
        public List<MyArticleInfo> Published { get; set; } = new();
        public List<MyArticleInfo> Drafts { get; set; } = new();
    }

    // A contributor's own topic request.
    [ExcludeFromCodeCoverage]
    public class MyTopicInfo
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string Outline { get; set; } = null!;
        public string WhyItMatters { get; set; } = string.Empty;
        public string? ConditionSlug { get; set; }
        public string? References { get; set; }
        public string Status { get; set; } = null!;
        public string? DecisionNote { get; set; }
        public string? ArticleSlug { get; set; }
        public bool RequestWriter { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    // A topic request as the CMS sees it.
    [ExcludeFromCodeCoverage]
    public class TopicRequestAdminInfo
    {
        public Guid TopicId { get; set; }
        public Guid ContributorId { get; set; }
        public string Title { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string Outline { get; set; } = null!;
        public string WhyItMatters { get; set; } = string.Empty;
        public string? ConditionSlug { get; set; }
        public string? References { get; set; }
        public string Status { get; set; } = null!;
        // Why it was declined, or what detail the team asked for.
        public string? DecisionReason { get; set; }
        public string? ArticleSlug { get; set; }
        // The doctor who suggested it wants someone else to write it: on accepting, the team picks the writer.
        public bool RequestWriter { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
