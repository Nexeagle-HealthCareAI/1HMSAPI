using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // A reader who asked to hear when a writer publishes. PENDING until the reader opens the link sent to the address: only a
    // CONFIRMED row is ever written to. Unsubscribing deletes the row; nothing else about the reader is kept.
    [ExcludeFromCodeCoverage]
    [Table("HealthWikiFollower")]
    public class HealthWikiFollower
    {
        public const string StatusPending = "PENDING";
        public const string StatusConfirmed = "CONFIRMED";

        public Guid FollowerId { get; set; }
        public Guid ContributorId { get; set; }
        public string Email { get; set; } = null!;
        public string Status { get; set; } = StatusPending;
        public DateTime CreatedAt { get; set; }
        public DateTime? ConfirmedAt { get; set; }
        public DateTime? LastAskedAt { get; set; }
    }
}
