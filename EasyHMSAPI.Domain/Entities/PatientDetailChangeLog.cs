using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    // One saved correction of a patient's name, age, gender or mobile number, with the reason and any admin approval
    // (create_patient_detail_change_log_2026_12.sql). The age rule reads the LAST age saved here.
    [ExcludeFromCodeCoverage]
    [Table("PatientDetailChangeLog")]
    public class PatientDetailChangeLog
    {
        public long LogId { get; set; }
        public Guid HospitalId { get; set; }

        [MaxLength(50)]
        public string PatientId { get; set; } = string.Empty;
        public Guid? AppointmentId { get; set; }

        /// <summary>"appointment-edit", "appointment-booking" (an existing patient picked in the booking pop-up), "patient-profile" or "public-update".</summary>
        [MaxLength(30)]
        public string Source { get; set; } = string.Empty;

        [MaxLength(200)] public string? OldName { get; set; }
        [MaxLength(200)] public string? NewName { get; set; }
        public short? OldAge { get; set; }
        [MaxLength(10)] public string? OldAgeUnit { get; set; }
        public short? NewAge { get; set; }
        [MaxLength(10)] public string? NewAgeUnit { get; set; }
        [MaxLength(20)] public string? OldSex { get; set; }
        [MaxLength(20)] public string? NewSex { get; set; }
        [MaxLength(20)] public string? OldMobile { get; set; }
        [MaxLength(20)] public string? NewMobile { get; set; }

        /// <summary>"minor", "major" (one, with a reason) or "approved" (two or more, approved by an admin).</summary>
        [MaxLength(20)]
        public string Severity { get; set; } = "minor";
        public int MajorChangeCount { get; set; }

        [MaxLength(500)]
        public string? Reason { get; set; }
        public Guid? ApprovedBy { get; set; }
        public bool IdentityDocumentSeen { get; set; }
        public Guid? ChangedBy { get; set; }
        public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    }
}
