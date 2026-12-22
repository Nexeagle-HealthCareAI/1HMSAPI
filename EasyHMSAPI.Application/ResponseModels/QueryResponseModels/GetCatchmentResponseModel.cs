using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetCatchmentResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public CatchmentData? Data { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class CatchmentData
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public string HospitalName { get; set; } = string.Empty;
        /// <summary>Null when the hospital has no saved location; the map then cannot open.</summary>
        public decimal? HospitalLatitude { get; set; }
        public decimal? HospitalLongitude { get; set; }
        /// <summary>Distance bands of the series, in km: 0-10, 10-25, 25-50, 50-100, 100-160.</summary>
        public int[] BandEdgesKm { get; set; } = Array.Empty<int>();
        public List<CatchmentAreaModel> Blocks { get; set; } = new();
        /// <summary>Pincodes, each within one block (blockKey).</summary>
        public List<CatchmentAreaModel> Places { get; set; } = new();
        public CatchmentCountsModel Unplaced { get; set; } = new();
        public string SeriesUnit { get; set; } = "week";
        public List<CatchmentBucketModel> Series { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class CatchmentAreaModel
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? BlockKey { get; set; }
        public string? Block { get; set; }
        public string? District { get; set; }
        public string? State { get; set; }
        public string? Pincode { get; set; }
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public decimal DistanceKm { get; set; }
        public string PlacedBy { get; set; } = "pincode";
        public CatchmentCountsModel Counts { get; set; } = new();
    }

    /// <summary>Each array is male, female, other, not recorded.</summary>
    [ExcludeFromCodeCoverage]
    public class CatchmentCountsModel
    {
        public int[] Patients { get; set; } = new int[4];
        public int[] Visits { get; set; } = new int[4];
        public int[] Admissions { get; set; } = new int[4];
        public int[] PrevPatients { get; set; } = new int[4];
        public int[] PrevVisits { get; set; } = new int[4];
        public int[] PrevAdmissions { get; set; } = new int[4];
    }

    [ExcludeFromCodeCoverage]
    public class CatchmentBucketModel
    {
        public DateTime Start { get; set; }
        /// <summary>Patients by band: the five bands, over 160 km, not placed.</summary>
        public int[] Bands { get; set; } = new int[7];
        /// <summary>Patients by sex: male, female, other, not recorded.</summary>
        public int[] Sexes { get; set; } = new int[4];
    }
}
