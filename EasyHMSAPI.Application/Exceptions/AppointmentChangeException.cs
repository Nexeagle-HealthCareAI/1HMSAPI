namespace EasyHMSAPI.Application.Exceptions
{
    // A move of a visit (doctor, day or time) that the rules do not allow: the visit is already being seen, the time has
    // passed, or the doctor is on leave that day.
    public class AppointmentChangeException : Exception
    {
        /// <summary>"APPT_CHANGE_BLOCKED_STATUS", "APPT_CHANGE_PAST" or "APPT_CHANGE_DOCTOR_OFF".</summary>
        public string Code { get; }

        public AppointmentChangeException(string code, string message) : base(message) { Code = code; }
    }
}
