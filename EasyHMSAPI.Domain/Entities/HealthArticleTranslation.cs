using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // An article in a second language (Hindi). Title, Description and Content are the working copy its writers edit; the Live*
    // fields are what readers see, copied from the working copy when it is approved, so a live version stays up while it is changed.
    // LiveSourceHash is a hash of the English the live version was checked against: when it no longer matches, the version is out of date.
    [ExcludeFromCodeCoverage]
    [Table("HealthArticleTranslation")]
    public class HealthArticleTranslation
    {
        public const string Hindi = "hi";
        public const string StatusDraft = "DRAFT";
        public const string StatusInReview = "IN_REVIEW";
        public const string StatusPublished = "PUBLISHED";

        public Guid ArticleId { get; set; }
        public string Lang { get; set; } = Hindi;
        public string Title { get; set; } = null!;
        public string? Description { get; set; }
        public string Content { get; set; } = null!;
        public string Status { get; set; } = StatusDraft;
        // When a machine translation last filled the working copy. Null: written by hand.
        public DateTime? MachineDraftedAt { get; set; }
        public string? ReviewerNote { get; set; }
        public DateTime? SubmittedAt { get; set; }
        // When the checking doctor was told by email that it waits for them. Null while waiting: not told yet.
        public DateTime? ReviewerToldAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public Guid? UpdatedByContributorId { get; set; }
        public string? LiveTitle { get; set; }
        public string? LiveDescription { get; set; }
        public string? LiveContent { get; set; }
        public string? LiveSourceHash { get; set; }
        public DateTime? PublishedAt { get; set; }
        public string? ApprovedByName { get; set; }
    }
}
