namespace EasyHMSAPI.Application.Services
{
    public enum GrowthPeriod { Day, Week, Month, Year }

    /// <summary>One period on the growth curve: what happened, or what is expected, with its likely range.</summary>
    public record GrowthCurvePoint(
        DateTime Start,
        DateTime End,
        decimal? Actual,
        decimal? Forecast,
        decimal? Low,
        decimal? High,
        decimal? EarlierForecast,
        bool IsCurrent,
        decimal? SoFar);

    public record GrowthCurve(
        GrowthPeriod Period,
        List<GrowthCurvePoint> Points,
        bool HasForecast,
        decimal? LastCompleteValue,
        decimal? PreviousCompleteValue,
        decimal? LastChangePercent,
        decimal? RecentChangePercent,
        int RecentPeriods,
        decimal? AverageErrorPercent,
        int BacktestCount,
        decimal TrendPercent,
        DayOfWeek? BusiestWeekday,
        decimal? BusiestWeekdayPercent,
        DayOfWeek? QuietestWeekday,
        decimal? QuietestWeekdayPercent,
        int? HighestMonth,
        decimal? HighestMonthPercent,
        int? LowestMonth,
        decimal? LowestMonthPercent,
        int CompletePeriods);

    /// <summary>
    /// The Admin Dashboard growth curve: a measure by day, week, month or year, followed by its
    /// forecast. The forecast is <see cref="HospitalGrowthCalculator.ForecastDaily"/> (recent level x
    /// weekday pattern x month of year x recent trend), added up per period, so the dashboard and
    /// the Growth board never disagree. Each of the last complete periods is forecast again as if
    /// from the day before it began; those "earlier forecasts" give the accuracy and, from how far
    /// they missed, the likely range, which widens with the square root of how far ahead it looks.
    /// Plain arithmetic on the hospital's own records; no language model is involved.
    /// </summary>
    public static class GrowthCurveCalculator
    {
        private const int MinNonZeroDaysForForecast = 28;
        private const int Backtests = 8;
        private const int EarlierShown = 6;

        public static int HistoryCount(GrowthPeriod p) => p switch
        {
            GrowthPeriod.Day => 28,
            GrowthPeriod.Week => 16,
            GrowthPeriod.Month => 12,
            _ => 6,
        };

        /// <summary>Future periods after the current one.</summary>
        public static int AheadCount(GrowthPeriod p) => p switch
        {
            GrowthPeriod.Day => 13,
            GrowthPeriod.Week => 8,
            GrowthPeriod.Month => 6,
            _ => 1,
        };

        public static DateTime StartOf(GrowthPeriod p, DateTime d) => p switch
        {
            GrowthPeriod.Day => d.Date,
            GrowthPeriod.Week => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
            GrowthPeriod.Month => new DateTime(d.Year, d.Month, 1),
            _ => new DateTime(d.Year, 1, 1),
        };

        public static DateTime NextStart(GrowthPeriod p, DateTime start) => p switch
        {
            GrowthPeriod.Day => start.AddDays(1),
            GrowthPeriod.Week => start.AddDays(7),
            GrowthPeriod.Month => start.AddMonths(1),
            _ => start.AddYears(1),
        };

        private static DateTime PrevStart(GrowthPeriod p, DateTime start) => p switch
        {
            GrowthPeriod.Day => start.AddDays(-1),
            GrowthPeriod.Week => start.AddDays(-7),
            GrowthPeriod.Month => start.AddMonths(-1),
            _ => start.AddYears(-1),
        };

        /// <param name="series">Zero-filled daily totals, in date order, up to and including today.</param>
        /// <param name="today">The hospital's today; its total so far is shown but not used to forecast.</param>
        public static GrowthCurve Build(IReadOnlyList<DayCount> series, DateTime today, GrowthPeriod period)
        {
            today = today.Date;
            var yesterday = today.AddDays(-1);
            var byDate = series.ToDictionary(d => d.Date.Date, d => (decimal)d.Count);
            decimal Sum(DateTime from, DateTime to)
            {
                decimal s = 0;
                for (var d = from; d <= to; d = d.AddDays(1)) if (byDate.TryGetValue(d, out var v)) s += v;
                return s;
            }
            var firstDate = series.Count > 0 ? series[0].Date.Date : today;
            var known = series.Where(d => d.Date <= yesterday).ToList();

            // Complete periods: whole periods from the first day of records to yesterday.
            var current = StartOf(period, today);
            var complete = new List<DateTime>();
            for (var s = PrevStart(period, current); s >= firstDate && complete.Count < HistoryCount(period); s = PrevStart(period, s))
                complete.Insert(0, s);

            // Earlier forecasts: each recent complete period forecast from the day before it began.
            var backtests = new List<(DateTime Start, decimal Forecast, decimal Actual)>();
            for (var k = complete.Count - 1; k >= 0 && backtests.Count < Backtests; k--)
            {
                var start = complete[k];
                var end = NextStart(period, start).AddDays(-1);
                var origin = start.AddDays(-1);
                var before = known.Where(d => d.Date <= origin).ToList();
                if (before.Count(d => d.Count > 0) < MinNonZeroDaysForForecast) break;
                var days = (end - origin).Days;
                var f = HospitalGrowthCalculator.ForecastDaily(before, origin, days, out _, out _, out _).Sum(d => (decimal)d.Count);
                backtests.Add((start, f, Sum(start, end)));
            }
            var scored = backtests.Where(b => b.Actual > 0).ToList();
            decimal? avgErr = scored.Count > 0 ? Math.Round(scored.Average(b => Math.Abs(b.Forecast - b.Actual) * 100m / b.Actual), 1) : null;
            var ratios = scored.Where(b => b.Forecast > 0).Select(b => b.Actual / b.Forecast).OrderBy(r => r).ToList();
            decimal lowRatio, highRatio;
            if (ratios.Count >= 3)
            {
                lowRatio = Math.Min(1m, Quantile(ratios, 0.1m));
                highRatio = Math.Max(1m, Quantile(ratios, 0.9m));
            }
            else
            {
                var spread = Math.Max(10m, avgErr ?? 20m) / 100m;
                lowRatio = 1 - spread;
                highRatio = 1 + spread;
            }
            var earlier = backtests.Take(EarlierShown).ToDictionary(b => b.Start, b => b.Forecast);

            var points = complete.Select(s => new GrowthCurvePoint(s, NextStart(period, s).AddDays(-1), Sum(s, NextStart(period, s).AddDays(-1)),
                null, null, null, earlier.TryGetValue(s, out var e) ? e : null, false, null)).ToList();

            // The forecast: the current period and those after it, from yesterday's records.
            var canForecast = known.Count(d => d.Count > 0) >= MinNonZeroDaysForForecast;
            decimal trend = 1m;
            if (canForecast)
            {
                var starts = new List<DateTime> { current };
                for (var i = 0; i < AheadCount(period); i++) starts.Add(NextStart(period, starts[^1]));
                var lastEnd = NextStart(period, starts[^1]).AddDays(-1);
                var daily = HospitalGrowthCalculator.ForecastDaily(known, yesterday, (lastEnd - yesterday).Days, out _, out _, out trend)
                    .ToDictionary(d => d.Date, d => (decimal)d.Count);
                for (var h = 0; h < starts.Count; h++)
                {
                    var s = starts[h];
                    var end = NextStart(period, s).AddDays(-1);
                    decimal ahead = 0;
                    for (var d = s < today ? today : s; d <= end; d = d.AddDays(1)) if (daily.TryGetValue(d, out var v)) ahead += v;
                    var recorded = s < today ? Sum(s, yesterday) : 0m;
                    var widen = (decimal)Math.Sqrt(h + 1);
                    var lo = Math.Max(0m, 1 - (1 - lowRatio) * widen);
                    var hi = 1 + (highRatio - 1) * widen;
                    points.Add(new GrowthCurvePoint(s, end, null,
                        Math.Round(recorded + ahead),
                        Math.Floor(recorded + ahead * lo),
                        Math.Ceiling(recorded + ahead * hi),
                        null, h == 0, h == 0 ? Sum(s, today) : null));
                }
            }
            else
            {
                points.Add(new GrowthCurvePoint(current, NextStart(period, current).AddDays(-1), null, null, null, null, null, true, Sum(current, today)));
            }

            decimal? last = complete.Count > 0 ? points[complete.Count - 1].Actual : null;
            decimal? prev = complete.Count > 1 ? points[complete.Count - 2].Actual : null;
            var recentN = period == GrowthPeriod.Year ? 1 : 3;
            decimal? recent = null;
            if (complete.Count >= recentN * 2)
            {
                var now = points.Skip(complete.Count - recentN).Take(recentN).Sum(p => p.Actual ?? 0);
                var before = points.Skip(complete.Count - 2 * recentN).Take(recentN).Sum(p => p.Actual ?? 0);
                if (before > 0) recent = Math.Round((now - before) * 100m / before, 1);
            }

            // Weekday pattern over the last year, and month of year once there is close to a year.
            var year = known.Where(d => d.Date > yesterday.AddDays(-365)).ToList();
            DayOfWeek? busy = null, quiet = null; decimal? busyPct = null, quietPct = null;
            var mean = year.Count > 0 ? (decimal)year.Average(d => d.Count) : 0m;
            if (year.Count >= 28 && mean > 0)
            {
                var shape = year.GroupBy(d => d.Date.DayOfWeek).Select(g => (Day: g.Key, Pct: Math.Round(((decimal)g.Average(d => d.Count) / mean - 1) * 100m))).OrderByDescending(x => x.Pct).ToList();
                (busy, busyPct) = (shape[0].Day, shape[0].Pct);
                (quiet, quietPct) = (shape[^1].Day, shape[^1].Pct);
            }
            var months = HospitalGrowthCalculator.MonthIndex(known);
            int? high = null, low = null; decimal? highPct = null, lowPct = null;
            if (months.Count >= 6)
            {
                var ordered = months.OrderByDescending(kv => kv.Value).ToList();
                (high, highPct) = (ordered[0].Key, Math.Round((ordered[0].Value - 1) * 100m));
                (low, lowPct) = (ordered[^1].Key, Math.Round((ordered[^1].Value - 1) * 100m));
            }

            return new GrowthCurve(period, points, canForecast, last, prev,
                last != null && prev is > 0 ? Math.Round((last.Value - prev.Value) * 100m / prev.Value, 1) : null,
                recent, recentN, avgErr, scored.Count, Math.Round((trend - 1m) * 100m, 1),
                busy, busyPct, quiet, quietPct, high, highPct, low, lowPct, complete.Count);
        }

        private static decimal Quantile(IReadOnlyList<decimal> sorted, decimal q)
        {
            var pos = q * (sorted.Count - 1);
            var i = (int)Math.Floor(pos);
            var j = Math.Min(sorted.Count - 1, i + 1);
            return sorted[i] + (sorted[j] - sorted[i]) * (pos - i);
        }
    }
}
