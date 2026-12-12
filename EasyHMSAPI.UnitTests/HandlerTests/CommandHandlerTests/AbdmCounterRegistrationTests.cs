using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    // ABDM M1 scan and share (SHARE_PATIENT_PROFILE_701, 702): a counter scan registers or matches the
    // patient with nothing typed, and gets a counter token valid for 60 minutes.
    [TestFixture]
    public class AbdmCounterRegistrationTests
    {
        private AppDbContext _db = null!;
        private Guid _hospitalId;
        private static readonly DateTime Now = new(2026, 12, 10, 8, 15, 0, DateTimeKind.Utc);

        [SetUp]
        public void SetUp()
        {
            _db = InMemoryDbContextFactory.CreateContext();
            _hospitalId = Guid.NewGuid();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_db);
            _db.Dispose();
        }

        private AbdmProfileShare Share(string address = "asha@sbx", string abha = "91-1111-2222-3333", string counter = "COUNTER-1", DateTime? at = null) => new()
        {
            ProfileShareId = Guid.NewGuid(),
            HospitalId = _hospitalId,
            HipId = "IN2810014366",
            CounterId = counter,
            RequestId = Guid.NewGuid().ToString(),
            AbhaNumber = abha,
            AbhaAddress = address,
            FullName = "Asha Devi",
            Gender = "F",
            DateOfBirth = "05-04-1990",
            Mobile = "+91 98765 43210",
            Address = "Ward 4, Kishanganj",
            ReceivedAt = at ?? Now
        };

        private async Task<AbdmProfileShare> ScanAsync(AbdmProfileShare share)
        {
            share.PatientId = await AbdmCounterRegistration.RegisterAsync(_db, share, CancellationToken.None);
            var (token, until) = await AbdmCounterRegistration.IssueTokenAsync(_db, share, share.ReceivedAt, CancellationToken.None);
            share.TokenNumber = token;
            share.TokenExpiresAt = until;
            _db.AbdmProfileShares.Add(share);
            await _db.SaveChangesAsync();
            return share;
        }

        [Test]
        public async Task AFirstScan_RegistersThePatientAndGivesTokenOneForAnHour()
        {
            var share = await ScanAsync(Share());

            var patient = _db.PatientRegistrations.Single();
            Assert.That(share.PatientId, Is.EqualTo(patient.PatientId));
            Assert.That(patient.FullName, Is.EqualTo("Asha Devi"));
            Assert.That(patient.Mobile, Is.EqualTo("9876543210"));
            Assert.That(patient.Sex, Is.EqualTo("Female"));
            Assert.That(patient.AbhaId, Is.EqualTo("91-1111-2222-3333"));
            Assert.That(patient.DateOfBirth, Is.EqualTo(new DateTime(1990, 4, 5)));
            Assert.That(share.TokenNumber, Is.EqualTo("1"));
            Assert.That(share.TokenExpiresAt, Is.EqualTo(Now.AddMinutes(60)));
            Assert.That(_db.AbhaAccount.Single().LinkedPatientId, Is.EqualTo(patient.PatientId));
        }

        [Test]
        public async Task TheSamePersonAtTheSameCounter_KeepsTheirPatientAndToken()
        {
            var first = await ScanAsync(Share());
            var again = await ScanAsync(Share(at: Now.AddMinutes(10)));

            Assert.That(_db.PatientRegistrations.Count(), Is.EqualTo(1));
            Assert.That(again.PatientId, Is.EqualTo(first.PatientId));
            Assert.That(again.TokenNumber, Is.EqualTo(first.TokenNumber));
        }

        [Test]
        public async Task ADifferentAbhaAddressOfTheSamePerson_UpdatesTheRecordWithoutANewPatient()
        {
            var first = await ScanAsync(Share());
            var other = await ScanAsync(Share(address: "asha.devi@sbx", at: Now.AddMinutes(5)));

            Assert.That(_db.PatientRegistrations.Count(), Is.EqualTo(1));
            Assert.That(other.PatientId, Is.EqualTo(first.PatientId));
            Assert.That(_db.AbhaAccount.Single().AbhaAddress, Is.EqualTo("asha.devi@sbx"));
        }

        [Test]
        public async Task TheNextPersonAtACounter_GetsTheNextNumber_AndAnotherCounterCountsOnItsOwn()
        {
            await ScanAsync(Share());
            var second = await ScanAsync(Share(address: "ravi@sbx", abha: "91-4444-5555-6666", at: Now.AddMinutes(1)));
            var otherCounter = await ScanAsync(Share(address: "ravi@sbx", abha: "91-4444-5555-6666", counter: "COUNTER-2", at: Now.AddMinutes(2)));

            Assert.That(second.TokenNumber, Is.EqualTo("2"));
            Assert.That(otherCounter.TokenNumber, Is.EqualTo("1"));
            Assert.That(otherCounter.PatientId, Is.EqualTo(second.PatientId));
        }

        [Test]
        public async Task AShareWithoutAMobile_IsNotRegistered_ButStillGetsAToken()
        {
            var share = Share();
            share.Mobile = null;

            var scanned = await ScanAsync(share);

            Assert.That(scanned.PatientId, Is.Null);
            Assert.That(_db.PatientRegistrations.Any(), Is.False);
            Assert.That(scanned.TokenNumber, Is.EqualTo("1"));
        }
    }
}
