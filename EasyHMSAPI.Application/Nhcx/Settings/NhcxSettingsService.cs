using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Settings
{
    public sealed class NhcxFacilityInput
    {
        public string? HfrId { get; set; }
        public string? IdentifierTypeCode { get; set; }
        public string? ParticipantCode { get; set; }
        public bool? RegistrationRequired { get; set; }
        public bool? CaptureMemberId { get; set; }
    }

    public sealed record NhcxFacilityView(string? HfrId, string? HfrFromAbdm, string EffectiveHfrId, string IdentifierTypeCode,
        string? ParticipantCode, string? GatewayDefaultCode, string? EffectiveParticipantCode, bool RegistrationRequired,
        bool CaptureMemberId, string Env, bool GatewayOpen, string? GatewayError, bool CanEdit, int PayerRows);

    public sealed record NhcxRegistryView(string? Code, string? Name, string? Status, bool StatusWarning, IReadOnlyList<string> Roles,
        bool RolesWarning, string? EndpointUrl, string? PublicUrl, string EndpointVerdict, string? RegistryFingerprint,
        string CertVerdict, string? Error, bool Hosted, IReadOnlyList<NhcxCheck>? Checks);

    public sealed record NhcxKeysView(IReadOnlyList<NhcxKeySlot> Slots, string? RegistryFingerprint, string RegistryMatches,
        bool ActiveKeyInline, bool CanRotate, string? Reason, string? RegistryError);

    /// <summary>
    /// The Claims settings screen (S19): the hospital's NHCX identity (D1), what the registry holds for it with the endpoint
    /// and certificate verdicts, registering the callback endpoint, the key slots and their rotation, and the re-check.
    /// Only the endpoint update and the certificate registration write to the registry.
    /// </summary>
    public sealed class NhcxSettingsService
    {
        public static readonly string[] IdentifierTypes = { "NHRR", "ROHINI", "PMJAY", "OIN", "PRN" };
        public const string EditPermission = "admin_panel";

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxPayerConfigs _payers;
        private readonly ILogger _logger;

        public NhcxSettingsService(AppDbContext db, NhcxGateway gateway, NhcxPayerConfigs payers, ILogger<NhcxSettingsService> logger)
        {
            _db = db;
            _gateway = gateway;
            _payers = payers;
            _logger = logger;
        }

        /// <summary>True when the user may change facility settings (the admin_panel permission, as the hospital letterhead uses).</summary>
        public async Task<bool> CanEditAsync(Guid? userId, CancellationToken ct)
        {
            if (userId == null) return false;
            return await _db.UserRoles.Where(ur => ur.UserID == userId.Value).SelectMany(ur => ur.Role.RolePermissions)
                .AnyAsync(rp => rp.IsAllowed && rp.PermissionKey == EditPermission, ct);
        }

        // ---------- card 1: facility profile ----------

        public async Task<NhcxFacilityView> GetAsync(Guid hospitalId, bool canEdit, CancellationToken ct)
        {
            var f = await _db.NhcxFacilities.AsNoTracking().FirstOrDefaultAsync(x => x.HospitalId == hospitalId, ct);
            var abdm = await AbdmHfrAsync(hospitalId, ct);
            var defaultCode = _gateway.IsOpen ? _gateway.Profiles!.Default.Code : null;
            var effectiveCode = !string.IsNullOrWhiteSpace(f?.ParticipantCode) ? f!.ParticipantCode : defaultCode;
            return new NhcxFacilityView(f?.HfrId, abdm, abdm ?? f?.HfrId ?? string.Empty, f?.IdentifierTypeCode ?? "NHRR",
                f?.ParticipantCode, defaultCode, effectiveCode, f?.RegistrationRequired ?? true, f?.CaptureMemberId ?? true,
                _gateway.Options.Env, _gateway.IsOpen, _gateway.OpenError, canEdit, await _payers.CountPayerRowsAsync(hospitalId, ct));
        }

        public async Task SaveAsync(Guid hospitalId, NhcxFacilityInput input, string? user, CancellationToken ct)
        {
            var f = await _db.NhcxFacilities.FirstOrDefaultAsync(x => x.HospitalId == hospitalId, ct);
            if (f == null)
            {
                f = new NhcxFacility { HospitalId = hospitalId };
                _db.NhcxFacilities.Add(f);
            }
            if (input.IdentifierTypeCode != null)
            {
                var t = input.IdentifierTypeCode.Trim().ToUpperInvariant();
                if (!IdentifierTypes.Contains(t)) throw new NhcxSettingsException("Choose the facility identifier type.");
                f.IdentifierTypeCode = t;
            }
            if (input.HfrId != null) f.HfrId = string.IsNullOrWhiteSpace(input.HfrId) ? null : input.HfrId.Trim();
            if (input.ParticipantCode != null)
            {
                var c = input.ParticipantCode.Trim();
                if (c.Length == 0) f.ParticipantCode = null;
                else
                {
                    var digits = c.EndsWith("@hcx", StringComparison.OrdinalIgnoreCase) ? c[..^4] : c;
                    if (digits.Length == 0 || !digits.All(char.IsLetterOrDigit))
                        throw new NhcxSettingsException("Write the participant code as its digits followed by @hcx.");
                    f.ParticipantCode = NhcxProtocol.NormalizeCode(c);
                }
            }
            if (input.RegistrationRequired.HasValue) f.RegistrationRequired = input.RegistrationRequired.Value;
            if (input.CaptureMemberId.HasValue) f.CaptureMemberId = input.CaptureMemberId.Value;
            f.UpdatedAt = DateTime.UtcNow;
            f.UpdatedBy = user;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("NHCX settings saved for hospital {Hospital} by {User}", hospitalId, user);
        }

        // ---------- card 2: participant registry ----------

        public async Task<NhcxRegistryView> RegistryAsync(Guid hospitalId, bool recheck, CancellationToken ct)
        {
            var view = await GetAsync(hospitalId, false, ct);
            var code = view.EffectiveParticipantCode;
            var publicUrl = string.IsNullOrWhiteSpace(_gateway.Options.PublicUrl) ? null : _gateway.Options.PublicUrl!.Trim();
            if (!_gateway.IsOpen)
                return Empty(code, publicUrl, "NHCX is not set up on this server: " + _gateway.OpenError, false);
            if (string.IsNullOrEmpty(code))
                return Empty(null, publicUrl, "Set the NHCX participant code first.", false);

            var own = _gateway.Profiles!.ByCode(code);
            var asker = own ?? _gateway.Profiles.Default;
            NhcxParticipantRecord rec;
            try { rec = await _gateway.Client!.FetchParticipantAsync(asker, code, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Empty(code, publicUrl, NhcxChecks.Explain(ex), own != null) with
                {
                    Checks = recheck ? await RecheckAsync(null, ct) : null,
                };
            }

            string? fp = null;
            var certVerdict = "unknown";
            try
            {
                var cert = await _gateway.Client!.FetchCertificateAsync(asker, code, ct);
                fp = NhcxKeyStore.Pretty(NhcxJwe.Fingerprint(cert.Key));
                var ownKey = own?.Key;
                certVerdict = ownKey == null ? "not-hosted"
                    : NhcxJwe.Fingerprint(cert.Key) == NhcxJwe.Fingerprint(ownKey) ? "match" : "mismatch";
            }
            catch (NhcxGatewayException ex) when (ex.Code == "CERT_NOT_FOUND") { certVerdict = "missing"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning("NHCX certificate lookup failed: {Error}", ex.Message); }

            var endpointVerdict = publicUrl == null ? "no-public-url"
                : string.IsNullOrWhiteSpace(rec.EndpointUrl) ? "elsewhere"
                : SameEndpoint(rec.EndpointUrl!, publicUrl) ? "reaches" : "elsewhere";

            return new NhcxRegistryView(rec.Code, rec.Name, rec.Status, !string.Equals(rec.Status, "Active", StringComparison.OrdinalIgnoreCase),
                rec.Roles, !rec.Roles.Any(r => string.Equals(r, "provider", StringComparison.OrdinalIgnoreCase)), rec.EndpointUrl, publicUrl,
                endpointVerdict, fp, certVerdict, null, own != null, recheck ? await RecheckAsync(rec.EndpointUrl, ct) : null);
        }

        private static NhcxRegistryView Empty(string? code, string? publicUrl, string error, bool hosted)
            => new(code, null, null, false, Array.Empty<string>(), false, null, publicUrl, publicUrl == null ? "no-public-url" : "unknown",
                null, "unknown", error, hosted, null);

        /// <summary>The registered endpoint reaches this gateway when it equals the public URL, bare or with /in (slashes trimmed, case ignored).</summary>
        public static bool SameEndpoint(string registered, string publicUrl)
        {
            static string N(string u) => u.Trim().TrimEnd('/').ToLowerInvariant();
            var r = N(registered);
            var p = N(publicUrl);
            return r == p || r == p + "/in" || (p.EndsWith("/in") && r == p[..^3]);
        }

        /// <summary>Re-check: G11 checks 1 to 4 and, when an endpoint is registered, the probe. Reports only.</summary>
        private async Task<IReadOnlyList<NhcxCheck>> RecheckAsync(string? endpoint, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            var report = await NhcxChecks.RunAsync(_gateway, cts.Token);
            var checks = report.Checks.ToList();
            var url = report.Participant?.EndpointUrl ?? endpoint;
            if (!string.IsNullOrWhiteSpace(url)) checks.Add(await NhcxChecks.TestEndpointAsync(_gateway, url!, ct));
            return checks;
        }

        /// <summary>Update the registry: register the typed endpoint, else this gateway's public URL.</summary>
        public async Task<string> RegisterEndpointAsync(Guid hospitalId, string? endpointUrl, string? user, CancellationToken ct)
        {
            var profile = await OwnProfileAsync(hospitalId, ct);
            var url = string.IsNullOrWhiteSpace(endpointUrl) ? _gateway.Options.PublicUrl?.Trim() : endpointUrl!.Trim();
            if (string.IsNullOrEmpty(url)) throw new NhcxSettingsException("The gateway has no public URL; give the endpoint to register.");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                throw new NhcxSettingsException("The endpoint must be an https URL.");
            try { await _gateway.Client!.UpdateParticipantAsync(profile, new JsonObject { ["endpoint_url"] = url }, ct); }
            catch (NhcxGatewayException ex) { throw new NhcxSettingsException(ex.Message, 502); }
            _logger.LogInformation("NHCX endpoint for {Participant} registered as {Url} by {User}", profile.Code, url, user);
            return url;
        }

        // ---------- card 3: encryption keys ----------

        public async Task<NhcxKeysView> KeysAsync(Guid hospitalId, CancellationToken ct)
        {
            if (!_gateway.IsOpen) return new NhcxKeysView(Array.Empty<NhcxKeySlot>(), null, "unknown", false, false,
                "NHCX is not set up on this server: " + _gateway.OpenError, null);
            var (canRotate, reason) = await RotationAllowedAsync(hospitalId, ct);
            var slots = _gateway.Keys!.Slots();
            string? fp = null;
            var matches = "unknown";
            string? error = null;
            try
            {
                var d = _gateway.Profiles!.Default;
                var cert = await _gateway.Client!.FetchCertificateAsync(d, d.Code, ct);
                fp = NhcxKeyStore.Pretty(NhcxJwe.Fingerprint(cert.Key));
                matches = slots.FirstOrDefault(s => s.Fingerprint == fp)?.Name switch
                {
                    "active" => "active",
                    "staged" => "staged",
                    "previous" => "previous",
                    _ => "neither",
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { error = NhcxChecks.Explain(ex); }
            return new NhcxKeysView(slots, fp, matches, _gateway.Keys.ActiveKeyInline, canRotate, reason, error);
        }

        /// <summary>One rotation step: stage, register, activate or retire.</summary>
        public async Task<string> RotateAsync(Guid hospitalId, string? action, string? privateKey, string? certificate, string? user, CancellationToken ct)
        {
            var (ok, reason) = await RotationAllowedAsync(hospitalId, ct);
            if (!ok) throw new NhcxSettingsException(reason!);
            var keys = _gateway.Keys!;
            try
            {
                switch ((action ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "stage":
                        keys.Stage(privateKey, certificate);
                        _logger.LogInformation("NHCX key staged by {User}", user);
                        return "Key staged. Register its certificate, then activate it.";
                    case "register":
                        var pem = keys.StagedCertificatePem();
                        await _gateway.Client!.UpdateParticipantAsync(_gateway.Profiles!.Default, new JsonObject { ["encryption_cert"] = pem }, ct);
                        _logger.LogInformation("NHCX staged certificate registered by {User}", user);
                        return "Certificate registered. Payers now encrypt with it; activate the key.";
                    case "activate":
                        keys.Activate();
                        _logger.LogInformation("NHCX staged key activated by {User}", user);
                        return "Key activated. The previous key still opens messages until it is retired.";
                    case "retire":
                        keys.Retire();
                        _logger.LogInformation("NHCX previous key retired by {User}", user);
                        return "Previous key retired.";
                    default:
                        throw new NhcxSettingsException("Choose a step: stage, register, activate or retire.");
                }
            }
            catch (NhcxGatewayException ex) { throw new NhcxSettingsException(ex.Message, ex.Code == NhcxKeyStore.Refusal ? 400 : 502); }
        }

        /// <summary>
        /// The gateway's keys belong to its main participant, so only the hospital using that participant code rotates them;
        /// every other hospital sees the slots read-only.
        /// </summary>
        private async Task<(bool, string?)> RotationAllowedAsync(Guid hospitalId, CancellationToken ct)
        {
            if (!_gateway.IsOpen) return (false, "NHCX is not set up on this server.");
            var view = await GetAsync(hospitalId, false, ct);
            var d = _gateway.Profiles!.Default;
            if (!NhcxProtocol.SameCode(view.EffectiveParticipantCode, d.Code))
                return (false, $"The encryption keys belong to participant {d.Code}; they are changed from the hospital that uses that code.");
            return (true, null);
        }

        private async Task<NhcxProfile> OwnProfileAsync(Guid hospitalId, CancellationToken ct)
        {
            if (!_gateway.IsOpen) throw new NhcxSettingsException("NHCX is not set up on this server: " + _gateway.OpenError, 503);
            var view = await GetAsync(hospitalId, false, ct);
            return _gateway.Profiles!.ByCode(view.EffectiveParticipantCode)
                   ?? throw new NhcxSettingsException(
                       $"This server does not send as {view.EffectiveParticipantCode}, so its registry record cannot be changed from here.");
        }

        private async Task<string?> AbdmHfrAsync(Guid hospitalId, CancellationToken ct)
        {
            var hip = await _db.AbdmFacilities.AsNoTracking().Where(a => a.HospitalId == hospitalId).Select(a => a.HipId).FirstOrDefaultAsync(ct);
            return string.IsNullOrWhiteSpace(hip) ? null : hip.Trim();
        }
    }
}
