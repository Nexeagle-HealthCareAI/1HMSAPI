using System;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class UpdatePatientProfileHandlerTests
    {
        private AppDbContext _context = null!;
        private UpdatePatientProfileHandler _handler = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _handler = new UpdatePatientProfileHandler(_context);
        }

        [TearDown]
        public void TearDown()
        {
            
            InMemoryDbContextFactory.Destroy(_context);
            _context?.Dispose();
        }

        [Test]
        public async Task Handle_ValidRequest_UpdatesProfile()
        {
            // Arrange
            var hospitalId = Guid.NewGuid();
            var user = TestDataFactory.SeedUser(_context);
            var patientId = "PAT123";
            var patient = new PatientRegistration 
            { 
                PatientId = patientId, 
                HospitalId = hospitalId, 
                FullName = "Old Name" 
            };
            _context.PatientRegistrations.Add(patient);
            await _context.SaveChangesAsync();

            var request = new UpdatePatientProfileRequestModel
            {
                PatientId = patientId,
                HospitalId = hospitalId,
                FullName = "New Name",
                Age = 30,
                // A different-looking name is a major correction: it needs a reason.
                PatientChangeReason = "Name corrected after checking the registration card"
            };

            // Act
            var response = await _handler.Handle(request, CancellationToken.None);

            // Assert
            Assert.That(response.Success, Is.True);
            
            var updated = await _context.PatientRegistrations.FirstOrDefaultAsync(p => p.PatientId == patientId);
            Assert.That(updated!.FullName, Is.EqualTo("New Name"));
            Assert.That(updated.Age, Is.EqualTo(30));
        }

        [Test]
        public async Task Handle_MajorNameChange_WithoutReason_IsRefused_AndNothingChanges()
        {
            var hospitalId = Guid.NewGuid();
            _context.PatientRegistrations.Add(new PatientRegistration { PatientId = "PAT124", HospitalId = hospitalId, FullName = "Old Name", Age = 30, AgeUnit = "Y", Sex = "Male" });
            await _context.SaveChangesAsync();

            var ex = Assert.ThrowsAsync<EasyHMSAPI.Application.Exceptions.PatientChangeException>(() => _handler.Handle(
                new UpdatePatientProfileRequestModel { PatientId = "PAT124", HospitalId = hospitalId, FullName = "Another Person" }, CancellationToken.None));

            Assert.That(ex!.Code, Is.EqualTo("REASON_REQUIRED"));
            var p = await _context.PatientRegistrations.AsNoTracking().FirstAsync(x => x.PatientId == "PAT124");
            Assert.That(p.FullName, Is.EqualTo("Old Name"));
            Assert.That(await _context.PatientDetailChangeLogs.AnyAsync(), Is.False);
        }

        [Test]
        public async Task Handle_AgeOnly_PlainCorrection_IsSavedAndLogged()
        {
            var hospitalId = Guid.NewGuid();
            _context.PatientRegistrations.Add(new PatientRegistration { PatientId = "PAT125", HospitalId = hospitalId, FullName = "Same Name", Age = 30, AgeUnit = "Y", Sex = "Male" });
            await _context.SaveChangesAsync();

            var response = await _handler.Handle(
                new UpdatePatientProfileRequestModel { PatientId = "PAT125", HospitalId = hospitalId, Age = 33, AgeUnit = "Y" }, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            var log = await _context.PatientDetailChangeLogs.SingleAsync();
            Assert.That(log.Source, Is.EqualTo("patient-profile"));
            Assert.That(log.OldAge, Is.EqualTo((short)30));
            Assert.That(log.NewAge, Is.EqualTo((short)33));
        }

        [Test]
        public async Task Handle_PatientNotFound_ReturnsFailure()
        {
            // Arrange
            var request = new UpdatePatientProfileRequestModel
            {
                PatientId = "UNKNOWN",
                HospitalId = Guid.NewGuid()
            };

            // Act
            var response = await _handler.Handle(request, CancellationToken.None);

            // Assert
            Assert.That(response.Success, Is.False);
            Assert.That(response.Message, Is.EqualTo("Patient not found."));
        }
    }
}
