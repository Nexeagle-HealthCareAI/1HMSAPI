using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    public sealed class OverviewTile
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string Value { get; set; } = "";
        public string Note { get; set; } = "";
        /// <summary>true: good news, false: needs attention, null: neutral.</summary>
        public bool? Good { get; set; }
    }

    public sealed record FunnelStep(string Label, int Count);

    public sealed class CoverageCell
    {
        public string Specialty { get; set; } = "";
        public int Partners { get; set; }
        public int Unclaimed { get; set; }
        /// <summary>Visits to the specialty-and-town page in the period.</summary>
        public int PageVisits { get; set; }
        /// <summary>People came to this page and there was nobody to see.</summary>
        public bool FoundNobody { get; set; }
    }

    public sealed class CoverageRow
    {
        public string Town { get; set; } = "";
        public List<CoverageCell> Cells { get; set; } = new();
    }

    public sealed class ReadyClinic
    {
        public Guid ClinicId { get; set; }
        public string Name { get; set; } = "";
        public string? City { get; set; }
        public int Visits30 { get; set; }
        public int Requests30 { get; set; }
        public bool Claimed { get; set; }
        public Guid? ClaimId { get; set; }
        /// <summary>interested, demo_booked, joined, not_now, or null when nobody has spoken to them yet.</summary>
        public string? OneHmsStatus { get; set; }
        public string Why { get; set; } = "";
    }

    public sealed class DoctorDekhoOverview
    {
        public int Days { get; set; }
        public List<OverviewTile> Tiles { get; set; } = new();
        public List<FunnelStep> Funnel { get; set; } = new();
        /// <summary>The step with the largest relative drop from the step before, as an index into Funnel.</summary>
        public int? BiggestDrop { get; set; }
        public List<string> Specialties { get; set; } = new();
        public List<CoverageRow> Coverage { get; set; } = new();
        public List<ReadyClinic> ReadyClinics { get; set; } = new();
    }

    /// <summary>The partner doctors a patient can see on Doctor Dekho in one town, as site specialty ids.</summary>
    public interface IPartnerDirectory
    {
        Task<List<string>> SpecialtiesInAsync(string town, CancellationToken ct);
    }

    /// <summary>Reads the same list the site shows (GET /public/doctors), so the counts match what patients see.</summary>
    public sealed class PartnerDirectory : IPartnerDirectory
    {
        private readonly IMediator _mediator;
        public PartnerDirectory(IMediator mediator) => _mediator = mediator;

        public async Task<List<string>> SpecialtiesInAsync(string town, CancellationToken ct)
        {
            var r = await _mediator.Send(new GetPublicDoctorsRequestModel { City = town, Page = 1, PageSize = 500 }, ct);
            return r.Doctors.Select(d => DoctorDekhoSpecialties.SlugFor(d.PrimaryMedicalSpecialityCategory)).Where(s => s != null).Select(s => s!).ToList();
        }
    }

    /// <summary>MedicalSpecialities.PatientFacingCategory to the site's specialty id, as DoctorDekhoWeb's mappers.ts does.</summary>
    public static class DoctorDekhoSpecialties
    {
        private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["General Physician"] = "general", ["Paediatrician"] = "pediatrics", ["Gynaecologist"] = "gynecology",
            ["Gynaecologist / Obstetrician"] = "gynecology", ["Obstetrician / Gynaecologist"] = "gynecology", ["Dermatologist (Skin)"] = "dermatology",
            ["ENT Specialist"] = "ent", ["Ophthalmologist (Eye)"] = "ophthalmology", ["Orthopaedic Surgeon (Bone)"] = "orthopedics",
            ["Cardiologist (Heart)"] = "cardiology", ["Neurologist"] = "neurology", ["Neurosurgeon"] = "neurosurgery", ["Psychiatrist"] = "psychiatry",
            ["Urologist"] = "urology", ["Gastroenterologist"] = "gastroenterology", ["GI/Surgical Gastroenterologist"] = "gastroenterology",
            ["Pulmonologist (Chest/Lungs)"] = "pulmonology", ["Oncologist (Cancer)"] = "oncology", ["Nephrologist (Kidney)"] = "nephrology",
            ["Endocrinologist (Hormones/Diabetes)"] = "endocrinology", ["Rheumatologist"] = "rheumatology", ["Physiotherapist / Rehab"] = "physiotherapy",
            ["General Surgeon"] = "generalsurgery",
        };

        /// <summary>The first specialties planned (decision 5), always shown even before anyone visits them.</summary>
        public static readonly string[] Focus = { "general", "cardiology", "dermatology", "gastroenterology", "pulmonology", "psychiatry", "nephrology", "endocrinology", "urology" };

        public static string? SlugFor(string? category) => category != null && Map.TryGetValue(category.Trim(), out var s) ? s : null;

        /// <summary>"Purnia", "purnea", "Purnea%20" to one key, so URL and database spellings of a town meet.</summary>
        public static string TownKey(string? town)
        {
            var k = new string((town ?? "").ToLowerInvariant().Where(char.IsLetter).ToArray());
            return k.StartsWith("purnia", StringComparison.Ordinal) ? "purnea" + k[6..] : k;
        }

        /// <summary>
        /// Whether a page address's town ("purnea-bihar", as the site's cityId writes it: the town, then the state) is this town.
        /// </summary>
        public static bool SameTown(string pathTownKey, string townKey) => townKey.Length > 0 && pathTownKey.StartsWith(townKey, StringComparison.Ordinal);

        /// <summary>"/specialties/urology/purnea-bihar" or ".../purnea-bihar/line-bazar" to (urology, purneabihar); compare towns with SameTown.</summary>
        public static (string Specialty, string Town)? FromPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var p = path.Split('?', '#')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 3 || !p[0].Equals("specialties", StringComparison.OrdinalIgnoreCase)) return null;
            return (p[1].ToLowerInvariant(), TownKey(Uri.UnescapeDataString(p[2])));
        }
    }

    public interface IDoctorDekhoOverviewService
    {
        Task<DoctorDekhoOverview> GetAsync(int days, CancellationToken ct);
    }

    /// <summary>
    /// The Doctor Dekho section's Overview in the CMS: the period's numbers against the period before, the path from search to visit with
    /// its biggest drop, the specialty-and-town pages people visited and found nobody on, and the clinics ready for the 1HMS pitch.
    /// </summary>
    public sealed class DoctorDekhoOverviewService : IDoctorDekhoOverviewService
    {
        private const string Site = "doctordekho";
        private readonly AppDbContext _db;
        private readonly IPartnerDirectory _partners;
        private readonly string[] _towns;
        public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public DoctorDekhoOverviewService(AppDbContext db, IPartnerDirectory partners, IConfiguration config)
        {
            _db = db;
            _partners = partners;
            var towns = config["Unclaimed:Towns"];
            _towns = string.IsNullOrWhiteSpace(towns) ? new[] { "Purnea", "Kishanganj" } : towns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }

        public async Task<DoctorDekhoOverview> GetAsync(int days, CancellationToken ct)
        {
            days = days is 7 or 30 or 90 ? days : 30;
            var now = Now();
            var since = now.AddDays(-days);
            var before = since.AddDays(-days);
            var o = new DoctorDekhoOverview { Days = days };

            // Requests in this period and the one before.
            var reqs = await _db.AppointmentRequests.AsNoTracking().Where(r => r.CreatedAt >= before)
                .Select(r => new { r.RequestId, r.CreatedAt, r.DueAt, r.Status, r.ChamberId }).ToListAsync(ct);
            var cur = reqs.Where(r => r.CreatedAt >= since).ToList();
            var prevCount = reqs.Count(r => r.CreatedAt < since);
            var ids = cur.Select(r => r.RequestId).ToList();
            var confirmedAt = await _db.AppointmentRequestEvents.AsNoTracking()
                .Where(e => ids.Contains(e.RequestId) && e.Status == UnclaimedRules.Confirmed)
                .GroupBy(e => e.RequestId).Select(g => new { RequestId = g.Key, At = g.Min(e => e.At) }).ToListAsync(ct);
            var answered = cur.Join(confirmedAt, r => r.RequestId, c => c.RequestId, (r, c) => new { r.CreatedAt, r.DueAt, c.At }).ToList();
            var inTime = answered.Count(x => x.At <= x.DueAt);
            var minutes = answered.Select(x => (x.At - x.CreatedAt).TotalMinutes).OrderBy(x => x).ToList();
            var visits = cur.Count(r => r.Status == UnclaimedRules.Visited);
            var noShows = cur.Count(r => r.Status == UnclaimedRules.NoShow);

            var published = await _db.UnclaimedDoctors.AsNoTracking().Where(d => d.Status == UnclaimedRules.DoctorPublished)
                .Select(d => new { d.DoctorId, d.PublishedAt }).ToListAsync(ct);
            var calls = await _db.HelpCalls.AsNoTracking().Where(c => c.CreatedAt >= since).Select(c => c.Status).ToListAsync(ct);

            // Partner doctors per town, as the site lists them.
            var partnerByTown = new Dictionary<string, List<string>>();
            foreach (var t in _towns)
            {
                try { partnerByTown[t] = await _partners.SpecialtiesInAsync(t, ct); }
                catch { partnerByTown[t] = new(); }
            }
            var partnersListed = partnerByTown.Values.Sum(v => v.Count);

            string Change(int now_, int was) => was == 0 ? $"none in the {days} days before"
                : $"{(now_ >= was ? "+" : "−")}{Math.Abs((now_ - was) * 100 / was)}% on the {days} days before";
            o.Tiles = new()
            {
                new() { Key = "doctors", Label = "Doctors listed", Value = (published.Count + partnersListed).ToString(),
                    Note = $"{partnersListed} on 1HMS · {published.Count(d => d.PublishedAt >= since)} added", Good = true },
                new() { Key = "requests", Label = "Requests", Value = cur.Count.ToString(), Note = Change(cur.Count, prevCount), Good = cur.Count >= prevCount ? true : null },
                new() { Key = "promise", Label = "Confirmed within promise", Value = answered.Count == 0 ? "—" : $"{inTime * 100 / answered.Count}%",
                    Note = minutes.Count == 0 ? "nothing confirmed yet" : $"median {Math.Round(minutes[minutes.Count / 2])} min to confirm", Good = answered.Count == 0 ? null : inTime * 100 / answered.Count >= 80 },
                new() { Key = "visits", Label = "Visits reported", Value = visits.ToString(), Note = noShows == 0 ? "no no-shows" : $"{noShows} no-show{(noShows == 1 ? "" : "s")}", Good = noShows == 0 ? true : noShows * 4 > visits ? false : null },
                new() { Key = "help", Label = "Help calls", Value = calls.Count.ToString(), Note = $"{calls.Count(s => s == "booked")} booked a partner", Good = null },
            };

            // From search to visit. Searches and page views come from the site's own tracking (bots left out).
            var events = await _db.AnalyticsEvents.AsNoTracking()
                .Where(e => e.OccurredAt >= since && !e.IsAutomated && (e.EventType == "search_performed" || e.EventType == "unclaimed_profile_viewed"))
                .GroupBy(e => e.EventType).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
            int Ev(string k) => events.FirstOrDefault(e => e.Key == k)?.N ?? 0;
            o.Funnel = new()
            {
                new("Searched for a doctor", Ev("search_performed")),
                new("Opened a doctor not on 1HMS", Ev("unclaimed_profile_viewed")),
                new("Sent a request", cur.Count),
                new("Clinic confirmed", answered.Count),
                new("Went to the visit", visits),
            };
            o.BiggestDrop = BiggestDrop(o.Funnel);

            // Specialty-and-town pages: who is listed, and who came looking.
            var unclaimedCats = await (from d in _db.UnclaimedDoctors.AsNoTracking()
                                       where d.Status == UnclaimedRules.DoctorPublished
                                       join ch in _db.UnclaimedChambers.AsNoTracking() on d.DoctorId equals ch.DoctorId
                                       join cl in _db.UnclaimedClinics.AsNoTracking() on ch.ClinicId equals cl.ClinicId
                                       join s in _db.MedicalSpecialities.AsNoTracking() on d.SpecialityId equals s.SpecialityId
                                       select new { d.DoctorId, s.PatientFacingCategory, cl.City }).Distinct().ToListAsync(ct);
            var paths = await _db.WebsiteVisits.AsNoTracking()
                .Where(v => v.VisitedAt >= since && !v.IsAutomated && (v.Site == Site || v.Site == null) && v.PagePath != null && v.PagePath.StartsWith("/specialties/"))
                .Select(v => v.PagePath).ToListAsync(ct);
            var visitsTo = paths.Select(DoctorDekhoSpecialties.FromPath).Where(p => p != null).GroupBy(p => p!.Value).ToDictionary(g => g.Key, g => g.Count());

            var townKeys = _towns.ToDictionary(t => t, DoctorDekhoSpecialties.TownKey);
            int SeenIn(string specialty, string townKey) => visitsTo.Where(kv => kv.Key.Specialty == specialty && DoctorDekhoSpecialties.SameTown(kv.Key.Town, townKey)).Sum(kv => kv.Value);
            var demand = visitsTo.Where(kv => townKeys.Values.Any(t => DoctorDekhoSpecialties.SameTown(kv.Key.Town, t))).GroupBy(kv => kv.Key.Specialty).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value));
            var known = new HashSet<string>(DoctorDekhoSpecialties.Focus);
            o.Specialties = DoctorDekhoSpecialties.Focus
                .Concat(demand.Where(d => !known.Contains(d.Key)).OrderByDescending(d => d.Value).Select(d => d.Key))
                .Distinct().Take(12).ToList();
            o.Coverage = _towns.Select(t => new CoverageRow
            {
                Town = t,
                Cells = o.Specialties.Select(s =>
                {
                    var partners = partnerByTown[t].Count(x => x == s);
                    var unclaimed = unclaimedCats.Count(u => DoctorDekhoSpecialties.TownKey(u.City) == townKeys[t] && DoctorDekhoSpecialties.SlugFor(u.PatientFacingCategory) == s);
                    var seen = SeenIn(s, townKeys[t]);
                    return new CoverageCell { Specialty = s, Partners = partners, Unclaimed = unclaimed, PageVisits = seen, FoundNobody = partners + unclaimed == 0 && seen > 0 };
                }).ToList(),
            }).ToList();

            // Clinics ready for the 1HMS pitch: 5 visits in 30 days, or a claim that asked about 1HMS.
            var since30 = now.AddDays(-30);
            var perClinic = await (from r in _db.AppointmentRequests.AsNoTracking()
                                   join ch in _db.UnclaimedChambers.AsNoTracking() on r.ChamberId equals ch.ChamberId
                                   where r.CreatedAt >= since30
                                   group r by ch.ClinicId into g
                                   select new { ClinicId = g.Key, Requests = g.Count(), Visits = g.Count(x => x.Status == UnclaimedRules.Visited) }).ToListAsync(ct);
            var claims = await (from c in _db.DoctorClaims.AsNoTracking()
                                where c.Status == ClaimRules.Approved && (c.WantsOneHms || c.OneHmsStatus != null)
                                join ch in _db.UnclaimedChambers.AsNoTracking() on c.DoctorId equals ch.DoctorId
                                select new { c.ClaimId, ch.ClinicId, c.OneHmsStatus, c.UpdatedAt }).ToListAsync(ct);
            var wanted = perClinic.Where(x => UnclaimedRules.ReadyForSales(x.Visits)).Select(x => x.ClinicId).Concat(claims.Select(c => c.ClinicId)).Distinct().ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => wanted.Contains(c.ClinicId) && c.LinkedHospitalId == null).ToListAsync(ct);
            o.ReadyClinics = clinics.Select(c =>
            {
                var n = perClinic.FirstOrDefault(x => x.ClinicId == c.ClinicId);
                var claim = claims.Where(x => x.ClinicId == c.ClinicId).OrderByDescending(x => x.UpdatedAt).FirstOrDefault();
                var why = new List<string>();
                if (n != null && n.Visits > 0) why.Add($"{n.Visits} visit{(n.Visits == 1 ? "" : "s")} in 30 days");
                if (claim != null) why.Add("claimed and asked about 1HMS");
                return new ReadyClinic
                {
                    ClinicId = c.ClinicId, Name = c.Name, City = c.City, Visits30 = n?.Visits ?? 0, Requests30 = n?.Requests ?? 0,
                    Claimed = claim != null, ClaimId = claim?.ClaimId, OneHmsStatus = claim?.OneHmsStatus, Why = string.Join(" · ", why),
                };
            }).Where(c => c.OneHmsStatus != "joined").OrderByDescending(c => c.Visits30).ThenBy(c => c.Name).ToList();
            return o;
        }

        /// <summary>The step that keeps the smallest share of the step before it (ignoring steps after an empty one).</summary>
        public static int? BiggestDrop(List<FunnelStep> steps)
        {
            int? at = null;
            double worst = double.MaxValue;
            for (var i = 1; i < steps.Count; i++)
            {
                if (steps[i - 1].Count == 0) break;
                var kept = (double)steps[i].Count / steps[i - 1].Count;
                if (kept < worst) { worst = kept; at = i; }
            }
            return at;
        }
    }
}
