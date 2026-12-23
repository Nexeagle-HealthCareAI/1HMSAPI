using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetGrowthCurveResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public GrowthCurveData? Data { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthCurveData
    {
        public string Measure { get; set; } = string.Empty;
        public string Period { get; set; } = string.Empty;
        /// <summary>"count", or "rupees" for revenue.</summary>
        public string Unit { get; set; } = "count";
        public DateTime Today { get; set; }
        public bool HasForecast { get; set; }
        public List<GrowthCurvePointModel> Points { get; set; } = new();
        public decimal? LastCompleteValue { get; set; }
        public decimal? PreviousCompleteValue { get; set; }
        public decimal? LastChangePercent { get; set; }
        /// <summary>The last RecentPeriods complete periods against the RecentPeriods before them.</summary>
        public decimal? RecentChangePercent { get; set; }
        public int RecentPeriods { get; set; }
        /// <summary>How far the earlier forecasts were from what happened, on average.</summary>
        public decimal? AverageErrorPercent { get; set; }
        public int BacktestCount { get; set; }
        public decimal TrendPercent { get; set; }
        public string? BusiestWeekday { get; set; }
        public decimal? BusiestWeekdayPercent { get; set; }
        public string? QuietestWeekday { get; set; }
        public decimal? QuietestWeekdayPercent { get; set; }
        public int? HighestMonth { get; set; }
        public decimal? HighestMonthPercent { get; set; }
        public int? LowestMonth { get; set; }
        public decimal? LowestMonthPercent { get; set; }
        public int CompletePeriods { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthCurvePointModel
    {
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public decimal? Actual { get; set; }
        public decimal? Forecast { get; set; }
        public decimal? Low { get; set; }
        public decimal? High { get; set; }
        /// <summary>What the forecast said for this period on the day before it began.</summary>
        public decimal? EarlierForecast { get; set; }
        public bool IsCurrent { get; set; }
        /// <summary>The current period's total up to now, today included.</summary>
        public decimal? SoFar { get; set; }
    }
}
