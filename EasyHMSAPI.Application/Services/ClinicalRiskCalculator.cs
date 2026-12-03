using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Data.Constants;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>One set of bedside observations, from a nurse's NEWS2 entry or a plain vitals reading.</summary>
    public record ClinicalObservation(DateTime At, int? RespiratoryRate, decimal? Spo2, bool OnOxygen, int? SystolicBp,
        int? Pulse, string? Consciousness, decimal? TemperatureC, string Source);

    /// <summary>A lab value we use: lactate, wbc, creatinine, potassium or platelets.</summary>
    public record ClinicalLabValue(DateTime At, string Name, decimal Value);

    public record RiskPoint(string Label, string Detail, int Points, string Source, DateTime? At);

    public record RiskAssessment(
        DateTime At,
        int News2,
        int Total,
        string Band,
        bool SingleParameterRed,
        int? News2RiseIn12h,
        int QsofaCount,
        bool SepsisFlag,
        List<RiskPoint> Points,
        List<string> Missing,
        string Protocol,
        ClinicalObservation? Latest,
        bool Stale = false);

    public record LaceScore(int Total, int Length, int Acuity, int Emergency, string Band);

    /// <summary>
    /// Transparent deterioration scoring. The base is NEWS2 (Royal College of Physicians, 2017), the
    /// score nurses already record in 1HMS, so every point traces back to one vital sign. On top of
    /// it a few labelled points are added for things NEWS2 cannot see: a NEWS2 that has risen fast,
    /// a raised lactate, an abnormal white cell count, a creatinine rise (KDIGO acute kidney injury)
    /// and age 65 or over. There are no hidden weights: what is shown on screen is the whole sum.
    /// The chance attached to a score is NOT made up here; it is the hospital's own observed rate
    /// for patients with that score (see ClinicalRiskHistory).
    /// </summary>
    public static class ClinicalRiskCalculator
    {
        public const string Low = "Low";
        public const string LowMedium = "Low–medium";
        public const string Medium = "Medium";
        public const string High = "High";

        /// <summary>Observations older than this no longer describe the patient: the score is still
        /// shown, marked as old, but it does not count as a current warning.</summary>
        public const int StaleAfterHours = 24;

        /// <summary>Drops readings no living patient can have (a typing slip, a test entry, a
        /// Fahrenheit value in the Celsius box), so they never add points. A temperature between
        /// 86 and 110 is read as Fahrenheit and converted. Each dropped value is reported.</summary>
        public static ClinicalObservation Plausible(ClinicalObservation o, List<string>? ignored = null)
        {
            T? Keep<T>(T? v, bool ok, string what) where T : struct
            {
                if (v == null || ok) return v;
                ignored?.Add($"Ignored {what} {v}: not a possible value");
                return null;
            }
            var temp = o.TemperatureC;
            if (temp is >= 86m and <= 110m) temp = Math.Round((temp.Value - 32m) * 5m / 9m, 1);
            return o with
            {
                RespiratoryRate = Keep(o.RespiratoryRate, o.RespiratoryRate is >= 4 and <= 60, "breathing rate"),
                Spo2 = Keep(o.Spo2, o.Spo2 is >= 50m and <= 100m, "oxygen saturation"),
                SystolicBp = Keep(o.SystolicBp, o.SystolicBp is >= 50 and <= 260, "systolic BP"),
                Pulse = Keep(o.Pulse, o.Pulse is >= 20 and <= 250, "pulse"),
                TemperatureC = Keep(temp, temp is >= 30m and <= 43m, "temperature"),
            };
        }

        public static RiskAssessment Assess(IReadOnlyList<ClinicalObservation> observations, IReadOnlyList<ClinicalLabValue> labs, int? age, DateTime at)
        {
            var points = new List<RiskPoint>();
            var missing = new List<string>();
            var raw = observations.Where(o => o.At <= at).OrderBy(o => o.At).ToList();
            var obs = raw.Select(o => Plausible(o)).ToList();
            if (raw.Count > 0) Plausible(raw[^1], missing);
            var latest = obs.LastOrDefault();

            var news2 = 0;
            var red = false;
            if (latest != null)
            {
                void Add(string label, string detail, int p)
                {
                    news2 += p;
                    if (p == 3) red = true;
                    if (p > 0) points.Add(new RiskPoint(label, detail, p, latest.Source, latest.At));
                }
                Add("Breathing rate", latest.RespiratoryRate is int rr ? $"{rr} /min" : "not recorded", EarlyWarningScoreCalculator.ComputeRespiratoryScore(latest.RespiratoryRate));
                Add("Oxygen saturation", latest.Spo2 is decimal s ? $"{s:0}%" : "not recorded", EarlyWarningScoreCalculator.ComputeSpo2Score(latest.Spo2));
                Add("On oxygen", "supplemental oxygen", EarlyWarningScoreCalculator.ComputeOxygenScore(latest.OnOxygen));
                Add("Systolic BP", latest.SystolicBp is int bp ? $"{bp} mmHg" : "not recorded", EarlyWarningScoreCalculator.ComputeBloodPressureScore(latest.SystolicBp));
                Add("Pulse", latest.Pulse is int hr ? $"{hr} /min" : "not recorded", EarlyWarningScoreCalculator.ComputePulseScore(latest.Pulse));
                Add("Consciousness", Pretty(latest.Consciousness), EarlyWarningScoreCalculator.ComputeConsciousnessScore(latest.Consciousness));
                Add("Temperature", latest.TemperatureC is decimal t ? $"{t:0.0} °C" : "not recorded", EarlyWarningScoreCalculator.ComputeTemperatureScore(latest.TemperatureC));

                if (latest.RespiratoryRate == null || latest.Spo2 == null || latest.SystolicBp == null || latest.Pulse == null || latest.TemperatureC == null)
                    missing.Add("Last observations are incomplete; missing signs count as normal");
                var hours = (at - latest.At).TotalHours;
                if (hours > 48) missing.Add($"No observations for {Math.Floor(hours / 24)} days; this score describes the patient back then, not now");
                else if (hours > 6) missing.Add($"No observations for {Math.Floor(hours)} h");
            }
            else
            {
                missing.Add("No observations recorded");
            }

            var total = news2;
            int? rise = null;
            if (latest != null)
            {
                var earlier = obs.Where(o => o.At >= latest.At.AddHours(-12) && o.At < latest.At).ToList();
                if (earlier.Count > 0)
                {
                    rise = news2 - earlier.Min(News2Of);
                    if (rise >= 3)
                    {
                        total += 2;
                        points.Add(new RiskPoint("NEWS2 rising fast", $"up {rise} in 12 h", 2, "Trend", latest.At));
                    }
                }
            }

            var recentLabs = labs.Where(l => l.At <= at && l.At > at.AddHours(-48)).OrderBy(l => l.At).ToList();
            ClinicalLabValue? Last(string name) => recentLabs.LastOrDefault(l => l.Name == name);

            var lactate = Last("lactate");
            if (lactate != null && lactate.At > at.AddHours(-24))
            {
                var p = lactate.Value >= 4 ? 3 : lactate.Value >= 2 ? 2 : 0;
                if (p > 0) { total += p; points.Add(new RiskPoint("Lactate raised", $"{lactate.Value:0.0} mmol/L", p, "Lab", lactate.At)); }
            }
            else if (news2 >= 5)
            {
                missing.Add("No lactate in the last 24 h; the score may be higher");
            }

            var wbc = Last("wbc");
            if (wbc != null && (wbc.Value > 12 || wbc.Value < 4))
            {
                total += 1;
                points.Add(new RiskPoint("White cell count abnormal", $"{wbc.Value:0.#} ×10⁹/L", 1, "Lab", wbc.At));
            }

            var creat = recentLabs.Where(l => l.Name == "creatinine").ToList();
            if (creat.Count >= 2 && creat[^1].Value - creat.Min(c => c.Value) >= 0.3m)
            {
                total += 1;
                points.Add(new RiskPoint("Creatinine rising", $"{creat.Min(c => c.Value):0.0} → {creat[^1].Value:0.0} mg/dL in 48 h", 1, "Lab", creat[^1].At));
            }

            if (age >= 65)
            {
                total += 1;
                points.Add(new RiskPoint("Age 65 or over", $"{age} years", 1, "Registration", null));
            }

            var qsofa = 0;
            if (latest != null)
            {
                if (latest.RespiratoryRate >= 22) qsofa++;
                if (latest.SystolicBp <= 100) qsofa++;
                if (!string.IsNullOrWhiteSpace(latest.Consciousness) && latest.Consciousness != IpdConstants.EwsConsciousnessLevel.Alert) qsofa++;
            }
            var sepsis = qsofa >= 2 || (lactate != null && lactate.At > at.AddHours(-24) && lactate.Value >= 2 && (latest?.TemperatureC is decimal tc && (tc > 38m || tc < 36m) || wbc != null && (wbc.Value > 12 || wbc.Value < 4)));

            var band = total >= 7 || news2 >= 7 ? High
                : total >= 5 || news2 >= 5 ? Medium
                : red ? LowMedium
                : Low;

            // No observations at all is no better than old ones: the score of 0 means "not measured", not "well".
            var stale = latest == null || (at - latest.At).TotalHours > StaleAfterHours;
            return new RiskAssessment(at, news2, total, band, red, rise, qsofa, sepsis,
                points.OrderByDescending(p => p.Points).ToList(), missing, Protocol(news2, red), latest, stale);
        }

        public static int News2Of(ClinicalObservation o)
        {
            var c = Plausible(o);
            return EarlyWarningScoreCalculator.ComputeTotal(c.RespiratoryRate, c.Spo2, c.OnOxygen, c.SystolicBp, c.Pulse, c.Consciousness, c.TemperatureC);
        }

        /// <summary>RCP NEWS2 clinical response, word for word in meaning. It depends on NEWS2 alone,
        /// never on the extra points, so it always matches the hospital's escalation policy.</summary>
        public static string Protocol(int news2, bool singleParameterRed)
        {
            if (news2 >= 7) return "Emergency assessment by a team with critical-care skills; continuous monitoring of vital signs.";
            if (news2 >= 5) return "Urgent review by a clinician skilled in acute illness; observations at least every hour.";
            if (singleParameterRed) return "Urgent ward-based review by a doctor; observations at least every hour.";
            if (news2 >= 1) return "Tell the nurse in charge; observations at least every 4–6 hours.";
            return "Routine monitoring; observations at least every 12 hours.";
        }

        /// <summary>LACE index at discharge (van Walraven et al., 2010). Comorbidity (Charlson) is not
        /// recorded in 1HMS yet, so C counts as 0 and the score can only under-call risk.</summary>
        public static LaceScore Lace(double lengthOfStayDays, bool emergencyAdmission, int priorAdmissionsIn6Months)
        {
            var l = lengthOfStayDays < 1 ? 0 : lengthOfStayDays < 2 ? 1 : lengthOfStayDays < 3 ? 2 : lengthOfStayDays < 4 ? 3
                : lengthOfStayDays < 7 ? 4 : lengthOfStayDays < 14 ? 5 : 7;
            var a = emergencyAdmission ? 3 : 0;
            var e = Math.Min(4, priorAdmissionsIn6Months);
            var total = l + a + e;
            return new LaceScore(total, l, a, e, total >= 10 ? High : total >= 5 ? Medium : Low);
        }

        /// <summary>Maps a lab parameter name, as technicians type it, to the few values we use.</summary>
        public static string? LabKey(string parameterName)
        {
            var n = parameterName.Trim().ToLowerInvariant();
            if (n.Contains("lactate") || n.Contains("lactic")) return "lactate";
            if (n.Contains("clearance") || n.Contains("ratio")) return null;
            if (n.Contains("creatinine")) return "creatinine";
            if (n == "wbc" || n.Contains("white blood") || n.Contains("leucocyte") || n.Contains("leukocyte") || n == "tlc") return "wbc";
            if (n.Contains("potassium") || n == "k" || n == "k+") return "potassium";
            if (n.Contains("platelet")) return "platelets";
            return null;
        }

        private static string Pretty(string? c) => string.IsNullOrWhiteSpace(c) ? "alert" : c.Replace('_', ' ').ToLowerInvariant();
    }
}
