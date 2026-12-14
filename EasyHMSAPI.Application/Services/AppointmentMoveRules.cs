using EasyHMSAPI.Data.Constants;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>A heads-up that does not stop a move (for example a slot that already has patients).</summary>
    public sealed class AppointmentChangeWarning
    {
        public string Code { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// The rules for moving a visit to another doctor, day or time (appointment standardisation step 3, decisions D-03, D-05, D-08, D-21).
    /// Pure functions with no database, so each rule has its own unit tests.
    /// </summary>
    public static class AppointmentMoveRules
    {
        // India time is the fixed rule (D-08).
        public static DateTime IstNow(DateTime utcNow) => utcNow.AddHours(5.5);

        /// <summary>D-03: a visit can be moved until the doctor starts seeing the patient.</summary>
        public static bool StatusAllowsMove(string? status)
        {
            if (string.IsNullOrWhiteSpace(status)) return true;
            return status != AppConstants.AppointmentStatus_UnderConsult
                && status != AppConstants.AppointmentStatus_LabRequired
                && status != AppConstants.AppointmentStatus_AwaitingReconsult
                && status != AppConstants.AppointmentStatus_Completed
                && status != AppConstants.AppointmentStatus_Cancelled;
        }

        public static string BlockedMessage(string? status)
        {
            if (status == AppConstants.AppointmentStatus_Cancelled)
                return "This visit is cancelled, so it cannot be moved. Please book a new visit instead.";
            if (status == AppConstants.AppointmentStatus_Completed)
                return "This visit is already completed, so it cannot be moved. Please book a new visit instead.";
            return "The doctor has already started this visit, so it cannot be moved. Please ask the doctor to finish it, or cancel it and book a new visit.";
        }

        /// <summary>Two times in the same minute count as the same time (the screens do not send seconds).</summary>
        public static bool SameMinute(DateTime a, DateTime b)
            => a.Date == b.Date && a.Hour == b.Hour && a.Minute == b.Minute;

        /// <summary>D-21: no move into the past. A slot that is running right now can still be used; one that has ended cannot.</summary>
        public static bool HasEnded(DateTime start, int slotMinutes, DateTime nowIst)
            => start.AddMinutes(slotMinutes > 0 ? slotMinutes : 15) <= nowIst;

        public const string PastMessage = "That time has already passed. Please choose a time from now onwards.";
        public const string NoFreeTimeTodayMessage = "No free time is left today for this doctor. Please choose another day.";

        public static string DoctorOffMessage(DateTime day)
            => $"The doctor is on leave on {day:dd MMM yyyy}. Please choose another day, or another doctor.";
    }
}
