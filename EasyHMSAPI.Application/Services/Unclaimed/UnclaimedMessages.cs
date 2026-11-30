using System.Globalization;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.Services.Models;
using EasyHMSAPI.Domain.Entities;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>
    /// The WhatsApp messages for unclaimed-doctor requests, help calls and the follow-up, all from the Doctor Dekho number. Patient
    /// templates are registered per language like the visit messages (name_en, name_hi, name_hinglish; see VisitMessages.Template).
    /// Every button is a URL button: Meta holds the start of the URL, the end ({{1}}) is filled here, so a tap opens a Doctor Dekho
    /// page that records the answer with a signed link (UnclaimedRules.PatientToken) and asks any follow-on question there.
    ///
    ///   request_received          patient_name, reference, doctor_name, clinic_name, preferred_day, promise   [Track: /requests/r/{{1}}]
    ///   request_confirmed         patient_name, doctor_name, clinic_name, when, token_note, fee, address     [Directions] [Can't come: /requests/answer/cant-come/{{1}}]
    ///   request_alternative_time  patient_name, doctor_name, clinic_name, when                              [Accept: /requests/answer/accept/{{1}}] [Another doctor: /requests/answer/other-doctor/{{1}}]
    ///   request_declined          patient_name, doctor_name, reference                                       [Other doctors: /requests/r/{{1}}]
    ///   request_delayed           patient_name, doctor_name, reference                                       [Other doctors: /requests/r/{{1}}]
    ///   request_visit_reminder    patient_name, doctor_name, clinic_name, when, token_note                   [Directions] [Can't come]
    ///   request_visit_check       patient_name, doctor_name                                                  [I went: /requests/answer/went/{{1}}] [I didn't go: /requests/answer/didnt-go/{{1}}]
    ///   request_followup_reminder patient_name, doctor_name, ends_on                                         [Yes, arrange it: /requests/answer/followup-yes/{{1}}] [Not needed: /requests/answer/followup-no/{{1}}]
    ///   help_call_received        reference, call_by
    ///   help_call_missed          reference
    ///   visit_details             doctor_name, clinic_name, opd_days, fee, address                           [Directions]
    ///   clinic_request            clinic_name, doctor_name, day, slot, patient (English)                     [Answer: /clinic/request/{{1}}]
    ///   clinic_monthly_summary    clinic_name, month, requests, visits (English)
    /// </summary>
    public static class UnclaimedMessages
    {
        public const string Received = "request_received", Confirmed = "request_confirmed", AlternativeTime = "request_alternative_time",
            Declined = "request_declined", Delayed = "request_delayed", Reminder = "request_visit_reminder", VisitCheck = "request_visit_check",
            FollowUpReminder = "request_followup_reminder", HelpCallReceived = "help_call_received", HelpCallMissed = "help_call_missed",
            VisitDetails = "visit_details", ClinicRequest = "clinic_request", ClinicMonthlySummary = "clinic_monthly_summary";

        /// <summary>What a message about one request needs.</summary>
        public sealed class RequestContext
        {
            public AppointmentRequest Request = null!;
            public string DoctorName = "Doctor";
            public UnclaimedClinic? Clinic;
            public UnclaimedChamber? Chamber;
            public string PatientToken = "";
        }

        public static string When(AppointmentRequest r, string? scheduleJson)
        {
            var at = UnclaimedRules.VisitAtIst(r, scheduleJson);
            if (at == null) return "-";
            return at.Value.TimeOfDay == TimeSpan.Zero
                ? at.Value.ToString("ddd d MMM", CultureInfo.InvariantCulture)
                : at.Value.ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture);
        }

        public static string Day(DateTime istDate, string slot) =>
            istDate.ToString("ddd d MMM", CultureInfo.InvariantCulture) + " (" + slot + ")";

        public static string Destination(UnclaimedClinic? c) =>
            c == null ? "-"
            : c.Latitude != null && c.Longitude != null
                ? FormattableString.Invariant($"{c.Latitude:0.######},{c.Longitude:0.######}")
                : Uri.EscapeDataString(string.Join(", ", new[] { c.Name, c.Address, c.City }.Where(x => !string.IsNullOrWhiteSpace(x))));

        public static string Address(UnclaimedClinic? c) =>
            c == null ? "-" : string.Join(", ", new[] { c.Name, c.Landmark, c.Address, c.City }.Where(x => !string.IsNullOrWhiteSpace(x)));

        public static string Fee(UnclaimedChamber? ch) =>
            ch?.Fee != null ? FormattableString.Invariant($"Rs {ch.Fee:0} (may change)") : "ask at the clinic";

        private static string FirstName(string? name) =>
            string.IsNullOrWhiteSpace(name) ? "there" : name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

        /// <summary>The named body variables and the button URL ends for one patient message about a request.</summary>
        public static (List<KeyValuePair<string, string>> Parameters, string[] Buttons) Build(string kind, RequestContext c)
        {
            var r = c.Request;
            var p = new List<KeyValuePair<string, string>> { new("patient_name", FirstName(r.PatientName)), new("doctor_name", c.DoctorName) };
            var clinicName = c.Clinic?.Name ?? "the clinic";
            switch (kind)
            {
                case Received:
                    p.Add(new("reference", r.Reference));
                    p.Add(new("clinic_name", clinicName));
                    p.Add(new("preferred_day", Day(r.PreferredDate, r.PreferredSlot)));
                    p.Add(new("promise", UnclaimedRules.PromiseText(r.CreatedAt)));
                    return (p, new[] { c.PatientToken });
                case Confirmed:
                    p.Add(new("clinic_name", clinicName));
                    p.Add(new("when", When(r, c.Chamber?.ScheduleJson)));
                    p.Add(new("token_note", string.IsNullOrWhiteSpace(r.TokenNote) ? "-" : r.TokenNote!));
                    p.Add(new("fee", Fee(c.Chamber)));
                    p.Add(new("address", Address(c.Clinic)));
                    return (p, new[] { Destination(c.Clinic), c.PatientToken });
                case AlternativeTime:
                    p.Add(new("clinic_name", clinicName));
                    var alt = new AppointmentRequest { ConfirmedDate = r.SuggestedDate, ConfirmedTime = r.SuggestedTime };
                    p.Add(new("when", When(alt, c.Chamber?.ScheduleJson)));
                    return (p, new[] { c.PatientToken, c.PatientToken });
                case Declined:
                case Delayed:
                    p.Add(new("reference", r.Reference));
                    return (p, new[] { c.PatientToken });
                case Reminder:
                    p.Add(new("clinic_name", clinicName));
                    p.Add(new("when", When(r, c.Chamber?.ScheduleJson)));
                    p.Add(new("token_note", string.IsNullOrWhiteSpace(r.TokenNote) ? "-" : r.TokenNote!));
                    return (p, new[] { Destination(c.Clinic), c.PatientToken });
                case VisitCheck:
                    return (p, new[] { c.PatientToken, c.PatientToken });
                case FollowUpReminder:
                    p.Add(new("ends_on", r.FollowUpDueOn?.ToString("ddd d MMM", CultureInfo.InvariantCulture) ?? "-"));
                    return (p, new[] { c.PatientToken, c.PatientToken });
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a request message.");
            }
        }

        public static async Task<WhatsAppSendResult> SendAsync(IWhatsAppMessagingService whatsApp, string kind, RequestContext c)
        {
            if (string.IsNullOrWhiteSpace(c.Request.PatientMobile)) return WhatsAppSendResult.Refused;
            var (name, code) = VisitMessages.Template(kind, c.Request.Language);
            var (parameters, buttons) = Build(kind, c);
            return await whatsApp.SendTemplateWithButtonsAsync(c.Request.PatientMobile!, name, code, parameters, buttons);
        }

        public static async Task<WhatsAppSendResult> SendHelpCallAsync(IWhatsAppMessagingService whatsApp, string kind, HelpCall call)
        {
            if (string.IsNullOrWhiteSpace(call.PatientMobile)) return WhatsAppSendResult.Refused;
            var (name, code) = VisitMessages.Template(kind, call.Language);
            var p = new List<KeyValuePair<string, string>> { new("reference", call.Reference) };
            if (kind == HelpCallReceived) p.Add(new("call_by", CallByText(call)));
            return await whatsApp.SendTemplateWithButtonsAsync(call.PatientMobile!, name, code, p, Array.Empty<string>());
        }

        public static string CallByText(HelpCall call) => call.CallBy switch
        {
            "evening" => "this evening",
            "tomorrow" => "tomorrow",
            _ => UnclaimedRules.InOfficeHours(call.CreatedAt) ? "within an hour" : "tomorrow morning",
        };

        /// <summary>The doctor's days and hours, map and fee, sent after a help call (the visit guide on WhatsApp).</summary>
        public static async Task<WhatsAppSendResult> SendVisitDetailsAsync(IWhatsAppMessagingService whatsApp, string mobile, string? language,
            string doctorName, UnclaimedClinic clinic, UnclaimedChamber chamber)
        {
            var (name, code) = VisitMessages.Template(VisitDetails, language);
            var days = string.Join(", ", UnclaimedRules.ScheduleDays(chamber.ScheduleJson).Select(d => $"{d.Day} {d.From}-{d.To}"));
            var p = new List<KeyValuePair<string, string>>
            {
                new("doctor_name", doctorName), new("clinic_name", clinic.Name), new("opd_days", days.Length == 0 ? "-" : days),
                new("fee", Fee(chamber)), new("address", Address(clinic)),
            };
            return await whatsApp.SendTemplateWithButtonsAsync(mobile, name, code, p, new[] { Destination(clinic) });
        }

        /// <summary>To an opted-in clinic: the day, slot and the patient's first name, age and gender (never the mobile before it
        /// confirms), with a single-use link to Confirm, Suggest a time or Decline.</summary>
        public static async Task<WhatsAppSendResult> SendClinicRequestAsync(IWhatsAppMessagingService whatsApp, UnclaimedClinic clinic,
            string doctorName, AppointmentRequest r, string clinicToken)
        {
            if (!UnclaimedRules.CanMessageClinic(clinic)) return WhatsAppSendResult.Refused;
            var patient = string.Join(", ", new[] { FirstName(r.PatientName), r.PatientAge?.ToString(CultureInfo.InvariantCulture), r.PatientGender }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            var p = new List<KeyValuePair<string, string>>
            {
                new("clinic_name", clinic.Name), new("doctor_name", doctorName),
                new("day", r.PreferredDate.ToString("ddd d MMM", CultureInfo.InvariantCulture)), new("slot", r.PreferredSlot), new("patient", patient),
            };
            return await whatsApp.SendTemplateWithButtonsAsync(clinic.WhatsAppNumber!, ClinicRequest + "_en", "en", p, new[] { clinicToken });
        }

        public static async Task<WhatsAppSendResult> SendMonthlySummaryAsync(IWhatsAppMessagingService whatsApp, UnclaimedClinic clinic,
            DateTime month, int requests, int visits)
        {
            if (!UnclaimedRules.CanMessageClinic(clinic)) return WhatsAppSendResult.Refused;
            var p = new List<KeyValuePair<string, string>>
            {
                new("clinic_name", clinic.Name), new("month", month.ToString("MMMM", CultureInfo.InvariantCulture)),
                new("requests", requests.ToString(CultureInfo.InvariantCulture)), new("visits", visits.ToString(CultureInfo.InvariantCulture)),
            };
            return await whatsApp.SendTemplateWithButtonsAsync(clinic.WhatsAppNumber!, ClinicMonthlySummary + "_en", "en", p, Array.Empty<string>());
        }
    }
}
