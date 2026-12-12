using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // A signed-in user changing their OWN mobile number or e-mail: the new value waits here until the code sent to it is entered
    // (create_pending_contact_changes_2026_12.sql). One row per (user, channel); the next request overwrites it.
    [ExcludeFromCodeCoverage]
    [Table("PendingContactChanges")]
    public class PendingContactChange
    {
        public Guid UserId { get; set; }

        /// <summary>"mobile" or "email".</summary>
        [MaxLength(10)]
        public string Channel { get; set; } = string.Empty;

        [MaxLength(256)]
        public string NewValue { get; set; } = string.Empty;

        [MaxLength(100)]
        public string? NewOtpHash { get; set; }
        public DateTime? NewOtpExpireAt { get; set; }

        /// <summary>Code sent to the current mobile number. Only for an account with no password.</summary>
        [MaxLength(100)]
        public string? CurrentOtpHash { get; set; }
        public DateTime? CurrentOtpExpireAt { get; set; }

        public int FailedAttempts { get; set; }
        public bool IsLocked { get; set; }
        public int PasswordFailures { get; set; }
        public DateTime? LockedUntil { get; set; }

        public DateTime? LastSentAt { get; set; }
        public DateTime? SendWindowStart { get; set; }
        public int SendCountInWindow { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    // One row per saved change of a mobile number or e-mail.
    [ExcludeFromCodeCoverage]
    [Table("UserContactChangeLog")]
    public class UserContactChangeLog
    {
        [Key]
        public long LogId { get; set; }
        public Guid UserId { get; set; }

        [MaxLength(10)]
        public string Channel { get; set; } = string.Empty;

        [MaxLength(256)]
        public string? OldValue { get; set; }

        [MaxLength(256)]
        public string? NewValue { get; set; }
        public Guid ChangedBy { get; set; }

        [MaxLength(30)]
        public string Method { get; set; } = string.Empty;
        public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    }
}
