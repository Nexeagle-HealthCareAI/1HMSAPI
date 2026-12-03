using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    internal static class ClinicalBoardShared
    {
        public const int HistoryDays = 180;

        public static readonly string[] ActiveStatuses =
        {
            IpdConstants.AdmissionStatus.Admitted, IpdConstants.AdmissionStatus.DischargeInitiated, IpdConstants.AdmissionStatus.DischargeBilled,
        };

        public static async Task<List<AdmissionStay>> StaysAsync(AppDbContext db, Guid hospitalId, DateTime since, CancellationToken ct) =>
            await db.Admission.AsNoTracking()
                .Where(a => a.HospitalId == hospitalId && a.AdmittedAt >= since && a.StatusCode != IpdConstants.AdmissionStatus.Cancelled && a.StatusCode != IpdConstants.AdmissionStatus.PreAdmit)
                .Select(a => new AdmissionStay(a.AdmissionId, a.PatientId, a.AdmittedAt, a.DischargedAt, a.StatusCode, a.AdmissionType))
                .ToListAsync(ct);

        public static async Task<List<FeedbackRow>> FeedbackAsync(AppDbContext db, Guid hospitalId, DateTime since, CancellationToken ct) =>
            await db.ClinicalPredictionFeedback.AsNoTracking()
                .Where(f => f.HospitalId == hospitalId && f.CreatedAt >= since)
                .Select(f => new FeedbackRow(f.AdmissionId, f.ModelKey, f.Response, f.Reason, f.CreatedAt))
                .ToListAsync(ct);

        public static (ClinicalWorklistRowModel Row, RiskAssessment Risk) Row(AdmissionClinicalData a, DateTime asOf,
            IReadOnlyList<CalibrationBucket> calibration, IReadOnlyCollection<AdmissionStay> stays)
        {
            var risk = ClinicalRiskCalculator.Assess(a.Observations, a.Labs, a.Age, asOf);
            var (chance, _) = ClinicalRiskHistory.ChanceFor(risk.Total, calibration);
            var prior = stays.Count(s => s.PatientId.Equals(a.PatientId, StringComparison.OrdinalIgnoreCase)
                                         && s.AdmissionId != a.AdmissionId && s.AdmittedAt < a.AdmittedAt && s.AdmittedAt >= a.AdmittedAt.AddMonths(-6));
            var lace = ClinicalRiskCalculator.Lace((asOf - a.AdmittedAt).TotalDays, ClinicalTrackRecord.IsEmergency(a.AdmissionType), prior);
            var row = new ClinicalWorklistRowModel
            {
                AdmissionId = a.AdmissionId,
                PatientId = a.PatientId,
                PatientName = a.PatientName,
                Age = a.Age,
                Sex = a.Sex,
                Diagnosis = a.Diagnosis,
                Bed = a.BedLabel,
                InIcu = a.InIcu,
                DayOfStay = Math.Max(1, (int)Math.Floor((asOf - a.AdmittedAt).TotalDays) + 1),
                News2 = risk.News2,
                Score = risk.Total,
                Band = risk.Band,
                ChancePercent = chance,
                SepsisFlag = risk.SepsisFlag,
                LastObservationAt = risk.Latest?.At,
                Stale = risk.Stale,
                TopDrivers = risk.Points.Take(3).Select(ToModel).ToList(),
                Last24h = a.Observations.Where(o => o.At > asOf.AddHours(-24) && o.At <= asOf)
                    .Select(o => new ClinicalScorePointModel { At = o.At, News2 = ClinicalRiskCalculator.News2Of(o) }).ToList(),
                LaceScore = lace.Total,
                LaceBand = lace.Band,
            };
            return (row, risk);
        }

        public static ClinicalPointModel ToModel(RiskPoint p) => new() { Label = p.Label, Detail = p.Detail, Points = p.Points, Source = p.Source, At = p.At };
    }

    public class GetClinicalBoardHandler : IRequestHandler<GetClinicalBoardRequestModel, GetClinicalBoardResponseModel>
    {
        private readonly AppDbContext _db;
        public GetClinicalBoardHandler(AppDbContext db) => _db = db;

        public async Task<GetClinicalBoardResponseModel> Handle(GetClinicalBoardRequestModel request, CancellationToken ct)
        {
            var response = new GetClinicalBoardResponseModel();
            try
            {
                var asOf = request.AsOf ?? DateTime.UtcNow;
                var hospitalId = request.HospitalId;
                var history = await ClinicalRiskHistory.LoadAsync(_db, hospitalId, asOf.AddDays(-ClinicalBoardShared.HistoryDays), asOf, null, ct);
                var stays = await ClinicalBoardShared.StaysAsync(_db, hospitalId, asOf.AddDays(-ClinicalBoardShared.HistoryDays - 400), ct);
                var calibration = ClinicalRiskHistory.Calibrate(history.Values, asOf.AddDays(-ClinicalBoardShared.HistoryDays), asOf);

                var active = history.Values.Where(a => ClinicalBoardShared.ActiveStatuses.Contains(a.StatusCode)).ToList();
                var rows = active.Select(a => ClinicalBoardShared.Row(a, asOf, calibration, stays)).ToList();

                var expected = await _db.Admission.AsNoTracking()
                    .Where(a => a.HospitalId == hospitalId && ClinicalBoardShared.ActiveStatuses.Contains(a.StatusCode))
                    .Select(a => new { a.AdmissionId, a.StatusCode, a.ExpectedDischargeAt })
                    .ToDictionaryAsync(a => a.AdmissionId, ct);

                var activePatients = active.Select(a => a.PatientId).Distinct().ToList();
                var criticalLabs = await (from r in _db.PathologyResult.AsNoTracking()
                                          join l in _db.PathologyOrderLine.AsNoTracking() on r.OrderLineId equals l.OrderLineId
                                          join o in _db.PathologyOrder.AsNoTracking() on l.OrderId equals o.OrderId
                                          where r.HospitalId == hospitalId && r.HasCriticalFlag && r.CreatedAt > asOf.AddHours(-24) && r.CreatedAt <= asOf
                                                && activePatients.Contains(o.PatientId)
                                          select new { o.PatientId, o.AdmissionId }).ToListAsync(ct);

                bool GettingWorse(RiskAssessment r) => !r.Stale && (r.News2 >= 5 || r.News2RiseIn12h >= 3);
                bool GoingHome(Guid id) => expected.TryGetValue(id, out var e) && (e.StatusCode != IpdConstants.AdmissionStatus.Admitted || (e.ExpectedDischargeAt != null && e.ExpectedDischargeAt <= asOf.AddHours(24)));

                var data = new ClinicalBoardData { AsOf = asOf };
                data.Attention = new()
                {
                    new() { Key = "worse", Label = "Getting worse now", Tone = "critical", Hint = "NEWS2 5 or more, or up 3 in 12 h",
                        AdmissionIds = rows.Where(x => GettingWorse(x.Risk)).Select(x => x.Row.AdmissionId).ToList() },
                    new() { Key = "predicted", Label = "Warning before NEWS2 shows it", Tone = "warning", Hint = "Medium or high with NEWS2 still under 5",
                        AdmissionIds = rows.Where(x => !x.Risk.Stale && !GettingWorse(x.Risk) && ClinicalTrackRecord.IsAlert(x.Risk.Band)).Select(x => x.Row.AdmissionId).ToList() },
                    new() { Key = "sepsis", Label = "Sepsis screen positive", Tone = "critical", Hint = "qSOFA 2+, or lactate 2+ with fever or abnormal white count",
                        AdmissionIds = rows.Where(x => !x.Risk.Stale && x.Risk.SepsisFlag).Select(x => x.Row.AdmissionId).ToList() },
                    new() { Key = "criticalLabs", Label = "Critical lab results, last 24 h", Tone = "warning", Hint = "Flagged critical by the lab",
                        AdmissionIds = active.Where(a => criticalLabs.Any(c => c.AdmissionId == a.AdmissionId || c.PatientId.Equals(a.PatientId, StringComparison.OrdinalIgnoreCase))).Select(a => a.AdmissionId).ToList() },
                    new() { Key = "noObs", Label = "No vitals for 6+ hours", Tone = "warning", Hint = "Scores are only as fresh as the observations",
                        AdmissionIds = rows.Where(x => x.Row.LastObservationAt == null || x.Row.LastObservationAt < asOf.AddHours(-6)).Select(x => x.Row.AdmissionId).ToList() },
                    new() { Key = "readmit", Label = "Going home at high readmission risk", Tone = "info", Hint = "LACE 10 or more: book an early review",
                        AdmissionIds = rows.Where(x => x.Row.LaceBand == ClinicalRiskCalculator.High && GoingHome(x.Row.AdmissionId)).Select(x => x.Row.AdmissionId).ToList() },
                };
                foreach (var t in data.Attention) t.Count = t.AdmissionIds.Count;

                int Rank(string band) => band == ClinicalRiskCalculator.High ? 3 : band == ClinicalRiskCalculator.Medium ? 2 : band == ClinicalRiskCalculator.LowMedium ? 1 : 0;
                // Current scores first; a score from day-old observations goes below them, since it
                // describes the patient as they were. Those patients still show in "No vitals for 6+ hours".
                data.Worklist = rows.Select(x => x.Row)
                    .OrderBy(r => r.Stale ? (r.LastObservationAt == null ? 2 : 1) : 0)
                    .ThenByDescending(r => Rank(r.Band)).ThenByDescending(r => r.Score).ThenByDescending(r => r.News2).ThenBy(r => r.PatientName)
                    .ToList();

                data.Outcomes = await OutcomesAsync(hospitalId, asOf, history, stays, ct);

                var feedback = await ClinicalBoardShared.FeedbackAsync(_db, hospitalId, asOf.AddDays(-120), ct);
                var diagnoses = await DiagnosesAsync(history.Keys.ToList(), ct);
                data.Models = new()
                {
                    ClinicalTrackRecord.Deterioration(history.Values, asOf, 90, feedback).Summary,
                    ClinicalTrackRecord.Sepsis(history.Values, asOf, 90, diagnoses, feedback).Summary,
                    ClinicalTrackRecord.Readmission(stays, asOf, 90, feedback).Summary,
                };

                response.Success = true;
                response.Message = "Clinical board computed.";
                response.Data = data;
            }
            catch (Exception ex)
            {
                response.Success = false;
                response.Message = $"Could not compute the clinical board: {ex.Message}";
            }
            return response;
        }

        private async Task<Dictionary<Guid, (string? Text, string? Icd)>> DiagnosesAsync(List<Guid> ids, CancellationToken ct) =>
            (await _db.DischargeSummary.AsNoTracking()
                .Where(d => ids.Contains(d.AdmissionId))
                .Select(d => new { d.AdmissionId, d.FinalDiagnosis, d.FinalDiagnosisIcd10Code })
                .ToListAsync(ct))
            .GroupBy(d => d.AdmissionId).ToDictionary(g => g.Key, g => (g.First().FinalDiagnosis, g.First().FinalDiagnosisIcd10Code));

        private async Task<List<ClinicalOutcomeModel>> OutcomesAsync(Guid hospitalId, DateTime asOf, Dictionary<Guid, AdmissionClinicalData> history,
            List<AdmissionStay> stays, CancellationToken ct)
        {
            var events = history.Values.SelectMany(a => a.Events.Select(e => e)).ToList();
            List<decimal> Weekly(IEnumerable<DateTime> dates)
            {
                var list = dates.ToList();
                return Enumerable.Range(0, 4).Select(w => (decimal)list.Count(d => d > asOf.AddDays(-28 + 7 * w) && d <= asOf.AddDays(-21 + 7 * w))).ToList();
            }
            ClinicalOutcomeModel Count(string key, string label, IEnumerable<DateTime> dates, string note, bool higherIsBetter = false)
            {
                var list = dates.ToList();
                return new ClinicalOutcomeModel
                {
                    Key = key, Label = label, HigherIsBetter = higherIsBetter, Note = note,
                    Value = list.Count(d => d > asOf.AddDays(-30) && d <= asOf),
                    Previous = list.Count(d => d > asOf.AddDays(-60) && d <= asOf.AddDays(-30)),
                    Weekly = Weekly(list),
                };
            }

            var discharged = stays.Where(s => s.DischargedAt != null).ToList();
            var deaths = events.Where(e => e.Kind == "Died").Select(e => e.At).ToList();
            var icu = events.Where(e => e.Kind == "Moved to ICU").Select(e => e.At).ToList();
            var rrt = events.Where(e => e.Kind == "Rapid-response call").Select(e => e.At).ToList();
            var leftAgainstAdvice = discharged.Where(s => s.StatusCode == IpdConstants.AdmissionStatus.Lama || s.StatusCode == IpdConstants.AdmissionStatus.Dama).Select(s => s.DischargedAt!.Value).ToList();
            var infections = await _db.InfectionEvent.AsNoTracking()
                .Where(i => i.HospitalId == hospitalId && i.DiagnosedAt > asOf.AddDays(-60) && i.DiagnosedAt <= asOf)
                .Select(i => i.DiagnosedAt).ToListAsync(ct);

            decimal? Readmit(DateTime from, DateTime to)
            {
                var index = discharged.Where(s => s.StatusCode == IpdConstants.AdmissionStatus.Discharged && s.DischargedAt > from && s.DischargedAt <= to).ToList();
                if (index.Count == 0) return null;
                var back = index.Count(s => stays.Any(o => o.AdmissionId != s.AdmissionId && o.PatientId.Equals(s.PatientId, StringComparison.OrdinalIgnoreCase)
                                                          && o.AdmittedAt > s.DischargedAt && o.AdmittedAt <= s.DischargedAt!.Value.AddDays(30)));
                return Math.Round(back * 100m / index.Count, 1);
            }
            decimal? Alos(DateTime from, DateTime to)
            {
                var d = discharged.Where(s => s.DischargedAt > from && s.DischargedAt <= to).ToList();
                return d.Count == 0 ? null : Math.Round((decimal)d.Average(s => (s.DischargedAt!.Value - s.AdmittedAt).TotalDays), 1);
            }
            var deathRate = discharged.Count(s => s.DischargedAt > asOf.AddDays(-30));

            return new List<ClinicalOutcomeModel>
            {
                Count("deaths", "Deaths in hospital", deaths, deathRate == 0 ? "no discharges this month" : $"{Math.Round(deaths.Count(d => d > asOf.AddDays(-30)) * 100m / Math.Max(1, deathRate), 1)}% of discharges"),
                Count("icu", "Moved to ICU unplanned", icu, "from a ward bed"),
                Count("rrt", "Rapid-response calls", rrt, "called to a ward patient"),
                new() { Key = "readmit", Label = "Back within 30 days", Unit = "percent", Value = Readmit(asOf.AddDays(-60), asOf.AddDays(-30)), Previous = Readmit(asOf.AddDays(-90), asOf.AddDays(-60)), Note = "of patients discharged 30–60 days ago" },
                Count("lama", "Left against advice", leftAgainstAdvice, "LAMA and DAMA"),
                Count("infections", "Hospital infections", infections, "recorded infection events"),
                new() { Key = "alos", Label = "Average stay", Unit = "days", Value = Alos(asOf.AddDays(-30), asOf), Previous = Alos(asOf.AddDays(-60), asOf.AddDays(-30)), Note = "patients discharged this month" },
            };
        }
    }

    public class GetPatientRiskExplanationHandler : IRequestHandler<GetPatientRiskExplanationRequestModel, GetPatientRiskExplanationResponseModel>
    {
        private readonly AppDbContext _db;
        public GetPatientRiskExplanationHandler(AppDbContext db) => _db = db;

        public async Task<GetPatientRiskExplanationResponseModel> Handle(GetPatientRiskExplanationRequestModel request, CancellationToken ct)
        {
            var response = new GetPatientRiskExplanationResponseModel();
            try
            {
                var asOf = request.AsOf ?? DateTime.UtcNow;
                var history = await ClinicalRiskHistory.LoadAsync(_db, request.HospitalId, asOf.AddDays(-ClinicalBoardShared.HistoryDays), asOf, null, ct);
                var a = history.TryGetValue(request.AdmissionId, out var found)
                    ? found
                    : (await ClinicalRiskHistory.LoadAsync(_db, request.HospitalId, DateTime.MinValue, asOf, new[] { request.AdmissionId }, ct)).GetValueOrDefault(request.AdmissionId);
                if (a == null)
                {
                    response.Success = false;
                    response.Message = "Admission not found in this hospital.";
                    return response;
                }
                var at = a.DischargedAt is DateTime d && d < asOf ? d : asOf;
                var stays = await ClinicalBoardShared.StaysAsync(_db, request.HospitalId, a.AdmittedAt.AddMonths(-7), ct);
                var calibration = ClinicalRiskHistory.Calibrate(history.Values, asOf.AddDays(-ClinicalBoardShared.HistoryDays), asOf);
                var (row, risk) = ClinicalBoardShared.Row(a, at, calibration, stays);
                var (_, bucket) = ClinicalRiskHistory.ChanceFor(risk.Total, calibration);

                var data = new PatientRiskExplanationData
                {
                    Patient = row,
                    AssessedAt = at,
                    DataUpTo = risk.Latest?.At,
                    Points = risk.Points.Select(ClinicalBoardShared.ToModel).ToList(),
                    Missing = risk.Missing,
                    Protocol = risk.Protocol,
                    QsofaCount = risk.QsofaCount,
                    Calibration = calibration.Select(ClinicalTrackRecord.ToModel).ToList(),
                    ChanceBucket = bucket?.Label,
                    CalibrationDays = ClinicalBoardShared.HistoryDays,
                    OverStay = ClinicalRiskHistory.Snapshots(a, a.AdmittedAt.AddDays(-1), at)
                        .Select(s => new ClinicalScorePointModel { At = s.At, News2 = s.News2, Total = s.Total }).ToList(),
                    Events = a.Events.Select(e => new ClinicalEventModel { At = e.At, Kind = e.Kind, Detail = e.Detail }).ToList(),
                };

                if (risk.Latest is ClinicalObservation o)
                {
                    void Item(string name, string? value, bool abnormal) { if (value != null) data.DataUsed.Add(new() { Item = name, Value = value, At = o.At, Source = o.Source, Abnormal = abnormal }); }
                    Item("Breathing rate", o.RespiratoryRate is int rr ? $"{rr} /min" : null, EarlyWarningScoreCalculator.ComputeRespiratoryScore(o.RespiratoryRate) > 0);
                    Item("Oxygen saturation", o.Spo2 is decimal s ? $"{s:0}%{(o.OnOxygen ? " on oxygen" : " on air")}" : null, EarlyWarningScoreCalculator.ComputeSpo2Score(o.Spo2) > 0 || o.OnOxygen);
                    Item("Blood pressure (systolic)", o.SystolicBp is int bp ? $"{bp} mmHg" : null, EarlyWarningScoreCalculator.ComputeBloodPressureScore(o.SystolicBp) > 0);
                    Item("Pulse", o.Pulse is int p ? $"{p} /min" : null, EarlyWarningScoreCalculator.ComputePulseScore(o.Pulse) > 0);
                    Item("Temperature", o.TemperatureC is decimal t ? $"{t:0.0} °C" : null, EarlyWarningScoreCalculator.ComputeTemperatureScore(o.TemperatureC) > 0);
                    Item("Consciousness", string.IsNullOrWhiteSpace(o.Consciousness) ? "alert" : o.Consciousness.Replace('_', ' ').ToLowerInvariant(), EarlyWarningScoreCalculator.ComputeConsciousnessScore(o.Consciousness) > 0);
                }
                foreach (var g in a.Labs.Where(l => l.At <= at && l.At > at.AddHours(-48)).GroupBy(l => l.Name))
                {
                    var l = g.OrderBy(x => x.At).Last();
                    var (label, unit, abnormal) = l.Name switch
                    {
                        "lactate" => ("Lactate", "mmol/L", l.Value >= 2),
                        "wbc" => ("White cell count", "×10⁹/L", l.Value > 12 || l.Value < 4),
                        "creatinine" => ("Creatinine", "mg/dL", l.Value > 1.3m),
                        "potassium" => ("Potassium", "mmol/L", l.Value > 5.5m || l.Value < 3.5m),
                        _ => ("Platelets", "", false),
                    };
                    data.DataUsed.Add(new() { Item = label, Value = $"{l.Value:0.##} {unit}".Trim(), At = l.At, Source = "Lab", Abnormal = abnormal });
                }

                var feedback = await _db.ClinicalPredictionFeedback.AsNoTracking()
                    .Where(f => f.HospitalId == request.HospitalId && f.AdmissionId == request.AdmissionId)
                    .Select(f => new FeedbackRow(f.AdmissionId, f.ModelKey, f.Response, f.Reason, f.CreatedAt)).ToListAsync(ct);
                data.Feedback = ClinicalTrackRecord.Summarise(feedback);

                response.Success = true;
                response.Message = "Risk explained.";
                response.Data = data;
            }
            catch (Exception ex)
            {
                response.Success = false;
                response.Message = $"Could not explain the risk: {ex.Message}";
            }
            return response;
        }
    }

    public class GetClinicalTrackRecordHandler : IRequestHandler<GetClinicalTrackRecordRequestModel, GetClinicalTrackRecordResponseModel>
    {
        private readonly AppDbContext _db;
        public GetClinicalTrackRecordHandler(AppDbContext db) => _db = db;

        public async Task<GetClinicalTrackRecordResponseModel> Handle(GetClinicalTrackRecordRequestModel request, CancellationToken ct)
        {
            var response = new GetClinicalTrackRecordResponseModel();
            try
            {
                var asOf = request.AsOf ?? DateTime.UtcNow;
                var days = Math.Clamp(request.Days, 14, 365);
                var history = await ClinicalRiskHistory.LoadAsync(_db, request.HospitalId, asOf.AddDays(-days - 2), asOf, null, ct);
                var stays = await ClinicalBoardShared.StaysAsync(_db, request.HospitalId, asOf.AddDays(-days - 30 - 200), ct);
                var feedback = await ClinicalBoardShared.FeedbackAsync(_db, request.HospitalId, asOf.AddDays(-days - 30), ct);
                var ids = history.Keys.ToList();
                var diagnoses = (await _db.DischargeSummary.AsNoTracking()
                        .Where(d => ids.Contains(d.AdmissionId))
                        .Select(d => new { d.AdmissionId, d.FinalDiagnosis, d.FinalDiagnosisIcd10Code }).ToListAsync(ct))
                    .GroupBy(d => d.AdmissionId).ToDictionary(g => g.Key, g => (g.First().FinalDiagnosis, g.First().FinalDiagnosisIcd10Code));

                response.Data = new()
                {
                    ClinicalTrackRecord.Deterioration(history.Values, asOf, days, feedback),
                    ClinicalTrackRecord.Sepsis(history.Values, asOf, days, diagnoses, feedback),
                    ClinicalTrackRecord.Readmission(stays, asOf, days, feedback),
                };
                response.Success = true;
                response.Message = "Track record computed.";
            }
            catch (Exception ex)
            {
                response.Success = false;
                response.Message = $"Could not compute the track record: {ex.Message}";
            }
            return response;
        }
    }

    public class SaveClinicalPredictionFeedbackHandler : IRequestHandler<SaveClinicalPredictionFeedbackRequestModel, SaveClinicalPredictionFeedbackResponseModel>
    {
        private static readonly string[] Responses = { "AGREE", "KNEW", "DISAGREE" };
        private static readonly string[] Models = { "deterioration", "sepsis", "readmission" };
        private readonly AppDbContext _db;
        public SaveClinicalPredictionFeedbackHandler(AppDbContext db) => _db = db;

        public async Task<SaveClinicalPredictionFeedbackResponseModel> Handle(SaveClinicalPredictionFeedbackRequestModel request, CancellationToken ct)
        {
            var answer = (request.Response ?? string.Empty).Trim().ToUpperInvariant();
            var modelKey = (request.ModelKey ?? string.Empty).Trim().ToLowerInvariant();
            if (!Responses.Contains(answer) || !Models.Contains(modelKey))
                return new() { Success = false, Message = "Response must be AGREE, KNEW or DISAGREE, for deterioration, sepsis or readmission." };
            var exists = await _db.Admission.AsNoTracking().AnyAsync(a => a.AdmissionId == request.AdmissionId && a.HospitalId == request.HospitalId, ct);
            if (!exists) return new() { Success = false, Message = "Admission not found in this hospital." };

            _db.ClinicalPredictionFeedback.Add(new ClinicalPredictionFeedback
            {
                HospitalId = request.HospitalId,
                AdmissionId = request.AdmissionId,
                ModelKey = modelKey,
                Score = request.Score,
                Band = request.Band?.Trim() is { Length: > 0 } b ? b[..Math.Min(20, b.Length)] : null,
                Response = answer,
                Reason = request.Reason?.Trim() is { Length: > 0 } r ? r[..Math.Min(500, r.Length)] : null,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = request.LoggedInUserName,
            });
            await _db.SaveChangesAsync(ct);
            return new() { Success = true, Message = "Thank you. Your answer is recorded." };
        }
    }
}
