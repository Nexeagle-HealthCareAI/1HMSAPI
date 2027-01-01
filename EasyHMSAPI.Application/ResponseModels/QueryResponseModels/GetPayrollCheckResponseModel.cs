using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetPayrollCheckResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public int Year { get; set; }
        public int Month { get; set; }
        /// <summary>False while the month still has days to come: they are unpaid in this run.</summary>
        public bool MonthOver { get; set; }
        /// <summary>Days or overtime changed after the run was worked out, so its amounts are old.</summary>
        public bool OutOfDate { get; set; }
        /// <summary>In but no out: paid as full days.</summary>
        public List<PayrollCheckDayDto> NoPunchOut { get; set; } = new();
        /// <summary>No punch and no leave: unpaid.</summary>
        public List<PayrollCheckStaffDto> Unpaid { get; set; } = new();
        /// <summary>Working days before the person's first punch ever, or the whole month when there is none: unpaid.</summary>
        public List<PayrollCheckStaffDto> NotRecorded { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class PayrollCheckDayDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        public DateOnly Date { get; set; }
        public DateTime? PunchIn { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class PayrollCheckStaffDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        public List<DateOnly> Dates { get; set; } = new();
        /// <summary>Leave was asked for on at least one of the days and is not decided yet.</summary>
        public bool LeaveWaiting { get; set; }
        /// <summary>When their attendance starts; null when nothing was ever recorded.</summary>
        public DateOnly? FirstPunch { get; set; }
    }
}
