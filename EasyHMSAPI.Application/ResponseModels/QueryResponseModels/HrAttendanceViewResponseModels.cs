using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetAttendanceDayResponseModel
    {
        public bool Success { get; set; } = true;
        public DateOnly Date { get; set; }
        /// <summary>Hospital wall-clock time the list was worked out at.</summary>
        public DateTime Now { get; set; }
        public List<AttendanceDayRowDto> Rows { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class AttendanceDayRowDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        public string EmployeeCode { get; set; } = "";
        public string Designation { get; set; } = "";
        public string? DepartmentName { get; set; }
        /// <summary>Null when the person is not on the duty plan that day.</summary>
        public string? ShiftName { get; set; }
        public TimeOnly? ShiftStart { get; set; }
        public TimeOnly? ShiftEnd { get; set; }
        public DateTime? PunchIn { get; set; }
        public DateTime? PunchOut { get; set; }
        /// <summary>In to out, or in to now for someone still in.</summary>
        public int? MinutesWorked { get; set; }
        /// <summary>
        /// IN | LEFT | NO_PUNCH_OUT | PRESENT | NO_PUNCH | NOT_IN | STARTS_LATER | ON_CALL | LEAVE | OFF | HOLIDAY | ABSENT
        /// </summary>
        public string State { get; set; } = "NO_PUNCH";
        /// <summary>Only for people on the duty plan.</summary>
        public int? MinutesLate { get; set; }
        public int? MinutesEarly { get; set; }
        public string? LeaveType { get; set; }
        /// <summary>False when no reader ID is linked, so the person's punches cannot arrive.</summary>
        public bool HasReaderId { get; set; }
        public bool CorrectedByHr { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetAttendanceToFixResponseModel
    {
        public bool Success { get; set; } = true;
        public int Year { get; set; }
        public int Month { get; set; }
        public List<AttendanceToFixDto> Items { get; set; } = new();
        /// <summary>Working staff with nothing recorded yet, so a missing day cannot be told from a missing link.</summary>
        public int StaffWithoutAttendance { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class AttendanceToFixDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        public string EmployeeCode { get; set; } = "";
        public string Designation { get; set; } = "";
        public DateOnly Date { get; set; }
        /// <summary>NO_PUNCH_OUT | NO_PUNCH</summary>
        public string Kind { get; set; } = "";
        public DateTime? PunchIn { get; set; }
        /// <summary>The day's present status, so entering an out time does not wipe a late mark.</summary>
        public string? Status { get; set; }
        public DateTime? ShiftStart { get; set; }
        /// <summary>When the planned shift ended: the time offered for a missing punch out.</summary>
        public DateTime? ShiftEnd { get; set; }
        public bool LeaveWaiting { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetHrWeeklyOffsResponseModel
    {
        public bool Success { get; set; } = true;
        /// <summary>Weekday codes used for everyone without their own day.</summary>
        public List<string> HospitalDays { get; set; } = new();
        public List<StaffWeeklyOffDto> Staff { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class StaffWeeklyOffDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        public string EmployeeCode { get; set; } = "";
        public string Designation { get; set; } = "";
        /// <summary>Null = the hospital's weekly off days.</summary>
        public string? Day { get; set; }
    }
}
