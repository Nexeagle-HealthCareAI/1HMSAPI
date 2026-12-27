using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Services.HospitalLink;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// Settings › Connected apps: a hospital's admin connects an app (NexMarket), ticks what it may do, gets its key once,
    /// and can change the permissions, pause, revoke and read every call it made. The key reaches only this hospital
    /// (see LinkController), so the hospital's own admin may issue it, unlike the platform-wide PublicApiClient keys.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Route("connected-apps")]
    [Authorize]
    [RequiresPermission("admin_panel")]
    public class ConnectedAppsController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ILogger<ConnectedAppsController> _logger;

        public ConnectedAppsController(AppDbContext db, ILogger<ConnectedAppsController> logger)
        {
            _db = db;
            _logger = logger;
        }

        public sealed class HospitalBody { public Guid HospitalId { get; set; } }
        public sealed class CreateBody
        {
            public Guid HospitalId { get; set; }
            public string? AppName { get; set; }
            public LinkScopes? Scopes { get; set; }
        }
        public sealed class ScopesBody
        {
            public Guid HospitalId { get; set; }
            public LinkScopes? Scopes { get; set; }
        }

        private async Task<string> WhoAsync() => await UserContextHelper.GetCurrentUserFullNameAsync(HttpContext) ?? "admin";

        private static string Status(HospitalLinkKey k) => k.RevokedAt != null ? "revoked" : k.PausedAt != null ? "paused" : "active";

        [HttpGet]
        public async Task<IActionResult> List([FromQuery] Guid hospitalId, CancellationToken ct)
        {
            if (hospitalId == Guid.Empty) return BadRequest(new { message = "hospitalId is needed." });
            var today = DateTime.UtcNow.Date;
            var keys = await _db.HospitalLinkKeys.AsNoTracking().Where(k => k.HospitalId == hospitalId).OrderBy(k => k.RevokedAt != null).ThenByDescending(k => k.CreatedAt).ToListAsync(ct);
            var keyIds = keys.Select(k => k.KeyId).ToList();
            var calls = await _db.HospitalLinkCalls.AsNoTracking().Where(c => keyIds.Contains(c.KeyId) && c.At >= today)
                .GroupBy(c => c.KeyId).Select(g => new { g.Key, n = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Ok(new
            {
                items = keys.Select(k => new
                {
                    id = k.KeyId, appName = k.AppName, keyHint = k.KeyHint, status = Status(k), scopes = LinkScopes.Parse(k.ScopesJson),
                    permissions = LinkScopes.Parse(k.ScopesJson).Names(), createdAt = k.CreatedAt, createdBy = k.CreatedBy,
                    lastUsedAt = k.LastUsedAt, callsToday = calls.TryGetValue(k.KeyId, out var n) ? n : 0,
                }),
            });
        }

        /// <summary>Doctors of this hospital, for the permission screen's doctor picker.</summary>
        [HttpGet("doctors")]
        public async Task<IActionResult> Doctors([FromQuery] Guid hospitalId, CancellationToken ct)
        {
            var rows = await (from d in _db.Doctors
                              join dd in _db.DoctorDepartments on d.DoctorID equals dd.DoctorID
                              join up in _db.UserProfiles on d.UserID equals up.UserID into ups
                              from up in ups.DefaultIfEmpty()
                              where dd.HospitalId == hospitalId
                              select new { id = d.DoctorID, name = up != null ? up.FullName : "Doctor" }).AsNoTracking().Distinct().OrderBy(x => x.name).ToListAsync(ct);
            return Ok(new { items = rows });
        }

        /// <summary>Makes a key with these permissions. The raw key is in this answer only; 1HMS keeps its hash.</summary>
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateBody body, CancellationToken ct)
        {
            if (body.HospitalId == Guid.Empty) return BadRequest(new { message = "hospitalId is needed." });
            var scopes = body.Scopes ?? new LinkScopes();
            if (scopes.Names().Count == 0) return BadRequest(new { message = "Tick at least one thing the app may do." });
            var name = string.IsNullOrWhiteSpace(body.AppName) ? "NexMarket" : body.AppName.Trim();
            if (name.Length > 60) name = name[..60];
            var raw = LinkKeys.NewKey();
            var now = DateTime.UtcNow;
            var who = await WhoAsync();
            var key = new HospitalLinkKey
            {
                KeyId = Guid.NewGuid(), HospitalId = body.HospitalId, AppName = name, KeyHash = LinkKeys.Hash(raw), KeyHint = LinkKeys.Hint(raw),
                ScopesJson = scopes.ToJson(), CreatedAt = now, CreatedBy = who, UpdatedAt = now, UpdatedBy = who,
            };
            _db.HospitalLinkKeys.Add(key);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Connected app {App} key {KeyId} made for hospital {HospitalId} by {Who}", name, key.KeyId, body.HospitalId, who);
            return Ok(new { id = key.KeyId, key = raw, keyHint = key.KeyHint, permissions = scopes.Names() });
        }

        private async Task<HospitalLinkKey?> FindAsync(Guid id, Guid hospitalId, CancellationToken ct) =>
            await _db.HospitalLinkKeys.FirstOrDefaultAsync(k => k.KeyId == id && k.HospitalId == hospitalId, ct);

        [HttpPut("{id:guid}/scopes")]
        public async Task<IActionResult> SetScopes(Guid id, [FromBody] ScopesBody body, CancellationToken ct)
        {
            var k = await FindAsync(id, body.HospitalId, ct);
            if (k == null) return NotFound();
            if (k.RevokedAt != null) return BadRequest(new { message = "This key was revoked. Make a new one." });
            k.ScopesJson = (body.Scopes ?? new LinkScopes()).ToJson();
            k.UpdatedAt = DateTime.UtcNow; k.UpdatedBy = await WhoAsync();
            await _db.SaveChangesAsync(ct);
            return Ok(new { ok = true, permissions = LinkScopes.Parse(k.ScopesJson).Names() });
        }

        [HttpPost("{id:guid}/pause")]
        public Task<IActionResult> Pause(Guid id, [FromBody] HospitalBody body, CancellationToken ct) => SetStateAsync(id, body.HospitalId, "pause", ct);

        [HttpPost("{id:guid}/resume")]
        public Task<IActionResult> Resume(Guid id, [FromBody] HospitalBody body, CancellationToken ct) => SetStateAsync(id, body.HospitalId, "resume", ct);

        [HttpPost("{id:guid}/revoke")]
        public Task<IActionResult> Revoke(Guid id, [FromBody] HospitalBody body, CancellationToken ct) => SetStateAsync(id, body.HospitalId, "revoke", ct);

        private async Task<IActionResult> SetStateAsync(Guid id, Guid hospitalId, string what, CancellationToken ct)
        {
            var k = await FindAsync(id, hospitalId, ct);
            if (k == null) return NotFound();
            if (k.RevokedAt != null) return BadRequest(new { message = "This key was already revoked." });
            var now = DateTime.UtcNow;
            if (what == "pause") k.PausedAt ??= now;
            else if (what == "resume") k.PausedAt = null;
            else k.RevokedAt = now;
            k.UpdatedAt = now; k.UpdatedBy = await WhoAsync();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Connected app key {KeyId}: {What} by {Who}", id, what, k.UpdatedBy);
            return Ok(new { ok = true, status = Status(k) });
        }

        /// <summary>Every call the app made, newest first, 50 a page, with the patient's name where a call was about one patient.</summary>
        [HttpGet("{id:guid}/activity")]
        public async Task<IActionResult> Activity(Guid id, [FromQuery] Guid hospitalId, [FromQuery] int page = 1, CancellationToken ct = default)
        {
            var k = await _db.HospitalLinkKeys.AsNoTracking().FirstOrDefaultAsync(x => x.KeyId == id && x.HospitalId == hospitalId, ct);
            if (k == null) return NotFound();
            page = Math.Max(1, page);
            var rows = await _db.HospitalLinkCalls.AsNoTracking().Where(c => c.KeyId == id).OrderByDescending(c => c.At).Skip((page - 1) * 50).Take(51).ToListAsync(ct);
            var more = rows.Count > 50;
            rows = rows.Take(50).ToList();
            var pids = rows.Where(r => r.PatientId != null).Select(r => r.PatientId!).Distinct().ToList();
            var names = (await _db.PatientRegistrations.AsNoTracking().Where(p => p.HospitalId == hospitalId && p.PatientId != null && pids.Contains(p.PatientId))
                .Select(p => new { p.PatientId, p.FullName }).ToListAsync(ct)).GroupBy(p => p.PatientId!).ToDictionary(g => g.Key, g => g.First().FullName);
            return Ok(new
            {
                items = rows.Select(r => new
                {
                    at = r.At, action = r.Action, what = Describe(r), patient = r.PatientId != null && names.TryGetValue(r.PatientId, out var n) ? n : null,
                    records = r.Records, result = r.Result,
                }),
                more,
            });
        }

        /// <summary>A plain line for the activity table.</summary>
        public static string Describe(HospitalLinkCall r) => r.Action switch
        {
            "whoami" => "Checked the connection",
            "appointments.book" => "Booked an OPD visit",
            "appointments.cancel" => "Cancelled an OPD visit",
            "appointments.reschedule" => "Moved an OPD visit",
            "admission.request" => "Admission request",
            "admission.list" => "Checked admission requests",
            "documents.list" when r.Detail != null && r.Detail.StartsWith("downloaded ", StringComparison.Ordinal) => "Downloaded " + r.Detail["downloaded ".Length..],
            "documents.list" => "Listed a patient's documents",
            "opd.pull" => $"Pulled {r.Records ?? 0} OPD records",
            "ipd.pull" => $"Pulled {r.Records ?? 0} IPD records",
            _ => r.Action,
        } + (r.Result == "refused" && r.Detail != null ? " (" + r.Detail + ")" : "");
    }
}
