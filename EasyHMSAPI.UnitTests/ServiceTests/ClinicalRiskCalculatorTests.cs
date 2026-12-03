using System;
using System.Collections.Generic;
using System.Linq;
using EasyHMSAPI.Application.Services;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    [TestFixture]
    public class ClinicalRiskCalculatorTests
    {
        private static readonly DateTime Now = new(2026, 12, 2, 14, 0, 0);

        private static ClinicalObservation Obs(double hoursAgo, int rr = 16, decimal spo2 = 98, bool o2 = false, int sbp = 124, int hr = 80, string? c = null, decimal temp = 37) =>
            new(Now.AddHours(-hoursAgo), rr, spo2, o2, sbp, hr, c, temp, "NEWS2 chart");

        [Test]
        public void Normal_vitals_score_zero_and_low()
        {
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1) }, Array.Empty<ClinicalLabValue>(), 40, Now);
            Assert.That(r.News2, Is.EqualTo(0));
            Assert.That(r.Total, Is.EqualTo(0));
            Assert.That(r.Band, Is.EqualTo(ClinicalRiskCalculator.Low));
            Assert.That(r.Points, Is.Empty);
            Assert.That(r.Protocol, Does.StartWith("Routine monitoring"));
        }

        [Test]
        public void Every_point_traces_to_a_sign_and_the_sum_is_the_score()
        {
            var obs = new[] { Obs(12), Obs(1, rr: 26, spo2: 91, o2: true, hr: 104, temp: 38.1m) };
            var labs = new[] { new ClinicalLabValue(Now.AddHours(-3), "lactate", 2.8m), new ClinicalLabValue(Now.AddHours(-8), "wbc", 16.2m) };

            var r = ClinicalRiskCalculator.Assess(obs, labs, 68, Now);

            // NEWS2: RR 26 = 3, SpO2 91 = 3, oxygen = 2, pulse 104 = 1, temp 38.1 = 1 → 10.
            Assert.That(r.News2, Is.EqualTo(10));
            Assert.That(r.News2RiseIn12h, Is.EqualTo(10));
            Assert.That(r.Points.Select(p => p.Label), Does.Contain("NEWS2 rising fast").And.Contain("Lactate raised").And.Contain("White cell count abnormal").And.Contain("Age 65 or over"));
            Assert.That(r.Points.Sum(p => p.Points), Is.EqualTo(r.Total));
            Assert.That(r.Total, Is.EqualTo(10 + 2 + 2 + 1 + 1));
            Assert.That(r.Band, Is.EqualTo(ClinicalRiskCalculator.High));
            Assert.That(r.Protocol, Does.StartWith("Emergency assessment"));
            Assert.That(r.SepsisFlag, Is.True, "lactate 2.8 with fever");
        }

        [Test]
        public void Extra_points_can_warn_before_NEWS2_does()
        {
            // NEWS2 3 (pulse 118 = 2, temp 38.4 = 1), but lactate 4.1 adds 3 → 6: medium.
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1, hr: 118, temp: 38.4m) }, new[] { new ClinicalLabValue(Now.AddHours(-2), "lactate", 4.1m) }, 54, Now);
            Assert.That(r.News2, Is.EqualTo(3));
            Assert.That(r.Total, Is.EqualTo(6));
            Assert.That(r.Band, Is.EqualTo(ClinicalRiskCalculator.Medium));
            Assert.That(r.Protocol, Does.StartWith("Tell the nurse"), "the protocol follows NEWS2 alone");
        }

        [Test]
        public void One_red_sign_is_low_medium_with_an_urgent_review()
        {
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1, c: "CONFUSION") }, Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(r.News2, Is.EqualTo(3));
            Assert.That(r.Band, Is.EqualTo(ClinicalRiskCalculator.LowMedium));
            Assert.That(r.Protocol, Does.StartWith("Urgent ward-based review"));
        }

        [Test]
        public void Stale_or_missing_data_is_said_out_loud()
        {
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(9, rr: 24, hr: 112) }, Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(r.Missing, Has.Some.StartsWith("No observations for 9 h"));

            var none = ClinicalRiskCalculator.Assess(Array.Empty<ClinicalObservation>(), Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(none.Missing, Has.Some.EqualTo("No observations recorded"));
            Assert.That(none.Stale, Is.True, "no observations is not the same as well");
            Assert.That(none.Band, Is.EqualTo(ClinicalRiskCalculator.Low));
        }

        [Test]
        public void Impossible_readings_are_ignored_and_reported()
        {
            // RR 99 and 54.4 °C cannot happen; only SpO2 93 (2 points) counts.
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1, rr: 99, spo2: 93, temp: 54.4m) }, Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(r.News2, Is.EqualTo(2));
            Assert.That(r.Points.Select(p => p.Label), Is.EqualTo(new[] { "Oxygen saturation" }));
            Assert.That(r.Missing, Has.Some.StartsWith("Ignored breathing rate 99").And.Some.StartsWith("Ignored temperature 54.4"));
        }

        [Test]
        public void A_Fahrenheit_temperature_is_converted()
        {
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1, temp: 102.2m) }, Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(r.Latest!.TemperatureC, Is.EqualTo(39.0m));
            Assert.That(r.Points.Single().Label, Is.EqualTo("Temperature"));
        }

        [Test]
        public void Day_old_observations_make_the_score_stale()
        {
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(24 * 150, rr: 26, spo2: 91) }, Array.Empty<ClinicalLabValue>(), 30, Now);
            Assert.That(r.Stale, Is.True);
            Assert.That(r.Missing, Has.Some.StartsWith("No observations for 150 days"));
            Assert.That(ClinicalRiskCalculator.Assess(new[] { Obs(5) }, Array.Empty<ClinicalLabValue>(), 30, Now).Stale, Is.False);
        }

        [Test]
        public void Creatinine_rise_of_0_3_in_48h_adds_a_point()
        {
            var labs = new[] { new ClinicalLabValue(Now.AddHours(-40), "creatinine", 1.0m), new ClinicalLabValue(Now.AddHours(-2), "creatinine", 1.4m) };
            var r = ClinicalRiskCalculator.Assess(new[] { Obs(1) }, labs, 30, Now);
            Assert.That(r.Points.Single().Label, Is.EqualTo("Creatinine rising"));
        }

        [TestCase(0.5, false, 0, 0, "Low")]
        [TestCase(5, true, 1, 8, "Medium")]
        [TestCase(15, true, 6, 14, "High")]
        public void Lace_index(double days, bool emergency, int prior, int expected, string band)
        {
            var l = ClinicalRiskCalculator.Lace(days, emergency, prior);
            Assert.That(l.Total, Is.EqualTo(expected));
            Assert.That(l.Band, Is.EqualTo(band));
        }

        [Test]
        public void Lab_names_and_units_are_understood()
        {
            Assert.That(ClinicalRiskCalculator.LabKey("Serum Lactate"), Is.EqualTo("lactate"));
            Assert.That(ClinicalRiskCalculator.LabKey("Total Leucocyte Count"), Is.EqualTo("wbc"));
            Assert.That(ClinicalRiskCalculator.LabKey("Creatinine Clearance"), Is.Null);
            Assert.That(ClinicalRiskCalculator.LabKey("Haemoglobin"), Is.Null);

            var parsed = ClinicalRiskHistory.ParseLabs("{\"TLC\":{\"value\":\"16200\",\"flag\":\"H\"},\"S. Creatinine\":\"1.2\",\"Lactate\":{\"value\":\"abc\"}}").ToList();
            Assert.That(parsed, Does.Contain(("wbc", 16.2m)));
            Assert.That(parsed, Does.Contain(("creatinine", 1.2m)));
            Assert.That(parsed.Any(p => p.Name == "lactate"), Is.False, "unreadable value is skipped");
            Assert.That(ClinicalRiskHistory.ParseLabs("not json"), Is.Empty);
        }
    }
}
