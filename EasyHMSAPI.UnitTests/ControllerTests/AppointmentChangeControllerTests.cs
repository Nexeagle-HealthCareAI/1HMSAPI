using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Api.Controllers;
using EasyHMSAPI.Application.Exceptions;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ControllerTests
{
    // The controller halves of the appointment standardisation work: how the API answers a refused move, a patient swap
    // and a patient correction, what it fills in on a new booking, and where the caller's identity comes from.
    [TestFixture]
    public class AppointmentChangeControllerTests
    {
        private Mock<IMediator> _mediator = null!;

        [SetUp]
        public void SetUp() => _mediator = new Mock<IMediator>();

        private static ControllerContext As(Guid? userId)
        {
            var claims = userId.HasValue ? new[] { new Claim("userId", userId.Value.ToString()) } : Array.Empty<Claim>();
            return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
        }

        private AppointmentsController Appointments(Guid? userId)
            => new AppointmentsController(_mediator.Object, new Mock<ILogger<AppointmentsController>>().Object) { ControllerContext = As(userId) };

        private static RegisterAppointmentRequestModel Request(Guid? appointmentId = null)
            => new RegisterAppointmentRequestModel
            {
                AppointmentId = appointmentId, DoctorId = Guid.NewGuid(), ApptDate = DateTime.Today.AddDays(1),
                Patient = new Patient { FullName = "Aarav Sharma", Mobile = "9000000001", Age = 8, AgeUnit = "Y", Sex = "Male" },
            };

        private static JsonElement BodyOf(IActionResult result)
        {
            var conflict = result as ConflictObjectResult;
            Assert.That(conflict, Is.Not.Null, "expected HTTP 409");
            Assert.That(conflict!.StatusCode, Is.EqualTo(409));
            return JsonSerializer.SerializeToElement(conflict.Value);
        }

        // ---- M-15: a refused move ----

        [Test]
        public async Task ARefusedMove_BecomesA409_WithTheCodeAndTheSentence()
        {
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new AppointmentChangeException("APPT_CHANGE_DOCTOR_OFF", "The doctor is on leave on 22 Dec 2026. Please choose another day, or another doctor."));

            var result = await Appointments(Guid.NewGuid()).RegisterAppointment(Guid.NewGuid(), false, Request(Guid.NewGuid()));

            var body = BodyOf(result);
            Assert.That(body.GetProperty("code").GetString(), Is.EqualTo("APPT_CHANGE_DOCTOR_OFF"));
            Assert.That(body.GetProperty("message").GetString(), Does.Contain("on leave"));
        }

        [Test]
        public async Task AnEditThatNamesAnotherPatient_BecomesA409_WithTheMessage()
        {
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new PatientMismatchException("This appointment belongs to another patient. To book for a different patient, please cancel this appointment and book a new one."));

            var result = await Appointments(Guid.NewGuid()).RegisterAppointment(Guid.NewGuid(), false, Request(Guid.NewGuid()));

            Assert.That(BodyOf(result).GetProperty("Message").GetString(), Does.Contain("cancel this appointment"));
        }

        [Test]
        public async Task APatientCorrectionThatNeedsMore_BecomesA409_WithTheCodeAndTheOldAndNewValues()
        {
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new PatientChangeException("REASON_REQUIRED", "Please give a reason for changing the patient's gender.")
                {
                    PatientId = "PTID1", MajorFields = new List<string> { "gender" }, VisitCount = 3,
                    OldName = "Aarav Sharma", NewName = "Aarav Sharma", OldAge = "8 Y", NewAge = "8 Y", OldSex = "Male", NewSex = "Female",
                });

            var result = await Appointments(Guid.NewGuid()).RegisterAppointment(Guid.NewGuid(), false, Request(Guid.NewGuid()));

            var body = BodyOf(result);
            Assert.That(body.GetProperty("code").GetString(), Is.EqualTo("REASON_REQUIRED"));
            Assert.That(body.GetProperty("patientId").GetString(), Is.EqualTo("PTID1"));
            Assert.That(body.GetProperty("visitCount").GetInt32(), Is.EqualTo(3));
            Assert.That(body.GetProperty("majorFields")[0].GetString(), Is.EqualTo("gender"));
            Assert.That(body.GetProperty("newSex").GetString(), Is.EqualTo("Female"));
        }

        // ---- S0-05 and S0-04: the start time on a new booking and on an update ----

        [Test]
        public async Task ANewBooking_WithoutAStartTime_GetsOneFromTheServerClock()
        {
            RegisterAppointmentRequestModel? seen = null;
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .Callback<IRequest<RegisterAppointmentResponseModel>, CancellationToken>((r, _) => seen = (RegisterAppointmentRequestModel)r)
                .ReturnsAsync(new RegisterAppointmentResponseModel());

            await Appointments(Guid.NewGuid()).RegisterAppointment(Guid.NewGuid(), true, Request());

            Assert.That(seen, Is.Not.Null);
            Assert.That(seen!.StartAt, Is.Not.Null);
            Assert.That(seen.StartAt!.Value, Is.EqualTo(DateTime.Now).Within(TimeSpan.FromMinutes(2)));
        }

        [Test]
        public async Task AnUpdate_WithoutAStartTime_StaysWithoutOne()
        {
            RegisterAppointmentRequestModel? seen = null;
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .Callback<IRequest<RegisterAppointmentResponseModel>, CancellationToken>((r, _) => seen = (RegisterAppointmentRequestModel)r)
                .ReturnsAsync(new RegisterAppointmentResponseModel());

            await Appointments(Guid.NewGuid()).RegisterAppointment(Guid.NewGuid(), false, Request(Guid.NewGuid()));

            Assert.That(seen, Is.Not.Null);
            Assert.That(seen!.StartAt, Is.Null);
        }

        [Test]
        public async Task TheUserOfABooking_IsTakenFromTheToken_NotFromTheBody()
        {
            RegisterAppointmentRequestModel? seen = null;
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<RegisterAppointmentResponseModel>>(), It.IsAny<CancellationToken>()))
                .Callback<IRequest<RegisterAppointmentResponseModel>, CancellationToken>((r, _) => seen = (RegisterAppointmentRequestModel)r)
                .ReturnsAsync(new RegisterAppointmentResponseModel());
            var fromToken = Guid.NewGuid();
            var request = Request();
            request.UserId = Guid.NewGuid();

            await Appointments(fromToken).RegisterAppointment(Guid.NewGuid(), false, request);

            Assert.That(seen!.UserId, Is.EqualTo(fromToken));
        }

        // ---- P-46: the caller of a profile edit comes from the token ----

        [Test]
        public async Task AProfileEdit_TakesTheCallerFromTheToken_NotFromTheBody()
        {
            UpdatePatientProfileRequestModel? seen = null;
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<UpdatePatientProfileResponseModel>>(), It.IsAny<CancellationToken>()))
                .Callback<IRequest<UpdatePatientProfileResponseModel>, CancellationToken>((r, _) => seen = (UpdatePatientProfileRequestModel)r)
                .ReturnsAsync(new UpdatePatientProfileResponseModel { Success = true });
            var fromToken = Guid.NewGuid();
            var controller = new PatientProfileController(_mediator.Object, new Mock<ILogger<PatientProfileController>>().Object) { ControllerContext = As(fromToken) };

            await controller.UpdatePatientProfile(Guid.NewGuid(), "PTID1", new UpdatePatientProfileRequestModel { FullName = "Aarav Sharma", CallerUserId = Guid.NewGuid() });

            Assert.That(seen!.CallerUserId, Is.EqualTo(fromToken));
        }

        [Test]
        public async Task AProfileEdit_WithoutAToken_HasNoCaller_EvenIfTheBodyNamesOne()
        {
            UpdatePatientProfileRequestModel? seen = null;
            _mediator.Setup(m => m.Send(It.IsAny<IRequest<UpdatePatientProfileResponseModel>>(), It.IsAny<CancellationToken>()))
                .Callback<IRequest<UpdatePatientProfileResponseModel>, CancellationToken>((r, _) => seen = (UpdatePatientProfileRequestModel)r)
                .ReturnsAsync(new UpdatePatientProfileResponseModel { Success = true });
            var controller = new PatientProfileController(_mediator.Object, new Mock<ILogger<PatientProfileController>>().Object) { ControllerContext = As(null) };

            await controller.UpdatePatientProfile(Guid.NewGuid(), "PTID1", new UpdatePatientProfileRequestModel { FullName = "Aarav Sharma", CallerUserId = Guid.NewGuid() });

            Assert.That(seen!.CallerUserId, Is.Null);
        }
    }
}
