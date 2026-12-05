using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>
    /// A file kept on a staff record: ID proof, PAN card, appointment letter, degree, registration
    /// certificate and the like. The file itself is in object storage; this row points at it.
    /// Removing a document marks it deleted, so who uploaded what stays on record.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("HrEmployeeDocuments")]
    public class HrEmployeeDocument
    {
        [Key]
        public Guid HrEmployeeDocumentId { get; set; } = Guid.NewGuid();

        [Required]
        public Guid HospitalId { get; set; }

        [Required]
        public Guid HrEmployeeId { get; set; }

        /// <summary>AADHAAR, PAN_CARD, APPOINTMENT_LETTER, DEGREE, REGISTRATION, EXPERIENCE, ID_PROOF, OTHER.</summary>
        [Required, MaxLength(40)]
        public string DocumentType { get; set; } = null!;

        [MaxLength(200)]
        public string? Title { get; set; }

        [Required, MaxLength(260)]
        public string FileName { get; set; } = null!;

        [MaxLength(100)]
        public string? ContentType { get; set; }

        public long SizeBytes { get; set; }

        /// <summary>Signed link as stored at upload; it is re-signed from the object key on every read.</summary>
        [MaxLength(2000)]
        public string? StorageUrl { get; set; }

        public Guid UploadedByUserId { get; set; }

        public DateTime UploadedAt { get; set; } = DateTime.UtcNow;

        public bool IsDeleted { get; set; }

        public DateTime? DeletedAt { get; set; }

        public Guid? DeletedByUserId { get; set; }
    }
}
