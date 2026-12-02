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
