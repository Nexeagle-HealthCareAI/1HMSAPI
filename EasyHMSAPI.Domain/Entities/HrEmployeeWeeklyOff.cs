using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>
    /// The fixed weekly off HR has set for one staff member. No row = the hospital's own weekly off days
    /// (HrPayrollSettings). A separate table rather than a column on HrEmployee, so an API deployed slightly
    /// ahead of the database script does not break every staff read.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("HrEmployeeWeeklyOffs")]
    public class HrEmployeeWeeklyOff
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.None)]
        public Guid HrEmployeeId { get; set; }

        public Guid HospitalId { get; set; }

        /// <summary>SUN | MON | TUE | WED | THU | FRI | SAT</summary>
        [Required]
        [MaxLength(3)]
        public string DayCode { get; set; } = null!;

        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
        public Guid? UpdatedByUserId { get; set; }
    }
}
