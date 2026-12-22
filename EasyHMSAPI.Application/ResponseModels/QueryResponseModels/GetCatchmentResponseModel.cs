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
        /// <summary>True once block outlines are loaded; the map then shades blocks.</summary>
        public bool HasBlockShapes { get; set; }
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
        /// <summary>The block's LGD code, when its name matched the Local Government Directory.</summary>
        public int? BlockCode { get; set; }
        /// <summary>Km from the hospital to the nearest part of the block's outline; equal to
        /// DistanceKm when the block has no outline yet. The map counts a block inside a circle
        /// when this is within it.</summary>
        public decimal NearestKm { get; set; }
        public bool HasShape { get; set; }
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

    [ExcludeFromCodeCoverage]
    public class GetCatchmentShapesResponseModel
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Attribution { get; set; } = string.Empty;
        /// <summary>A GeoJSON FeatureCollection of block outlines within 200 km of the hospital;
        /// each feature carries code, name, district, state, lat, lng and nearestKm.</summary>
        public System.Text.Json.Nodes.JsonObject? Shapes { get; set; }
    }
}
