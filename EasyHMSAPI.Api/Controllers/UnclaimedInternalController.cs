using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Services.Unclaimed;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// Unclaimed doctors for the CMS (server-to-server through NexeagleCMSAPI, shared key), like the Health Wiki's internal routes.
    /// The CMS says who acted in X-Actor, and sends X-Show-Mobile: true only for users allowed to see patient numbers
    /// (requests.handle); everyone else sees them masked.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Route("internal/unclaimed")]
    [AllowAnonymous]
    [SkipHospitalAccessCheck]
    [ServiceFilter(typeof(InternalApiKeyFilter))]
    [EnableRateLimiting("PerIpPolicy")]
    public class UnclaimedInternalController : ControllerBase
    {
        private readonly IUnclaimedAdminService _service;
        private readonly IUnclaimedJobRunner _job;
        private readonly IUnclaimedClaimService _claims;
        private readonly IUnclaimedTodayService _today;
        private readonly IDoctorDekhoOverviewService _overview;
        private readonly ILogger<UnclaimedInternalController> _logger;

        public UnclaimedInternalController(IUnclaimedAdminService service, IUnclaimedJobRunner job, IUnclaimedClaimService claims, IUnclaimedTodayService today, IDoctorDekhoOverviewService overview, ILogger<UnclaimedInternalController> logger)
        {
            _claims = claims;
            _today = today;
            _overview = overview;
            _service = service;
            _job = job;
            _logger = logger;
        }

        private string Actor()
        {
            var a = Request.Headers["X-Actor"].ToString();
            return string.IsNullOrWhiteSpace(a) ? "cms" : a.Trim();
        }

        private bool ShowMobile() => string.Equals(Request.Headers["X-Show-Mobile"].ToString(), "true", StringComparison.OrdinalIgnoreCase);

        private async Task<IActionResult> Safe(Func<Task<IActionResult>> work, string what)
        {
            try { return await work(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error {What}", what);
                return StatusCode(500, new { message = "An error occurred. Try again." });
            }
        }

        private IActionResult Answer(Result r) => r.Ok ? Ok(r.Data ?? new { ok = true }) : StatusCode(r.Code, new { message = r.Error, data = r.Data });

        public sealed class ReasonBody { public string? Reason { get; set; } }
        public sealed class AssignBody { public string? To { get; set; } }
        public sealed class ClaimBody { public Guid DoctorId { get; set; } }
        public sealed class NoteBody { public string? Note { get; set; } }

        [HttpGet("summary")]
        public Task<IActionResult> Summary(CancellationToken ct) => Safe(async () => Ok(await _service.SummaryAsync(ct)), "reading the summary");

        [HttpGet("specialties")]
        public Task<IActionResult> Specialties(CancellationToken ct) => Safe(async () => Ok(await _service.SpecialtiesAsync(ct)), "listing specialties");

        // ---- Clinics ----------------------------------------------------------------------------------------------------------

        [HttpGet("clinics")]
        public Task<IActionResult> Clinics([FromQuery] string? city, [FromQuery] string? search, CancellationToken ct) =>
            Safe(async () => Ok(await _service.ListClinicsAsync(city, search, ct)), "listing clinics");

        [HttpGet("clinics/{id:guid}")]
        public Task<IActionResult> Clinic(Guid id, CancellationToken ct) =>
            Safe(async () => (await _service.GetClinicAsync(id, ct)) is { } c ? Ok(c) : NotFound(new { message = "Clinic not found." }), "reading a clinic");

        [HttpPost("clinics")]
        public Task<IActionResult> SaveClinic([FromBody] ClinicWrite body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.SaveClinicAsync(body, Actor(), ct)), "saving a clinic");

        // ---- Doctors ----------------------------------------------------------------------------------------------------------

        [HttpGet("doctors")]
        public Task<IActionResult> Doctors([FromQuery] string? status, [FromQuery] string? city, [FromQuery] Guid? specialityId, [FromQuery] bool recheck,
            [FromQuery] bool flagged, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
            Safe(async () =>
            {
                var (rows, total) = await _service.ListDoctorsAsync(status, city, specialityId, recheck, flagged, search, page, pageSize, ct);
                return Ok(new { items = rows, total, page, pageSize });
            }, "listing unclaimed doctors");

        [HttpGet("doctors/{id:guid}")]
        public Task<IActionResult> Doctor(Guid id, CancellationToken ct) =>
            Safe(async () => (await _service.GetDoctorAsync(id, ct)) is { } d ? Ok(d) : NotFound(new { message = "Doctor not found." }), "reading a doctor");

        [HttpPost("doctors")]
        public Task<IActionResult> CreateDoctor([FromBody] DoctorWrite body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.SaveDoctorAsync(null, body, Actor(), ct)), "creating a doctor");

        [HttpPut("doctors/{id:guid}")]
        public Task<IActionResult> UpdateDoctor(Guid id, [FromBody] DoctorWrite body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.SaveDoctorAsync(id, body, Actor(), ct)), "updating a doctor");

        [HttpPost("doctors/{id:guid}/publish")]
        public Task<IActionResult> Publish(Guid id, CancellationToken ct) =>
            Safe(async () => Answer(await _service.PublishAsync(id, Actor(), ct)), "publishing a doctor");

        [HttpPost("doctors/{id:guid}/delist")]
        public Task<IActionResult> Delist(Guid id, [FromBody] ReasonBody? body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.DelistAsync(id, body?.Reason, Actor(), ct)), "delisting a doctor");

        [HttpPost("doctors/{id:guid}/verified")]
        public Task<IActionResult> Verified(Guid id, CancellationToken ct) =>
            Safe(async () => Answer(await _service.MarkVerifiedAsync(id, Actor(), ct)), "marking a doctor checked");

        [HttpPost("doctors/{id:guid}/registration-checked")]
        public Task<IActionResult> RegistrationChecked(Guid id, CancellationToken ct) =>
            Safe(async () => Answer(await _service.MarkRegistrationCheckedAsync(id, Actor(), ct)), "marking a registration checked");

        [HttpPost("doctors/{id:guid}/clear-flag")]
        public Task<IActionResult> ClearFlag(Guid id, CancellationToken ct) =>
            Safe(async () => Answer(await _service.ClearFlagAsync(id, Actor(), ct)), "clearing a review flag");

        [HttpPost("doctors/{id:guid}/claim")]
        public Task<IActionResult> Claim(Guid id, [FromBody] ClaimBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.ClaimAsync(id, body.DoctorId, Actor(), ct)), "linking a claimed doctor");

        // Rows already read from Excel by the CMS. Without commit=true nothing is saved: the answer is the row-by-row check.
        [HttpPost("import")]
        public Task<IActionResult> Import([FromBody] List<ImportRow> rows, [FromQuery] bool commit, CancellationToken ct) =>
            Safe(async () => Answer(await _service.ImportAsync(rows ?? new(), commit, Actor(), ct)), "importing doctors");

        [HttpGet("import/template")]
        public IActionResult ImportTemplate() =>
            File(UnclaimedImportFile.Template(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "unclaimed-doctors-template.xlsx");

        // The filled-in template (.xlsx or .csv, up to 2 MB). Same check and commit as /import.
        [HttpPost("import/file")]
        [RequestSizeLimit(2_000_000)]
        public Task<IActionResult> ImportFile(IFormFile file, [FromQuery] bool commit, CancellationToken ct) =>
            Safe(async () =>
            {
                if (file == null || file.Length == 0) return BadRequest(new { message = "Choose the filled-in template." });
                List<ImportRow> rows;
                try
                {
                    using var stream = file.OpenReadStream();
                    rows = UnclaimedImportFile.Read(stream, file.FileName);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
                {
                    return BadRequest(new { message = ex is InvalidOperationException ? ex.Message : "The file could not be read. Use the template." });
                }
                if (rows.Count == 0) return BadRequest(new { message = "The file has no rows under the headings." });
                return Answer(await _service.ImportAsync(rows, commit, Actor(), ct));
            }, "importing a file");

        // ---- Requests ---------------------------------------------------------------------------------------------------------

        [HttpGet("requests")]
        public Task<IActionResult> Requests([FromQuery] string? status, [FromQuery] bool overdue, [FromQuery] string? assignedTo, CancellationToken ct) =>
            Safe(async () => Ok(await _service.RequestQueueAsync(status, overdue, assignedTo, ShowMobile(), ct)), "listing requests");

        [HttpGet("requests/{id:guid}")]
        public Task<IActionResult> GetRequest(Guid id, CancellationToken ct) =>
            Safe(async () => (await _service.GetRequestAsync(id, ShowMobile(), ct)) is { } r ? Ok(r) : NotFound(new { message = "Request not found." }), "reading a request");

        [HttpPost("requests/{id:guid}/assign")]
        public Task<IActionResult> AssignRequest(Guid id, [FromBody] AssignBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.AssignRequestAsync(id, body?.To, Actor(), ct)), "assigning a request");

        [HttpPost("requests/{id:guid}/outcome")]
        public Task<IActionResult> RequestOutcome(Guid id, [FromBody] OutcomeBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.RequestOutcomeAsync(id, body, Actor(), ct)), "recording a request outcome");

        // ---- Help calls -------------------------------------------------------------------------------------------------------

        [HttpGet("help-calls")]
        public Task<IActionResult> HelpCalls([FromQuery] string? status, [FromQuery] string? assignedTo, CancellationToken ct) =>
            Safe(async () => Ok(await _service.HelpCallQueueAsync(status, assignedTo, ShowMobile(), ct)), "listing help calls");

        [HttpGet("help-calls/{id:guid}")]
        public Task<IActionResult> HelpCall(Guid id, CancellationToken ct) =>
            Safe(async () => (await _service.GetHelpCallAsync(id, ShowMobile(), ct)) is { } c ? Ok(c) : NotFound(new { message = "Help call not found." }), "reading a help call");

        [HttpPost("help-calls/{id:guid}/assign")]
        public Task<IActionResult> AssignHelpCall(Guid id, [FromBody] AssignBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.AssignHelpCallAsync(id, body?.To, Actor(), ct)), "assigning a help call");

        [HttpPost("help-calls/{id:guid}/outcome")]
        public Task<IActionResult> HelpCallOutcome(Guid id, [FromBody] HelpCallOutcomeBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.HelpCallOutcomeAsync(id, body, Actor(), ct)), "recording a help call outcome");

        // ---- Claims and Link to 1HMS ---------------------------------------------------------------------------------------

        // The Doctor Dekho section's Overview: numbers, search to visit, empty specialty-and-town pages, clinics ready for 1HMS.
        [HttpGet("overview")]
        public Task<IActionResult> Overview([FromQuery] int days, CancellationToken ct) =>
            Safe(async () => Ok(await _overview.GetAsync(days, ct)), "building the Doctor Dekho overview");

        // Today: every open piece of work in one list, most urgent first. mine=true: mine and nobody's.
        [HttpGet("today")]
        public Task<IActionResult> Today([FromQuery] bool mine, CancellationToken ct) =>
            Safe(async () => Ok(await _today.ListAsync(mine ? Actor() : null, ShowMobile(), ct)), "listing today's work");

        // Is this doctor already listed? Same registration number, or a similar name in the same town.
        [HttpGet("doctors/duplicates")]
        public Task<IActionResult> Duplicates([FromQuery] string? name, [FromQuery] string? registrationNumber, [FromQuery] string? city, [FromQuery] Guid? except, CancellationToken ct) =>
            Safe(async () => Ok(await _today.DuplicatesAsync(name, registrationNumber, city, except, ct)), "checking for duplicates");

        // view: check (default: verified or needs a call), waiting, approved, rejected, hms (interested in 1HMS)
        [HttpGet("claims")]
        public Task<IActionResult> Claims([FromQuery] string? view, CancellationToken ct) =>
            Safe(async () => Ok(await _claims.ListAsync(view, ct)), "listing claims");

        [HttpPost("claims/{id:guid}/approve")]
        public Task<IActionResult> ApproveClaim(Guid id, [FromBody] ClaimDecisionBody? body, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.ApproveAsync(id, body?.Note, Actor(), ct)), "approving a claim");

        [HttpPost("claims/{id:guid}/reject")]
        public Task<IActionResult> RejectClaim(Guid id, [FromBody] ClaimDecisionBody? body, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.RejectAsync(id, body?.Note, Actor(), ct)), "rejecting a claim");

        [HttpPost("claims/{id:guid}/one-hms")]
        public Task<IActionResult> OneHms(Guid id, [FromBody] OneHmsBody body, CancellationToken ct) =>
            Safe(async () => Answer(await _claims.SetOneHmsAsync(id, body?.Status, Actor(), ct)), "recording 1HMS interest");

        // 1HMS doctors who could be this unclaimed doctor, for Link to 1HMS (a person confirms; then POST doctors/{id}/claim).
        [HttpGet("doctors/{id:guid}/link-candidates")]
        public Task<IActionResult> LinkCandidates(Guid id, CancellationToken ct) =>
            Safe(async () => Ok(await _claims.LinkCandidatesAsync(id, ct)), "suggesting 1HMS doctors");

        // ---- Follow-ups -------------------------------------------------------------------------------------------------------

        [HttpGet("follow-ups/counts")]
        public Task<IActionResult> FollowUpCounts(CancellationToken ct) => Safe(async () => Ok(await _service.FollowUpCountsAsync(ct)), "counting follow-ups");

        // view: today, waiting, noshow, feedback, due. Clinics ready for sales: follow-ups/sales.
        [HttpGet("follow-ups")]
        public Task<IActionResult> FollowUps([FromQuery] string view, CancellationToken ct) =>
            Safe(async () => Ok(await _service.FollowUpsAsync(view ?? "today", ShowMobile(), ct)), "listing follow-ups");

        [HttpGet("follow-ups/sales")]
        public Task<IActionResult> Sales(CancellationToken ct) => Safe(async () => Ok(await _service.SalesReadyAsync(ct)), "listing clinics ready for sales");

        [HttpPost("follow-ups/{id:guid}/handled")]
        public Task<IActionResult> Handled(Guid id, [FromBody] NoteBody? body, CancellationToken ct) =>
            Safe(async () => Answer(await _service.MarkFollowUpHandledAsync(id, body?.Note, Actor(), ct)), "closing a follow-up");

        // Runs the job now (timers, reminders, "did you go", summaries, upkeep) and says what it did. It also runs every 5 minutes
        // when switched on in Night Jobs.
        [HttpPost("job/run")]
        public Task<IActionResult> RunJob(CancellationToken ct) => Safe(async () => Ok(await _job.RunAsync(DateTime.UtcNow, ct)), "running the unclaimed job");
    }
}
