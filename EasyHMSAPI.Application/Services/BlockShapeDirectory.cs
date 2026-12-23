using System.IO.Compression;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>A block's outline and official centre. Rings are lists of [lat, lng].</summary>
    public record BlockShape(int Code, string Name, string District, string State, decimal Latitude, decimal Longitude,
        IReadOnlyList<double[][]> Rings, JsonNode Geometry);

    /// <summary>
    /// Development block outlines for the catchment map, keyed by LGD block code, built by
    /// tools/catchment-boundaries (from the LGD block layer on the government's Bharatmaps service,
    /// or from Survey of India villages grouped by LGD block). Shipped inside this assembly as
    /// Resources/block-shapes.geojson.gz; the file's own "attribution" is the credit shown on the
    /// map. Without the file the directory is empty and the map works as in phase 1.
    /// </summary>
    public static class BlockShapeDirectory
    {
        public const string DefaultAttribution = "Block boundaries: Local Government Directory (LGD)";
        private static string? _fileAttribution;

        /// <summary>The credit for the outlines in use, as their file states it.</summary>
        public static string Attribution
        {
            get
            {
                if (TestShapes.Value != null) return DefaultAttribution;
                _ = Embedded.Value; // loading the file sets its credit
                return _fileAttribution ?? DefaultAttribution;
            }
        }
        private const string ResourceName = "EasyHMSAPI.Application.Resources.block-shapes.geojson.gz";
        private static readonly Lazy<Dictionary<int, BlockShape>> Embedded = new(LoadEmbedded);
        private static readonly AsyncLocal<IReadOnlyDictionary<int, BlockShape>?> TestShapes = new();
        private static IReadOnlyDictionary<int, BlockShape> Shapes => TestShapes.Value ?? Embedded.Value;

        public static int Count => Shapes.Count;
        public static BlockShape? Find(int code) => Shapes.TryGetValue(code, out var s) ? s : null;

        /// <summary>For tests: use these outlines in place of the embedded ones until disposed.
        /// Scoped to the calling async flow, so parallel tests do not see each other's.</summary>
        public static IDisposable UseShapes(IReadOnlyDictionary<int, BlockShape> shapes)
        {
            var before = TestShapes.Value;
            TestShapes.Value = shapes;
            return new Restore(() => TestShapes.Value = before);
        }

        private sealed class Restore : IDisposable
        {
            private readonly Action _undo;
            public Restore(Action undo) => _undo = undo;
            public void Dispose() => _undo();
        }

        /// <summary>Blocks any part of which lies within km of the point.</summary>
        public static IEnumerable<BlockShape> Within(decimal lat, decimal lng, decimal km) =>
            Shapes.Values.Where(s => CatchmentCalculator.DistanceKm(lat, lng, s.Latitude, s.Longitude) <= km + 150 && NearestKm(s, lat, lng) <= km);

        private static Dictionary<int, BlockShape> LoadEmbedded()
        {
            using var stream = typeof(BlockShapeDirectory).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null) return new Dictionary<int, BlockShape>();
            using var gz = new GZipStream(stream, CompressionMode.Decompress);
            var shapes = Parse(gz, out var attribution);
            _fileAttribution = attribution;
            return shapes;
        }

        /// <summary>Reads a GeoJSON FeatureCollection whose features carry code, name, district,
        /// state, lat and lng properties and a Polygon or MultiPolygon geometry in [lng, lat].</summary>
        public static Dictionary<int, BlockShape> Parse(Stream geojson) => Parse(geojson, out _);

        public static Dictionary<int, BlockShape> Parse(Stream geojson, out string? attribution)
        {
            var result = new Dictionary<int, BlockShape>();
            var root = JsonNode.Parse(geojson);
            attribution = null;
            try { attribution = root?["attribution"]?.GetValue<string>(); } catch { attribution = null; }
            if (root?["features"] is not JsonArray features) return result;
            foreach (var f in features)
            {
                var p = f?["properties"];
                var g = f?["geometry"];
                if (p == null || g == null) continue;
                int code;
                try { code = p["code"]!.GetValue<int>(); } catch { continue; }
                var polygons = g["type"]?.GetValue<string>() switch
                {
                    "Polygon" => new[] { g["coordinates"]!.AsArray() },
                    "MultiPolygon" => g["coordinates"]!.AsArray().Select(x => x!.AsArray()).ToArray(),
                    _ => Array.Empty<JsonArray>(),
                };
                // Outer rings only: holes are rare in blocks and do not change "how near is it".
                var rings = polygons.Where(poly => poly.Count > 0).Select(poly => poly[0]!.AsArray()
                        .Select(pt => new[] { pt![1]!.GetValue<double>(), pt[0]!.GetValue<double>() }).ToArray())
                    .Where(r => r.Length >= 3).ToList();
                if (rings.Count == 0) continue;
                result[code] = new BlockShape(code,
                    p["name"]?.GetValue<string>() ?? string.Empty, p["district"]?.GetValue<string>() ?? string.Empty, p["state"]?.GetValue<string>() ?? string.Empty,
                    (decimal)(p["lat"]?.GetValue<double>() ?? rings[0].Average(x => x[0])), (decimal)(p["lng"]?.GetValue<double>() ?? rings[0].Average(x => x[1])),
                    rings, g.DeepClone());
            }
            return result;
        }

        /// <summary>Straight-line km from a point to the nearest part of a block; 0 when the point
        /// is inside it. Worked on a flat projection centred on the point, which is well within a
        /// kilometre over the 200 km the map covers.</summary>
        public static decimal NearestKm(BlockShape shape, decimal lat, decimal lng)
        {
            var lat0 = (double)lat;
            var lng0 = (double)lng;
            var kx = 111.320 * Math.Cos(lat0 * Math.PI / 180);
            const double ky = 110.574;
            var best = double.MaxValue;
            foreach (var ring in shape.Rings)
            {
                var inside = false;
                for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                {
                    double xi = (ring[i][1] - lng0) * kx, yi = (ring[i][0] - lat0) * ky;
                    double xj = (ring[j][1] - lng0) * kx, yj = (ring[j][0] - lat0) * ky;
                    if ((yi > 0) != (yj > 0) && 0 < (xj - xi) * (0 - yi) / (yj - yi) + xi) inside = !inside;
                    best = Math.Min(best, SegmentDistance(xi, yi, xj, yj));
                }
                if (inside) return 0m;
            }
            return Math.Round((decimal)best, 1);
        }

        private static double SegmentDistance(double x1, double y1, double x2, double y2)
        {
            var dx = x2 - x1;
            var dy = y2 - y1;
            var len = dx * dx + dy * dy;
            var t = len == 0 ? 0 : Math.Clamp(-(x1 * dx + y1 * dy) / len, 0, 1);
            var px = x1 + t * dx;
            var py = y1 + t * dy;
            return Math.Sqrt(px * px + py * py);
        }
    }
}
