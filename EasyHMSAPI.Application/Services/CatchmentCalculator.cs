namespace EasyHMSAPI.Application.Services
{
    /// <summary>A registered patient's home, as recorded.</summary>
    public record CatchmentPatient(string PatientId, string? Sex, string? Pincode, string? Block, string? District, string? State);

    /// <summary>One visit or admission.</summary>
    public record CatchmentEvent(string PatientId, DateTime Date, bool IsAdmission);

    /// <summary>Counts split as male, female, other, not recorded.</summary>
    public class SexCounts
    {
        public int[] Patients { get; } = new int[4];
        public int[] Visits { get; } = new int[4];
        public int[] Admissions { get; } = new int[4];
        public int[] PrevPatients { get; } = new int[4];
        public int[] PrevVisits { get; } = new int[4];
        public int[] PrevAdmissions { get; } = new int[4];
        public int TotalPatients => Patients.Sum();
    }

    public class CatchmentArea
    {
        public string Key { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Block { get; init; }
        public string? District { get; init; }
        public string? State { get; init; }
        public string? Pincode { get; init; }
        /// <summary>The block's LGD code, when its name matched the Local Government Directory.</summary>
        public int? BlockCode { get; init; }
        /// <summary>Km from the hospital to the nearest part of the block's outline (0 when the
        /// hospital is inside it); the same as DistanceKm when there is no outline.</summary>
        public decimal NearestKm { get; set; }
        public bool HasShape { get; set; }
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public decimal DistanceKm { get; set; }
        /// <summary>pincode, block, district: how the position was found.</summary>
        public string PlacedBy { get; set; } = "pincode";
        public SexCounts Counts { get; } = new();
    }

    public class CatchmentBucket
    {
        public DateTime Start { get; init; }
        /// <summary>Patients by distance band: 0-10, 10-25, 25-50, 50-100, 100-160, over 160 km, not placed.</summary>
        public int[] Bands { get; } = new int[7];
        /// <summary>Patients by sex: male, female, other, not recorded.</summary>
        public int[] Sexes { get; } = new int[4];
    }

    public class CatchmentResult
    {
        public List<CatchmentArea> Blocks { get; } = new();
        public List<CatchmentArea> Places { get; } = new();
        public SexCounts Unplaced { get; } = new();
        public List<CatchmentBucket> Series { get; } = new();
        public string SeriesUnit { get; set; } = "week";
    }

    /// <summary>
    /// The catchment map: where the hospital's patients live, by block and by pincode, and how far
    /// that is from the hospital. A recorded block is matched to its LGD code by name within its
    /// district. Each patient is placed by the most exact thing recorded: the pincode (India Post
    /// directory), else the block's official centre (when its outline is loaded), else the middle
    /// of the pincodes of the hospital's other patients in that block (once there are 3), else the
    /// district's centre, else "not placed". A block with an outline sits at its official centre and
    /// carries the distance to its nearest edge; one without sits at the middle of its patients.
    /// Distances are straight lines. Patients are counted once per period, by the sex on their
    /// registration.
    /// </summary>
    public static class CatchmentCalculator
    {
        public static readonly int[] BandEdgesKm = { 10, 25, 50, 100, 160 };
        private const int MinPatientsForBlockCentre = 3;

        public static int SexIndex(string? sex) => SexGroup(sex) switch
        {
            "Male" => 0,
            "Female" => 1,
            "Other" => 2,
            _ => 3,
        };

        private static string? SexGroup(string? sex)
        {
            var s = (sex ?? string.Empty).Trim().ToUpperInvariant();
            return s.StartsWith("M") ? "Male" : s.StartsWith("F") ? "Female" : s.Length > 0 ? "Other" : null;
        }

        public static decimal DistanceKm(decimal lat1, decimal lng1, decimal lat2, decimal lng2)
        {
            const double R = 6371.0088;
            double Rad(decimal d) => (double)d * Math.PI / 180;
            var dLat = Rad(lat2 - lat1);
            var dLng = Rad(lng2 - lng1);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
            return Math.Round((decimal)(2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)))), 1);
        }

        public static int Band(decimal? km)
        {
            if (km == null) return 6;
            for (var i = 0; i < BandEdgesKm.Length; i++) if (km <= BandEdgesKm[i]) return i;
            return 5;
        }

        private static string Clean(string? s) => (s ?? string.Empty).Trim();
        private static string BlockKey(string? state, string? district, string? block) =>
            $"{Clean(state).ToLowerInvariant()}|{Clean(district).ToLowerInvariant()}|{Clean(block).ToLowerInvariant()}";

        private static decimal Median(IEnumerable<decimal> values)
        {
            var v = values.OrderBy(x => x).ToList();
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        /// <param name="registered">Every registration of the hospital (used for block centres too).</param>
        /// <param name="events">Visits and admissions from the start of the previous period to the end of this one.</param>
        public static CatchmentResult Build(
            decimal hospitalLat, decimal hospitalLng,
            IReadOnlyList<CatchmentPatient> registered,
            IReadOnlyList<CatchmentEvent> events,
            DateTime from, DateTime to,
            Func<string?, PincodePlace?>? findPincode = null,
            Func<string?, string?, (decimal Lat, decimal Lng)?>? districtCentre = null,
            Func<string?, string?, string?, LgdBlock?>? findBlock = null,
            Func<int, BlockShape?>? findShape = null)
        {
            findPincode ??= PincodeDirectory.Find;
            districtCentre ??= PincodeDirectory.DistrictCentre;
            findBlock ??= LgdBlockDirectory.Find;
            findShape ??= BlockShapeDirectory.Find;
            from = from.Date; to = to.Date;
            var days = (to - from).Days + 1;
            var prevFrom = from.AddDays(-days);
            var prevTo = from.AddDays(-1);

            var byId = registered.GroupBy(p => p.PatientId.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());

            // Where each registered patient lives: district and state fall back to the pincode's.
            (string Block, string? District, string? State, PincodePlace? Pin, LgdBlock? Lgd, string Key) Home(CatchmentPatient p)
            {
                var pin = findPincode(p.Pincode);
                var district = string.IsNullOrWhiteSpace(p.District) ? pin?.District : Clean(p.District);
                var state = string.IsNullOrWhiteSpace(p.State) ? pin?.State : Clean(p.State);
                if (string.IsNullOrWhiteSpace(p.Block))
                    return ("Block not recorded", district, state, pin, null, BlockKey(state, district, "Block not recorded"));
                // The official block, by name within the district (LGD code); the name as typed otherwise.
                var lgd = findBlock(state, district, p.Block);
                return lgd != null
                    ? (lgd.Name, lgd.District, lgd.State, pin, lgd, "lgd:" + lgd.Code)
                    : (Clean(p.Block), district, state, pin, null, BlockKey(state, district, p.Block));
            }

            // Block centres learnt from the hospital's own registrations with a known pincode.
            var blockCentres = registered
                .Select(p => (Home: Home(p), p))
                .Where(x => x.Home.Block != "Block not recorded" && x.Home.Pin?.Latitude != null && x.Home.Pin.Longitude != null)
                .GroupBy(x => x.Home.Key)
                .Where(g => g.Count() >= MinPatientsForBlockCentre)
                .ToDictionary(g => g.Key, g => (Lat: Median(g.Select(x => x.Home.Pin!.Latitude!.Value)), Lng: Median(g.Select(x => x.Home.Pin!.Longitude!.Value))));

            var result = new CatchmentResult { SeriesUnit = days <= 92 ? "week" : "month" };
            var blocks = new Dictionary<string, CatchmentArea>();
            var places = new Dictionary<string, CatchmentArea>();
            var blockPoints = new Dictionary<string, List<(decimal Lat, decimal Lng)>>();

            // Each active patient's place, worked out once.
            var placeOf = new Dictionary<string, (CatchmentArea? Block, CatchmentArea? Place, decimal? Km, int Sex)>();
            (CatchmentArea? Block, CatchmentArea? Place, decimal? Km, int Sex) Locate(string pid)
            {
                if (placeOf.TryGetValue(pid, out var known)) return known;
                if (!byId.TryGetValue(pid, out var reg)) return placeOf[pid] = (null, null, null, 3);
                var sex = SexIndex(reg.Sex);
                var home = Home(reg);
                var key = home.Key;
                var shape = home.Lgd != null ? findShape(home.Lgd.Code) : null;
                (decimal Lat, decimal Lng)? at = null;
                var by = "pincode";
                if (home.Pin?.Latitude != null && home.Pin.Longitude != null) at = (home.Pin.Latitude.Value, home.Pin.Longitude.Value);
                else if (shape != null) { at = (shape.Latitude, shape.Longitude); by = "block"; }
                else if (home.Block != "Block not recorded" && blockCentres.TryGetValue(key, out var bc)) { at = bc; by = "block"; }
                else if (districtCentre(home.District, home.State) is { } dc) { at = dc; by = "district"; }
                if (at == null) return placeOf[pid] = (null, null, null, sex);

                if (!blocks.TryGetValue(key, out var block))
                {
                    blocks[key] = block = new CatchmentArea { Key = key, Name = home.Block, Block = home.Block, District = home.District, State = home.State, PlacedBy = by, BlockCode = home.Lgd?.Code };
                    blockPoints[key] = new List<(decimal, decimal)>();
                }
                blockPoints[key].Add(at.Value);
                if (by == "pincode" && block.PlacedBy != "pincode") block.PlacedBy = "pincode";

                CatchmentArea? place = null;
                if (home.Pin?.Latitude != null && home.Pin.Longitude != null)
                {
                    var pkey = key + "|" + home.Pin.Pincode;
                    if (!places.TryGetValue(pkey, out place))
                    {
                        places[pkey] = place = new CatchmentArea
                        {
                            Key = pkey, Name = $"{home.Pin.Locality} ({home.Pin.Pincode})", Block = home.Block, District = home.District, State = home.State,
                            Pincode = home.Pin.Pincode, Latitude = home.Pin.Latitude.Value, Longitude = home.Pin.Longitude.Value,
                            DistanceKm = DistanceKm(hospitalLat, hospitalLng, home.Pin.Latitude.Value, home.Pin.Longitude.Value),
                        };
                        place.NearestKm = place.DistanceKm;
                    }
                }
                return placeOf[pid] = (block, place, DistanceKm(hospitalLat, hospitalLng, at.Value.Lat, at.Value.Lng), sex);
            }

            void Count(SexCounts c, int sex, bool current, bool admission, bool firstOfPatient)
            {
                if (current)
                {
                    (admission ? c.Admissions : c.Visits)[sex]++;
                    if (firstOfPatient) c.Patients[sex]++;
                }
                else
                {
                    (admission ? c.PrevAdmissions : c.PrevVisits)[sex]++;
                    if (firstOfPatient) c.PrevPatients[sex]++;
                }
            }

            var seenNow = new HashSet<string>();
            var seenPrev = new HashSet<string>();
            DateTime BucketOf(DateTime d) => result.SeriesUnit == "week" ? d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)) : new DateTime(d.Year, d.Month, 1);
            var buckets = new Dictionary<DateTime, (CatchmentBucket Bucket, HashSet<string> Seen)>();

            foreach (var e in events.OrderBy(e => e.Date))
            {
                var date = e.Date.Date;
                var current = date >= from && date <= to;
                if (!current && (date < prevFrom || date > prevTo)) continue;
                var pid = e.PatientId.Trim().ToLowerInvariant();
                if (pid.Length == 0) continue;
                var (block, place, km, sex) = Locate(pid);
                var first = (current ? seenNow : seenPrev).Add(pid);

                if (block == null) Count(result.Unplaced, sex, current, e.IsAdmission, first);
                else
                {
                    Count(block.Counts, sex, current, e.IsAdmission, first);
                    if (place != null) Count(place.Counts, sex, current, e.IsAdmission, first);
                }

                if (current)
                {
                    var start = BucketOf(date);
                    if (!buckets.TryGetValue(start, out var b)) buckets[start] = b = (new CatchmentBucket { Start = start }, new HashSet<string>());
                    if (b.Seen.Add(pid))
                    {
                        b.Bucket.Bands[block == null ? 6 : Band(km)]++;
                        b.Bucket.Sexes[sex]++;
                    }
                }
            }

            foreach (var (key, block) in blocks)
            {
                // A block with an official outline sits at its official centre and counts as inside
                // a circle as soon as any part of it is; otherwise at the middle of its patients.
                var shape = block.BlockCode is int code ? findShape(code) : null;
                if (shape != null)
                {
                    block.Latitude = shape.Latitude;
                    block.Longitude = shape.Longitude;
                    block.HasShape = true;
                    block.NearestKm = BlockShapeDirectory.NearestKm(shape, hospitalLat, hospitalLng);
                }
                else
                {
                    var pts = blockPoints[key];
                    block.Latitude = Median(pts.Select(p => p.Lat));
                    block.Longitude = Median(pts.Select(p => p.Lng));
                }
                block.DistanceKm = DistanceKm(hospitalLat, hospitalLng, block.Latitude, block.Longitude);
                if (shape == null) block.NearestKm = block.DistanceKm;
            }

            result.Blocks.AddRange(blocks.Values.OrderByDescending(b => b.Counts.TotalPatients).ThenBy(b => b.Name));
            result.Places.AddRange(places.Values.OrderByDescending(p => p.Counts.TotalPatients).ThenBy(p => p.Name));
            // Every bucket of the period, empty ones included, so the chart has no gaps.
            for (var s = BucketOf(from); s <= to; s = result.SeriesUnit == "week" ? s.AddDays(7) : s.AddMonths(1))
                result.Series.Add(buckets.TryGetValue(s, out var b) ? b.Bucket : new CatchmentBucket { Start = s });
            return result;
        }
    }
}
