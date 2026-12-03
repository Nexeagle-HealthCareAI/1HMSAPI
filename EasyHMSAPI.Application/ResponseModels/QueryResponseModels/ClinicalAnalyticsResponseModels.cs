using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetClinicalBoardResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public ClinicalBoardData? Data { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalBoardData
    {
        public DateTime AsOf { get; set; }
        public List<ClinicalAttentionModel> Attention { get; set; } = new();
        public List<ClinicalWorklistRowModel> Worklist { get; set; } = new();
        public List<ClinicalOutcomeModel> Outcomes { get; set; } = new();
        public List<ClinicalModelSummary> Models { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalAttentionModel
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int Count { get; set; }
        public string Hint { get; set; } = string.Empty;
        /// <summary>critical | warning | info</summary>
        public string Tone { get; set; } = "info";
        public List<Guid> AdmissionIds { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalPointModel
    {
        public string Label { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public int Points { get; set; }
        public string Source { get; set; } = string.Empty;
        public DateTime? At { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalScorePointModel
    {
        public DateTime At { get; set; }
        public int News2 { get; set; }
        public int Total { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalWorklistRowModel
    {
        public Guid AdmissionId { get; set; }
        public string PatientId { get; set; } = string.Empty;
        public string? PatientName { get; set; }
        public int? Age { get; set; }
        public string? Sex { get; set; }
        public string? Diagnosis { get; set; }
        public string? Bed { get; set; }
        public bool InIcu { get; set; }
        public int DayOfStay { get; set; }
        public int News2 { get; set; }
        public int Score { get; set; }
        public string Band { get; set; } = string.Empty;
        /// <summary>This hospital's observed chance of an event within 24 h at this score; null
        /// until there are enough past scores in the range.</summary>
        public decimal? ChancePercent { get; set; }
        public bool SepsisFlag { get; set; }
        public DateTime? LastObservationAt { get; set; }
        /// <summary>The latest observations are over 24 h old: the score describes the patient back then.</summary>
        public bool Stale { get; set; }
        public List<ClinicalPointModel> TopDrivers { get; set; } = new();
        public List<ClinicalScorePointModel> Last24h { get; set; } = new();
        public int LaceScore { get; set; }
        public string LaceBand { get; set; } = string.Empty;
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalOutcomeModel
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public decimal? Value { get; set; }
        public decimal? Previous { get; set; }
        /// <summary>count | percent | days</summary>
        public string Unit { get; set; } = "count";
        public bool HigherIsBetter { get; set; }
        public List<decimal> Weekly { get; set; } = new();
        public string Note { get; set; } = string.Empty;
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalModelSummary
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>Reliable | Fair | Learning</summary>
        public string Trust { get; set; } = "Learning";
        public string Headline { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public decimal? CaughtPercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GetPatientRiskExplanationResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public PatientRiskExplanationData? Data { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class PatientRiskExplanationData
    {
        public ClinicalWorklistRowModel Patient { get; set; } = new();
        public DateTime AssessedAt { get; set; }
        public DateTime? DataUpTo { get; set; }
        public List<ClinicalPointModel> Points { get; set; } = new();
        public List<string> Missing { get; set; } = new();
        public string Protocol { get; set; } = string.Empty;
        public int QsofaCount { get; set; }
        public List<ClinicalCalibrationModel> Calibration { get; set; } = new();
        public string? ChanceBucket { get; set; }
        /// <summary>How many days of past scores the calibration counts.</summary>
        public int CalibrationDays { get; set; }
        public List<ClinicalDataItemModel> DataUsed { get; set; } = new();
        public List<ClinicalScorePointModel> OverStay { get; set; } = new();
        public List<ClinicalEventModel> Events { get; set; } = new();
        public ClinicalFeedbackSummary Feedback { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalCalibrationModel
    {
        public string Label { get; set; } = string.Empty;
        public int MinScore { get; set; }
        public int MaxScore { get; set; }
        public int Scores { get; set; }
        public int FollowedByEvent { get; set; }
        public decimal? ObservedPercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalDataItemModel
    {
        public string Item { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public DateTime? At { get; set; }
        public string Source { get; set; } = string.Empty;
        public bool Abnormal { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalEventModel
    {
        public DateTime At { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalFeedbackSummary
    {
        public int Agree { get; set; }
        public int AlreadyKnew { get; set; }
        public int Disagree { get; set; }
        public List<string> RecentReasons { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GetClinicalTrackRecordResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<ClinicalTrackRecordModel> Data { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalTrackRecordModel
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Method { get; set; } = string.Empty;
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public List<ClinicalKpiModel> Kpis { get; set; } = new();
        public List<ClinicalCalibrationModel> Calibration { get; set; } = new();
        public List<ClinicalMonthModel> Months { get; set; } = new();
        public List<ClinicalMissModel> Misses { get; set; } = new();
        public ClinicalFeedbackSummary Feedback { get; set; } = new();
        public ClinicalModelSummary Summary { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalKpiModel
    {
        public string Label { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalMonthModel
    {
        public string Month { get; set; } = string.Empty;
        public int Events { get; set; }
        public int Caught { get; set; }
        public decimal? CaughtPercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ClinicalMissModel
    {
        public Guid AdmissionId { get; set; }
        public string Patient { get; set; } = string.Empty;
        public string What { get; set; } = string.Empty;
        public DateTime At { get; set; }
        public string ScoreBefore { get; set; } = string.Empty;
        public string WhyMissed { get; set; } = string.Empty;
    }
}
