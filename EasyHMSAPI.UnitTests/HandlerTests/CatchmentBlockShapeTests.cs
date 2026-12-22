using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests
{
    [TestFixture]
    public class CatchmentBlockShapeTests
    {
        private const decimal HospLat = 25.7771m, HospLng = 87.4753m;

        /// <summary>A square block of half-width h degrees around a centre, as the build script writes it.</summary>
        private static string Square(int code, string name, double lat, double lng, double h) =>
            $@"{{""type"":""Feature"",""properties"":{{""code"":{code},""name"":""{name}"",""district"":""Purnia"",""state"":""Bihar"",""lat"":{lat},""lng"":{lng}}},
               ""geometry"":{{""type"":""Polygon"",""coordinates"":[[[{lng - h},{lat - h}],[{lng + h},{lat - h}],[{lng + h},{lat + h}],[{lng - h},{lat + h}],[{lng - h},{lat - h}]]]}}}}";

        private static Dictionary<int, BlockShape> Shapes(params string[] features) =>
            BlockShapeDirectory.Parse(new MemoryStream(Encoding.UTF8.GetBytes($@"{{""type"":""FeatureCollection"",""features"":[{string.Join(",", features)}]}}")));

        [Test]
        public void Matches_recorded_block_names_to_their_LGD_codes()
        {
            Assert.That(LgdBlockDirectory.Count, Is.GreaterThan(7000));
            var east = LgdBlockDirectory.Find("Bihar", "Purnia", "Purnia East");
            Assert.That(east, Is.Not.Null);
            Assert.That(east!.Code, Is.EqualTo(2007));
            Assert.That(LgdBlockDirectory.Find(" bihar", "PURNIA", "purnia-east")!.Code, Is.EqualTo(2007), "case, spaces and dashes ignored");
            Assert.That(LgdBlockDirectory.Find("Bihar", "Purnia", "Krityanand Nagar")!.Name, Is.EqualTo("Krityanand Nagar"));
            // A block whose district changed since the list was made: unique by name within the state.
            Assert.That(LgdBlockDirectory.Find("Bihar", "Some new district", "Krityanand Nagar")!.Code, Is.EqualTo(2006));
            Assert.That(LgdBlockDirectory.Find("Bihar", "Purnia", "Nowhere"), Is.Null);
            Assert.That(LgdBlockDirectory.Find("Bihar", "Purnia", null), Is.Null);
        }

        [Test]
        public void Reads_outlines_and_measures_the_distance_to_the_nearest_edge()
        {
            var shapes = Shapes(Square(1, "Home", (double)HospLat, (double)HospLng, 0.05), Square(2, "East", 25.7771, 88.0, 0.1));
            Assert.That(shapes, Has.Count.EqualTo(2));
            Assert.That(BlockShapeDirectory.NearestKm(shapes[1], HospLat, HospLng), Is.EqualTo(0m), "the hospital is inside its own block");
            var centre = CatchmentCalculator.DistanceKm(HospLat, HospLng, 25.7771m, 88.0m);
            var edge = BlockShapeDirectory.NearestKm(shapes[2], HospLat, HospLng);
            // The west edge is 0.1 degrees of longitude (about 10 km here) nearer than the centre.
            Assert.That(centre - edge, Is.InRange(9.5m, 10.5m));
        }

        [Test]
        public void A_block_with_an_outline_sits_at_its_official_centre_and_places_patients_without_a_pincode()
        {
            var shapes = Shapes(Square(2007, "Purnia East", 25.83, 87.52, 0.08));
            var people = new List<CatchmentPatient>
            {
                new("P1", "F", null, "Purnia East", "Purnia", "Bihar"),
                new("P2", "M", null, "purnia east", "PURNIA", "Bihar"),
            };
            var events = people.Select(p => new CatchmentEvent(p.PatientId, new DateTime(2026, 11, 2), false)).ToList();
            var r = CatchmentCalculator.Build(HospLat, HospLng, people, events, new DateTime(2026, 10, 1), new DateTime(2026, 12, 29),
                _ => null, (_, _) => null, LgdBlockDirectory.Find, code => shapes.TryGetValue(code, out var s) ? s : null);

            var block = r.Blocks.Single();
            Assert.That(block.Key, Is.EqualTo("lgd:2007"), "both spellings land in one block");
            Assert.That(block.BlockCode, Is.EqualTo(2007));
            Assert.That(block.HasShape, Is.True);
            Assert.That(block.PlacedBy, Is.EqualTo("block"));
            Assert.That(block.Latitude, Is.EqualTo(25.83m));
            Assert.That(block.Counts.Patients, Is.EqualTo(new[] { 1, 1, 0, 0 }));
            Assert.That(block.NearestKm, Is.LessThan(block.DistanceKm));
            Assert.That(r.Unplaced.Patients.Sum(), Is.EqualTo(0));
        }

        [Test]
        public void Without_outlines_a_matched_block_still_uses_its_code_and_phase_one_placing()
        {
            var people = new List<CatchmentPatient> { new("P1", "F", null, "Purnia East", "Purnia", "Bihar") };
            var r = CatchmentCalculator.Build(HospLat, HospLng, people, new[] { new CatchmentEvent("P1", new DateTime(2026, 11, 2), false) },
                new DateTime(2026, 10, 1), new DateTime(2026, 12, 29), _ => null, (_, _) => (25.9m, 87.4m), LgdBlockDirectory.Find, _ => null);
            var block = r.Blocks.Single();
            Assert.That(block.BlockCode, Is.EqualTo(2007));
            Assert.That(block.HasShape, Is.False);
            Assert.That(block.PlacedBy, Is.EqualTo("district"));
            Assert.That(block.NearestKm, Is.EqualTo(block.DistanceKm));
        }

        [Test]
        public async Task Shapes_route_returns_every_block_within_200_km_with_its_nearest_distance()
        {
            using var db = InMemoryDbContextFactory.CreateContext();
            var id = Guid.NewGuid();
            db.Hospitals.Add(new Hospital
            {
                HospitalID = id, Name = "GLISAN", City = "Purnia", Contact = "0", Country = "India", Location = "Purnia",
                Pincode = "854301", RegistrationNumber = "R1", State = "Bihar", Type = "Hospital", Latitude = HospLat, Longitude = HospLng,
            });
            await db.SaveChangesAsync();
            var shapes = Shapes(Square(1, "Near", 25.9, 87.6, 0.05), Square(2, "Edge", 25.7771, 89.45, 0.2), Square(3, "Far", 22.5, 88.3, 0.1));

            using (BlockShapeDirectory.UseShapes(shapes))
            {
                var r = await new GetCatchmentShapesHandler(db).Handle(new GetCatchmentShapesRequestModel { HospitalId = id }, CancellationToken.None);
                Assert.That(r.Success, Is.True, r.Message);
                Assert.That(r.Attribution, Is.EqualTo(BlockShapeDirectory.DefaultAttribution));
                var features = r.Shapes!["features"]!.AsArray();
                var codes = features.Select(f => f!["properties"]!["code"]!.GetValue<int>()).ToList();
                // "Edge" has its centre over 200 km away but its western edge inside 200 km.
                Assert.That(codes, Is.EqualTo(new[] { 1, 2 }));
                Assert.That(features[1]!["properties"]!["nearestKm"]!.GetValue<decimal>(), Is.LessThan(200m));
                Assert.That(features[0]!["geometry"]!["type"]!.GetValue<string>(), Is.EqualTo("Polygon"));
            }
            Assert.That(BlockShapeDirectory.Find(1), Is.Null, "the override ends with its scope");
        }

        [Test]
        public void Ships_outlines_for_Bihar_West_Bengal_and_Assam_with_their_credit()
        {
            Assert.That(BlockShapeDirectory.Count, Is.GreaterThan(1000));
            Assert.That(BlockShapeDirectory.Attribution, Does.Contain("Bharatmaps").And.Contain("DataMeet"));
            var kasba = BlockShapeDirectory.Find(2005);
            Assert.That(kasba, Is.Not.Null);
            Assert.That(kasba!.Name, Is.EqualTo("Kasba"));
            Assert.That(BlockShapeDirectory.NearestKm(kasba, kasba.Latitude, kasba.Longitude), Is.EqualTo(0m), "the official centre lies inside the block");
            // Every Bihar block in the LGD list has an outline.
            var bihar = Enumerable.Range(1, 9999).Select(LgdBlockDirectory.ByCode).Where(b => b != null && b.StateCode == 10).ToList();
            Assert.That(bihar, Is.Not.Empty);
            Assert.That(bihar.Where(b => BlockShapeDirectory.Find(b!.Code) == null), Is.Empty);
        }
    }
}
