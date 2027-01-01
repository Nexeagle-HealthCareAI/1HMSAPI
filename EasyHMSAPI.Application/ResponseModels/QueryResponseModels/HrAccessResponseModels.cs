namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    public class GetHrAccessResponseModel
    {
        public bool Success { get; set; }
        public bool Forbidden { get; set; }
        public string? Message { get; set; }
        /// <summary>True for the Admin doctor (Admin or AdminDoctor role): only they change the switches.</summary>
        public bool CanEdit { get; set; }
        public List<string> SwitchKeys { get; set; } = new();
        public List<HrAccessPersonDto> People { get; set; } = new();
    }

    public class HrAccessPersonDto
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Mobile { get; set; }
        /// <summary>Roles other than the HR switches role, e.g. "Doctor", "Nurse".</summary>
        public List<string> Roles { get; set; } = new();
        /// <summary>Head of HR (Admin doctor): holds every switch and approves HR managers' leave.</summary>
        public bool IsHead { get; set; }
        /// <summary>Holds at least one switch and is not head of HR.</summary>
        public bool IsManager { get; set; }
        /// <summary>Switches set on this screen for this person.</summary>
        public List<string> Keys { get; set; } = new();
        /// <summary>Switches that come from one of the person's other roles; the screen cannot take these away.</summary>
        public List<string> KeysFromRoles { get; set; } = new();
        public string? StaffDesignation { get; set; }
    }

    public class GetMyHrResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>False when the caller's login is not linked to a staff record at this hospital.</summary>
        public bool Linked { get; set; }
        public Guid? HrEmployeeId { get; set; }
        public string? Name { get; set; }
        public string? EmployeeCode { get; set; }
        public string? Designation { get; set; }
        public string? DepartmentName { get; set; }
        public DateOnly? DateOfJoining { get; set; }
        public bool IsHead { get; set; }
        public bool IsManager { get; set; }
        /// <summary>Who decides this person's leave, in words: names of HR managers, "the Admin doctor", or recorded straight away.</summary>
        public string ApproverText { get; set; } = string.Empty;
        public int Year { get; set; }
        public int Month { get; set; }
        public List<MyLeaveBalanceDto> Balances { get; set; } = new();
        public List<HrLeaveRequestDto> Requests { get; set; } = new();
        public List<MyAttendanceDayDto> Days { get; set; } = new();
        public List<MyDutyDto> Duties { get; set; } = new();
        /// <summary>The caller's sign-in mobile, shown when no staff record matches it so HR can add them with it.</summary>
        public string? LoginMobile { get; set; }
        /// <summary>Whether this person can sign in to 1HMS and open their own page.</summary>
        public bool HasLogin { get; set; }
        public bool HasReaderId { get; set; }
        /// <summary>The first day with a punch; empty days before it say nothing about the person.</summary>
        public DateOnly? FirstPunch { get; set; }
    }

    public class MyLeaveBalanceDto
    {
        public string LeaveType { get; set; } = string.Empty;
        public decimal Left { get; set; }
        public decimal Used { get; set; }
        public decimal Pending { get; set; }
    }

    /// <summary>
    /// One day of the attendance calendar. Status: PRESENT, LATE, HALF_DAY, ABSENT, ON_LEAVE, MISSED_PUNCH (in but no out),
    /// NO_PUNCH (a finished working day with nothing recorded), WEEKLY_OFF, HOLIDAY, or NONE for a working day with nothing recorded (a future day, or no punch yet).
    /// </summary>
    public class MyAttendanceDayDto
    {
        public DateOnly Date { get; set; }
        public string Status { get; set; } = "NONE";
        public DateTime? PunchIn { get; set; }
        public DateTime? PunchOut { get; set; }
        public decimal? Hours { get; set; }
        public string? Note { get; set; }
        /// <summary>Every time the reader saw the person that date, corrected or not.</summary>
        public List<DateTime> Punches { get; set; } = new();
        public DateTime? ShiftStart { get; set; }
        public DateTime? ShiftEnd { get; set; }
        public bool CorrectedByHr { get; set; }
        public bool LeaveWaiting { get; set; }
    }

    public class MyDutyDto
    {
        public DateOnly Date { get; set; }
        public string ShiftName { get; set; } = string.Empty;
        public TimeOnly Start { get; set; }
        public TimeOnly End { get; set; }
        public bool IsOnCall { get; set; }
    }
}
