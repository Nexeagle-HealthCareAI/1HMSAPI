using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>One piece of work in the CMS "Today" list: a request, a help call, a follow-up, a claim, a recheck or a flag.</summary>
    public sealed class TodayItem
    {
        /// <summary>type:id, unique across the list.</summary>
        public string Key { get; set; } = "";
        /// <summary>request, help, follow, claim, recheck, flag.</summary>
        public string Type { get; set; } = "";
        public Guid RefId { get; set; }
        public Guid? DoctorId { get; set; }
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public DateTime? DueAt { get; set; }
        public bool Late { get; set; }
        public int Score { get; set; }
        /// <summary>Why it sits where it does, in words for the person on duty.</summary>
        public string Why { get; set; } = "";
        public string? CallWho { get; set; }
        public string? CallNumber { get; set; }
        public string? Language { get; set; }
        public string? AssignedTo { get; set; }
        public string? Status { get; set; }
        public List<TodayFact> Facts { get; set; } = new();
        /// <summary>request: the patient's preferred day (yyyy-MM-dd) and slot, the default answer.</summary>
        public string? PreferredDate { get; set; }
        public string? PreferredSlot { get; set; }
        /// <summary>follow: which follow-up list it came from (waiting, noshow, feedback, due).</summary>
        public string? View { get; set; }
    }

    public sealed record TodayFact(string K, string V);

    public sealed class DuplicateMatch
    {
        public Guid DoctorId { get; set; }
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public string? ClinicName { get; set; }
        public string? City { get; set; }
        /// <summary>registration (same registration number) or name (similar name in the same town).</summary>
        public string Reason { get; set; } = "";
    }

    /// <summary>How urgent each kind of work is. Higher first. Kept apart from the database so it can be tested on its own.</summary>
    public static class TodayRules
    {
        public const double DuplicateNameScore = DoctorNameMatcher.MatchThreshold;

        /// <summary>Work with a promise (requests, help calls): the less time left, the higher; late work above everything else.</summary>
        public static int Promised(DateTime dueAt, DateTime now, bool visitToday)
        {
            var left = (dueAt - now).TotalMinutes;
            var s = 1000 - (int)Math.Clamp(left, -600, 600);
            if (left <= 0) s += 400;
            if (visitToday) s += 150;
            return s;
        }

        public static int Claim(DateTime createdAt, bool needsCall, DateTime now) =>
            700 + (int)Math.Min((now - createdAt).TotalHours * 10, 200) + (needsCall ? 30 : 0);

        public static int FollowUp(string view) => view switch
        {
            "feedback" => 680,
            "noshow" => 650,
            "due" => 620,
            _ => 600,
        };

        public static int Flag() => 660;

        /// <summary>The title of a flag item: a report from the site says so; anything else is the no-show check.</summary>
        public static string FlagTitle(string name, string? reason) =>
            reason != null && reason.StartsWith("Doctor asked to be removed", StringComparison.Ordinal) ? $"{name} asked to be removed"
            : reason != null && reason.StartsWith("Reported as incorrect", StringComparison.Ordinal) ? $"{name}: a patient reported a problem"
            : $"{name} is flagged";

        /// <summary>Why a flag item is on the list, in the reporter's words when there are any.</summary>
        public static string FlagWhy(string? reason) => string.IsNullOrWhiteSpace(reason) ? "repeated no-shows, refusals or “not good” visits this month" : reason!;

        /// <summary>Profiles past 90 days: older and busier first.</summary>
        public static int Recheck(DateTime? lastVerifiedAt, int requests30, DateTime now)
        {
            var days = lastVerifiedAt == null ? 120 : (now - lastVerifiedAt.Value).TotalDays;
            return 300 + (int)Math.Min(Math.Max(days - 90, 0) * 5, 150) + Math.Min(requests30 * 3, 60);
        }

        public static string Minutes(double m)
        {
            var a = (int)Math.Round(Math.Abs(m));
            var text = a >= 60 ? $"{a / 60} h {a % 60} min" : $"{a} min";
            return m < 0 ? $"{text} late" : $"in {text}";
        }

        /// <summary>Registration numbers compared without spaces, dots, dashes or case ("BMC 41207" = "bmc-41207").</summary>
        public static string? Reg(string? r)
        {
            if (string.IsNullOrWhiteSpace(r)) return null;
            var s = new string(r.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            return s.Length >= 3 ? s : null;
        }
    }

    public interface IUnclaimedTodayService
    {
        Task<List<TodayItem>> ListAsync(string? mineFor, bool showMobile, CancellationToken ct);
        Task<List<DuplicateMatch>> DuplicatesAsync(string? name, string? registrationNumber, string? city, Guid? exceptId, CancellationToken ct);
    }

    /// <summary>
    /// The CMS "Today" list: every open piece of work from the request and help-call queues, the follow-ups that need a person, claims to
    /// check, flagged profiles and rechecks, in one list sorted by urgency, each with its reason and the number to call.
    /// </summary>
    public sealed class UnclaimedTodayService : IUnclaimedTodayService
    {
        private readonly AppDbContext _db;
        private readonly IUnclaimedAdminService _admin;
        private readonly IUnclaimedClaimService _claims;
        public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public UnclaimedTodayService(AppDbContext db, IUnclaimedAdminService admin, IUnclaimedClaimService claims)
        {
            _db = db;
            _admin = admin;
            _claims = claims;
        }

        public async Task<List<TodayItem>> ListAsync(string? mineFor, bool showMobile, CancellationToken ct)
        {
            var now = Now();
            var todayIst = UnclaimedRules.ToIst(now).Date;
            var items = new List<TodayItem>();

            // Requests: a link still with the clinic, or a time suggested to the patient, is someone else's turn until it is late.
            foreach (var r in await _admin.RequestQueueAsync(null, false, null, showMobile, ct))
            {
                var late = r.DueAt <= now;
                if ((r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested) && !late) continue;
                var visitToday = r.PreferredDate.Date == todayIst;
                var why = late ? $"promised to the patient {TodayRules.Minutes((r.DueAt - now).TotalMinutes).Replace(" late", "")} ago"
                               : $"promised to the patient {TodayRules.Minutes((r.DueAt - now).TotalMinutes)}";
                if (visitToday) why += ", and they want to go today";
                if (r.Status == UnclaimedRules.Sent) why += "; the clinic didn't answer the WhatsApp link";
                if (!r.MobileVerified) why += "; number not verified, so call the patient first";
                items.Add(new TodayItem
                {
                    Key = $"request:{r.Id}", Type = "request", RefId = r.Id, Title = $"{r.Patient} → {r.DoctorName}",
                    Subtitle = $"{r.ClinicName} · wants {r.PreferredDate:ddd d MMM}, {r.PreferredSlot} · {r.Reference}",
                    DueAt = r.DueAt, Late = late, Score = TodayRules.Promised(r.DueAt, now, visitToday), Why = why,
                    CallWho = r.MobileVerified ? "the clinic" : "the patient", CallNumber = r.MobileVerified ? r.ClinicPhone : r.Mobile,
                    Language = r.Language, AssignedTo = r.AssignedTo, Status = r.Status,
                    PreferredDate = r.PreferredDate.ToString("yyyy-MM-dd"), PreferredSlot = r.PreferredSlot,
                    Facts = new()
                    {
                        new("Patient", $"{r.Patient} · {r.Reference}"),
                        new("Wants", $"{r.PreferredDate:ddd d MMM}, {r.PreferredSlot}"),
                        new("Doctor sits", r.Days.Count == 0 ? "No OPD days on the profile" : string.Join(" · ", r.Days.GroupBy(d => $"{d.From}–{d.To}").Select(g => $"{string.Join(", ", g.Select(d => d.Day))} {g.Key}"))),
                        new("Mobile", r.MobileVerified ? r.Mobile : $"{r.Mobile} (not verified)"),
                        new("Clinic phone", r.ClinicPhone ?? "—"),
                    },
                });
            }

            foreach (var c in await _admin.HelpCallQueueAsync(null, null, showMobile, ct))
            {
                var late = c.DueAt <= now;
                items.Add(new TodayItem
                {
                    Key = $"help:{c.Id}", Type = "help", RefId = c.Id, Title = $"Call back {c.Patient} · {c.Town}",
                    Subtitle = $"{(string.IsNullOrWhiteSpace(c.Words) ? c.Topic : $"“{c.Words}”")} · {c.Language} · {c.Reference}",
                    DueAt = c.DueAt, Late = late, Score = TodayRules.Promised(c.DueAt, now, false) - (c.Attempts > 0 && !late ? 100 : 0),
                    Why = (late ? "asked for a call, now " : "asked for a call, due ") + TodayRules.Minutes((c.DueAt - now).TotalMinutes) + (c.Attempts > 0 ? $"; {c.Attempts} unanswered so far" : ""),
                    CallWho = "the patient", CallNumber = c.Mobile, Language = c.Language, AssignedTo = c.AssignedTo, Status = c.Status,
                    Facts = new() { new("Topic", c.Topic ?? "—"), new("Their words", string.IsNullOrWhiteSpace(c.Words) ? "—" : $"“{c.Words}”"), new("Town", c.Town ?? "—"), new("Call", c.CallBy.Replace('_', ' ')) },
                });
            }

            var followWhy = new Dictionary<string, string>
            {
                ["waiting"] = "no answer to “did you go” on WhatsApp",
                ["noshow"] = "didn’t go and hasn’t picked another time",
                ["feedback"] = "said the visit was not good or they waited long",
                ["due"] = "free follow-up ends soon",
            };
            foreach (var view in followWhy.Keys)
                foreach (var f in await _admin.FollowUpsAsync(view, showMobile, ct))
                    items.Add(new TodayItem
                    {
                        Key = $"follow:{f.Id}:{view}", Type = "follow", RefId = f.Id, View = view,
                        Title = $"{f.Patient} · {f.DoctorName}", Subtitle = $"{f.ClinicName} · {f.Visit} · {f.What}",
                        Score = TodayRules.FollowUp(view), Why = followWhy[view], CallWho = "the patient", CallNumber = f.Mobile, Status = f.Status,
                        Facts = new() { new("Visit", $"{f.Visit}, {f.ClinicName}"), new("Now", f.What), new("Reference", f.Reference) },
                    });

            var claims = await _claims.ListAsync("check", ct);
            var flagged = (await _admin.ListDoctorsAsync(null, null, null, false, true, null, 1, 100, ct)).Rows;
            var recheck = (await _admin.ListDoctorsAsync(null, null, null, true, false, null, 1, 100, ct)).Rows.Where(d => !d.Flagged).ToList();
            var phones = await ClinicPhonesAsync(claims.Select(c => c.DoctorId).Concat(flagged.Select(d => d.Id)).Concat(recheck.Select(d => d.Id)).Distinct().ToList(), ct);

            foreach (var c in claims)
            {
                var needsCall = c.Status == ClaimRules.NeedsCall;
                items.Add(new TodayItem
                {
                    Key = $"claim:{c.ClaimId}", Type = "claim", RefId = c.ClaimId, DoctorId = c.DoctorId,
                    Title = $"{c.DoctorName}: claimed by {c.ClaimantName}", Subtitle = $"{c.ClinicName}, {c.City} · {(needsCall ? "no code: call the clinic" : "code verified")}",
                    Score = TodayRules.Claim(c.CreatedAt, needsCall, now),
                    Why = (needsCall ? "the code couldn't confirm it, so it needs a call" : "the code was verified on the clinic's number")
                        + (c.RegistrationMatches == true ? " and the registration matches ours" : c.RegistrationMatches == false ? ", but the registration doesn't match ours" : ""),
                    CallWho = "the clinic", CallNumber = phones.GetValueOrDefault(c.DoctorId), Status = c.Status,
                    Facts = new()
                    {
                        new("Claimed by", $"{c.ClaimantName} ({(c.ClaimantRole == "doctor" ? "the doctor" : "clinic staff")})"),
                        new("Registration", (string.Join(", ", new[] { c.RegistrationNumber, c.RegistrationCouncil }.Where(x => !string.IsNullOrWhiteSpace(x))) is var reg && reg.Length > 0 ? reg : "—")
                            + (c.OurRegistrationNumber != null ? $" (ours: {c.OurRegistrationNumber})" : "")),
                        new("Corrections", string.IsNullOrWhiteSpace(c.Corrections) ? "None" : $"“{c.Corrections}”"),
                        new("Request links", c.RequestLinksConsent ? "The clinic agreed" : "Not agreed"),
                        new("1HMS", c.WantsOneHms ? "Wants to hear about it" : "Not asked for"),
                    },
                });
            }

            // A flag comes from a patient's report on the site (their words follow the colon) or from the nightly no-show check; say
            // which, so the call starts from the right question.
            foreach (var d in flagged)
                items.Add(new TodayItem
                {
                    Key = $"flag:{d.Id}", Type = "flag", RefId = d.Id, DoctorId = d.Id, Subtitle = $"{d.ClinicName}, {d.City}",
                    Title = TodayRules.FlagTitle(d.Name, d.FlagReason),
                    Score = TodayRules.Flag(), Why = TodayRules.FlagWhy(d.FlagReason),
                    CallWho = "the clinic", CallNumber = phones.GetValueOrDefault(d.Id), Status = d.Status,
                    Facts = new() { new("Requests", $"{d.Requests30} in 30 days"), new("Last checked", d.LastVerifiedAt?.ToString("d MMM yyyy") ?? "Never") },
                });

            foreach (var d in recheck)
            {
                var days = d.LastVerifiedAt == null ? (int?)null : (int)(now - d.LastVerifiedAt.Value).TotalDays;
                items.Add(new TodayItem
                {
                    Key = $"recheck:{d.Id}", Type = "recheck", RefId = d.Id, DoctorId = d.Id,
                    Title = $"{d.Name}, last checked {(days == null ? "never" : $"{days} days ago")}", Subtitle = $"{d.ClinicName}, {d.City} · {d.Requests30} requests this month",
                    Score = TodayRules.Recheck(d.LastVerifiedAt, d.Requests30, now),
                    Why = $"past 90 days{(d.Requests30 > 0 ? $" with {d.Requests30} requests this month" : "")}; it comes off the site at 120",
                    CallWho = "the clinic", CallNumber = phones.GetValueOrDefault(d.Id), Status = d.Status,
                    Facts = new() { new("Requests", $"{d.Requests30} in 30 days"), new("Specialty", d.Specialty ?? "—") },
                });
            }

            // "Mine": my own work and work nobody has taken yet.
            if (!string.IsNullOrWhiteSpace(mineFor)) items = items.Where(i => i.AssignedTo == null || i.AssignedTo == mineFor).ToList();
            return items.OrderByDescending(i => i.Score).ThenBy(i => i.DueAt ?? DateTime.MaxValue).ToList();
        }

        /// <summary>The primary clinic's reception number for each doctor.</summary>
        private async Task<Dictionary<Guid, string?>> ClinicPhonesAsync(List<Guid> doctorIds, CancellationToken ct)
        {
            if (doctorIds.Count == 0) return new();
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => doctorIds.Contains(c.DoctorId)).ToListAsync(ct);
            var clinicIds = chambers.Select(c => c.ClinicId).Distinct().ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).ToDictionaryAsync(c => c.ClinicId, ct);
            return chambers.GroupBy(c => c.DoctorId).ToDictionary(g => g.Key,
                g => g.OrderByDescending(c => c.IsPrimary).Select(c => clinics.GetValueOrDefault(c.ClinicId)?.ReceptionPhone).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)));
        }

        public async Task<List<DuplicateMatch>> DuplicatesAsync(string? name, string? registrationNumber, string? city, Guid? exceptId, CancellationToken ct)
        {
            var reg = TodayRules.Reg(registrationNumber);
            if (string.IsNullOrWhiteSpace(name) && reg == null) return new();
            var doctors = await _db.UnclaimedDoctors.AsNoTracking().Where(d => d.Status != "delisted" && (exceptId == null || d.DoctorId != exceptId))
                .Select(d => new { d.DoctorId, d.FullName, d.Status, d.RegistrationNumber }).ToListAsync(ct);
            var ids = doctors.Select(d => d.DoctorId).ToList();
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => ids.Contains(c.DoctorId)).ToListAsync(ct);
            var clinicIds = chambers.Select(c => c.ClinicId).Distinct().ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).ToDictionaryAsync(c => c.ClinicId, ct);
            var town = city?.Trim();

            var found = new List<DuplicateMatch>();
            foreach (var d in doctors)
            {
                var mine = chambers.Where(c => c.DoctorId == d.DoctorId).OrderByDescending(c => c.IsPrimary).Select(c => clinics.GetValueOrDefault(c.ClinicId)).Where(c => c != null).ToList();
                var sameReg = reg != null && TodayRules.Reg(d.RegistrationNumber) == reg;
                var sameTown = string.IsNullOrWhiteSpace(town) || mine.Any(c => string.Equals(c!.City, town, StringComparison.OrdinalIgnoreCase));
                var sameName = !string.IsNullOrWhiteSpace(name) && sameTown && DoctorNameMatcher.Score(name, d.FullName) >= TodayRules.DuplicateNameScore;
                if (!sameReg && !sameName) continue;
                found.Add(new DuplicateMatch
                {
                    DoctorId = d.DoctorId, Name = d.FullName, Status = d.Status, ClinicName = mine.FirstOrDefault()?.Name, City = mine.FirstOrDefault()?.City,
                    Reason = sameReg ? "registration" : "name",
                });
            }
            return found.OrderBy(m => m.Reason == "registration" ? 0 : 1).Take(5).ToList();
        }
    }
}
