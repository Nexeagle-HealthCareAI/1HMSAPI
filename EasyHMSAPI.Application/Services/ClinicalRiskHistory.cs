using System.Text.Json;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services
{
    public record ClinicalEvent(DateTime At, string Kind, string Detail);

    public class AdmissionClinicalData
    {
        public Guid AdmissionId { get; init; }
        public string PatientId { get; init; } = string.Empty;
        public string? PatientName { get; set; }
        public string? Sex { get; set; }
        public int? Age { get; set; }
        public string? Diagnosis { get; init; }
        public DateTime AdmittedAt { get; init; }
        public DateTime? DischargedAt { get; init; }
        public string StatusCode { get; init; } = string.Empty;
        public string? AdmissionType { get; init; }
        public string? PayerType { get; init; }
        public string? BedLabel { get; set; }
        public bool InIcu { get; set; }
        public List<ClinicalObservation> Observations { get; } = new();
        public List<ClinicalLabValue> Labs { get; } = new();
        public List<ClinicalEvent> Events { get; } = new();
    }

    public record RiskSnapshot(Guid AdmissionId, DateTime At, int News2, int Total, string Band);

    public record CalibrationBucket(string Label, int MinScore, int MaxScore, int Snapshots, int FollowedByEvent)
    {
        public decimal? ObservedPercent => Snapshots == 0 ? null : Math.Round(FollowedByEvent * 100m / Snapshots, 1);
    }

    /// <summary>
    /// Loads what the deterioration score needs for a set of admissions (observations, labs,
    /// outcomes), re-scores past stays at every observation, and checks each score against what
    /// happened in the next 24 hours. "What happened" means an outcome the hospital already
    /// records: a rapid-response call, a move into an ICU-type bed, or death.
    /// </summary>
    public static class ClinicalRiskHistory
    {
        public const int EventWindowHours = 24;
        public const int MinSnapshotsForPercent = 30;

        public static readonly (string Label, int Min, int Max)[] Buckets =
            { ("0–2", 0, 2), ("3–4", 3, 4), ("5–6", 5, 6), ("7–8", 7, 8), ("9+", 9, 99) };

        private static readonly string[] IcuWards =
        {
            IpdConstants.WardType.Icu, IpdConstants.WardType.Nicu, IpdConstants.WardType.Picu,
            IpdConstants.WardType.Hdu, IpdConstants.WardType.Ccu, IpdConstants.WardType.Iccu,
        };

        public static bool IsIcuWard(string? wardType) =>
            !string.IsNullOrWhiteSpace(wardType) && IcuWards.Contains(wardType.Trim().ToUpperInvariant());

        public static async Task<Dictionary<Guid, AdmissionClinicalData>> LoadAsync(AppDbContext db, Guid hospitalId,
            DateTime from, DateTime to, IReadOnlyCollection<Guid>? onlyAdmissions, CancellationToken ct)
        {
            var admissionsQuery = db.Admission.AsNoTracking().Where(a => a.HospitalId == hospitalId
                && a.StatusCode != IpdConstants.AdmissionStatus.Cancelled && a.StatusCode != IpdConstants.AdmissionStatus.PreAdmit);
            admissionsQuery = onlyAdmissions != null
                ? admissionsQuery.Where(a => onlyAdmissions.Contains(a.AdmissionId))
                : admissionsQuery.Where(a => a.AdmittedAt <= to && (a.DischargedAt == null || a.DischargedAt >= from));
            var admissions = await admissionsQuery
                .Select(a => new { a.AdmissionId, a.PatientId, a.Diagnosis, a.AdmissionReason, a.AdmittedAt, a.DischargedAt, a.StatusCode, a.AdmissionType, a.PayerType })
                .ToListAsync(ct);
            var result = admissions.ToDictionary(a => a.AdmissionId, a => new AdmissionClinicalData
            {
                AdmissionId = a.AdmissionId, PatientId = a.PatientId, Diagnosis = a.Diagnosis ?? a.AdmissionReason,
                AdmittedAt = a.AdmittedAt, DischargedAt = a.DischargedAt, StatusCode = a.StatusCode,
                AdmissionType = a.AdmissionType, PayerType = a.PayerType,
            });
            if (result.Count == 0) return result;
            var ids = result.Keys.ToList();

            var patientIds = admissions.Select(a => a.PatientId).Distinct().ToList();
            var people = (await db.PatientRegistrations.AsNoTracking()
                    .Where(p => p.HospitalId == hospitalId && p.PatientId != null && patientIds.Contains(p.PatientId))
                    .Select(p => new { p.PatientId, p.FullName, p.Sex, p.Age, p.AgeUnit, p.DateOfBirth })
                    .ToListAsync(ct))
                .GroupBy(p => p.PatientId!.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
            foreach (var a in result.Values)
            {
                if (!people.TryGetValue(a.PatientId.ToLowerInvariant(), out var p)) continue;
                a.PatientName = p.FullName;
                a.Sex = p.Sex;
                a.Age = Handlers.QueryHandlers.GetHospitalGrowthHandler.AgeYears(p.Age, p.AgeUnit, p.DateOfBirth, a.AdmittedAt);
            }

            var ews = await db.EarlyWarningScore.AsNoTracking()
                .Where(e => ids.Contains(e.AdmissionId) && e.ScoredAt <= to)
                .Select(e => new { e.AdmissionId, e.ScoredAt, e.RespiratoryRate, e.Spo2, e.SupplementalOxygen, e.SystolicBp, e.Pulse, e.ConsciousnessLevel, e.TemperatureC })
                .ToListAsync(ct);
            foreach (var e in ews)
                result[e.AdmissionId].Observations.Add(new ClinicalObservation(e.ScoredAt, e.RespiratoryRate, e.Spo2, e.SupplementalOxygen,
                    e.SystolicBp, e.Pulse, e.ConsciousnessLevel, e.TemperatureC, "NEWS2 chart"));

            var vitals = await db.VitalReading.AsNoTracking()
                .Where(v => ids.Contains(v.AdmissionId) && v.RecordedAt <= to)
                .Select(v => new { v.AdmissionId, v.RecordedAt, v.RespiratoryRate, v.SpO2, v.SystolicBP, v.Pulse, v.Temperature, v.TemperatureUnit, v.GcsTotal })
                .ToListAsync(ct);
            foreach (var v in vitals)
            {
                var list = result[v.AdmissionId].Observations;
                // A NEWS2 entry within 10 minutes already holds this set of vitals.
                if (list.Any(o => o.Source == "NEWS2 chart" && Math.Abs((o.At - v.RecordedAt).TotalMinutes) <= 10)) continue;
                decimal? tempC = v.Temperature is decimal t
                    ? (string.Equals(v.TemperatureUnit, "F", StringComparison.OrdinalIgnoreCase) || t > 45 ? Math.Round((t - 32) * 5 / 9, 1) : t)
                    : null;
                var consciousness = v.GcsTotal is int g && g < 15 ? "CONFUSION" : null;
                list.Add(new ClinicalObservation(v.RecordedAt, v.RespiratoryRate, v.SpO2, false, v.SystolicBP, v.Pulse, consciousness, tempC, "Nursing vitals"));
            }
            foreach (var a in result.Values) a.Observations.Sort((x, y) => x.At.CompareTo(y.At));

            var labRows = await (from r in db.PathologyResult.AsNoTracking()
                                 join l in db.PathologyOrderLine.AsNoTracking() on r.OrderLineId equals l.OrderLineId
                                 join o in db.PathologyOrder.AsNoTracking() on l.OrderId equals o.OrderId
                                 where r.HospitalId == hospitalId && r.CreatedAt <= to
                                       && ((o.AdmissionId != null && ids.Contains(o.AdmissionId.Value)) || patientIds.Contains(o.PatientId))
                                 select new { o.AdmissionId, o.PatientId, r.CreatedAt, r.ResultValuesJson }).ToListAsync(ct);
            foreach (var row in labRows)
            {
                var targets = row.AdmissionId is Guid aid && result.ContainsKey(aid)
                    ? new[] { result[aid] }
                    : result.Values.Where(a => a.PatientId.Equals(row.PatientId, StringComparison.OrdinalIgnoreCase)
                                               && row.CreatedAt >= a.AdmittedAt.AddHours(-24) && (a.DischargedAt == null || row.CreatedAt <= a.DischargedAt)).ToArray();
                foreach (var (name, value) in ParseLabs(row.ResultValuesJson))
                    foreach (var t in targets) t.Labs.Add(new ClinicalLabValue(row.CreatedAt, name, value));
            }

            var rrt = await db.RapidResponseActivation.AsNoTracking()
                .Where(r => ids.Contains(r.AdmissionId))
                .Select(r => new { r.AdmissionId, r.CalledAt, r.TriggerReason })
                .ToListAsync(ct);
            foreach (var r in rrt) result[r.AdmissionId].Events.Add(new ClinicalEvent(r.CalledAt, "Rapid-response call", r.TriggerReason));

            var beds = await (from b in db.BedAssignment.AsNoTracking()
                              join m in db.BedMaster.AsNoTracking() on b.BedId equals m.BedId
                              where ids.Contains(b.AdmissionId)
                              orderby b.AssignedAt
                              select new { b.AdmissionId, b.AssignedAt, b.ReleasedAt, m.WardType, m.WardName, m.BedCode, m.BedName }).ToListAsync(ct);
            foreach (var g in beds.GroupBy(b => b.AdmissionId))
            {
                var a = result[g.Key];
                var ordered = g.OrderBy(b => b.AssignedAt).ToList();
                for (var i = 1; i < ordered.Count; i++)
                    if (IsIcuWard(ordered[i].WardType) && !IsIcuWard(ordered[i - 1].WardType))
                        a.Events.Add(new ClinicalEvent(ordered[i].AssignedAt, "Moved to ICU", ordered[i].WardName ?? ordered[i].WardType ?? "ICU"));
                var current = ordered.LastOrDefault(b => b.ReleasedAt == null) ?? ordered.Last();
                a.BedLabel = current.BedCode ?? current.BedName ?? current.WardName;
                a.InIcu = IsIcuWard(current.WardType);
            }

            var deaths = await db.AdmissionStatusHistory.AsNoTracking()
                .Where(h => ids.Contains(h.AdmissionId) && h.ToStatus == IpdConstants.AdmissionStatus.Expired)
                .Select(h => new { h.AdmissionId, h.ChangedAt })
                .ToListAsync(ct);
            foreach (var a in result.Values.Where(a => a.StatusCode == IpdConstants.AdmissionStatus.Expired))
            {
                var at = deaths.Where(d => d.AdmissionId == a.AdmissionId).Select(d => (DateTime?)d.ChangedAt).FirstOrDefault() ?? a.DischargedAt;
                if (at != null) a.Events.Add(new ClinicalEvent(at.Value, "Died", "in hospital"));
            }
            foreach (var a in result.Values) a.Events.Sort((x, y) => x.At.CompareTo(y.At));
            return result;
        }

        public static IEnumerable<(string Name, decimal Value)> ParseLabs(string json)
        {
            Dictionary<string, JsonElement>? entries;
            try { entries = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json); }
            catch (JsonException) { yield break; }
            if (entries == null) yield break;
            foreach (var (name, el) in entries)
            {
                var key = ClinicalRiskCalculator.LabKey(name);
                if (key == null) continue;
                var raw = el.ValueKind switch
                {
                    JsonValueKind.String => el.GetString(),
                    JsonValueKind.Number => el.GetRawText(),
                    JsonValueKind.Object when el.TryGetProperty("value", out var v) => v.ValueKind == JsonValueKind.Number ? v.GetRawText() : v.GetString(),
                    _ => null,
                };
                if (!decimal.TryParse(raw?.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value)) continue;
                if (key == "wbc" && value > 200) value /= 1000m; // reported per µL rather than ×10⁹/L
                if (key == "creatinine" && value > 30) value /= 88.4m; // µmol/L to mg/dL
                yield return (key, value);
            }
        }

        /// <summary>Scores an admission at each of its observations between from and to.</summary>
        public static List<RiskSnapshot> Snapshots(AdmissionClinicalData a, DateTime from, DateTime to)
        {
            var list = new List<RiskSnapshot>();
            foreach (var o in a.Observations.Where(o => o.At >= from && o.At <= to))
            {
                var r = ClinicalRiskCalculator.Assess(a.Observations, a.Labs, a.Age, o.At);
                list.Add(new RiskSnapshot(a.AdmissionId, o.At, r.News2, r.Total, r.Band));
            }
            return list;
        }

        public static bool FollowedByEvent(AdmissionClinicalData a, DateTime at) =>
            a.Events.Any(e => e.At > at && e.At <= at.AddHours(EventWindowHours));

        public static List<CalibrationBucket> Calibrate(IEnumerable<AdmissionClinicalData> admissions, DateTime from, DateTime to)
        {
            var counts = Buckets.Select(_ => (n: 0, e: 0)).ToArray();
            foreach (var a in admissions)
            {
                // Scores taken within 24 h of now cannot be judged yet.
                foreach (var s in Snapshots(a, from, to.AddHours(-EventWindowHours)))
                {
                    var i = Array.FindIndex(Buckets, b => s.Total >= b.Min && s.Total <= b.Max);
                    if (i < 0) continue;
                    counts[i].n++;
                    if (FollowedByEvent(a, s.At)) counts[i].e++;
                }
            }
            return Buckets.Select((b, i) => new CalibrationBucket(b.Label, b.Min, b.Max, counts[i].n, counts[i].e)).ToList();
        }

        /// <summary>The hospital's own rate for this score, or null while there are too few past
        /// scores in that range to quote one honestly.</summary>
        public static (decimal? Percent, CalibrationBucket? Bucket) ChanceFor(int total, IReadOnlyList<CalibrationBucket> calibration)
        {
            var b = calibration.FirstOrDefault(c => total >= c.MinScore && total <= c.MaxScore);
            if (b == null) return (null, null);
            return (b.Snapshots >= MinSnapshotsForPercent ? b.ObservedPercent : null, b);
        }
    }
}
