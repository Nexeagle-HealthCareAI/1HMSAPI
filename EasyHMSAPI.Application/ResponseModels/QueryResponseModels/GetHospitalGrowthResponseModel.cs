using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetHospitalGrowthResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public HospitalGrowthData? Data { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class HospitalGrowthData
    {
        public DateTime AsOf { get; set; }
        public List<GrowthForecastModel> Forecasts { get; set; } = new();
        public List<GrowthAreaModel> Areas { get; set; } = new();
        public List<GrowthAgeBandModel> Pyramid { get; set; } = new();
        public List<GrowthSeasonModel> Seasonality { get; set; } = new();
        public List<GrowthKpiModel> Kpis { get; set; } = new();
        public List<GrowthJourneyStepModel> Journey { get; set; } = new();
        public List<GrowthBusyHourModel> BusyHours { get; set; } = new();
        public List<GrowthSuggestionModel> Suggestions { get; set; } = new();
        /// <summary>Cities where people search Doctor Dekho for care but few of them come here.</summary>
        public List<GrowthDemandGapModel> DemandGaps { get; set; } = new();
        public List<GrowthDistrictModel> Districts { get; set; } = new();
        /// <summary>OPD visits and IPD admissions expected by sex and age group.</summary>
        public List<GrowthSegmentModel> Segments { get; set; } = new();
        /// <summary>The most common kinds of admission, by specialty and by condition.</summary>
        public List<GrowthIpdCategoryModel> IpdMix { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GrowthForecastModel
    {
        /// <summary>day | week | month</summary>
        public string Key { get; set; } = string.Empty;
        public int Days { get; set; }
        public decimal Total { get; set; }
        public decimal Low { get; set; }
        public decimal High { get; set; }
        public decimal NewPatients { get; set; }
        public decimal Admissions { get; set; }
        public decimal NoShows { get; set; }
        public decimal PriorPeriodTotal { get; set; }
        public decimal? ChangeVsPriorPercent { get; set; }
        public List<GrowthDriverModel> Drivers { get; set; } = new();
        public decimal? LastForecast { get; set; }
        public decimal? LastActual { get; set; }
        public decimal? LastErrorPercent { get; set; }
        public decimal? AverageErrorPercent { get; set; }
        public int BacktestCount { get; set; }
        public List<GrowthPointModel> History { get; set; } = new();
        public List<GrowthPointModel> Projected { get; set; } = new();
        public List<GrowthSpecialtyModel> BySpecialty { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GrowthDriverModel
    {
        public string What { get; set; } = string.Empty;
        public decimal EffectPercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthPointModel
    {
        public DateTime Date { get; set; }
        public decimal Count { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthSpecialtyModel
    {
        public string Name { get; set; } = string.Empty;
        public decimal Forecast { get; set; }
        public decimal? ChangePercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthAreaModel
    {
        public string Label { get; set; } = string.Empty;
        public string? Pincode { get; set; }
        public string? City { get; set; }
        public string? District { get; set; }
        public string? State { get; set; }
        public int Patients90Days { get; set; }
        public int Visits90Days { get; set; }
        public decimal? GrowthPercent { get; set; }
        public decimal NextMonthForecast { get; set; }
        public string? TopSpecialty { get; set; }
        /// <summary>Doctor Dekho searches made from this city in the last 90 days, across all
        /// hospitals; null when the area has no city to match on.</summary>
        public int? Searches90Days { get; set; }
        /// <summary>Of this area's visits here, how many were booked online.</summary>
        public int BookedOnline90Days { get; set; }
        public string? TopSearchedNeed { get; set; }
        /// <summary>Post office locality for the pincode, from India Post's directory.</summary>
        public string? Locality { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthDistrictModel
    {
        public string District { get; set; } = string.Empty;
        public string? State { get; set; }
        public int Visits90Days { get; set; }
        public int Patients90Days { get; set; }
        public decimal? GrowthPercent { get; set; }
        public decimal SharePercent { get; set; }
        public decimal NextMonthForecast { get; set; }
        /// <summary>Busiest blocks in the district (city, then post office locality, when no block is recorded), with visits.</summary>
        public List<string> TopPlaces { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GrowthSegmentModel
    {
        /// <summary>opd | ipd</summary>
        public string Kind { get; set; } = string.Empty;
        /// <summary>sex | age</summary>
        public string Dimension { get; set; } = string.Empty;
        public string Segment { get; set; } = string.Empty;
        public int Last30Days { get; set; }
        public decimal Next7Days { get; set; }
        public decimal Next30Days { get; set; }
        public decimal? ChangePercent { get; set; }
        public decimal SharePercent { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthIpdCategoryModel
    {
        /// <summary>specialty | condition</summary>
        public string Grouping { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public int Admissions90Days { get; set; }
        public int Previous90Days { get; set; }
        public decimal? GrowthPercent { get; set; }
        public decimal Next30Forecast { get; set; }
        public decimal? MalePercent { get; set; }
        public decimal? FemalePercent { get; set; }
        public decimal? Over60Percent { get; set; }
        public decimal? Under18Percent { get; set; }
        public decimal? AverageStayDays { get; set; }
        public List<string> CommonDiagnoses { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GrowthDemandGapModel
    {
        public string City { get; set; } = string.Empty;
        public string? State { get; set; }
        public int Searches90Days { get; set; }
        public int VisitsHere90Days { get; set; }
        public int BookedOnlineHere90Days { get; set; }
        public string? TopSearchedNeed { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthAgeBandModel
    {
        public string Band { get; set; } = string.Empty;
        public int Male { get; set; }
        public int Female { get; set; }
        public int Other { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthSeasonModel
    {
        public string Specialty { get; set; } = string.Empty;
        /// <summary>12 values, January first: that month's busy-ness against the specialty's
        /// average month (1 = average). Null where there is not yet enough history.</summary>
        public List<decimal?> MonthIndex { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class GrowthKpiModel
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public decimal? Value { get; set; }
        /// <summary>count | percent | inr</summary>
        public string Unit { get; set; } = "count";
        public decimal? Change { get; set; }
        /// <summary>percent | points</summary>
        public string ChangeUnit { get; set; } = "percent";
        /// <summary>True when a rise is good news (drives the colour on screen).</summary>
        public bool HigherIsBetter { get; set; } = true;
        public string Note { get; set; } = string.Empty;
    }

    [ExcludeFromCodeCoverage]
    public class GrowthJourneyStepModel
    {
        public string Step { get; set; } = string.Empty;
        public decimal? MedianMinutes { get; set; }
        public int Samples { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthBusyHourModel
    {
        /// <summary>0 = Sunday … 6 = Saturday</summary>
        public int DayOfWeek { get; set; }
        public int Hour { get; set; }
        public decimal Predicted { get; set; }
        public decimal? MedianWaitMinutes { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class GrowthSuggestionModel
    {
        public string Kind { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Evidence { get; set; } = string.Empty;
    }
}
