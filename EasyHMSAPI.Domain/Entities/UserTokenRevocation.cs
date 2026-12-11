using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // One row per user: every sign-in token issued BEFORE ValidAfter is refused (create_user_token_revocations_2026_12.sql).
    [ExcludeFromCodeCoverage]
    [Table("UserTokenRevocations")]
    public class UserTokenRevocation
    {
        [Key]
        public Guid UserId { get; set; }
        public DateTime ValidAfter { get; set; }

        [MaxLength(60)]
        public string? Reason { get; set; }
        public Guid? RevokedBy { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
