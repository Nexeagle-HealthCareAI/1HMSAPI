using System;
using System.Collections.Generic;
using System.Linq;
using EasyHMSAPI.Application.Services;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    [TestFixture]
    public class HospitalGrowthCalculatorTests
    {
        private static readonly DateTime AsOf = new(2026, 11, 30);

        private static List<DayCount> Series(int days, Func<DateTime, int> count) =>
            Enumerable.Range(0, days).Select(i => AsOf.AddDays(-days + 1 + i)).Select(d => new DayCount(d, count(d))).ToList();

        [Test]
        public void Flat_history_forecasts_the_same_level_and_its_back_test_is_exact()
        {
            var f = HospitalGrowthCalculator.Forecast(Series(400, _ => 10), AsOf, 7);

            Assert.That(f.Total, Is.EqualTo(70));
            Assert.That(f.Low, Is.LessThanOrEqualTo(70));
            Assert.That(f.High, Is.GreaterThanOrEqualTo(70));
            Assert.That(f.BacktestCount, Is.GreaterThanOrEqualTo(3));
            Assert.That(f.LastActual, Is.EqualTo(70));
            Assert.That(f.AverageErrorPercent, Is.EqualTo(0));
            Assert.That(f.TrendEffectPercent, Is.EqualTo(0));
        }

        [Test]
        public void Weekday_pattern_carries_into_tomorrow()
        {
            // Closed on Sundays, 12 a day otherwise. 30 Nov 2026 is a Monday, so tomorrow is a Tuesday.
            var history = Series(200, d => d.DayOfWeek == DayOfWeek.Sunday ? 0 : 12);

            var tomorrow = HospitalGrowthCalculator.Forecast(history, AsOf, 1);
            var sundayFromSaturday = HospitalGrowthCalculator.Forecast(history, AsOf.AddDays(-2), 1);

            Assert.That(tomorrow.Total, Is.EqualTo(12));
            Assert.That(sundayFromSaturday.Total, Is.EqualTo(0));
            Assert.That(tomorrow.WeekdayEffectPercent, Is.GreaterThan(0), "a weekday is busier than the average day");
        }

        [Test]
        public void Rising_visits_show_up_as_a_positive_recent_trend()
        {
            var history = Series(120, d => (d - AsOf.AddDays(-120)).Days / 4 + 5);

            var f = HospitalGrowthCalculator.Forecast(history, AsOf, 7);

            Assert.That(f.TrendEffectPercent, Is.GreaterThan(0));
            Assert.That(f.Total, Is.GreaterThan(f.PriorPeriodTotal * 0.9m));
        }

        [Test]
        public void A_busy_month_every_year_raises_that_month_only_once_there_is_a_year_of_history()
        {
            var twoYears = Series(730, d => d.Month == 12 ? 20 : 10);
            var index = HospitalGrowthCalculator.MonthIndex(twoYears);
            Assert.That(index[12], Is.GreaterThan(1.5m));
            Assert.That(index[6], Is.LessThan(1m));

            Assert.That(HospitalGrowthCalculator.MonthIndex(Series(100, _ => 10)), Is.Empty, "100 days is not a season");
        }

        [Test]
        public void Empty_history_forecasts_zero_without_failing()
        {
            var f = HospitalGrowthCalculator.Forecast(new List<DayCount>(), AsOf, 30);
            Assert.That(f.Total, Is.EqualTo(0));
            Assert.That(f.Daily, Has.Count.EqualTo(30));
            Assert.That(f.BacktestCount, Is.EqualTo(0));
        }

        [Test]
        public void Zero_filled_series_and_period_change()
        {
            var dates = new[] { AsOf.AddDays(-3), AsOf.AddDays(-3).AddHours(5), AsOf };
            var s = HospitalGrowthCalculator.ZeroFilled(dates, AsOf);
            Assert.That(s.Select(d => d.Count), Is.EqualTo(new[] { 2, 0, 0, 1 }));

            var flat = Series(60, _ => 5);
            Assert.That(HospitalGrowthCalculator.ChangePercent(flat, AsOf, 30), Is.EqualTo(0));
            Assert.That(HospitalGrowthCalculator.ChangePercent(Series(20, _ => 5), AsOf, 30), Is.Null);
        }
    }
}
