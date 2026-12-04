using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EasyHMSAPI.Domain.Entities;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>
    /// The rules for unclaimed doctors on Doctor Dekho (claude/unclaimed-doctors-design.md), kept free of the database so they can be
    /// tested on their own: request statuses and the moves allowed between them, the confirmation promise, routing (clinic WhatsApp
    /// link or staff call), publish checks, rechecks, and the follow-up timing (reminder, "did you go", free follow-up, monthly
    /// clinic summary). Times in and out are UTC; the clock rules are India time.
    /// </summary>
    public static class UnclaimedRules
    {
        // ---- Request statuses -------------------------------------------------------------------------------------------------
        public const string New = "new", Calling = "calling", Sent = "sent", Confirmed = "confirmed", Suggested = "suggested",
            Declined = "declined", Expired = "expired", Cancelled = "cancelled", Visited = "visited", NoShow = "no_show";

        public static readonly IReadOnlyList<string> AllStatuses = new[] { New, Calling, Sent, Confirmed, Suggested, Declined, Expired, Cancelled, Visited, NoShow };

        /// <summary>Still waiting for the clinic (counts against the confirmation promise).</summary>
        public static bool IsOpen(string status) => status is New or Calling or Sent or Suggested;

        private static readonly Dictionary<string, string[]> Moves = new()
        {
            [New] = new[] { Calling, Sent, Confirmed, Suggested, Declined, Expired, Cancelled },
            [Calling] = new[] { New, Sent, Confirmed, Suggested, Declined, Expired, Cancelled },
            // Back to New when a clinic link gets no reply and the request joins the staff queue.
            [Sent] = new[] { New, Calling, Confirmed, Suggested, Declined, Expired, Cancelled },
            [Suggested] = new[] { Calling, Confirmed, Declined, Expired, Cancelled },
            [Confirmed] = new[] { Visited, NoShow, Cancelled },
            // A wrong "did you go" answer can be put right by staff.
            [Visited] = new[] { NoShow },
            [NoShow] = new[] { Visited },
            [Declined] = Array.Empty<string>(),
            [Expired] = Array.Empty<string>(),
            [Cancelled] = Array.Empty<string>(),
        };

        public static bool CanMove(string from, string to) => Moves.TryGetValue(from, out var next) && next.Contains(to);

        // ---- Routes, actors, sources --------------------------------------------------------------------------------------------
        public const string RouteLink = "link", RouteCall = "call";
        public const string ActorPatient = "patient", ActorStaff = "staff", ActorClinic = "clinic", ActorSystem = "system";
        public const string Morning = "morning", Afternoon = "afternoon", Evening = "evening";
        public static readonly IReadOnlyList<string> Slots = new[] { Morning, Afternoon, Evening };

        // ---- Doctor statuses ----------------------------------------------------------------------------------------------------
        public const string DoctorDraft = "draft", DoctorPublished = "published", DoctorDelisted = "delisted", DoctorClaimed = "claimed";

        // ---- Help calls ---------------------------------------------------------------------------------------------------------
        public static readonly IReadOnlyList<string> HelpCallStatuses = new[] { "new", "calling", "no_answer", "booked", "requested", "visit_details_sent", "emergency_advised", "closed" };
        public static readonly IReadOnlyList<string> HelpCallBy = new[] { "within_hour", "evening", "tomorrow" };
        public static bool IsHelpCallOpen(string status) => status is "new" or "calling" or "no_answer";

        // ---- Clock (India time) -------------------------------------------------------------------------------------------------
        public static readonly TimeSpan IstOffset = TimeSpan.FromHours(5.5);
        public static readonly TimeSpan OfficeOpens = new(9, 0, 0), OfficeCloses = new(19, 0, 0), LateFrom = new(18, 0, 0);
        public static readonly TimeSpan NextDayPromise = new(10, 0, 0);
        public static readonly TimeSpan ConfirmWithin = TimeSpan.FromHours(2);
        public static readonly TimeSpan LinkWait = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan DelayNoticeAfter = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan ExpireAfter = TimeSpan.FromHours(24);

        public static DateTime ToIst(DateTime utc) => utc + IstOffset;
        public static DateTime FromIst(DateTime ist) => DateTime.SpecifyKind(ist - IstOffset, DateTimeKind.Utc);

        public static bool InOfficeHours(DateTime nowUtc)
        {
            var t = ToIst(nowUtc).TimeOfDay;
            return t >= OfficeOpens && t < OfficeCloses;
        }

        /// <summary>The promise shown before sending: confirmed within 2 hours, 9 am–7 pm; before 9 am by 11 am; from 6 pm, by 10 am
        /// the next day. Never later than 7 pm on the same day.</summary>
        public static DateTime DueAt(DateTime createdUtc)
        {
            var ist = ToIst(createdUtc);
            var t = ist.TimeOfDay;
            DateTime dueIst;
            if (t < OfficeOpens) dueIst = ist.Date + OfficeOpens + ConfirmWithin;
            else if (t >= LateFrom) dueIst = ist.Date.AddDays(1) + NextDayPromise;
            else
            {
                dueIst = ist + ConfirmWithin;
                if (dueIst.TimeOfDay > OfficeCloses || dueIst.Date > ist.Date) dueIst = ist.Date + OfficeCloses;
            }
            return FromIst(dueIst);
        }

        /// <summary>"by 4:30 pm today" / "by 10:00 am tomorrow", for the patient.</summary>
        public static string PromiseText(DateTime createdUtc)
        {
            var due = ToIst(DueAt(createdUtc));
            var day = due.Date == ToIst(createdUtc).Date ? "today" : "tomorrow";
            return "by " + due.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant() + " " + day;
        }

        /// <summary>When a help call should be made by. Within an hour (office hours; otherwise 10 am next working morning), this
        /// evening (7 pm today, or tomorrow when asked after 6 pm), tomorrow (1 pm).</summary>
        public static DateTime HelpCallDueAt(string callBy, DateTime createdUtc)
        {
            var ist = ToIst(createdUtc);
            DateTime dueIst = callBy switch
            {
                "evening" => ist.TimeOfDay < LateFrom ? ist.Date + OfficeCloses : ist.Date.AddDays(1) + OfficeCloses,
                "tomorrow" => ist.Date.AddDays(1) + new TimeSpan(13, 0, 0),
                _ => ist.TimeOfDay < OfficeOpens ? ist.Date + NextDayPromise
                    : ist.TimeOfDay >= LateFrom ? ist.Date.AddDays(1) + NextDayPromise
                    : ist.AddHours(1),
            };
            return FromIst(dueIst);
        }

        // ---- Routing ------------------------------------------------------------------------------------------------------------

        /// <summary>The clinic gets a WhatsApp link only when it opted in, has not opted out, has a number, and it is office hours.
        /// Every other request goes to the staff call queue.</summary>
        public static string Route(UnclaimedClinic clinic, DateTime nowUtc) =>
            CanMessageClinic(clinic) && InOfficeHours(nowUtc) ? RouteLink : RouteCall;

        public static bool CanMessageClinic(UnclaimedClinic clinic) =>
            clinic.WhatsAppOptIn && clinic.WhatsAppOptedOutAt == null && !string.IsNullOrWhiteSpace(clinic.WhatsAppNumber) && clinic.Status == "active";

        /// <summary>A link with no answer in 30 minutes goes to the staff call queue.</summary>
        public static bool LinkTimedOut(AppointmentRequest r, DateTime nowUtc) =>
            r.Route == RouteLink && r.LinkSentAt != null && r.LinkAnsweredAt == null && r.MovedToCallAt == null
            && IsOpen(r.Status) && nowUtc - r.LinkSentAt.Value >= LinkWait;

        public static bool IsOverdue(AppointmentRequest r, DateTime nowUtc) => IsOpen(r.Status) && nowUtc >= r.DueAt;

        /// <summary>30 minutes after the promise: tell the patient it is taking longer, with partner doctors. Once.</summary>
        public static bool DelayNoticeDue(AppointmentRequest r, DateTime nowUtc) =>
            IsOpen(r.Status) && r.DelayNoticeSentAt == null && nowUtc >= r.DueAt + DelayNoticeAfter;

        public static bool ShouldExpire(AppointmentRequest r, DateTime nowUtc) =>
            IsOpen(r.Status) && nowUtc - r.CreatedAt >= ExpireAfter && nowUtc >= r.DueAt;

        // ---- References, slugs, masking -----------------------------------------------------------------------------------------
        private const string RefAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ"; // no 0/O, 1/I/L

        public static string NewReference(string prefix)
        {
            var b = new StringBuilder(prefix).Append('-');
            for (var i = 0; i < 4; i++) b.Append(RefAlphabet[RandomNumberGenerator.GetInt32(RefAlphabet.Length)]);
            return b.ToString();
        }

        /// <summary>Same shape as Doctor Dekho's doctorSlug(): "dr-s-rahman-urologist-purnea--{id}".</summary>
        public static string Slug(string fullName, string? specialty, string? city, Guid id)
        {
            var words = Regex.Replace(string.Join(" ", new[] { fullName, specialty, city }.Where(x => !string.IsNullOrWhiteSpace(x))).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            return words + "--" + id;
        }

        /// <summary>98XXXXXX10. Staff without requests.handle, and the clinic before it confirms, see only this.</summary>
        public static string MaskMobile(string? mobile)
        {
            var digits = new string((mobile ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length > 10) digits = digits[^10..];
            return digits.Length < 4 ? "XXXXXXXXXX" : digits[..2] + new string('X', digits.Length - 4) + digits[^2..];
        }

        /// <summary>Indian mobile as 10 digits starting 6–9, else null. "+91 98765 43210" and "09876543210" are mobiles; "06454-222333"
        /// (an STD code, then the number) is a landline even though its digits could look like a mobile.</summary>
        public static string? CleanMobile(string? mobile)
        {
            var raw = (mobile ?? "").Trim();
            var digits = new string(raw.Where(char.IsDigit).ToArray());
            if (digits.Length == 12 && digits.StartsWith("91", StringComparison.Ordinal)) digits = digits[2..];
            else if (digits.Length == 11 && digits[0] == '0')
            {
                if (Regex.IsMatch(raw, @"^0\d{2,4}[\s\-/]")) return null;
                digits = digits[1..];
            }
            return digits.Length == 10 && digits[0] >= '6' ? digits : null;
        }

        /// <summary>The most contact numbers kept for a doctor, and the most besides the reception number for a clinic.</summary>
        public const int MaxContactPhones = 3;

        /// <summary>
        /// Team-only contact numbers as stored ("; " between them), or the problem with them. Blanks and repeats (+91 or not) are dropped; each
        /// number needs 6 to 15 digits and only digits, spaces, +, -, / and brackets. Null when none are left.
        /// </summary>
        public static (string? Stored, string? Problem) ContactPhones(IEnumerable<string?>? numbers, string whose)
        {
            var list = new List<string>();
            foreach (var raw in numbers ?? Enumerable.Empty<string?>())
            {
                var n = Regex.Replace((raw ?? "").Trim(), @"\s+", " ");
                if (n.Length == 0) continue;
                var digits = n.Count(char.IsDigit);
                if (!Regex.IsMatch(n, @"^\+?[0-9 ()\-/]+$") || digits < 6 || digits > 15) return (null, $"Check {whose} number \"{n}\".");
                static string Key(string v) => CleanMobile(v) ?? new string(v.Where(char.IsDigit).ToArray());
                if (!list.Any(x => Key(x) == Key(n))) list.Add(n);
            }
            if (list.Count > MaxContactPhones) return (null, $"Keep up to {MaxContactPhones} of {whose} numbers.");
            return (list.Count == 0 ? null : string.Join("; ", list), null);
        }

        /// <summary>Stored contact numbers back as a list.</summary>
        public static List<string> SplitPhones(string? stored) =>
            (stored ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        // ---- Publishing and rechecks --------------------------------------------------------------------------------------------
        public static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(90), UnpublishAfter = TimeSpan.FromDays(120);

        /// <summary>What stops a profile being published (empty: it can be). Checked by the API, not only the CMS screen.</summary>
        public static List<string> PublishProblems(UnclaimedDoctor d, IReadOnlyList<UnclaimedChamber> chambers, DateTime nowUtc, bool consentRequired)
        {
            var p = new List<string>();
            if (string.IsNullOrWhiteSpace(d.FullName)) p.Add("Name is missing.");
            if (d.SpecialityId == Guid.Empty) p.Add("Specialty is missing.");
            if (chambers.Count == 0) p.Add("Add at least one chamber (clinic and OPD days).");
            else if (!chambers.Any(c => ScheduleDays(c.ScheduleJson).Count > 0)) p.Add("Add the OPD days to a chamber.");
            if (string.IsNullOrWhiteSpace(d.Source)) p.Add("Say where the information came from.");
            if (d.LastVerifiedAt == null || nowUtc - d.LastVerifiedAt.Value > RecheckAfter) p.Add("Check the details again (last check over 90 days ago).");
            if (consentRequired && d.ConsentStatus == "none") p.Add("Record the clinic's consent.");
            if (d.Status == DoctorClaimed) p.Add("This doctor has been claimed.");
            return p;
        }

        public static bool DueForRecheck(UnclaimedDoctor d, DateTime nowUtc) =>
            d.Status == DoctorPublished && (d.LastVerifiedAt == null || nowUtc - d.LastVerifiedAt.Value > RecheckAfter);

        public static bool ShouldAutoUnpublish(UnclaimedDoctor d, DateTime nowUtc) =>
            d.Status == DoctorPublished && (d.LastVerifiedAt == null || nowUtc - d.LastVerifiedAt.Value > UnpublishAfter);

        // ---- OPD schedule -------------------------------------------------------------------------------------------------------
        public sealed record ScheduleDay(string Day, string From, string To);
        private static readonly string[] DayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

        public static List<ScheduleDay> ScheduleDays(string? json)
        {
            var list = new List<ScheduleDay>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return list;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var day = e.TryGetProperty("day", out var d) ? d.GetString() : null;
                    var from = e.TryGetProperty("from", out var f) ? f.GetString() : null;
                    var to = e.TryGetProperty("to", out var t) ? t.GetString() : null;
                    var d3 = (day ?? "").Trim();
                    if (d3.Length > 3) d3 = d3[..3];
                    day = DayNames.FirstOrDefault(n => string.Equals(n, d3, StringComparison.OrdinalIgnoreCase));
                    if (day != null && ParseTime(from) != null && ParseTime(to) != null) list.Add(new ScheduleDay(day, from!.Trim(), to!.Trim()));
                }
            }
            catch (System.Text.Json.JsonException) { }
            return list;
        }

        public static TimeSpan? ParseTime(string? hhmm) =>
            TimeSpan.TryParseExact((hhmm ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;

        /// <summary>The doctor sits at this chamber on that India date.</summary>
        public static bool SitsOn(string? scheduleJson, DateTime istDate) =>
            ScheduleDays(scheduleJson).Any(s => s.Day == DayNames[(int)istDate.DayOfWeek]);

        /// <summary>When the OPD starts on that date (India time), if the schedule says.</summary>
        public static TimeSpan? OpdStart(string? scheduleJson, DateTime istDate) =>
            ScheduleDays(scheduleJson).Where(s => s.Day == DayNames[(int)istDate.DayOfWeek]).Select(s => ParseTime(s.From)).Min();

        // ---- Follow-up ----------------------------------------------------------------------------------------------------------
        public static readonly TimeSpan ReminderAt = new(18, 0, 0), SameDayBefore = TimeSpan.FromHours(2);
        public static readonly TimeSpan VisitCheckAt = new(10, 0, 0), VisitCheckRetryAt = new(18, 0, 0);
        public static readonly TimeSpan FollowUpReminderAt = new(10, 0, 0);
        public const int FollowUpReminderDaysBefore = 2;
        public const string Went = "went", DidNotGo = "did_not_go";
        public const string Good = "good", Ok = "ok", NotGood = "not_good", OnTime = "on_time", WaitedLong = "waited_long";

        /// <summary>The visit's India date and, when known, time.</summary>
        public static DateTime? VisitAtIst(AppointmentRequest r, string? scheduleJson)
        {
            if (r.ConfirmedDate == null) return null;
            var date = r.ConfirmedDate.Value.Date;
            var time = ParseTime(r.ConfirmedTime) ?? OpdStart(scheduleJson, date);
            return time == null ? date : date + time.Value;
        }

        /// <summary>"send", "skip" (the moment has passed: mark it handled without sending) or null (not yet). Evening-before reminder
        /// at 6 pm; a visit confirmed for the same day gets it 2 hours before the time. Nothing if confirmed within the last hour
        /// (the confirmation message has just said it all).</summary>
        public static string? ReminderDue(AppointmentRequest r, string? scheduleJson, DateTime nowUtc)
        {
            if (r.Status != Confirmed || r.ReminderSentAt != null || r.ConfirmedDate == null) return null;
            var now = ToIst(nowUtc);
            var visitDate = r.ConfirmedDate.Value.Date;
            var visitAt = VisitAtIst(r, scheduleJson);
            if (visitDate < now.Date) return "skip";
            if (nowUtc - r.UpdatedAt < TimeSpan.FromHours(1)) return visitDate == now.Date ? "skip" : null;
            if (visitDate == now.Date.AddDays(1)) return now.TimeOfDay >= ReminderAt ? "send" : null;
            if (visitDate == now.Date)
            {
                if (visitAt == null || visitAt.Value.TimeOfDay == TimeSpan.Zero) return "skip";
                if (now >= visitAt.Value) return "skip";
                return now >= visitAt.Value - SameDayBefore ? "send" : null;
            }
            return null;
        }

        /// <summary>"send", "retry", "staff" (two tries, no answer: show it to staff) or null. First ask at 10 am the day after the
        /// visit; one retry from 6 pm; after that staff see it in the Follow-ups tab.</summary>
        public static string? VisitCheckDue(AppointmentRequest r, DateTime nowUtc)
        {
            if (r.Status != Confirmed || r.VisitOutcome != null || r.ConfirmedDate == null) return null;
            var now = ToIst(nowUtc);
            var dayAfter = r.ConfirmedDate.Value.Date.AddDays(1);
            if (now.Date < dayAfter) return null;
            if (r.VisitCheckSentAt == null)
            {
                if (now.Date > dayAfter.AddDays(2)) return "staff";
                return now.Date > dayAfter || now.TimeOfDay >= VisitCheckAt ? "send" : null;
            }
            if (r.VisitCheckRetriedAt == null)
            {
                var sentIst = ToIst(r.VisitCheckSentAt.Value);
                var retryAt = sentIst.Date + VisitCheckRetryAt;
                if (sentIst >= retryAt) retryAt = retryAt.AddDays(1).Date + VisitCheckAt;
                return now >= retryAt ? "retry" : null;
            }
            return null;
        }

        /// <summary>Two tries with no answer, a day after the retry: staff should call.</summary>
        public static bool VisitCheckNeedsStaff(AppointmentRequest r, DateTime nowUtc) =>
            r.Status == Confirmed && r.VisitOutcome == null && r.VisitCheckRetriedAt != null && nowUtc - r.VisitCheckRetriedAt.Value >= TimeSpan.FromHours(12);

        /// <summary>Records "I went" / "I didn't go" and sets the status and the free follow-up date. Returns the new status, or null
        /// when the answer can't apply (already answered, not confirmed).</summary>
        public static string? ApplyVisitAnswer(AppointmentRequest r, string answer, int? freeFollowUpDays, DateTime nowUtc)
        {
            if (r.Status != Confirmed || r.VisitOutcome != null || r.ConfirmedDate == null) return null;
            if (ToIst(nowUtc).Date < r.ConfirmedDate.Value.Date) return null;
            if (answer == Went)
            {
                r.VisitOutcome = Went;
                r.Status = Visited;
                if (freeFollowUpDays is > 0) r.FollowUpDueOn = r.ConfirmedDate.Value.Date.AddDays(freeFollowUpDays.Value);
            }
            else if (answer == DidNotGo)
            {
                r.VisitOutcome = DidNotGo;
                r.Status = NoShow;
            }
            else return null;
            r.VisitAnsweredAt = nowUtc;
            r.UpdatedAt = nowUtc;
            r.ClosedAt ??= nowUtc;
            return r.Status;
        }

        /// <summary>Private feedback after "I went". Never published. Returns false when it can't apply.</summary>
        public static bool ApplyFeedback(AppointmentRequest r, string? overall, string? onTime, DateTime nowUtc)
        {
            if (r.Status != Visited) return false;
            var o = overall is Good or Ok or NotGood ? overall : null;
            var t = onTime is OnTime or WaitedLong ? onTime : null;
            if (o == null && t == null) return false;
            if (o != null) r.FeedbackOverall = o;
            if (t != null) r.FeedbackOnTime = t;
            r.FeedbackAt = nowUtc;
            r.UpdatedAt = nowUtc;
            return true;
        }

        /// <summary>"Not good" or a wait over an hour: a person should look at it.</summary>
        public static bool FeedbackNeedsStaff(AppointmentRequest r) => r.FeedbackOverall == NotGood || r.FeedbackOnTime == WaitedLong;

        /// <summary>"send", "skip" or null. Two days before the free follow-up period ends, from 10 am.</summary>
        public static string? FollowUpReminderDue(AppointmentRequest r, DateTime nowUtc)
        {
            if (r.Status != Visited || r.FollowUpDueOn == null || r.FollowUpReminderSentAt != null) return null;
            var now = ToIst(nowUtc);
            var due = r.FollowUpDueOn.Value.Date;
            if (now.Date > due) return "skip";
            if (now.Date < due.AddDays(-FollowUpReminderDaysBefore)) return null;
            return now.TimeOfDay >= FollowUpReminderAt ? "send" : null;
        }

        /// <summary>From the 1st of the month, 10 am, once per month, to clinics that can be messaged.</summary>
        public static bool MonthlySummaryDue(UnclaimedClinic c, DateTime nowUtc)
        {
            if (!CanMessageClinic(c)) return false;
            var now = ToIst(nowUtc);
            if (now.TimeOfDay < FollowUpReminderAt) return false;
            if (c.MonthlySummarySentAt == null) return true;
            var sent = ToIst(c.MonthlySummarySentAt.Value);
            return sent.Year != now.Year || sent.Month != now.Month;
        }

        /// <summary>The month a summary sent now reports on: the previous India month (first day, India date).</summary>
        public static DateTime SummaryMonth(DateTime nowUtc)
        {
            var now = ToIst(nowUtc);
            return new DateTime(now.Year, now.Month, 1).AddMonths(-1);
        }

        public const int ReviewFlagCount = 3, ReadyForSalesVisits = 5;
        public static readonly TimeSpan FlagWindow = TimeSpan.FromDays(30);

        /// <summary>Why a clinic's profiles should be reviewed (null: no need). 3 no-shows or 3 "not good" in 30 days.</summary>
        public static string? ReviewFlag(int noShows30, int notGood30) =>
            noShows30 >= ReviewFlagCount ? $"{noShows30} patients didn't go in 30 days"
            : notGood30 >= ReviewFlagCount ? $"{notGood30} patients said \"not good\" in 30 days"
            : null;

        public static bool ReadyForSales(int visits30) => visits30 >= ReadyForSalesVisits;

        // ---- Retention ----------------------------------------------------------------------------------------------------------
        public static readonly TimeSpan KeepPatientDetails = TimeSpan.FromDays(365);

        public static void Anonymise(AppointmentRequest r, DateTime nowUtc)
        {
            r.PatientName = null; r.PatientMobile = null; r.Reason = null; r.AnonymisedAt = nowUtc;
        }

        public static void Anonymise(HelpCall c, DateTime nowUtc)
        {
            c.PatientName = null; c.PatientMobile = null; c.Words = null; c.AnonymisedAt = nowUtc;
        }

        // ---- Links in WhatsApp messages -----------------------------------------------------------------------------------------

        /// <summary>The end of a patient's answer link ("did you go", "can't come", free follow-up): the request id and a signature, so
        /// the link works without signing in but can't be guessed or changed. "{id-base64url}.{signature}".</summary>
        public static string PatientToken(Guid requestId, string secret)
        {
            var id = Base64Url(requestId.ToByteArray());
            return id + "." + Sign("patient:" + id, secret);
        }

        public static Guid? ReadPatientToken(string? token, string secret)
        {
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrEmpty(secret)) return null;
            var parts = token.Split('.');
            if (parts.Length != 2) return null;
            var expected = Sign("patient:" + parts[0], secret);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[1]))) return null;
            try
            {
                var bytes = FromBase64Url(parts[0]);
                return bytes.Length == 16 ? new Guid(bytes) : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>A new single-use clinic link token and the hash stored for it (the token itself is only in the message).</summary>
        public static (string Token, string Hash) NewClinicToken()
        {
            var token = Base64Url(RandomNumberGenerator.GetBytes(24));
            return (token, HashToken(token));
        }

        public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        public static readonly TimeSpan ClinicLinkLife = TimeSpan.FromHours(24);

        private static string Sign(string value, string secret)
        {
            using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return Base64Url(h.ComputeHash(Encoding.UTF8.GetBytes(value)))[..16];
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
