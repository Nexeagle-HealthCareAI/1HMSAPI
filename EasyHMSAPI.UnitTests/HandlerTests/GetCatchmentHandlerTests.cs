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
    public class GetCatchmentHandlerTests
    {
        private const decimal HospLat = 25.7771m, HospLng = 87.4753m;
        private static readonly DateTime From = new(2026, 10, 1), To = new(2026, 12, 29);

        // Invented pincodes, so the tests never depend on the real directory.
        private static PincodePlace? Pin(string? p) => p switch
        {
            "900001" => new PincodePlace("900001", "Purnia", "Bihar", "Near town", 25.80m, 87.47m),
            "900002" => new PincodePlace("900002", "Purnia", "Bihar", "Kasba bazar", 25.85m, 87.53m),
            "900003" => new PincodePlace("900003", "Kishanganj", "Bihar", "Far town", 26.10m, 87.95m),
            _ => null,
        };
        private static (decimal, decimal)? District(string? d, string? s) => d == "Araria" ? (26.15m, 87.45m) : null;

        // Phase 1 placing, without official outlines (those are covered in CatchmentBlockShapeTests).
        private static CatchmentResult Build(IReadOnlyList<CatchmentPatient> people, IReadOnlyList<CatchmentEvent> events) =>
            CatchmentCalculator.Build(HospLat, HospLng, people, events, From, To, Pin, District, findShape: _ => null);

        [Test]
        public void Places_each_patient_by_pincode_then_block_centre_then_district_then_not_at_all()
        {
            var people = new List<CatchmentPatient>
            {
                new("P1", "M", "900002", "Kasba", "Purnia", "Bihar"),
                new("P2", "F", "900002", "Kasba", "Purnia", "Bihar"),
                new("P3", "F", "900002", "Kasba", "Purnia", "Bihar"),
                new("P4", "F", null, "Kasba", "Purnia", "Bihar"),          // block centre from the three above
                new("P5", "M", null, "Jokihat", "Araria", "Bihar"),       // district centre
                new("P6", "M", null, null, null, null),                    // not placed
            };
            var events = people.Select(p => new CatchmentEvent(p.PatientId, new DateTime(2026, 11, 2), false)).ToList();
            var r = Build(people, events);

            var kasba = r.Blocks.Single(b => b.Name == "Kasba");
            Assert.That(kasba.Counts.Patients, Is.EqualTo(new[] { 1, 3, 0, 0 }));
            Assert.That(kasba.Latitude, Is.EqualTo(25.85m));
            Assert.That(kasba.DistanceKm, Is.InRange(8m, 10m));
            var jokihat = r.Blocks.Single(b => b.Name == "Jokihat");
            Assert.That(jokihat.PlacedBy, Is.EqualTo("district"));
            Assert.That(r.Unplaced.Patients, Is.EqualTo(new[] { 1, 0, 0, 0 }));
            // Only patients with a known pincode appear at pincode level.
            Assert.That(r.Places.Single().Counts.Patients.Sum(), Is.EqualTo(3));
            Assert.That(r.Places.Single().Name, Is.EqualTo("Kasba bazar (900002)"));
        }

        [Test]
        public void Counts_patients_once_visits_and_admissions_each_time_and_the_period_before()
        {
            var people = new List<CatchmentPatient> { new("P1", "Female", "900001", "Purnia East", "Purnia", "Bihar"), new("P2", "male", "900001", "Purnia East", "Purnia", "Bihar") };
            var events = new List<CatchmentEvent>
            {
                new("P1", new DateTime(2026, 10, 5), false), new("P1", new DateTime(2026, 11, 5), false), new("p1", new DateTime(2026, 11, 6), true),
                new("P2", new DateTime(2026, 9, 1), false),   // the 90 days before
                new("P2", new DateTime(2026, 6, 1), false),   // before both: left out
                new("P2", new DateTime(2027, 1, 2), false),   // after the period: left out
            };
            var block = Build(people, events).Blocks.Single();
            Assert.That(block.Counts.Patients, Is.EqualTo(new[] { 0, 1, 0, 0 }));
            Assert.That(block.Counts.Visits, Is.EqualTo(new[] { 0, 2, 0, 0 }));
            Assert.That(block.Counts.Admissions, Is.EqualTo(new[] { 0, 1, 0, 0 }));
            Assert.That(block.Counts.PrevPatients, Is.EqualTo(new[] { 1, 0, 0, 0 }));
            Assert.That(block.Counts.PrevVisits, Is.EqualTo(new[] { 1, 0, 0, 0 }));
        }

        [Test]
        public void Every_patient_is_in_a_block_or_not_placed_and_the_flow_has_every_week()
        {
            var people = Enumerable.Range(0, 60).Select(i => new CatchmentPatient($"P{i}", i % 3 == 0 ? "F" : i % 3 == 1 ? "M" : null,
                i % 4 == 0 ? "900003" : i % 4 == 1 ? "900001" : i % 4 == 2 ? null : "900002", i % 5 == 0 ? null : "B" + (i % 2), "Purnia", "Bihar")).ToList();
            var events = people.Select((p, i) => new CatchmentEvent(p.PatientId, From.AddDays(i), i % 7 == 0)).ToList();
            var r = Build(people, events);

            var placed = r.Blocks.Sum(b => b.Counts.Patients.Sum());
            Assert.That(placed + r.Unplaced.Patients.Sum(), Is.EqualTo(60));
            Assert.That(r.Blocks.Any(b => b.Name == "Block not recorded"), Is.True);
            Assert.That(r.SeriesUnit, Is.EqualTo("week"));
            Assert.That(r.Series.First().Start, Is.EqualTo(new DateTime(2026, 9, 28)), "weeks start on Monday");
            Assert.That(r.Series, Has.Count.EqualTo(14));
            Assert.That(r.Series.Sum(b => b.Bands.Sum()), Is.EqualTo(60));
            Assert.That(r.Series.Sum(b => b.Sexes.Sum()), Is.EqualTo(60));
            // Kishanganj's pincode is about 60 km away: the 50 to 100 km band holds at least those patients
            // (others without a pincode can land there through their block's centre).
            Assert.That(r.Series.Sum(b => b.Bands[3]), Is.GreaterThanOrEqualTo(people.Count(p => p.Pincode == "900003")));
        }

        [Test]
        public void Bands_and_distance()
        {
            Assert.That(CatchmentCalculator.Band(4m), Is.EqualTo(0));
            Assert.That(CatchmentCalculator.Band(25m), Is.EqualTo(1));
            Assert.That(CatchmentCalculator.Band(160m), Is.EqualTo(4));
            Assert.That(CatchmentCalculator.Band(161m), Is.EqualTo(5));
            Assert.That(CatchmentCalculator.Band(null), Is.EqualTo(6));
            // Purnia to Kishanganj town, about 63 km in a straight line.
            Assert.That(CatchmentCalculator.DistanceKm(HospLat, HospLng, 26.10m, 87.95m), Is.InRange(58m, 62m));
        }

        [Test]
        public void The_pincode_directory_gives_a_district_centre()
        {
            var purnia = PincodeDirectory.DistrictCentre("Purnia", "Bihar");
            Assert.That(purnia, Is.Not.Null);
            Assert.That(purnia!.Value.Lat, Is.InRange(25.5m, 26.2m));
            Assert.That(purnia.Value.Lng, Is.InRange(87.0m, 88.0m));
            Assert.That(PincodeDirectory.DistrictCentre(" purnia ", null), Is.EqualTo(purnia), "state left out, case ignored");
            Assert.That(PincodeDirectory.DistrictCentre("Nowhere", "Bihar"), Is.Null);
        }

        [Test]
        public void A_year_or_more_is_shown_by_month()
        {
            var r = CatchmentCalculator.Build(HospLat, HospLng, new List<CatchmentPatient>(), new List<CatchmentEvent>(), new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), Pin, District);
            Assert.That(r.SeriesUnit, Is.EqualTo("month"));
            Assert.That(r.Series, Has.Count.EqualTo(12));
        }

        [Test]
        public async Task Handler_reads_only_this_hospital_and_asks_for_a_location_when_none_is_saved()
        {
            using var db = InMemoryDbContextFactory.CreateContext();
            var withLocation = Guid.NewGuid();
            var without = Guid.NewGuid();
            Hospital H(Guid id, string name) => new()
            {
                HospitalID = id, Name = name, City = "Purnia", Contact = "0", Country = "India", Location = "Purnia",
                Pincode = "854301", RegistrationNumber = "R1", State = "Bihar", Type = "Hospital",
            };
            var located = H(withLocation, "GLISAN");
            located.Latitude = HospLat;
            located.Longitude = HospLng;
            db.Hospitals.Add(located);
            db.Hospitals.Add(H(without, "No pin"));
            var today = new DateTime(2026, 12, 22);
            void Visit(Guid h, string pid, DateTime d, string status = "COMPLETED") => db.Appointments.Add(new Appointment
            {
                ApptId = Guid.NewGuid(), HospitalId = h, DoctorId = Guid.NewGuid(), PatientId = pid, ApptDate = d, StartAt = d.AddHours(10),
                EndAt = d.AddHours(10.25), CurrentStatusCode = status, LastStatusCodeAt = d, CreatedAt = d,
            });
            db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = withLocation, PatientId = "PT1", Sex = "F", District = "Purnia", State = "Bihar", Block = "Kasba" });
            db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = withLocation, PatientId = "PT2", Sex = "M" });
            Visit(withLocation, "PT1", today.AddDays(-3));
            Visit(withLocation, "PT1", today.AddDays(-2), AppConstants.AppointmentStatus_Cancelled);
            Visit(withLocation, "PT2", today.AddDays(-10));
            Visit(without, "PT9", today.AddDays(-3));
            db.Admission.Add(new Admission { AdmissionId = Guid.NewGuid(), HospitalId = withLocation, PatientId = "PT1", AdmissionNo = "A1", AdmittedAt = today.AddDays(-1), PayerType = "CASH", StatusCode = "ADMITTED" });
            await db.SaveChangesAsync();
            var handler = new GetCatchmentHandler(db);

            var r = await handler.Handle(new GetCatchmentRequestModel { HospitalId = withLocation, To = today }, CancellationToken.None);
            Assert.That(r.Success, Is.True, r.Message);
            Assert.That(r.Data!.From, Is.EqualTo(today.AddDays(-89)));
            var visits = r.Data.Blocks.Sum(b => b.Counts.Visits.Sum()) + r.Data.Unplaced.Visits.Sum();
            Assert.That(visits, Is.EqualTo(2), "cancelled and other hospitals left out");
            Assert.That(r.Data.Blocks.Sum(b => b.Counts.Admissions.Sum()) + r.Data.Unplaced.Admissions.Sum(), Is.EqualTo(1));
            Assert.That(r.Data.Unplaced.Patients, Is.EqualTo(new[] { 1, 0, 0, 0 }), "PT2 has no address");

            var none = await handler.Handle(new GetCatchmentRequestModel { HospitalId = without, To = today }, CancellationToken.None);
            Assert.That(none.Success, Is.True);
            Assert.That(none.Data!.HospitalLatitude, Is.Null);
            Assert.That(none.Data.Blocks, Is.Empty);
            Assert.That(none.Message, Does.Contain("location"));

            var bad = await handler.Handle(new GetCatchmentRequestModel { HospitalId = withLocation, From = today, To = today.AddDays(-1) }, CancellationToken.None);
            Assert.That(bad.Success, Is.False);
        }
    }
}
