using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    // An article as the CMS sees it. The text fields are the WORKING COPY: the open edit when a published
    // article has one, otherwise the live text. Status is always the live article's status.
    [ExcludeFromCodeCoverage]
    public class HealthArticleAdminInfo
    {
        public string Slug { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string? Description { get; set; }
        public string Content { get; set; } = null!;
        public string? RelatedConditionSlug { get; set; }
        // What the article is about (topic slugs), and for a sector update its kind (ANALYSIS, OPINION, RESEARCH, CASE_STUDY, ENGINEERING).
        public List<string> Tags { get; set; } = new();
        // The date the author chose for it to go live (UTC). A PUBLISHED article with a date still ahead is not visible to readers yet.
        public DateTime? ScheduledFor { get; set; }
        public string? Kind { get; set; }
        public string? CoverImageUrl { get; set; }
        public string? CoverImageAlt { get; set; }
        public string? Disclosure { get; set; }
        public string? References { get; set; }
        public Guid? AuthorContributorId { get; set; }
        public Guid? ReviewerContributorId { get; set; }
        public string Status { get; set; } = null!;
        // Why the article (or its edit) was sent back.
        public string? ReviewerComment { get; set; }
        public DateTime? PublishedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        // A published article with an edit waiting for approval. The live text is unchanged until it is approved.
        public bool HasPendingRevision { get; set; }
        // Pulled back to review by the team: the author cannot publish it again on their own.
        public bool HoldForReview { get; set; }
        // The person whose topic this article was written for, so the editor knows who the default reviewer is and why. Not public.
        public Guid? SuggestedByContributorId { get; set; }
        public string? SuggestedByName { get; set; }
        // DRAFT | IN_REVIEW, null when there is no open edit.
        public string? RevisionStatus { get; set; }
        public long ViewCount { get; set; }
        public long LikeCount { get; set; }
        // Filled only when one article is read (GET {slug}), never in the list.
        public List<HealthArticleAdminCoAuthor>? CoAuthors { get; set; }
        public List<HealthArticleAdminComment>? Comments { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HealthArticleAdminCoAuthor
    {
        public Guid ContributorId { get; set; }
        public string Name { get; set; } = null!;
        // INVITED | ACCEPTED | DECLINED
        public string Status { get; set; } = null!;
    }

    /// <summary>A working comment between the people writing and reviewing an article. The team reads them; it does not write them.</summary>
    public class HealthArticleAdminComment
    {
        public string AuthorName { get; set; } = null!;
        public string? Quote { get; set; }
        public string Body { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        public bool Resolved { get; set; }
    }

    public class GetHealthArticlesAdminResponseModel
    {
        public List<HealthArticleAdminInfo> Articles { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class HealthArticleHistoryEntry
    {
        public DateTime At { get; set; }
        public string Actor { get; set; } = null!;
        public string Action { get; set; } = null!;
        public string? Detail { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetHealthArticleHistoryResponseModel
    {
        public bool Found { get; set; }
        public List<HealthArticleHistoryEntry> Entries { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GetHealthWikiConditionsResponseModel
    {
        public List<string> Conditions { get; set; } = new();
    }

    // Numbers on the Health Wiki section tabs in the CMS.
    [ExcludeFromCodeCoverage]
    public class GetHealthWikiSummaryResponseModel
    {
        public int PendingContributors { get; set; }
        public int OpenTopics { get; set; }
        // Readers' comments held by the words check or newly reported.
        public int WaitingReaderComments { get; set; }
    }
}
