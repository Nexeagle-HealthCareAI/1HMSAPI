namespace EasyHMSAPI.Application.Exceptions
{
    // An appointment edit named a different existing patient from the one on the appointment.
    public class PatientMismatchException : Exception
    {
        public PatientMismatchException(string message) : base(message) { }
    }
}
