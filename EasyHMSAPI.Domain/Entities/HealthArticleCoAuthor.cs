using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // A second (third, ...) writer of an article. The author invites a verified contributor; the name is shown to readers only once
    // that person has accepted, so nobody's name can be put on an article without their say.
    [ExcludeFromCodeCoverage]
    [Table("HealthArticleCoAuthor")]
    public class HealthArticleCoAuthor
    {
        public const string StatusInvited = "INVITED";
        public const string StatusAccepted = "ACCEPTED";
        public const string StatusDeclined = "DECLINED";

        public Guid ArticleId { get; set; }
        public Guid ContributorId { get; set; }
        public string Status { get; set; } = StatusInvited;
        public DateTime InvitedAt { get; set; }
        public DateTime? RespondedAt { get; set; }
    }
}
