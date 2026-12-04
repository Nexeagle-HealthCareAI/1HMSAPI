using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // Sign-up option A (decision B26): a mobile number being verified BEFORE any account exists. No user data, only the
    // number, the code and counters. Deleted when the account is created, and by the night job after a day of no activity.
    [ExcludeFromCodeCoverage]
    [Table("PendingSignups")]
    public class PendingSignup
    {
        [Key]
        [MaxLength(20)]
        public string MobileNumber { get; set; } = string.Empty;

        [MaxLength(100)]
        public string? OtpHash { get; set; }
        public DateTime? OtpExpireAt { get; set; }
        public bool IsOtpUsed { get; set; }
        public int FailedAttempts { get; set; }
        public bool IsLocked { get; set; }

        public DateTime? VerifiedAt { get; set; }
        // Id of the signup token issued when the code was right. Only the token carrying this id is accepted (single use). A new code does not
        // clear it: the token is replaced only when a newer code is verified.
        public Guid? TokenId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        public ICollection<PendingSignupSend> Sends { get; set; } = new List<PendingSignupSend>();
    }

    [ExcludeFromCodeCoverage]
    [Table("PendingSignupSends")]
    public class PendingSignupSend
    {
        [Key]
        public long SendId { get; set; }

        [MaxLength(20)]
        public string MobileNumber { get; set; } = string.Empty;
        public DateTime SentAt { get; set; } = DateTime.UtcNow;
    }
}
