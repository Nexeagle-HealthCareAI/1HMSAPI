using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Services
{
    public record LgdBlock(int Code, int StateCode, string State, int DistrictCode, string District, string Name);

    /// <summary>
    /// The Local Government Directory's development blocks (Ministry of Panchayati Raj, Government
    /// Open Data Licence India), one row per block with its LGD code, shipped inside this assembly
    /// (~70 KB gzipped). Registrations store the block by name, picked from the same LGD list, so
    /// a name is matched within its state and district, and, where the district has changed
    /// since, by name within the state when that name is unique there.
    /// Rebuilt from lgdirectory.gov.in "All Development Blocks of India" (dump of March 2022).
    /// </summary>
    public static class LgdBlockDirectory
    {
        private const string ResourceName = "EasyHMSAPI.Application.Resources.lgd-blocks.csv.gz";
        private static readonly Lazy<Data> Loaded = new(Load);

        private sealed record Data(
            Dictionary<int, LgdBlock> ByCode,
            Dictionary<string, LgdBlock> ByDistrict,
            Dictionary<string, List<LgdBlock>> ByState);

        public static int Count => Loaded.Value.ByCode.Count;

        public static LgdBlock? ByCode(int code) => Loaded.Value.ByCode.TryGetValue(code, out var b) ? b : null;

        public static LgdBlock? Find(string? state, string? district, string? block)
        {
            if (string.IsNullOrWhiteSpace(block)) return null;
            var d = Loaded.Value;
            if (d.ByDistrict.TryGetValue(Key(state, district, block), out var hit)) return hit;
            return d.ByState.TryGetValue(Key(state, null, block), out var list) && list.Count == 1 ? list[0] : null;
        }

        private static readonly Regex NotLetter = new("[^a-z]", RegexOptions.Compiled);
        private static string Norm(string? s) => NotLetter.Replace((s ?? string.Empty).ToLowerInvariant(), string.Empty);
        private static string Key(string? state, string? district, string block) => $"{Norm(state)}|{Norm(district)}|{Norm(block)}";

        private static Data Load()
        {
            var byCode = new Dictionary<int, LgdBlock>(8000);
            using var stream = typeof(LgdBlockDirectory).Assembly.GetManifestResourceStream(ResourceName);
            if (stream != null)
            {
                using var gz = new GZipStream(stream, CompressionMode.Decompress);
                using var reader = new StreamReader(gz);
                reader.ReadLine();
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    var f = line.Split(',');
                    if (f.Length < 6 || !int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)) continue;
                    int.TryParse(f[1], out var sc);
                    int.TryParse(f[3], out var dc);
                    byCode[code] = new LgdBlock(code, sc, f[2], dc, f[4], f[5]);
                }
            }
            var byDistrict = new Dictionary<string, LgdBlock>();
            foreach (var b in byCode.Values) byDistrict.TryAdd(Key(b.State, b.District, b.Name), b);
            var byState = byCode.Values.GroupBy(b => Key(b.State, null, b.Name)).ToDictionary(g => g.Key, g => g.ToList());
            return new Data(byCode, byDistrict, byState);
        }
    }
}
