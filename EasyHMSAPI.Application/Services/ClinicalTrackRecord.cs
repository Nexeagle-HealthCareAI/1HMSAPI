using System.Globalization;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;

namespace EasyHMSAPI.Application.Services
{
    public record AdmissionStay(Guid AdmissionId, string PatientId, DateTime AdmittedAt, DateTime? DischargedAt, string StatusCode, string? AdmissionType);

    public record FeedbackRow(Guid AdmissionId, string ModelKey, string Response, string? Reason, DateTime CreatedAt);

    /// <summary>
    /// Judges each score against what actually happened. Nothing here is stored as a prediction at
    /// the time: past stays are re-scored from their recorded observations with today's rules, which
    /// is what the board will show from now on. The screen says so.
    /// </summary>
    public static class ClinicalTrackRecord
    {
        public static bool IsAlert(string band) => band == ClinicalRiskCalculator.High || band == ClinicalRiskCalculator.Medium;

        public static bool IsEmergency(string? admissionType) =>
            !string.IsNullOrWhiteSpace(admissionType) && admissionType.Contains("EMERG", StringComparison.OrdinalIgnoreCase);

        public static string Trust(int cases, decimal? caughtPercent) =>
            cases < 10 || caughtPercent == null ? "Learning" : caughtPercent >= 75 ? "Reliable" : caughtPercent >= 50 ? "Fair" : "Weak";

        public static ClinicalTrackRecordModel Deterioration(IReadOnlyCollection<AdmissionClinicalData> history, DateTime asOf, int days, IReadOnlyCollection<FeedbackRow> feedback)
        {
            var from = asOf.AddDays(-days);
            var model = new ClinicalTrackRecordModel
            {
                Key = "deterioration",
                Name = "Getting worse in the next 24 h",
                From = from,
                To = asOf,
                Method = "NEWS2 from nursing observations, plus labelled points for a fast NEWS2 rise, lactate, white cell count, creatinine rise and age 65+. Medium or high counts as a warning. An event is a rapid-response call, a move to an ICU bed, or death within 24 h. Past stays are re-scored from their recorded observations.",
            };

            var snapshots = history.ToDictionary(a => a.AdmissionId, a => ClinicalRiskHistory.Snapshots(a, from.AddHours(-ClinicalRiskHistory.EventWindowHours), asOf));

            var events = new List<(AdmissionClinicalData A, ClinicalEvent E, bool Caught, double? LeadHours, List<RiskSnapshot> Before)>();
            foreach (var a in history)
            {
                DateTime? lastCounted = null;
                foreach (var e in a.Events.Where(e => e.At >= from && e.At <= asOf))
                {
                    if (lastCounted != null && e.At <= lastCounted.Value.AddHours(ClinicalRiskHistory.EventWindowHours)) continue; // one episode
                    lastCounted = e.At;
                    var before = snapshots[a.AdmissionId].Where(s => s.At >= e.At.AddHours(-ClinicalRiskHistory.EventWindowHours) && s.At < e.At).ToList();
                    var alerts = before.Where(s => IsAlert(s.Band)).ToList();
                    events.Add((a, e, alerts.Count > 0, alerts.Count > 0 ? (e.At - alerts.Min(s => s.At)).TotalHours : null, before));
                }
            }

            var judgedTo = asOf.AddHours(-ClinicalRiskHistory.EventWindowHours);
            var highStarts = new List<(AdmissionClinicalData A, RiskSnapshot S)>();
            foreach (var a in history)
            {
                string? previous = null;
                foreach (var s in snapshots[a.AdmissionId])
                {
                    if (s.Band == ClinicalRiskCalculator.High && previous != ClinicalRiskCalculator.High && s.At >= from && s.At <= judgedTo)
                        highStarts.Add((a, s));
                    previous = s.Band;
                }
            }
            var rightAlerts = highStarts.Count(h => ClinicalRiskHistory.FollowedByEvent(h.A, h.S.At));

            var caught = events.Count(e => e.Caught);
            decimal? caughtPct = events.Count == 0 ? null : Math.Round(caught * 100m / events.Count, 1);
            var leads = events.Where(e => e.LeadHours != null).Select(e => e.LeadHours!.Value).OrderBy(h => h).ToList();
            var medianLead = leads.Count == 0 ? (double?)null : leads[leads.Count / 2];
            var stays = snapshots.Count(kv => kv.Value.Any(s => s.At >= from));

            model.Kpis = new()
            {
                new() { Label = "Got worse, and we warned", Value = events.Count == 0 ? "—" : $"{caught} of {events.Count}", Note = caughtPct == null ? "no events in this period" : $"{caughtPct:0}% caught" },
                new() { Label = "Warning time", Value = medianLead == null ? "—" : $"{Math.Round(medianLead.Value)} h", Note = "median, first warning to the event" },
                new() { Label = "High alerts followed by an event", Value = highStarts.Count == 0 ? "—" : $"{rightAlerts} of {highStarts.Count}", Note = "the rest were watched with no event" },
                new() { Label = "High alerts per day", Value = Math.Round(highStarts.Count / (decimal)Math.Max(1, days - 1), 1).ToString(CultureInfo.InvariantCulture), Note = "whole hospital; kept low to avoid fatigue" },
                new() { Label = "Stays checked", Value = stays.ToString(CultureInfo.InvariantCulture), Note = $"with observations, last {days} days" },
            };
            model.Calibration = ClinicalRiskHistory.Calibrate(history, from, asOf).Select(ToModel).ToList();
            model.Months = Months(asOf, events.Select(e => (e.E.At, e.Caught)).ToList());
            model.Misses = events.Where(e => !e.Caught).OrderByDescending(e => e.E.At).Take(10).Select(e => new ClinicalMissModel
            {
                AdmissionId = e.A.AdmissionId,
                Patient = Who(e.A),
                What = e.E.Kind + (string.IsNullOrWhiteSpace(e.E.Detail) ? "" : $" ({e.E.Detail})"),
                At = e.E.At,
                ScoreBefore = e.Before.Count == 0 ? "no score" : $"highest {e.Before.Max(s => s.Total)} (NEWS2 {e.Before.Max(s => s.News2)})",
                WhyMissed = WhyMissed(e.A, e.E, e.Before),
            }).ToList();
            model.Feedback = Summarise(feedback.Where(f => f.ModelKey == "deterioration" && f.CreatedAt >= from));
            model.Summary = new ClinicalModelSummary
            {
                Key = model.Key, Name = model.Name, CaughtPercent = caughtPct, Trust = Trust(events.Count, caughtPct),
                Headline = events.Count == 0 ? "No events to judge yet in this period." : $"Warned about {caught} of {events.Count} patients who got worse{(medianLead == null ? "" : $", a median {Math.Round(medianLead.Value)} h before")}.",
                Detail = highStarts.Count == 0 ? "No high alerts yet." : $"{rightAlerts} of {highStarts.Count} high alerts were followed by an event · {model.Kpis[3].Value} high alerts a day",
            };
            return model;
        }

        public static ClinicalTrackRecordModel Sepsis(IReadOnlyCollection<AdmissionClinicalData> history, DateTime asOf, int days,
            IReadOnlyDictionary<Guid, (string? Text, string? Icd)> diagnoses, IReadOnlyCollection<FeedbackRow> feedback)
        {
            var from = asOf.AddDays(-days);
            bool IsSepsis(Guid id) => diagnoses.TryGetValue(id, out var d) && (
                (d.Icd ?? "").Trim().ToUpperInvariant() is var icd && (icd.StartsWith("A40") || icd.StartsWith("A41") || icd.StartsWith("R65.2") || icd.StartsWith("R652"))
                || (d.Text ?? "").Contains("seps", StringComparison.OrdinalIgnoreCase) || (d.Text ?? "").Contains("septic", StringComparison.OrdinalIgnoreCase));

            var inPeriod = history.Where(a => a.AdmittedAt >= from || a.DischargedAt >= from || a.DischargedAt == null).ToList();
            var flagged = inPeriod.Where(a => a.Observations.Any(o => o.At >= from &&
                ClinicalRiskCalculator.Assess(a.Observations, a.Labs, a.Age, o.At).SepsisFlag)).Select(a => a.AdmissionId).ToHashSet();
            var cases = inPeriod.Where(a => IsSepsis(a.AdmissionId)).ToList();
            var caught = cases.Count(a => flagged.Contains(a.AdmissionId));
            decimal? pct = cases.Count == 0 ? null : Math.Round(caught * 100m / cases.Count, 1);
            var flaggedRight = flagged.Count(IsSepsis);

            return new ClinicalTrackRecordModel
            {
                Key = "sepsis",
                Name = "Sepsis screen",
                From = from,
                To = asOf,
                Method = "Rule-based, not learned: qSOFA of 2 or more (breathing 22+, systolic BP 100 or less, not fully alert), or lactate 2 mmol/L or more with fever or an abnormal white count. A case is a stay whose discharge diagnosis is sepsis (ICD-10 A40, A41, R65.2, or the word sepsis).",
                Kpis = new()
                {
                    new() { Label = "Sepsis cases we flagged", Value = cases.Count == 0 ? "—" : $"{caught} of {cases.Count}", Note = pct == null ? "no sepsis diagnoses in this period" : $"{pct:0}% flagged during the stay" },
                    new() { Label = "Flags that were sepsis", Value = flagged.Count == 0 ? "—" : $"{flaggedRight} of {flagged.Count}", Note = "others: another illness" },
                    new() { Label = "Stays checked", Value = inPeriod.Count.ToString(CultureInfo.InvariantCulture), Note = $"last {days} days" },
                },
                Misses = cases.Where(a => !flagged.Contains(a.AdmissionId)).Take(10).Select(a => new ClinicalMissModel
                {
                    AdmissionId = a.AdmissionId, Patient = Who(a), What = "Sepsis diagnosis at discharge", At = a.DischargedAt ?? a.AdmittedAt,
                    ScoreBefore = a.Observations.Count == 0 ? "no observations" : $"{a.Observations.Count} observation sets",
                    WhyMissed = a.Observations.Count == 0 ? "No observations recorded during the stay"
                        : a.Labs.All(l => l.Name != "lactate") ? "No lactate measured, and vitals never met two qSOFA signs"
                        : "Vitals and lactate never met the screen's thresholds",
                }).ToList(),
                Feedback = Summarise(feedback.Where(f => f.ModelKey == "sepsis" && f.CreatedAt >= from)),
                Summary = new ClinicalModelSummary
                {
                    Key = "sepsis", Name = "Sepsis screen", CaughtPercent = pct, Trust = Trust(cases.Count, pct),
                    Headline = cases.Count == 0 ? "No sepsis diagnoses to judge yet." : $"Flagged {caught} of {cases.Count} stays later diagnosed as sepsis.",
                    Detail = "Rule-based (qSOFA + lactate), not learned",
                },
            };
        }

        public static ClinicalTrackRecordModel Readmission(IReadOnlyCollection<AdmissionStay> stays, DateTime asOf, int days, IReadOnlyCollection<FeedbackRow> feedback)
        {
            // Only discharges at least 30 days old can be judged.
            var to = asOf.AddDays(-30);
            var from = to.AddDays(-days);
            var byPatient = stays.GroupBy(s => s.PatientId.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.OrderBy(s => s.AdmittedAt).ToList());
            var index = stays.Where(s => s.StatusCode == Data.Constants.IpdConstants.AdmissionStatus.Discharged && s.DischargedAt >= from && s.DischargedAt <= to).ToList();

            var rows = index.Select(s =>
            {
                var mine = byPatient[s.PatientId.ToLowerInvariant()];
                var prior = mine.Count(o => o.AdmissionId != s.AdmissionId && o.AdmittedAt < s.AdmittedAt && o.AdmittedAt >= s.AdmittedAt.AddMonths(-6));
                var lace = ClinicalRiskCalculator.Lace((s.DischargedAt!.Value - s.AdmittedAt).TotalDays, IsEmergency(s.AdmissionType), prior);
                var back = mine.Any(o => o.AdmissionId != s.AdmissionId && o.AdmittedAt > s.DischargedAt && o.AdmittedAt <= s.DischargedAt.Value.AddDays(30));
                return (s, lace, back);
            }).ToList();

            ClinicalCalibrationModel Band(string band, int min, int max)
            {
                var g = rows.Where(r => r.lace.Band == band).ToList();
                return new ClinicalCalibrationModel
                {
                    Label = band, MinScore = min, MaxScore = max, Scores = g.Count, FollowedByEvent = g.Count(r => r.back),
                    ObservedPercent = g.Count == 0 ? null : Math.Round(g.Count(r => r.back) * 100m / g.Count, 1),
                };
            }
            var cal = new List<ClinicalCalibrationModel> { Band(ClinicalRiskCalculator.Low, 0, 4), Band(ClinicalRiskCalculator.Medium, 5, 9), Band(ClinicalRiskCalculator.High, 10, 19) };
            var readmits = rows.Where(r => r.back).ToList();
            var seen = readmits.Count(r => r.lace.Band != ClinicalRiskCalculator.Low);
            decimal? pct = readmits.Count == 0 ? null : Math.Round(seen * 100m / readmits.Count, 1);

            return new ClinicalTrackRecordModel
            {
                Key = "readmission",
                Name = "Back within 30 days",
                From = from,
                To = to,
                Method = "LACE index at discharge: length of stay, emergency admission, and admissions in the 6 months before. Long-term conditions (the C in LACE) are not recorded in 1HMS yet, so they count as zero and the score can only under-call risk. Judged on discharges at least 30 days old.",
                Kpis = new()
                {
                    new() { Label = "“High” group came back", Value = cal[2].ObservedPercent is decimal h ? $"{h:0}%" : "—", Note = $"{cal[2].Scores} discharges" },
                    new() { Label = "“Low” group came back", Value = cal[0].ObservedPercent is decimal l ? $"{l:0}%" : "—", Note = $"{cal[0].Scores} discharges" },
                    new() { Label = "Readmissions we saw coming", Value = readmits.Count == 0 ? "—" : $"{seen} of {readmits.Count}", Note = "scored medium or high at discharge" },
                    new() { Label = "Discharges checked", Value = rows.Count.ToString(CultureInfo.InvariantCulture), Note = "30–" + (days + 30) + " days ago" },
                },
                Calibration = cal,
                Months = Months(asOf.AddDays(-30), readmits.Select(r => (r.s.DischargedAt!.Value, r.lace.Band != ClinicalRiskCalculator.Low)).ToList()),
                Misses = readmits.Where(r => r.lace.Band == ClinicalRiskCalculator.Low).Take(10).Select(r => new ClinicalMissModel
                {
                    AdmissionId = r.s.AdmissionId, Patient = r.s.PatientId, What = "Readmitted within 30 days", At = r.s.DischargedAt!.Value,
                    ScoreBefore = $"LACE {r.lace.Total}", WhyMissed = r.lace.Emergency == 0 ? "Planned admission with a short stay and no recent admissions" : "Short stay with no recent admissions",
                }).ToList(),
                Feedback = Summarise(feedback.Where(f => f.ModelKey == "readmission" && f.CreatedAt >= from)),
                Summary = new ClinicalModelSummary
                {
                    Key = "readmission", Name = "Back within 30 days", CaughtPercent = pct, Trust = Trust(readmits.Count, pct),
                    Headline = rows.Count == 0 ? "No discharges old enough to judge yet."
                        : $"“High” group: {(cal[2].ObservedPercent is decimal hh ? $"{hh:0}%" : "—")} came back; “low” group: {(cal[0].ObservedPercent is decimal ll ? $"{ll:0}%" : "—")}.",
                    Detail = $"LACE index · {rows.Count} discharges checked",
                },
            };
        }

        public static ClinicalCalibrationModel ToModel(CalibrationBucket b) => new()
        {
            Label = b.Label, MinScore = b.MinScore, MaxScore = b.MaxScore, Scores = b.Snapshots, FollowedByEvent = b.FollowedByEvent, ObservedPercent = b.ObservedPercent,
        };

        public static ClinicalFeedbackSummary Summarise(IEnumerable<FeedbackRow> rows)
        {
            var list = rows.ToList();
            return new ClinicalFeedbackSummary
            {
                Agree = list.Count(r => r.Response == "AGREE"),
                AlreadyKnew = list.Count(r => r.Response == "KNEW"),
                Disagree = list.Count(r => r.Response == "DISAGREE"),
                RecentReasons = list.Where(r => r.Response == "DISAGREE" && !string.IsNullOrWhiteSpace(r.Reason))
                    .OrderByDescending(r => r.CreatedAt).Select(r => r.Reason!.Trim()).Distinct().Take(5).ToList(),
            };
        }

        private static List<ClinicalMonthModel> Months(DateTime asOf, List<(DateTime At, bool Caught)> events) =>
            Enumerable.Range(0, 3).Select(i => new DateTime(asOf.Year, asOf.Month, 1).AddMonths(-2 + i)).Select(m =>
            {
                var inMonth = events.Where(e => e.At >= m && e.At < m.AddMonths(1)).ToList();
                return new ClinicalMonthModel
                {
                    Month = m.ToString("MMMM", CultureInfo.InvariantCulture),
                    Events = inMonth.Count,
                    Caught = inMonth.Count(e => e.Caught),
                    CaughtPercent = inMonth.Count == 0 ? null : Math.Round(inMonth.Count(e => e.Caught) * 100m / inMonth.Count, 1),
                };
            }).ToList();

        public static string Who(AdmissionClinicalData a) =>
            string.Join(", ", new[] { a.Sex is { Length: > 0 } s ? s[..1].ToUpperInvariant() : null, a.Age?.ToString(CultureInfo.InvariantCulture), a.BedLabel }
                .Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } w ? w : a.PatientId;

        private static string WhyMissed(AdmissionClinicalData a, ClinicalEvent e, List<RiskSnapshot> before)
        {
            var lastObs = a.Observations.LastOrDefault(o => o.At < e.At);
            if (lastObs == null || (e.At - lastObs.At).TotalHours > 8)
                return lastObs == null ? "No observations recorded before the event" : $"No observations in the {Math.Floor((e.At - lastObs.At).TotalHours)} h before the event";
            if (before.Count > 0 && before.Max(s => s.News2) < 3) return "Observations stayed in the normal range";
            return "Scored, but below the warning threshold";
        }
    }
}
