using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // A note on an article from someone working on it (its author, a co-author or its reviewer), usually about one sentence, which is
    // kept in Quote. Never shown to readers. Marked done by setting ResolvedAt.
    [ExcludeFromCodeCoverage]
    [Table("HealthArticleComment")]
    public class HealthArticleComment
    {
        public Guid CommentId { get; set; }
        public Guid ArticleId { get; set; }
        public Guid ContributorId { get; set; }
        // The words of the article the comment is about, as they were when it was written. Null for a comment on the whole article.
        public string? Quote { get; set; }
        public string Body { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        public DateTime? ResolvedAt { get; set; }
        public Guid? ResolvedByContributorId { get; set; }
    }
}
