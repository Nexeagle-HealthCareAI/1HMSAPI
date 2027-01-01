using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // What a reader wrote under a live article, with the name they gave. No account and no contact detail is kept. VISIBLE at once,
    // or HELD when the words check stopped it until a moderator allows it. Never deleted or hidden once visible. A row with
    // ParentCommentId is a reply from one of the article's people (ContributorId).
    [ExcludeFromCodeCoverage]
    [Table("HealthArticleReaderComment")]
    public class HealthArticleReaderComment
    {
        public const string StatusVisible = "VISIBLE";
        public const string StatusHeld = "HELD";

        public Guid CommentId { get; set; }
        public Guid ArticleId { get; set; }
        public Guid? ParentCommentId { get; set; }
        public string AuthorName { get; set; } = null!;
        public Guid? ContributorId { get; set; }
        // A keyed hash of the reader's anonymous cookie id; only used to limit how often one visitor posts.
        public string? VisitorKeyHash { get; set; }
        public string Body { get; set; } = null!;
        public string Status { get; set; } = StatusVisible;
        public int ReportCount { get; set; }
        public int ReportsSeen { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? AllowedAt { get; set; }
        public string? AllowedBy { get; set; }
        // Set by the NexEagle team from the CMS: readers no longer see the comment. The row and the reason are kept.
        public DateTime? TakenDownAt { get; set; }
        public string? TakenDownBy { get; set; }
        public string? TakenDownReason { get; set; }
        // When the article's author was told by email about this comment (or it was decided not to tell them). Null: not yet.
        public DateTime? AuthorToldAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [Table("HealthArticleReaderCommentReport")]
    public class HealthArticleReaderCommentReport
    {
        public Guid CommentId { get; set; }
        public string VisitorKeyHash { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
    }
}
