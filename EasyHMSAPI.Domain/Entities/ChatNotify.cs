using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>A phone or browser that turned on team chat notifications. Removed when its owner signs out there.</summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatPushSubscriptions")]
    public class ChatPushSubscription
    {
        [Key]
        public Guid ChatPushSubscriptionId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid UserId { get; set; }

        /// <summary>Address the browser's push service gave this device.</summary>
        [Required, MaxLength(1000)]
        public string Endpoint { get; set; } = string.Empty;

        /// <summary>SHA-256 of the endpoint in hex, so the same device is stored once.</summary>
        [Required, MaxLength(64)]
        public string EndpointHash { get; set; } = string.Empty;

        /// <summary>The device's public key (base64url), used to encrypt what is sent to it.</summary>
        [Required, MaxLength(200)]
        public string P256dh { get; set; } = string.Empty;

        [Required, MaxLength(100)]
        public string Auth { get; set; } = string.Empty;

        [MaxLength(120)]
        public string? DeviceLabel { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? LastSuccessAt { get; set; }
        public int FailureCount { get; set; }
    }

    /// <summary>
    /// One person's urgent message or tag. Kept so that one still unread after a few minutes is followed
    /// up on WhatsApp, and then by SMS. Holds no message text.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("ChatAlerts")]
    public class ChatAlert
    {
        [Key]
        public Guid ChatAlertId { get; set; } = Guid.NewGuid();

        public Guid HospitalId { get; set; }
        public Guid ChatConversationId { get; set; }
        public Guid ChatMessageId { get; set; }
        public Guid UserId { get; set; }

        /// <summary>MENTION or URGENT.</summary>
        [Required, MaxLength(20)]
        public string Reason { get; set; } = "MENTION";

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public int PushedDevices { get; set; }
        public DateTime? WhatsAppAt { get; set; }
        public bool? WhatsAppOk { get; set; }
        public DateTime? SmsAt { get; set; }
        public bool? SmsOk { get; set; }
        public DateTime? ClosedAt { get; set; }

        /// <summary>READ, DONE, NO_MOBILE or DELETED.</summary>
        [MaxLength(20)]
        public string? ClosedReason { get; set; }
    }
}
