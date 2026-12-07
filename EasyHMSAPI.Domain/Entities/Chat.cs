using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>
    /// A team chat at one hospital: a one-to-one chat (DIRECT), a group anyone made (GROUP), or the
    /// hospital's announcements (ANNOUNCEMENT, one per hospital; everyone there reads it, only the
    /// Admin doctor and HR managers post).
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatConversations")]
    public class ChatConversation
    {
        [Key]
        public Guid ChatConversationId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid HospitalId { get; set; }

        /// <summary>DIRECT, GROUP or ANNOUNCEMENT.</summary>
        [Required, MaxLength(20)]
        public string Kind { get; set; } = "GROUP";

        /// <summary>Group name; empty for a one-to-one chat, whose title is the other person's name.</summary>
        [MaxLength(120)]
        public string? Title { get; set; }

        /// <summary>For DIRECT only: the two user ids in order, so a pair has one chat.</summary>
        [MaxLength(80)]
        public string? DirectKey { get; set; }

        /// <summary>When true only the group's admins may post.</summary>
        public bool OnlyAdminsPost { get; set; }

        public Guid CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? LastMessageAt { get; set; }
    }

    /// <summary>A person in a chat, with their own read position and mute setting.</summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatMembers")]
    public class ChatMember
    {
        [Key]
        public Guid ChatMemberId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid ChatConversationId { get; set; }

        [Required]
        public Guid UserId { get; set; }

        public bool IsAdmin { get; set; }
        public bool Muted { get; set; }

        /// <summary>Everything sent at or before this time counts as read.</summary>
        public DateTime? LastReadAt { get; set; }

        public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
        /// <summary>Set when the person leaves or is removed; earlier messages stay readable to them.</summary>
        public DateTime? LeftAt { get; set; }
    }

    /// <summary>
    /// One message. The text keeps tags as tokens: @[Name](user:id), @[Everyone](all) and
    /// #[Name](patient:id). A file, when attached, is in object storage under the message's id.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatMessages")]
    public class ChatMessage
    {
        [Key]
        public Guid ChatMessageId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid ChatConversationId { get; set; }

        [Required]
        public Guid HospitalId { get; set; }

        [Required]
        public Guid SenderUserId { get; set; }

        [MaxLength(4000)]
        public string Body { get; set; } = string.Empty;

        /// <summary>Urgent announcements reach everyone, even in quiet hours.</summary>
        public bool IsUrgent { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? DeletedAt { get; set; }

        [MaxLength(260)]
        public string? FileName { get; set; }

        [MaxLength(100)]
        public string? FileContentType { get; set; }

        public long? FileSizeBytes { get; set; }

        [MaxLength(2000)]
        public string? FileUrl { get; set; }
    }

    /// <summary>A person or a patient tagged in a message.</summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatMentions")]
    public class ChatMention
    {
        [Key]
        public Guid ChatMentionId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid ChatMessageId { get; set; }

        [Required]
        public Guid ChatConversationId { get; set; }

        /// <summary>USER or PATIENT.</summary>
        [Required, MaxLength(10)]
        public string Kind { get; set; } = "USER";

        public Guid? UserId { get; set; }

        [MaxLength(50)]
        public string? PatientId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
