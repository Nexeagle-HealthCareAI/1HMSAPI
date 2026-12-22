using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests
{
    [TestFixture]
    public class GetGrowthCurveHandlerTests
    {
        // A Tuesday, so weeks and months are part-way through.
        private static readonly DateTime Today = new(2026, 12, 22);
        private static readonly Guid Hospital = Guid.NewGuid();

        /// <summary>Two years of days: busy Mondays, quiet Sundays, slowly growing.</summary>
        private static List<DayCount> Steady(int days = 730)
        {
            var start = Today.AddDays(-days + 1);
            return Enumerable.Range(0, days).Select(i =>
            {
                var d = start.AddDays(i);
                var weekday = d.DayOfWeek switch { DayOfWeek.Monday => 1.4, DayOfWeek.Sunday => 0.5, _ => 1.0 };
                return new DayCount(d, (int)Math.Round(30 * weekday * (1 + i * 0.0005)));
            }).ToList();
        }

        [TestCase(GrowthPeriod.Day, 28, 14)]
        [TestCase(GrowthPeriod.Week, 16, 9)]
        [TestCase(GrowthPeriod.Month, 12, 7)]
        [TestCase(GrowthPeriod.Year, 1, 2)]
        public void Each_grouping_has_complete_periods_then_the_current_one_and_the_forecast(GrowthPeriod period, int history, int ahead)
        {
            var curve = GrowthCurveCalculator.Build(Steady(), Today, period);

            Assert.That(curve.HasForecast, Is.True);
            Assert.That(curve.Points.Count(p => p.Actual != null), Is.EqualTo(history));
            Assert.That(curve.Points.Count(p => p.Forecast != null), Is.EqualTo(ahead));
            var current = curve.Points.Single(p => p.IsCurrent);
            Assert.That(current.Start, Is.EqualTo(GrowthCurveCalculator.StartOf(period, Today)));
            Assert.That(current.SoFar, Is.Not.Null);
            // Periods follow one another without gaps.
            for (var i = 1; i < curve.Points.Count; i++)
                Assert.That(curve.Points[i].Start, Is.EqualTo(curve.Points[i - 1].End.AddDays(1)));
            foreach (var f in curve.Points.Where(p => p.Forecast != null))
                Assert.That(f.Low, Is.LessThanOrEqualTo(f.Forecast).And.Not.Negative, "low");
            foreach (var f in curve.Points.Where(p => p.Forecast != null))
                Assert.That(f.High, Is.GreaterThanOrEqualTo(f.Forecast), "high");
        }

        [Test]
        public void Weeks_start_on_monday_and_the_current_month_counts_what_is_recorded()
        {
            Assert.That(GrowthCurveCalculator.StartOf(GrowthPeriod.Week, Today), Is.EqualTo(new DateTime(2026, 12, 21)));
            Assert.That(GrowthCurveCalculator.StartOf(GrowthPeriod.Week, new DateTime(2026, 12, 27)), Is.EqualTo(new DateTime(2026, 12, 21)));

            var series = Steady();
            var curve = GrowthCurveCalculator.Build(series, Today, GrowthPeriod.Month);
            var current = curve.Points.Single(p => p.IsCurrent);
            var recorded = series.Where(d => d.Date >= new DateTime(2026, 12, 1) && d.Date <= Today.AddDays(-1)).Sum(d => d.Count);
            // The month's expected total is what is already recorded plus the forecast for the days left.
            Assert.That(current.Forecast, Is.GreaterThan(recorded));
            Assert.That(current.Low, Is.GreaterThanOrEqualTo(recorded));
            Assert.That(current.SoFar, Is.EqualTo(recorded + series.Last().Count));
        }

        [Test]
        public void The_range_widens_further_ahead_and_earlier_forecasts_give_the_accuracy()
        {
            var curve = GrowthCurveCalculator.Build(Steady(), Today, GrowthPeriod.Month);
            var future = curve.Points.Where(p => p.Forecast != null && !p.IsCurrent).ToList();
            decimal Width(GrowthCurvePoint p) => (p.High!.Value - p.Low!.Value) / p.Forecast!.Value;
            Assert.That(Width(future.Last()), Is.GreaterThan(Width(future.First())));

            var earlier = curve.Points.Where(p => p.EarlierForecast != null).ToList();
            Assert.That(earlier, Has.Count.EqualTo(6));
            Assert.That(earlier.All(p => p.Actual != null), Is.True);
            Assert.That(curve.BacktestCount, Is.EqualTo(8));
            Assert.That(curve.AverageErrorPercent, Is.Not.Null.And.LessThan(15m));
        }

        [Test]
        public void Names_the_busiest_and_quietest_weekday_and_the_recent_direction()
        {
            var curve = GrowthCurveCalculator.Build(Steady(), Today, GrowthPeriod.Day);
            Assert.That(curve.BusiestWeekday, Is.EqualTo(DayOfWeek.Monday));
            Assert.That(curve.QuietestWeekday, Is.EqualTo(DayOfWeek.Sunday));
            Assert.That(curve.BusiestWeekdayPercent, Is.GreaterThan(20m));
            Assert.That(curve.QuietestWeekdayPercent, Is.LessThan(-30m));

            var months = GrowthCurveCalculator.Build(Steady(), Today, GrowthPeriod.Month);
            Assert.That(months.RecentChangePercent, Is.Not.Null.And.GreaterThan(-5m).And.LessThan(10m));
            Assert.That(months.RecentPeriods, Is.EqualTo(3));
        }

        [Test]
        public void A_new_hospital_shows_what_it_has_and_no_forecast()
        {
            var curve = GrowthCurveCalculator.Build(Steady(20), Today, GrowthPeriod.Week);
            Assert.That(curve.HasForecast, Is.False);
            Assert.That(curve.Points.Single(p => p.IsCurrent).Forecast, Is.Null);
            Assert.That(curve.Points.Count(p => p.Actual != null), Is.EqualTo(2), "only whole weeks since the first record");

            Assert.That(GrowthCurveCalculator.Build(new List<DayCount>(), Today, GrowthPeriod.Month).Points, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Counts_each_measure_from_the_hospitals_own_records()
        {
            using var db = InMemoryDbContextFactory.CreateContext();
            var other = Guid.NewGuid();
            for (var i = 0; i < 400; i++)
            {
                var d = Today.AddDays(-i);
                db.Appointments.Add(Appt(Hospital, d, "COMPLETED"));
                if (i % 2 == 0) db.Appointments.Add(Appt(Hospital, d, AppConstants.AppointmentStatus_Cancelled));
                db.Appointments.Add(Appt(other, d, "COMPLETED"));
                db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = Hospital, PatientId = $"P{i}", RegisteredAt = d.AddHours(11) });
                db.BillingPayment.Add(Pay(d, 1000m, BillingConstants.PaymentType.Payment));
                if (i % 10 == 0) db.BillingPayment.Add(Pay(d, 200m, BillingConstants.PaymentType.Refund));
                if (i % 3 == 0) db.Admission.Add(new Admission { AdmissionId = Guid.NewGuid(), HospitalId = Hospital, PatientId = $"P{i}", AdmissionNo = $"A{i}", AdmittedAt = d.AddHours(9), PayerType = "CASH", StatusCode = "ADMITTED" });
            }
            db.Admission.Add(new Admission { AdmissionId = Guid.NewGuid(), HospitalId = Hospital, PatientId = "X", AdmissionNo = "AX", AdmittedAt = Today.AddDays(-30), PayerType = "CASH", StatusCode = IpdConstants.AdmissionStatus.Cancelled });
            db.Admission.Add(new Admission { AdmissionId = Guid.NewGuid(), HospitalId = Hospital, PatientId = "Y", AdmissionNo = "AY", AdmittedAt = Today.AddDays(5), PayerType = "CASH", StatusCode = IpdConstants.AdmissionStatus.PreAdmit });
            await db.SaveChangesAsync();
            var handler = new GetGrowthCurveHandler(db);

            async Task<decimal?> LastMonth(string measure)
            {
                var r = await handler.Handle(new GetGrowthCurveRequestModel { HospitalId = Hospital, Measure = measure, Period = "month", Today = Today }, CancellationToken.None);
                Assert.That(r.Success, Is.True, r.Message);
                Assert.That(r.Data!.HasForecast, Is.True, measure);
                return r.Data.LastCompleteValue;
            }

            Assert.That(await LastMonth("visits"), Is.EqualTo(30), "November, cancelled and other hospitals left out");
            Assert.That(await LastMonth("patients"), Is.EqualTo(30));
            Assert.That(await LastMonth("admissions"), Is.EqualTo(10));
            Assert.That(await LastMonth("revenue"), Is.EqualTo(30 * 1000m - 3 * 200m));

            var revenue = await handler.Handle(new GetGrowthCurveRequestModel { HospitalId = Hospital, Measure = "revenue", Period = "week", Today = Today }, CancellationToken.None);
            Assert.That(revenue.Data!.Unit, Is.EqualTo("rupees"));
            Assert.That(revenue.Data.Period, Is.EqualTo("week"));

            var bad = await handler.Handle(new GetGrowthCurveRequestModel { HospitalId = Hospital, Measure = "beds", Period = "month" }, CancellationToken.None);
            Assert.That(bad.Success, Is.False);
            Assert.That(bad.Message, Does.StartWith("Measure must"));
        }

        private static Appointment Appt(Guid hospital, DateTime date, string status) => new()
        {
            ApptId = Guid.NewGuid(), HospitalId = hospital, DoctorId = Guid.NewGuid(), PatientId = "P",
            ApptDate = date, StartAt = date.AddHours(10), EndAt = date.AddHours(10.25), CurrentStatusCode = status,
            LastStatusCodeAt = date, CreatedAt = date,
        };

        private static BillingPayment Pay(DateTime date, decimal amount, string type) => new()
        {
            PaymentId = Guid.NewGuid(), HospitalId = Hospital, EncounterId = Guid.NewGuid(), PaymentType = type, PaymentMode = "CASH",
            Amount = amount, PaidAt = date.AddHours(12), CreatedAt = date, UpdatedAt = date,
        };
    }
}
