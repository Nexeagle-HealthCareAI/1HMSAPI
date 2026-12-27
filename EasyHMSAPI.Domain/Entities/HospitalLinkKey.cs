using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // A key a hospital's admin makes in Settings › Connected apps for one app (NexMarket today).
    // Unlike PublicApiClient (platform-wide, public data only, issued by a console tool), this key is tied to ONE hospital and
    // reaches only that hospital's data, and only what ScopesJson allows, so the hospital's own admin may issue and revoke it.
    // Only the key's hash is stored; the raw key is shown once when it is made.
    [ExcludeFromCodeCoverage]
    [Table("HospitalLinkKey")]
    public class HospitalLinkKey
    {
        [Key]
        public Guid KeyId { get; set; }
        public Guid HospitalId { get; set; }
        public string AppName { get; set; } = "NexMarket";
        public string KeyHash { get; set; } = null!;
        // The key's last four characters, to tell keys apart on screen.
        public string KeyHint { get; set; } = "";
        // What the app may do: see LinkScopes in EasyHMSAPI.Application.Services.
        public string ScopesJson { get; set; } = "{}";
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime? PausedAt { get; set; }
        public DateTime? RevokedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }
    }

    // One call an app made with a HospitalLinkKey: what, which patient (by 1HMS patient id), how many records, and the result.
    [ExcludeFromCodeCoverage]
    [Table("HospitalLinkCall")]
    public class HospitalLinkCall
    {
        [Key]
        public Guid CallId { get; set; }
        public Guid KeyId { get; set; }
        public Guid HospitalId { get; set; }
        public DateTime At { get; set; }
        // e.g. "documents.download", "opd.pull", "admission.request".
        public string Action { get; set; } = null!;
        public string? PatientId { get; set; }
        public string? Detail { get; set; }
        public int? Records { get; set; }
        // done | refused | failed
        public string Result { get; set; } = "done";
    }
}
