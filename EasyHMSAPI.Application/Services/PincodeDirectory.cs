using System.IO.Compression;
using System.Globalization;

namespace EasyHMSAPI.Application.Services
{
    public record PincodePlace(string Pincode, string District, string State, string Locality, decimal? Latitude, decimal? Longitude);

    /// <summary>
    /// India Post's pincode directory (data.gov.in, all-India pincode list), boiled down to one row
    /// per pincode: district, state, the head or sub post office's locality, and the median
    /// position of its offices. Shipped inside this assembly (~300 KB gzipped) so growth analytics
    /// can place and group patients by pincode without calling out to a map service.
    /// Rebuilt from 1HMS-NLP-Router/location_API/location_brain/pincodes_gov.csv.
    /// </summary>
    public static class PincodeDirectory
    {
        private const string ResourceName = "EasyHMSAPI.Application.Resources.pincodes.csv.gz";
        private static readonly Lazy<Dictionary<string, PincodePlace>> Places = new(Load);

        public static PincodePlace? Find(string? pincode)
        {
            var p = pincode?.Trim();
            return p is { Length: 6 } && Places.Value.TryGetValue(p, out var place) ? place : null;
        }

        public static int Count => Places.Value.Count;

        private static readonly Lazy<Dictionary<string, (decimal Lat, decimal Lng)>> DistrictCentres = new(() =>
            Places.Value.Values
                .Where(p => p.Latitude != null && p.Longitude != null && !string.IsNullOrWhiteSpace(p.District))
                .GroupBy(p => DistrictKey(p.District, p.State))
                .ToDictionary(g => g.Key, g => (Median(g.Select(p => p.Latitude!.Value)), Median(g.Select(p => p.Longitude!.Value)))));

        /// <summary>The middle of a district's post offices (median position), for patients with a
        /// district but no usable pincode. State may be empty; the first district of that name wins.</summary>
        public static (decimal Lat, decimal Lng)? DistrictCentre(string? district, string? state)
        {
            if (string.IsNullOrWhiteSpace(district)) return null;
            if (DistrictCentres.Value.TryGetValue(DistrictKey(district, state), out var c)) return c;
            var prefix = district.Trim().ToLowerInvariant() + "|";
            foreach (var kv in DistrictCentres.Value) if (kv.Key.StartsWith(prefix, StringComparison.Ordinal)) return kv.Value;
            return null;
        }

        private static string DistrictKey(string? district, string? state) =>
            $"{(district ?? string.Empty).Trim().ToLowerInvariant()}|{(state ?? string.Empty).Trim().ToLowerInvariant()}";

        private static decimal Median(IEnumerable<decimal> values)
        {
            var v = values.OrderBy(x => x).ToList();
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        private static Dictionary<string, PincodePlace> Load()
        {
            var result = new Dictionary<string, PincodePlace>(20000);
            using var stream = typeof(PincodeDirectory).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null) return result;
            using var gz = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            reader.ReadLine(); // header
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var f = SplitCsv(line);
                if (f.Count < 6 || f[0].Length != 6) continue;
                decimal? Num(string s) => decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
                result[f[0]] = new PincodePlace(f[0], f[1], f[2], f[3], Num(f[4]), Num(f[5]));
            }
            return result;
        }

        private static List<string> SplitCsv(string line)
        {
            var fields = new List<string>();
            var sb = new System.Text.StringBuilder();
            var quoted = false;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else sb.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            fields.Add(sb.ToString());
            return fields;
        }
    }
}
