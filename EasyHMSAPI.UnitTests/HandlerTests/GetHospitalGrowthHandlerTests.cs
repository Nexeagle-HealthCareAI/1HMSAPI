using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests
{
    [TestFixture]
    public class GetHospitalGrowthHandlerTests
    {
        private static readonly DateTime AsOf = new(2026, 11, 30);
        private static readonly Guid Hospital = Guid.NewGuid();
        private static readonly Guid Doctor = Guid.NewGuid();

        private static Appointment Visit(string patientId, DateTime date, string status = "COMPLETED", string? source = null) => new()
        {
            ApptId = Guid.NewGuid(), HospitalId = Hospital, DoctorId = Doctor, PatientId = patientId,
            ApptDate = date, StartAt = date.AddHours(10), EndAt = date.AddHours(10.25), CurrentStatusCode = status,
            LastStatusCodeAt = date.AddHours(10.3), CreatedAt = date, BookingSource = source,
        };

        [Test]
        public async Task Builds_forecasts_areas_people_and_measures_from_the_hospitals_own_visits()
        {
            using var db = InMemoryDbContextFactory.CreateContext();

            // Old town: 3 patients seen every week for a year. New colony: 4 new patients in the last 30 days only.
            for (var p = 0; p < 3; p++)
            {
                db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = Hospital, PatientId = $"OLD{p}", City = "Old town", Pincode = "855107", Sex = "Male", Age = 64 });
                for (var w = 0; w < 52; w++) db.Appointments.Add(Visit($"OLD{p}", AsOf.AddDays(-7 * w - p)));
            }
            for (var p = 0; p < 4; p++)
            {
                db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = Hospital, PatientId = $"NEW{p}", City = "New colony", Pincode = "855108", Sex = "F", DateOfBirth = new DateTime(1996, 5, 1) });
                db.Appointments.Add(Visit($"NEW{p}", AsOf.AddDays(-2 - p * 5), source: AppConstants.BookingSource_NexeaglePublic));
            }
            db.Appointments.Add(Visit("OLD0", AsOf.AddDays(-1), AppConstants.AppointmentStatus_Cancelled)); // never counted
            db.Admission.Add(new Admission { AdmissionId = Guid.NewGuid(), HospitalId = Hospital, PatientId = "OLD1", AdmissionNo = "A1", AdmittedAt = AsOf.AddDays(-3), PayerType = "TPA", StatusCode = "ADMITTED" });
            // Two prescriptions with medicines in the last 30 days; one followed by a pharmacy sale.
            foreach (var (pid, sold) in new[] { ("OLD0", true), ("OLD1", false) })
            {
                var rx = new Prescription { PrescriptionId = Guid.NewGuid(), HospitalId = Hospital, PatientId = pid, ApptId = Guid.NewGuid(), CreatedAt = AsOf.AddDays(-5) };
                db.Prescription.Add(rx);
                db.PrescriptionMedicine.Add(new PrescriptionMedicine { PresMedicineId = Guid.NewGuid(), PrescriptionId = rx.PrescriptionId, MedicineName = "Paracetamol", CreatedAt = rx.CreatedAt, UpdatedAt = rx.CreatedAt });
                if (sold) db.BillingChargeEvent.Add(new BillingChargeEvent { ChargeEventId = Guid.NewGuid(), HospitalId = Hospital, PatientId = pid, SourceModule = BillingConstants.SourceModule.PharmacyCounter, ServiceDate = AsOf.AddDays(-4), NetAmount = 40 });
            }
            db.AnalyticsEvents.Add(new AnalyticsEvent { EventId = Guid.NewGuid(), EventType = AppConstants.AnalyticsEventType_SearchPerformed, OccurredAt = AsOf.AddDays(-1), City = "Elsewhere", MetadataJson = "{\"city\":\"New colony\"}", SpecialtyId = "general-physician" });
            await db.SaveChangesAsync();

            var result = await new GetHospitalGrowthHandler(db).Handle(new GetHospitalGrowthRequestModel { HospitalId = Hospital, AsOf = AsOf }, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            var data = result.Data!;
            Assert.That(data.Forecasts.Select(f => f.Key), Is.EqualTo(new[] { "day", "week", "month" }));
            Assert.That(data.Forecasts.All(f => f.Low <= f.Total && f.Total <= f.High), Is.True);

            var colony = data.Areas.Single(a => a.Pincode == "855108");
            Assert.That(colony.Label, Is.EqualTo("New colony · 855108"));
            Assert.That(colony.Patients90Days, Is.EqualTo(4));
            Assert.That(colony.GrowthPercent, Is.Null, "no visits before, so no growth figure");
            Assert.That(data.Areas.First().Pincode, Is.EqualTo("855107"), "busiest area first");

            Assert.That(data.Pyramid.Single(b => b.Band == "60–69").Male, Is.EqualTo(3));
            Assert.That(data.Pyramid.Single(b => b.Band == "30–44").Female, Is.EqualTo(4));

            var kpi = data.Kpis.ToDictionary(k => k.Key);
            Assert.That(kpi["newPatients"].Value, Is.EqualTo(4));
            Assert.That(kpi["insured"].Value, Is.EqualTo(100));
            Assert.That(kpi["online"].Value, Is.GreaterThan(0));
            Assert.That(kpi["rxFilledHere"].Value, Is.EqualTo(50));
            Assert.That(colony.Searches90Days, Is.EqualTo(1), "the city the patient chose wins over the connection's city");
            Assert.That(colony.TopSearchedNeed, Is.EqualTo("General Physician"));
            Assert.That(colony.BookedOnline90Days, Is.EqualTo(4));
            Assert.That(data.Districts.First().District, Is.EqualTo("Kishanganj"), "both pincodes are in Kishanganj district");
            Assert.That(data.Segments.Any(x => x.Kind == "opd" && x.Dimension == "sex"), Is.True);
        }

        [Test]
        public void Searches_are_matched_to_areas_by_city_and_unmet_cities_are_listed()
        {
            var areas = new System.Collections.Generic.List<EasyHMSAPI.Application.ResponseModels.QueryResponseModels.GrowthAreaModel>
            {
                new() { Label = "Kishanganj · 855107", City = "Kishanganj", Visits90Days = 40 },
                new() { Label = "855999" },
            };
            var searches = Enumerable.Range(0, 6).Select(i => new GetHospitalGrowthHandler.SearchEvent(AsOf, "kishanganj", "Bihar", i < 4 ? "Paediatrics" : "Cardiology"))
                .Concat(Enumerable.Range(0, 12).Select(_ => new GetHospitalGrowthHandler.SearchEvent(AsOf, "Purnia", "Bihar", "Orthopaedics")))
                .Append(new GetHospitalGrowthHandler.SearchEvent(AsOf, null, null, "Skin"))
                .ToList();
            var visits = new System.Collections.Generic.List<(string? City, bool Online)> { ("Purnia", true), ("Purnia", false), ("Kishanganj", true) };

            var gaps = GetHospitalGrowthHandler.ApplySearchDemand(areas, searches, visits);

            Assert.That(areas[0].Searches90Days, Is.EqualTo(6));
            Assert.That(areas[0].TopSearchedNeed, Is.EqualTo("Paediatrics"));
            Assert.That(areas[1].Searches90Days, Is.Null, "no city, nothing to match");
            Assert.That(gaps.Select(g => g.City), Is.EqualTo(new[] { "Purnia", "kishanganj" }));
            Assert.That(gaps[0].Searches90Days, Is.EqualTo(12));
            Assert.That(gaps[0].BookedOnlineHere90Days, Is.EqualTo(1));
            Assert.That(gaps[0].VisitsHere90Days, Is.EqualTo(2));
            Assert.That(gaps[0].TopSearchedNeed, Is.EqualTo("Orthopaedics"));
        }

        [TestCase("{\"city\":\"Purnia\",\"state\":\"Bihar\",\"query\":\"fever\"}", "Purnia", "Bihar")]
        [TestCase("{\"query\":\"fever\"}", null, null)]
        [TestCase("not json", null, null)]
        [TestCase(null, null, null)]
        public void The_city_a_patient_chose_is_read_from_the_search(string? json, string? city, string? state)
        {
            Assert.That(GetHospitalGrowthHandler.MetadataPlace(json), Is.EqualTo((city, state)));
        }

        [Test]
        public void Admissions_are_grouped_by_specialty_and_by_condition()
        {
            var stays = new System.Collections.Generic.List<GetHospitalGrowthHandler.IpdStay>
            {
                new(AsOf.AddDays(-5), AsOf.AddDays(-2), "General Medicine", "A90", "Dengue fever", ("M", 30)),
                new(AsOf.AddDays(-10), AsOf.AddDays(-6), "General Medicine", "A91", "Dengue haemorrhagic fever", ("F", 64)),
                new(AsOf.AddDays(-12), null, "Obstetrics", null, "Normal delivery", ("F", 24)),
                new(AsOf.AddDays(-120), AsOf.AddDays(-118), "General Medicine", "J18", "Pneumonia", ("M", 70)),
            };

            var mix = GetHospitalGrowthHandler.IpdMix(stays, AsOf);

            var med = mix.Single(c => c.Grouping == "specialty" && c.Category == "General Medicine");
            Assert.That(med.Admissions90Days, Is.EqualTo(2));
            Assert.That(med.Previous90Days, Is.EqualTo(1));
            Assert.That(med.GrowthPercent, Is.EqualTo(100));
            Assert.That(med.MalePercent, Is.EqualTo(50));
            Assert.That(med.Over60Percent, Is.EqualTo(50));
            Assert.That(med.AverageStayDays, Is.EqualTo(3.5m));
            var infections = mix.Single(c => c.Grouping == "condition" && c.Category == "Infections");
            Assert.That(infections.Admissions90Days, Is.EqualTo(2));
            Assert.That(infections.CommonDiagnoses, Has.Count.EqualTo(2));
            Assert.That(mix.Any(c => c.Grouping == "condition" && c.Category == "Normal delivery"), Is.True, "uncoded diagnoses keep their own words");
        }

        [Test]
        public void Segment_forecasts_add_up_to_the_hospital_forecast()
        {
            var events = Enumerable.Range(0, 120).SelectMany(d => new[]
            {
                (AsOf.AddDays(-d), ((string?)"Male", (int?)35)),
                (AsOf.AddDays(-d), ((string?)"Female", (int?)35)),
                (AsOf.AddDays(-d), ((string?)"Female", (int?)70)),
                (AsOf.AddDays(-d), ((string?)null, (int?)null)),
            }).ToList();

            var segs = GetHospitalGrowthHandler.Segments("opd", events, AsOf, 28, 120);

            var sex = segs.Where(s => s.Dimension == "sex").ToList();
            Assert.That(sex.Select(s => s.Segment), Is.EqualTo(new[] { "Male", "Female" }));
            Assert.That(sex.Sum(s => s.Next30Days), Is.EqualTo(90).Within(1), "three quarters have a sex on record");
            Assert.That(sex.Single(s => s.Segment == "Female").SharePercent, Is.EqualTo(66.7m).Within(0.1m));
            Assert.That(segs.Where(s => s.Dimension == "age").Select(s => s.Segment), Is.EqualTo(new[] { "30–44", "70+" }));
        }

        [Test]
        public void A_group_missing_for_four_weeks_is_not_forecast_to_vanish()
        {
            // Women came steadily until 35 days ago; men every day.
            var events = Enumerable.Range(0, 120).Select(d => (AsOf.AddDays(-d), ((string?)"Male", (int?)35)))
                .Concat(Enumerable.Range(35, 85).Select(d => (AsOf.AddDays(-d), ((string?)"Female", (int?)35)))).ToList();
            var female = GetHospitalGrowthHandler.Segments("opd", events, AsOf, 14, 60).Single(s => s.Dimension == "sex" && s.Segment == "Female");
            Assert.That(female.Next30Days, Is.GreaterThan(0));
        }

        [Test]
        public void A_place_is_forecast_from_its_own_visits()
        {
            var id = Guid.NewGuid();
            GetHospitalGrowthHandler.Visit V(string pid, int daysAgo) => new(id, pid, AsOf.AddDays(-daysAgo), AsOf.AddDays(-daysAgo), "COMPLETED", null, null);
            // 90 visits in 90 days, only 6 of them with an address; the hospital expects 30 next month.
            var visits = Enumerable.Range(0, 84).Select(d => V("x" + d, d)).Concat(Enumerable.Range(0, 6).Select(d => V("p", d * 10))).ToList();
            var areas = GetHospitalGrowthHandler.Areas(visits, AsOf, 30, _ => "General",
                pid => pid == "p" ? ("854301", "Purnia", "Purnia", "Bihar") : (null, null, null, null));
            Assert.That(areas.Single().NextMonthForecast, Is.EqualTo(2), "6 visits in 90 days is about 2 a month, not a share of 30");
        }

        [Test]
        public void Pincodes_resolve_to_district_and_place()
        {
            var p = EasyHMSAPI.Application.Services.PincodeDirectory.Find("855107");
            Assert.That(p, Is.Not.Null);
            Assert.That(p!.District, Is.EqualTo("Kishanganj"));
            Assert.That(p.State, Is.EqualTo("Bihar"));
            Assert.That(p.Latitude, Is.Not.Null);
            Assert.That(EasyHMSAPI.Application.Services.PincodeDirectory.Find("12"), Is.Null);
            Assert.That(EasyHMSAPI.Application.Services.PincodeDirectory.Count, Is.GreaterThan(19000));
        }

        [TestCase(30, "Y", null, 30)]
        [TestCase(8, "Months", null, 0)]
        [TestCase(null, null, null, null)]
        public void Age_comes_from_date_of_birth_first_then_the_recorded_age(int? age, string? unit, string? dob, int? expected)
        {
            Assert.That(GetHospitalGrowthHandler.AgeYears((short?)age, unit, dob == null ? null : DateTime.Parse(dob), AsOf), Is.EqualTo(expected));
        }

        [Test]
        public void Date_of_birth_wins_over_a_stale_age()
        {
            Assert.That(GetHospitalGrowthHandler.AgeYears(20, "Y", new DateTime(1990, 12, 25), AsOf), Is.EqualTo(35));
        }

        [Test]
        public void Journey_uses_medians_and_drops_impossible_times()
        {
            var t = AsOf.AddHours(10);
            var steps = GetHospitalGrowthHandler.Journey(
                new() { (t, t.AddMinutes(10)), (t, t.AddMinutes(20)), (t, t.AddMinutes(30)), (t, t.AddMinutes(-5)) },
                new() { (t, t.AddMinutes(8)) },
                new());
            Assert.That(steps[0].MedianMinutes, Is.EqualTo(20));
            Assert.That(steps[0].Samples, Is.EqualTo(3));
            Assert.That(steps[2].MedianMinutes, Is.Null);
        }
    }
}
