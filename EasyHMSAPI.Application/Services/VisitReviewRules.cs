using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Entities;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// Who may rate a doctor from the Doctor Dekho visit page (/appointments/visit/{id}), where the after-visit WhatsApp message
    /// (VisitMessages.After) takes the patient. Such a rating carries the appointment and is shown as "Visited through Doctor Dekho".
    /// The appointment id is the only gate, as for the visit page itself; these rules keep it to a real, finished Doctor Dekho visit with
    /// this doctor, rated once and while it is recent.
    /// </summary>
    public static class VisitReviewRules
    {
        /// <summary>How long after the doctor marks the visit complete it can still be rated.</summary>
        public static readonly TimeSpan RateWithin = TimeSpan.FromDays(60);

        /// <summary>Null when this appointment may be rated for this doctor now; otherwise the patient-facing reason.</summary>
        public static string? WhyNot(Appointment? a, Guid doctorId, DateTime nowUtc, bool alreadyRated)
        {
            if (a == null) return "Appointment not found.";
            if (a.DoctorId != doctorId) return "This visit was with another doctor.";
            if (a.BookingSource != AppConstants.BookingSource_NexeaglePublic) return "Only visits booked on Doctor Dekho can be rated here.";
            if (a.CurrentStatusCode != AppConstants.AppointmentStatus_Completed) return "You can rate the doctor once the visit is over.";
            if (nowUtc - a.LastStatusCodeAt > RateWithin) return "This visit is too long ago to rate.";
            if (alreadyRated) return "You've already rated this visit.";
            return null;
        }

        /// <summary>The last 10 digits, so "+91 98765 43210" and "9876543210" are the same number; null when there are none.</summary>
        public static string? NormalizeMobile(string? mobile)
        {
            if (string.IsNullOrWhiteSpace(mobile)) return null;
            var digits = new string(mobile.Where(char.IsDigit).ToArray());
            if (digits.Length == 0) return null;
            return digits.Length > 10 ? digits[^10..] : digits;
        }
    }
}
