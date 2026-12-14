using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.Services.Unclaimed;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// Unclaimed doctors for Doctor Dekho (claude/unclaimed-doctors-design.md): doctors whose hospital is not on 1HMS, listed by the
    /// NexEagle team. Kept apart from /public/doctors on purpose: the WhatsApp bot books from that list, and an unclaimed doctor can
    /// never be booked instantly, only requested. Sending a request or a help call needs the patient's WhatsApp sign-in
    /// (/public/patient-auth); answers from WhatsApp buttons and the clinic's link use signed links instead.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [AllowAnonymous]
    [SkipHospitalAccessCheck]
    [ServiceFilter(typeof(PublicApiKeyFilter))]
    [EnableRateLimiting("PublicBookingPolicy")]
    public class PublicUnclaimedController : ControllerBase
    {
        private readonly IUnclaimedPublicService _service;
        private readonly IUnclaimedClaimService _claims;
        private readonly IPatientTokenValidator _patientTokenValidator;
        private readonly ILogger<PublicUnclaimedController> _logger;

        public PublicUnclaimedController(IUnclaimedPublicService service, IUnclaimedClaimService claims, IPatientTokenValidator patientTokenValidator, ILogger<PublicUnclaimedController> logger)
        {
            _claims = claims;
            _service = service;
            _patientTokenValidator = patientTokenValidator;
            _logger = logger;
        }

        private async Task<IActionResult> Safe(Func<Task<IActionResult>> work, string what)
        {
            try { return await work(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error {What}", what);
                return StatusCode(500, new { message = "Something went wrong. Please try again." });
            }
        }

        private IActionResult Answer(Result r) => r.Ok ? Ok(r.Data ?? new { ok = true }) : StatusCode(r.Code, new { message = r.Error, data = r.Data });

        private async Task<string?> PatientMobileAsync(CancellationToken ct)
        {
            var auth = await _patientTokenValidator.ValidateAsync(Request.Headers.Authorization.ToString(), ct);
            return auth.IsValid ? auth.Mobile : null;
        }

        // ---- Profiles (read) --------------------------------------------------------------------------------------------------

        [HttpGet("public/unclaimed/doctors")]
        [EnableRateLimiting("TrackVisitPolicy")]
        public Task<IActionResult> List([FromQuery] string? city, [FromQuery] string? specialtyCategory, [FromQuery] string? search,
            [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
            Safe(async () => Ok(await _service.ListAsync(city, specialtyCategory, search, page, pageSize, ct)), "listing unclaimed doctors");

        // A claimed doctor answers only { claimedDoctorId } so the page can redirect permanently to the partner page.
        [HttpGet("public/unclaimed/doctors/{doctorId:guid}")]
        [EnableRateLimiting("TrackVisitPolicy")]
        public Task<IActionResult> Get(Guid doctorId, CancellationToken ct) =>
            Safe(async () =>
            {
                var d = await _service.GetAsync(doctorId, ct);
                if (d == null) return NotFound(new { message = "Doctor not found." });
                return d.ClaimedDoctorId != null ? Ok(new { claimedDoctorId = d.ClaimedDoctorId }) : Ok(d);
            }, "reading an unclaimed doctor");

        [HttpGet("public/unclaimed/specialty-counts")]
        [EnableRateLimiting("TrackVisitPolicy")]
        public Task<IActionResult> SpecialtyCounts([FromQuery] string? city, CancellationToken ct) =>
            Safe(async () => Ok(await _service.SpecialtyCountsAsync(city, ct)), "counting unclaimed doctors");

        [HttpGet("public/unclaimed/doctors/{doctorId:guid}/alternatives")]
        [EnableRateLimiting("TrackVisitPolicy")]
        public Task<IActionResult> Alternatives(Guid doctorId, CancellationToken ct) =>
            Safe(async () => Ok(await _service.AlternativesAsync(doctorId, ct)), "reading partner alternatives");

        [HttpPost("public/unclaimed/leads")]
        [EnableRateLimiting("TrackVisitPolicy")]
        public Task<IActionResult> Lead([FromBody] LeadBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.LeadAsync(body, ct)), "recording a lead");

        [HttpPost("public/unclaimed/doctors/{doctorId:guid}/report")]
        public Task<IActionResult> Report(Guid doctorId, [FromBody] ReportBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.ReportAsync(doctorId, body, ct)), "reporting a profile");

        // ---- Claim this profile (no sign-in: the code goes to the clinic's number we already have) ----------------------------

        [HttpPost("public/unclaimed/doctors/{doctorId:guid}/claim")]
        [EnableRateLimiting("PatientAuthPolicy")]
        public Task<IActionResult> StartClaim(Guid doctorId, [FromBody] ClaimBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.StartAsync(doctorId, body, ct)), "starting a claim");

        [HttpPost("public/unclaimed/claims/{claimId:guid}/verify")]
        [EnableRateLimiting("PatientAuthPolicy")]
        public Task<IActionResult> VerifyClaim(Guid claimId, [FromBody] ClaimVerifyBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.VerifyAsync(claimId, body, ct)), "verifying a claim");

        [HttpPost("public/unclaimed/claims/{claimId:guid}/resend")]
        [EnableRateLimiting("PatientAuthPolicy")]
        public Task<IActionResult> ResendClaim(Guid claimId, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.ResendAsync(claimId, ct)), "resending a claim code");

        // ---- Requests (patient signed in) -------------------------------------------------------------------------------------

        [HttpPost("public/unclaimed/requests")]
        public Task<IActionResult> CreateRequest([FromBody] CreateRequestBody body, CancellationToken ct) =>
            Safe(async () =>
            {
                var mobile = await PatientMobileAsync(ct);
                if (mobile == null) return Unauthorized(new { message = "Please verify your number on WhatsApp first." });
                return Answer(await _service.CreateRequestAsync(mobile, body, ct));
            }, "sending an appointment request");

        /// <summary>A request with a name and mobile number but no WhatsApp code: the team calls the patient before the clinic.</summary>
        [HttpPost("public/unclaimed/requests/by-phone")]
        [EnableRateLimiting("PatientAuthPolicy")]
        public Task<IActionResult> CreateRequestByPhone([FromBody] CreateRequestBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.CreateUnverifiedRequestAsync(body, ct)), "sending an appointment request by phone");

        [HttpGet("public/unclaimed/requests/mine")]
        public Task<IActionResult> MyRequests(CancellationToken ct) =>
            Safe(async () =>
            {
                var mobile = await PatientMobileAsync(ct);
                if (mobile == null) return Unauthorized(new { message = "Please log in again." });
                return Ok(await _service.MyRequestsAsync(mobile, ct));
            }, "reading the patient's requests");

        [HttpPatch("public/unclaimed/requests/{requestId:guid}/cancel")]
        public Task<IActionResult> Cancel(Guid requestId, CancellationToken ct) =>
            Safe(async () =>
            {
                var mobile = await PatientMobileAsync(ct);
                if (mobile == null) return Unauthorized(new { message = "Please log in again." });
                return Answer(await _service.CancelAsync(mobile, requestId, ct));
            }, "cancelling a request");

        // ---- Answers from WhatsApp buttons (signed link) ----------------------------------------------------------------------

        [HttpGet("public/unclaimed/answers/{token}")]
        public Task<IActionResult> GetAnswer(string token, CancellationToken ct) =>
            Safe(async () => Answer(await _service.GetAnswerAsync(token, ct)), "reading an answer link");

        [HttpPost("public/unclaimed/answers/{token}")]
        public Task<IActionResult> PostAnswer(string token, [FromBody] AnswerBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.AnswerAsync(token, body, ct)), "recording an answer");

        // ---- Clinic link (phase 2) --------------------------------------------------------------------------------------------

        [HttpGet("public/unclaimed/clinic-link/{token}")]
        public Task<IActionResult> GetClinicLink(string token, CancellationToken ct) =>
            Safe(async () => Answer(await _service.GetClinicLinkAsync(token, ct)), "reading a clinic link");

        [HttpPost("public/unclaimed/clinic-link/{token}/answer")]
        public Task<IActionResult> AnswerClinicLink(string token, [FromBody] ClinicAnswerBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.AnswerClinicLinkAsync(token, body, ct)), "recording a clinic answer");

        [HttpPost("public/unclaimed/clinic-link/{token}/stop")]
        public Task<IActionResult> StopClinic(string token, CancellationToken ct) =>
            Safe(async () => Answer(await _service.StopClinicMessagesAsync(token, ct)), "stopping clinic messages");

        // ---- Help calls (option 5) --------------------------------------------------------------------------------------------

        [HttpPost("public/help-calls")]
        public Task<IActionResult> CreateHelpCall([FromBody] HelpCallBody body, CancellationToken ct) =>
            Safe(async () =>
            {
                var mobile = await PatientMobileAsync(ct);
                if (mobile == null) return Unauthorized(new { message = "Please verify your number on WhatsApp first." });
                return Answer(await _service.CreateHelpCallAsync(mobile, body, ct));
            }, "creating a help call");

        [HttpGet("public/help-calls/mine")]
        public Task<IActionResult> MyHelpCalls(CancellationToken ct) =>
            Safe(async () =>
            {
                var mobile = await PatientMobileAsync(ct);
                if (mobile == null) return Unauthorized(new { message = "Please log in again." });
                return Ok(await _service.MyHelpCallsAsync(mobile, ct));
            }, "reading the patient's help calls");
    }
}
