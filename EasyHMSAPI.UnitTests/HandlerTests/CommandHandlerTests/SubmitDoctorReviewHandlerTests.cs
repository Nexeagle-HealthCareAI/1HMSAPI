using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class SubmitDoctorReviewHandlerTests
    {
        private AppDbContext _context = null!;
        private SubmitDoctorReviewHandler _handler = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _handler = new SubmitDoctorReviewHandler(_context);
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Guid SeedPublicDoctor()
        {
            var user = TestDataFactory.SeedUser(_context);
            var hospital = TestDataFactory.SeedHospital(_context, user.UserID, isPubliclyListed: true);
            var doctor = TestDataFactory.SeedDoctor(_context, user, isPubliclyListed: true);
            TestDataFactory.SeedDoctorDepartment(_context, doctor.DoctorID, hospital.HospitalID);
            return doctor.DoctorID;
        }

        [Test]
        public async Task Handle_ValidReview_PersistsAndReturnsSuccess()
        {
            var doctorId = SeedPublicDoctor();
            var request = new SubmitDoctorReviewRequestModel
            {
                DoctorId = doctorId,
                AuthorName = "Priya",
                Rating = 5,
                Comment = "Excellent doctor.",
                IpAddress = "127.0.0.1",
            };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            Assert.That(response.ReviewId, Is.Not.Null);

            var saved = _context.DoctorReviews.Single();
            Assert.That(saved.DoctorId, Is.EqualTo(doctorId));
            Assert.That(saved.Rating, Is.EqualTo(5));
            Assert.That(saved.Comment, Is.EqualTo("Excellent doctor."));
            Assert.That(saved.AuthorName, Is.EqualTo("Priya"));
            Assert.That(saved.IsHidden, Is.False);
            Assert.That(saved.SubmittedIp, Is.EqualTo("127.0.0.1"));
        }

        [Test]
        public async Task Handle_BlankAuthorName_StoresNull()
        {
            var doctorId = SeedPublicDoctor();
            var request = new SubmitDoctorReviewRequestModel
            {
                DoctorId = doctorId,
                AuthorName = "   ",
                Rating = 4,
                Comment = "Good.",
            };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            Assert.That(_context.DoctorReviews.Single().AuthorName, Is.Null);
        }

        [TestCase(0)]
        [TestCase(6)]
        public async Task Handle_RatingOutOfRange_ReturnsFailure(int rating)
        {
            var doctorId = SeedPublicDoctor();
            var request = new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = rating, Comment = "x" };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task Handle_BlankComment_SavesRatingOnlyReview()
        {
            var doctorId = SeedPublicDoctor();
            var request = new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5, Comment = "  " };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            Assert.That(_context.DoctorReviews.Single().Comment, Is.Null);
        }

        [Test]
        public async Task Handle_NoCommentProvided_SavesRatingOnlyReview()
        {
            var doctorId = SeedPublicDoctor();
            var request = new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 4 };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            Assert.That(_context.DoctorReviews.Single().Comment, Is.Null);
        }

        [Test]
        public async Task Handle_SamePatientMobile_SecondRatingForSameDoctor_ReturnsFailure()
        {
            var doctorId = SeedPublicDoctor();
            var first = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5, PatientMobile = "9876543210" }, CancellationToken.None);
            Assert.That(first.Success, Is.True);

            var second = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 2, PatientMobile = "9876543210" }, CancellationToken.None);

            Assert.That(second.Success, Is.False);
            Assert.That(second.Message, Is.EqualTo("You've already rated this doctor."));
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task Handle_SamePatientMobile_WithAndWithoutCountryCode_TreatedAsSameNumber()
        {
            var doctorId = SeedPublicDoctor();
            var first = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5, PatientMobile = "9876543210" }, CancellationToken.None);
            Assert.That(first.Success, Is.True);

            var second = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 3, PatientMobile = "+91 9876543210" }, CancellationToken.None);

            Assert.That(second.Success, Is.False);
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task Handle_DifferentPatientMobile_BothRatingsPersist()
        {
            var doctorId = SeedPublicDoctor();
            var first = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5, PatientMobile = "9876543210" }, CancellationToken.None);
            var second = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 4, PatientMobile = "9876543211" }, CancellationToken.None);

            Assert.That(first.Success, Is.True);
            Assert.That(second.Success, Is.True);
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(2));
        }

        [Test]
        public async Task Handle_NoPatientMobile_NoDedupCheckApplied()
        {
            var doctorId = SeedPublicDoctor();
            var first = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5 }, CancellationToken.None);
            var second = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 3 }, CancellationToken.None);

            Assert.That(first.Success, Is.True);
            Assert.That(second.Success, Is.True);
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(2));
            Assert.That(_context.DoctorReviews.All(r => r.SubmittedMobileHash == null), Is.True);
        }

        [Test]
        public async Task Handle_DoctorNotPubliclyListed_ReturnsFailure()
        {
            var user = TestDataFactory.SeedUser(_context);
            var doctor = TestDataFactory.SeedDoctor(_context, user, isPubliclyListed: false);
            var request = new SubmitDoctorReviewRequestModel { DoctorId = doctor.DoctorID, Rating = 5, Comment = "x" };

            var response = await _handler.Handle(request, CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(response.Message, Is.EqualTo("Doctor not found."));
        }

        // ── Rating from the Doctor Dekho visit page ─────────────────────────────

        private (Guid DoctorId, Appointment Appt) SeedVisit(string status = "COMPLETED", string? source = null, int daysAgo = 1, string mobile = "+91 98765 43210")
        {
            var user = TestDataFactory.SeedUser(_context);
            var hospital = TestDataFactory.SeedHospital(_context, user.UserID, isPubliclyListed: true);
            var doctor = TestDataFactory.SeedDoctor(_context, user, isPubliclyListed: true);
            TestDataFactory.SeedDoctorDepartment(_context, doctor.DoctorID, hospital.HospitalID);
            var patientId = "P-" + Guid.NewGuid().ToString("N")[..6];
            _context.PatientRegistrations.Add(new PatientRegistration
            {
                RegistrationId = Guid.NewGuid(), HospitalId = hospital.HospitalID, PatientId = patientId, FullName = "Test Patient", Mobile = mobile,
            });
            var when = DateTime.UtcNow.AddDays(-daysAgo);
            var a = new Appointment
            {
                ApptId = Guid.NewGuid(), HospitalId = hospital.HospitalID, DoctorId = doctor.DoctorID, PatientId = patientId,
                ApptDate = when.Date, StartAt = when, EndAt = when.AddMinutes(15),
                CurrentStatusCode = status, BookingSource = source ?? AppConstants.BookingSource_NexeaglePublic,
                CreatedAt = when.AddDays(-1), LastStatusCodeAt = when,
            };
            _context.Appointments.Add(a);
            _context.SaveChanges();
            return (doctor.DoctorID, a);
        }

        [Test]
        public async Task Handle_FinishedDoctorDekhoVisit_SavesVerifiedRatingWithThePatientsOwnNumber()
        {
            var (doctorId, appt) = SeedVisit();

            var response = await _handler.Handle(new SubmitDoctorReviewRequestModel
            { DoctorId = doctorId, Rating = 5, AppointmentId = appt.ApptId, PatientMobile = "1111111111" }, CancellationToken.None);

            Assert.That(response.Success, Is.True);
            var saved = _context.DoctorReviews.Single();
            Assert.That(saved.ApptId, Is.EqualTo(appt.ApptId));
            Assert.That(saved.IsVisitVerified, Is.True);
            Assert.That(saved.SubmittedMobileHash, Is.EqualTo(EasyHMSAPI.Application.Services.ApiKeyHasher.Hash("9876543210")));
        }

        [Test]
        public async Task Handle_SameVisitTwice_SecondIsRefused()
        {
            var (doctorId, appt) = SeedVisit();
            await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 4, AppointmentId = appt.ApptId }, CancellationToken.None);

            var second = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 1, AppointmentId = appt.ApptId }, CancellationToken.None);

            Assert.That(second.Success, Is.False);
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(1));
        }

        [TestCase("SCHEDULED", null, 1, "You can rate the doctor once the visit is over.")]
        [TestCase("COMPLETED", "HOSPITAL", 1, "Only visits booked on Doctor Dekho can be rated here.")]
        [TestCase("COMPLETED", null, 90, "This visit is too long ago to rate.")]
        public async Task Handle_VisitThatCannotBeRated_IsRefusedWithTheReason(string status, string? source, int daysAgo, string message)
        {
            var (doctorId, appt) = SeedVisit(status, source, daysAgo);

            var response = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = doctorId, Rating = 5, AppointmentId = appt.ApptId }, CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(response.Message, Is.EqualTo(message));
            Assert.That(_context.DoctorReviews.Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task Handle_VisitWithAnotherDoctor_IsRefused()
        {
            var (_, appt) = SeedVisit();
            var other = SeedPublicDoctor();

            var response = await _handler.Handle(new SubmitDoctorReviewRequestModel { DoctorId = other, Rating = 5, AppointmentId = appt.ApptId }, CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(response.Message, Is.EqualTo("This visit was with another doctor."));
        }
    }
}
