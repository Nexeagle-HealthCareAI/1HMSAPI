namespace EasyHMSAPI.Application.Services
{
    public record DayCount(DateTime Date, int Count);

    /// <summary>A forecast for one horizon (1, 7 or 30 days), with what moved it and how close
    /// the same forecast came when it was made in the past.</summary>
    public record HorizonForecast(
        int Days,
        decimal Total,
        decimal Low,
        decimal High,
        List<DayCount> Daily,
        decimal WeekdayEffectPercent,
        decimal SeasonEffectPercent,
        decimal TrendEffectPercent,
        decimal PriorPeriodTotal,
        decimal? LastForecast,
        decimal? LastActual,
        decimal? LastErrorPercent,
        decimal? AverageErrorPercent,
        int BacktestCount);

    /// <summary>
    /// Pure forecast maths for the Hospital growth board. Same three factors as
    /// <see cref="PatientVolumeTrendCalculator"/> (weekday pattern x month of year x recent trend),
    /// but every calculation takes an "as of" date, so the forecast can be re-run as if it were made
    /// on past dates and compared with what really happened. That back-test gives the likely range
    /// and the "last forecast vs actual" line shown beside every number.
    /// </summary>
    public static class HospitalGrowthCalculator
    {
        private const int WeekdayWindowDays = 365;
        private const int MinDaysPerMonthForSeason = 20;
        private const int MinHistoryDaysForSeason = 300;
        private const int BacktestOrigins = 8;
        private const int MinHistoryForForecast = 28;

        /// <summary>History must be zero-filled, one row per day, in date order.</summary>
        public static HorizonForecast Forecast(IReadOnlyList<DayCount> history, DateTime asOf, int days)
        {
            var known = history.Where(d => d.Date <= asOf.Date).ToList();
            var daily = ForecastDaily(known, asOf.Date, days, out var weekdayEffect, out var seasonEffect, out var trend);
            var total = daily.Sum(d => d.Count);

            var prior = known.Where(d => d.Date > asOf.Date.AddDays(-days)).Sum(d => d.Count);

            // Back-test: the same forecast made `days`, 2*`days`, … days ago, against what followed.
            var errors = new List<(decimal Forecast, decimal Actual, decimal ErrorPercent)>();
            for (var k = 1; k <= BacktestOrigins; k++)
            {
                var origin = asOf.Date.AddDays(-days * k);
                var before = known.Where(d => d.Date <= origin).ToList();
                if (before.Count(d => d.Count > 0) < MinHistoryForForecast) break;
                var f = ForecastDaily(before, origin, days, out _, out _, out _).Sum(d => d.Count);
                var a = known.Where(d => d.Date > origin && d.Date <= origin.AddDays(days)).Sum(d => d.Count);
                if (a <= 0) continue;
                errors.Add((f, a, (f - a) * 100m / a));
            }

            decimal low, high;
            decimal? avgErr = errors.Count > 0 ? Math.Round(errors.Average(e => Math.Abs(e.ErrorPercent)), 1) : null;
            var ratios = errors.Where(e => e.Forecast > 0).Select(e => e.Actual / e.Forecast).OrderBy(r => r).ToList();
            if (ratios.Count >= 3)
            {
                // The range is what past forecasts actually turned out to be: the 10th to 90th
                // percentile of actual ÷ forecast, applied to today's forecast. A forecast that has
                // often been far off gets a wide range, however steady the recent days look.
                low = total * Quantile(ratios, 0.1m);
                high = total * Quantile(ratios, 0.9m);
            }
            else
            {
                var spread = Math.Max(10m, avgErr ?? 20m) / 100m;
                low = total * (1 - spread);
                high = total * (1 + spread);
            }
            low = Math.Min(low, total);
            high = Math.Max(high, total);

            var last = errors.Count > 0 ? errors[0] : default;
            return new HorizonForecast(
                Days: days,
                Total: total,
                Low: Math.Max(0, Math.Floor(low)),
                High: Math.Ceiling(high),
                Daily: daily,
                WeekdayEffectPercent: Math.Round(weekdayEffect * 100m, 1),
                SeasonEffectPercent: Math.Round(seasonEffect * 100m, 1),
                TrendEffectPercent: Math.Round((trend - 1m) * 100m, 1),
                PriorPeriodTotal: prior,
                LastForecast: errors.Count > 0 ? last.Forecast : null,
                LastActual: errors.Count > 0 ? last.Actual : null,
                LastErrorPercent: errors.Count > 0 ? Math.Round(last.ErrorPercent, 1) : null,
                AverageErrorPercent: avgErr,
                BacktestCount: errors.Count);
        }

        private static decimal Quantile(IReadOnlyList<decimal> sorted, decimal q)
        {
            var pos = q * (sorted.Count - 1);
            var i = (int)Math.Floor(pos);
            var j = Math.Min(sorted.Count - 1, i + 1);
            return sorted[i] + (sorted[j] - sorted[i]) * (pos - i);
        }

        public static List<DayCount> ForecastDaily(IReadOnlyList<DayCount> known, DateTime asOf, int days,
            out decimal weekdayEffect, out decimal seasonEffect, out decimal trend)
        {
            weekdayEffect = 0; seasonEffect = 0; trend = 1;
            var result = new List<DayCount>();
            if (known.Count == 0)
            {
                for (var i = 1; i <= days; i++) result.Add(new DayCount(asOf.AddDays(i), 0));
                return result;
            }

            // Level: the last four weeks. Shape: how each weekday and each month compare with their
            // own longer history. Taking the level from a whole year would lag a growing hospital.
            var window = known.Where(d => d.Date > asOf.AddDays(-WeekdayWindowDays)).ToList();
            if (window.Count == 0) window = known.ToList();
            var windowMean = (decimal)window.Average(d => d.Count);
            var weekdayShape = window.GroupBy(d => d.Date.DayOfWeek)
                .ToDictionary(g => g.Key, g => windowMean > 0 ? (decimal)g.Average(d => d.Count) / windowMean : 1m);

            var level = Mean(known, asOf, 28);
            var levelDays = known.Where(d => d.Date > asOf.AddDays(-28) && d.Date <= asOf).ToList();
            // The last four weeks carry their own weekday mix; remove it so the level is a plain average day.
            var levelShape = levelDays.Count > 0 ? levelDays.Average(d => weekdayShape.TryGetValue(d.Date.DayOfWeek, out var w) ? w : 1m) : 1m;
            if (levelShape > 0) level /= levelShape;

            var monthIndex = MonthIndex(known);
            var levelSeason = levelDays.Count > 0 ? levelDays.Average(d => monthIndex.TryGetValue(d.Date.Month, out var m) ? m : 1m) : 1m;
            if (levelSeason <= 0) levelSeason = 1m;

            var recent14 = Mean(known, asOf, 14);
            var recent56 = Mean(known, asOf, 56);
            trend = recent56 > 0 ? Clamp(recent14 / recent56, 0.7m, 1.3m) : 1m;

            decimal weekdaySum = 0, seasonSum = 0;
            for (var i = 1; i <= days; i++)
            {
                var date = asOf.AddDays(i);
                var shape = weekdayShape.TryGetValue(date.DayOfWeek, out var w) ? w : 1m;
                var season = Clamp((monthIndex.TryGetValue(date.Month, out var mi) ? mi : 1m) / levelSeason, 0.7m, 1.3m);
                weekdaySum += shape;
                seasonSum += season;
                result.Add(new DayCount(date, (int)Math.Round(level * shape * season * trend)));
            }
            weekdayEffect = weekdaySum / days - 1m;
            seasonEffect = seasonSum / days - 1m;
            return result;
        }

        /// <summary>Busy-ness of each calendar month against the series' own average day, from all
        /// years. Empty until there is close to a year of history: one season is not a pattern.</summary>
        public static Dictionary<int, decimal> MonthIndex(IReadOnlyList<DayCount> series)
        {
            var index = new Dictionary<int, decimal>();
            if (series.Count < MinHistoryDaysForSeason) return index;
            var overall = (decimal)series.Average(d => d.Count);
            if (overall <= 0) return index;
            foreach (var g in series.GroupBy(d => d.Date.Month))
            {
                if (g.Count() < MinDaysPerMonthForSeason) continue;
                index[g.Key] = Clamp((decimal)g.Average(d => d.Count) / overall, 0.5m, 2m);
            }
            return index;
        }

        /// <summary>Change of the last `days` against the `days` before them, in percent; null when
        /// there was nothing before.</summary>
        public static decimal? ChangePercent(IReadOnlyList<DayCount> series, DateTime asOf, int days)
        {
            var now = series.Where(d => d.Date > asOf.AddDays(-days) && d.Date <= asOf).Sum(d => d.Count);
            var before = series.Where(d => d.Date > asOf.AddDays(-2 * days) && d.Date <= asOf.AddDays(-days)).Sum(d => d.Count);
            if (before == 0) return null;
            return Math.Round((now - before) * 100m / before, 1);
        }

        /// <summary>Turns dated events into a zero-filled daily series from the first event to asOf.</summary>
        public static List<DayCount> ZeroFilled(IEnumerable<DateTime> dates, DateTime asOf)
        {
            var counts = dates.GroupBy(d => d.Date).ToDictionary(g => g.Key, g => g.Count());
            if (counts.Count == 0) return new List<DayCount>();
            var start = counts.Keys.Min();
            var end = asOf.Date;
            if (start > end) return new List<DayCount>();
            return Enumerable.Range(0, (end - start).Days + 1)
                .Select(i => start.AddDays(i))
                .Select(d => new DayCount(d, counts.TryGetValue(d, out var c) ? c : 0))
                .ToList();
        }

        private static decimal Mean(IReadOnlyList<DayCount> known, DateTime asOf, int days)
        {
            var slice = known.Where(d => d.Date > asOf.AddDays(-days) && d.Date <= asOf).ToList();
            return slice.Count == 0 ? 0m : (decimal)slice.Average(d => d.Count);
        }

        private static decimal Clamp(decimal v, decimal min, decimal max) => v < min ? min : v > max ? max : v;
    }
}
