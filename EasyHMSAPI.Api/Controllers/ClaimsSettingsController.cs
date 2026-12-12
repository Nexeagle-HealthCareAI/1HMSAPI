using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Nhcx.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// Claims settings (NHA nhcx-full S19) and payer configuration (S20), under Claims. Everyone on the hospital's claims desk
    /// may read and re-check; changes need the admin_panel permission. Every route takes the hospitalId, which the hospital
    /// access filter checks against the user's memberships.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Authorize]
    [Route("claims/settings")]
    public class ClaimsSettingsController : ControllerBase
    {
        private readonly NhcxSettingsService _settings;
        private readonly NhcxParticipantMaster _participants;
        private readonly NhcxPayerConfigs _payers;
        private readonly ILogger<ClaimsSettingsController> _logger;

        public ClaimsSettingsController(NhcxSettingsService settings, NhcxParticipantMaster participants, NhcxPayerConfigs payers,
            ILogger<ClaimsSettingsController> logger)
        {
            _settings = settings;
            _participants = participants;
            _payers = payers;
            _logger = logger;
        }

        public sealed class EndpointRequest { public string? EndpointUrl { get; set; } }
        public sealed class KeyRequest { public string? Action { get; set; } public string? PrivateKey { get; set; } public string? Certificate { get; set; } }
        public sealed class AddPayerRequest { public string? PayerCode { get; set; } public string? Base { get; set; } }

        // ---------- S19 ----------

        [HttpGet]
        public Task<IActionResult> Get([FromQuery] Guid hospitalId, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var canEdit = await _settings.CanEditAsync(UserContextHelper.GetUserId(User), ct);
            return Ok(await _settings.GetAsync(hospitalId, canEdit, ct));
        });

        [HttpPost]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> Save([FromQuery] Guid hospitalId, [FromBody] NhcxFacilityInput body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            await _settings.SaveAsync(hospitalId, body, await UserName(ct), ct);
            return Ok(new { Success = true, Message = "Claims settings saved." });
        });

        [HttpGet("registry")]
        public Task<IActionResult> Registry([FromQuery] Guid hospitalId, [FromQuery] bool recheck, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _settings.RegistryAsync(hospitalId, recheck, ct)));

        [HttpPost("endpoint")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> Endpoint([FromQuery] Guid hospitalId, [FromBody] EndpointRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var url = await _settings.RegisterEndpointAsync(hospitalId, body.EndpointUrl, await UserName(ct), ct);
            return Ok(new { Success = true, Message = $"The registry now delivers to {url}." });
        });

        [HttpGet("keys")]
        public Task<IActionResult> Keys([FromQuery] Guid hospitalId, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _settings.KeysAsync(hospitalId, ct)));

        [HttpPost("keys")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> Rotate([FromQuery] Guid hospitalId, [FromBody] KeyRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var message = await _settings.RotateAsync(hospitalId, body.Action, body.PrivateKey, body.Certificate, await UserName(ct), ct);
            return Ok(new { Success = true, Message = message });
        });

        [HttpGet("participants")]
        public Task<IActionResult> Participants([FromQuery] Guid hospitalId, [FromQuery] string? role, [FromQuery] string? kind,
            [FromQuery] string? search, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _participants.SummaryAsync(role, kind, search, DateTimeOffset.UtcNow, ct)));

        [HttpPost("participants/refresh")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> RefreshParticipants([FromQuery] Guid hospitalId, CancellationToken ct) => Run(hospitalId, async () =>
        {
            try
            {
                var (payers, tpas) = await _participants.RefreshAsync(DateTimeOffset.UtcNow, ct);
                return Ok(new { Success = true, Message = $"Participant list refreshed: {payers} payers, {tpas} TPAs." });
            }
            catch (Application.Nhcx.Gateway.NhcxGatewayException ex)
            {
                return StatusCode(502, new { Success = false, Message = "The registry could not be read, so nothing changed: " + ex.Message });
            }
        });

        // ---------- S20 ----------

        [HttpGet("payers")]
        public Task<IActionResult> Payers([FromQuery] Guid hospitalId, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _payers.ListAsync(hospitalId, ct)));

        [HttpGet("payers/{id:int}")]
        public Task<IActionResult> Payer([FromQuery] Guid hospitalId, int id, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _payers.GetAsync(hospitalId, id, ct)));

        [HttpPost("payers")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> AddPayer([FromQuery] Guid hospitalId, [FromBody] AddPayerRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var id = await _payers.AddAsync(hospitalId, body.PayerCode, body.Base, await UserName(ct), ct);
            var detail = await _payers.GetAsync(hospitalId, id, ct);
            return Ok(new { Success = true, Id = id, Message = $"Configuration added for {detail.PayerName}." });
        });

        [HttpPut("payers/{id:int}")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> SavePayer([FromQuery] Guid hospitalId, int id, [FromBody] NhcxPayerConfigInput body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            await _payers.SaveAsync(hospitalId, id, body, await UserName(ct), ct);
            return Ok(new { Success = true, Message = "Payer configuration saved." });
        });

        [HttpDelete("payers/{id:int}")]
        [RequiresPermission(NhcxSettingsService.EditPermission)]
        public Task<IActionResult> DeletePayer([FromQuery] Guid hospitalId, int id, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var (name, baseKind) = await _payers.DeleteAsync(hospitalId, id, await UserName(ct), ct);
            return Ok(new { Success = true, Message = $"Configuration removed; {name} follows the {baseKind.ToUpperInvariant()} default." });
        });

        // ---------- helpers ----------

        private async Task<IActionResult> Run(Guid hospitalId, Func<Task<IActionResult>> action)
        {
            if (hospitalId == Guid.Empty) return BadRequest(new { Success = false, Message = "HospitalId is required." });
            try { return await action(); }
            catch (NhcxSettingsException ex) { return StatusCode(ex.Status, new { Success = false, ex.Message }); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Claims settings request failed for hospital {HospitalId}", hospitalId);
                return StatusCode(500, new { Success = false, Message = "Something went wrong while handling the claims settings." });
            }
        }

        private async Task<string?> UserName(CancellationToken ct)
            => await UserContextHelper.GetCurrentUserFullNameAsync(HttpContext, ct) ?? User.Identity?.Name;
    }
}
