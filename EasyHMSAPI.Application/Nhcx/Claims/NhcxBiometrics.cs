using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>One attempt as the screen sees it: never a token, only whether it is live and whether it can be refreshed.</summary>
    public sealed record NhcxBioAttempt(int Id, string Stage, string Method, string Status, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt,
        bool TokenValid, bool Refreshable, DateTimeOffset? TokenExpiresAt, DateTimeOffset? RefreshExpiresAt, string? Message);

    public sealed record NhcxBioView(bool Required, string Stage, IReadOnlyList<NhcxBioAttempt> Attempts, NhcxBioAttempt? Preauth,
        NhcxBioAttempt? Discharge, string? Refusal);

    /// <summary>The answer to init, capture and verify: the attempt, and for face the QR page or the capture state.</summary>
    public sealed record NhcxBioStep(NhcxBioAttempt Attempt, string? QrUrl, string? CaptureStatus, string Message);

    /// <summary>The ABDM biometric service as this desk calls it. A seam so tests can answer without the network.</summary>
    public interface INhcxBioService
    {
        Task<(int Status, string Body)> SendAsync(HttpMethod method, string url, JsonNode? body, IDictionary<string, string> headers, CancellationToken ct);
    }

    /// <summary>The real service: plain JSON over the gateway's client, with ABDM's session token (G3) as the bearer.</summary>
    public sealed class NhcxBioHttpService : INhcxBioService
    {
        private readonly NhcxGateway _gateway;

        public NhcxBioHttpService(NhcxGateway gateway) => _gateway = gateway;

        public async Task<(int Status, string Body)> SendAsync(HttpMethod method, string url, JsonNode? body, IDictionary<string, string> headers, CancellationToken ct)
        {
            if (!_gateway.IsOpen) throw new NhcxSettingsException("The NHCX connection is not open, so the biometric service cannot be reached.", 503);
            var token = await _gateway.Client!.TokenAsync(_gateway.Profiles!.Default, ct);
            using var req = new HttpRequestMessage(method, url);
            if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            try
            {
                using var res = await _gateway.Http().SendAsync(req, ct);
                return ((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                throw new NhcxSettingsException("The ABDM biometric service could not be reached; try again in a minute.", 502);
            }
        }
    }

    /// <summary>
    /// A18 and D31: proof that the beneficiary was at the hospital. The desk authenticates the beneficiary against their ABHA by
    /// fingerprint, iris or face; the user token that results rides on the sends to the insurer at its stage (Preauth: the
    /// eligibility check and the pre-authorisation; Discharge: the claim). Required where the payer's adapter requires proof of
    /// presence or the plan asks for the Aadhaar proof of identity (ADN); optional for anyone else. Tokens never leave the server.
    /// </summary>
    public sealed class NhcxBiometrics
    {
        public const string Preauth = "Preauth";
        public const string Discharge = "Discharge";
        private static readonly string[] Methods = { "FINGERPRINT", "IRIS", "FACE_AUTH" };
        private static readonly IReadOnlyDictionary<string, string> MethodWords = new Dictionary<string, string>
        {
            ["FINGERPRINT"] = "fingerprint", ["IRIS"] = "iris", ["FACE_AUTH"] = "face",
        };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxPreauthDraft _draft;
        private readonly INhcxBioService _service;
        private readonly ILogger<NhcxBiometrics> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxBiometrics(AppDbContext db, NhcxGateway gateway, NhcxPreauthDraft draft, INhcxBioService service,
            ILogger<NhcxBiometrics> logger, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _gateway = gateway;
            _draft = draft;
            _service = service;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private NhcxOptions Options => _gateway.Options;

        // ================= the card =================

        public async Task<NhcxBioView> ViewAsync(NhcxClaim claim, string? askedStage, CancellationToken ct)
        {
            var required = await _draft.RequiresProofAsync(claim, ct);
            var stage = StageFor(claim, askedStage);
            string? refusal = string.IsNullOrWhiteSpace(claim.PayerId) ? "Choose the payer the authentication is for." : null;
            var rows = await Owned(_db, claim).AsNoTracking().OrderByDescending(r => r.Id).ToListAsync(ct);
            var now = _now();
            NhcxBioAttempt? Current(string s) => Pick(rows, claim.PayerId, s, now) is { } r ? Shape(r, now) : null;
            return new NhcxBioView(required, stage, rows.Select(r => Shape(r, now)).ToList(), Current(Preauth), Current(Discharge), refusal);
        }

        // ================= init, capture, verify, refresh =================

        public async Task<NhcxBioStep> InitAsync(NhcxClaim claim, string? askedStage, string? method, string? user, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(claim.PayerId)) throw new NhcxSettingsException("Choose the payer the authentication is for.");
            if (askedStage != null && askedStage is not (Preauth or Discharge)) throw new NhcxSettingsException("Choose the stage of the stay: Preauth or Discharge.");
            var stage = StageFor(claim, askedStage);
            method = method?.Trim().ToUpperInvariant();
            if (method == null || !Methods.Contains(method)) throw new NhcxSettingsException("Choose fingerprint, iris or face.");
            var abha = Digits(claim.AbhaNumber);
            if (method != "FACE_AUTH" && abha.Length != 14)
                throw new NhcxSettingsException("A fingerprint or iris authentication names the ABHA number, 14 digits.");
            var face = method == "FACE_AUTH";
            var host = RequireHost(face ? Options.FaceUrl : Options.BiometricUrl);

            var now = _now();
            var row = new NhcxBiometricAuth
            {
                PatientId = claim.PatientId, ClaimId = claim.Id, PayerCode = claim.PayerId!.Trim(), Stage = stage, Method = method,
                Status = "initiated", AbhaNumber = abha.Length == 14 ? abha : null, RequestedBy = user, CreatedAt = now, UpdatedAt = now,
            };
            _db.NhcxBiometricAuths.Add(row);
            await _db.SaveChangesAsync(ct);

            JsonObject answer;
            try
            {
                answer = face
                    ? await CallAsync(HttpMethod.Post, host + "/faceauth/init", new JsonObject { ["scope"] = new JsonArray("abha-enrol", "face-auth") },
                        FaceHeaders(Headers(row, withProcess: false)), ct)
                    : await CallAsync(HttpMethod.Post, host + "/auth/init", new JsonObject
                    {
                        ["scope"] = Scope(method), ["loginHint"] = "abha-number", ["loginId"] = NhcxFhir.HyphenatedAbha(abha),
                        ["otpSystem"] = "aadhaar", ["authMode"] = method,
                    }, Headers(row, withProcess: true), ct);
            }
            catch (NhcxSettingsException ex) when (ex.Data.Contains("service")) { await FailAsync(row, ex.Message, ct); throw; }
            var txn = NhcxFhir.Str(answer["txnId"]);
            if (string.IsNullOrWhiteSpace(txn))
            {
                await FailAsync(row, "The biometric service answered without a transaction id.", ct);
                throw new NhcxSettingsException("The biometric service answered without a transaction id.", 502);
            }
            row.TxnId = txn;
            row.Message = NhcxFhir.Str(answer["message"]);
            row.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            var qr = face ? $"{RequireHost(Options.FaceQrUrl)}?txnId={Uri.EscapeDataString(txn)}" : null;
            var words = face ? "Scan the code with the ABHA app." : $"{Capitalised(method)}: capture on the device, then verify.";
            return new NhcxBioStep(Shape(row, _now()), qr, null, words);
        }

        public async Task<NhcxBioStep> CaptureAsync(NhcxClaim claim, int id, CancellationToken ct)
        {
            var row = await FindAsync(claim, id, ct);
            if (row.Method != "FACE_AUTH") throw new NhcxSettingsException("Choose fingerprint, iris or face.");
            var answer = await CallAsync(HttpMethod.Post, RequireHost(Options.FaceUrl) + "/capture/pid", new JsonObject { ["txnId"] = row.TxnId },
                FaceHeaders(Headers(row, withProcess: false)), ct);
            var status = (NhcxFhir.Str(answer["status"]) ?? "PENDING").ToUpperInvariant();
            if (status == "COMPLETE" && row.Status == "initiated")
            {
                row.Status = "captured";
                row.UpdatedAt = _now();
                await _db.SaveChangesAsync(ct);
            }
            return new NhcxBioStep(Shape(row, _now()), null, status, status == "COMPLETE" ? "Face captured." : "Awaiting the capture...");
        }

        public async Task<NhcxBioStep> VerifyAsync(NhcxClaim claim, int id, string? pid, string? aadhaarSealed, string? mobile, CancellationToken ct)
        {
            var row = await FindAsync(claim, id, ct);
            if (row.Status is not ("initiated" or "captured") || string.IsNullOrWhiteSpace(row.TxnId))
                throw new NhcxSettingsException("That authentication attempt cannot be verified any more; start a new one.");
            JsonObject answer;
            try
            {
                if (row.Method == "FACE_AUTH")
                {
                    var sealedText = (aadhaarSealed ?? string.Empty).Trim();
                    if (sealedText.Length == 0) throw new NhcxSettingsException("An Aadhaar number has 12 digits.");
                    if (sealedText.All(char.IsDigit)) throw new NhcxSettingsException("Seal the Aadhaar number in the page before sending it; a number in clear is not accepted.");
                    if (row.Status != "captured") throw new NhcxSettingsException("The face capture is not complete yet; wait for the patient to finish the scan on their phone.");
                    answer = await CallAsync(HttpMethod.Post, RequireHost(Options.FaceUrl) + "/v2/auth/verify", new JsonObject
                    {
                        ["authData"] = new JsonObject
                        {
                            ["authMethods"] = new JsonArray("face_auth"),
                            ["face"] = new JsonObject { ["txnId"] = row.TxnId, ["aadhaar"] = sealedText, ["mobile"] = Digits(mobile) },
                        },
                        ["authMode"] = "FACE_AUTH",
                    }, FaceHeaders(Headers(row, withProcess: true)), ct);
                }
                else
                {
                    var word = MethodWords[row.Method];
                    if (string.IsNullOrWhiteSpace(pid)) throw new NhcxSettingsException($"Capture the {word} on the device and send its PID block.");
                    var (key, pidKey) = row.Method == "FINGERPRINT" ? ("bio", "fingerPrintAuthPid") : ("iris", "irisAuthPid");
                    answer = await CallAsync(HttpMethod.Post, RequireHost(Options.BiometricUrl) + "/auth/verify", new JsonObject
                    {
                        ["scope"] = Scope(row.Method),
                        ["authData"] = new JsonObject
                        {
                            ["authMethods"] = new JsonArray(key),
                            [key] = new JsonObject { ["txnId"] = row.TxnId, [pidKey] = pid.Trim() },
                        },
                        ["authMode"] = row.Method,
                    }, Headers(row, withProcess: true), ct);
                }
            }
            catch (NhcxSettingsException ex) when (ex.Data.Contains("service"))
            {
                await FailAsync(row, ex.Message, ct);
                throw;
            }

            var tokens = answer["tokens"] as JsonObject ?? answer;
            var result = NhcxFhir.Str(answer["authResult"]);
            var token = NhcxFhir.Str(tokens["token"]);
            if ((result != null && !string.Equals(result, "success", StringComparison.OrdinalIgnoreCase)) || string.IsNullOrWhiteSpace(token))
            {
                var why = result != null && !string.Equals(result, "success", StringComparison.OrdinalIgnoreCase)
                    ? NhcxFhir.Str(answer["message"]) ?? "The biometric service did not verify the beneficiary."
                    : "The biometric service answered without a user token.";
                await FailAsync(row, why, ct);
                throw new NhcxSettingsException(why, 502);
            }
            var now = _now();
            row.Status = "verified";
            row.UserToken = token;
            row.TokenExpiresAt = now.AddSeconds(Seconds(tokens["expiresIn"], 1800));
            row.RefreshToken = NhcxFhir.Str(tokens["refreshToken"]);
            row.RefreshExpiresAt = row.RefreshToken == null ? null : now.AddSeconds(Seconds(tokens["refreshExpiresIn"], 1_296_000));
            var matched = Digits(NhcxFhir.Str(answer["accounts"]?[0]?["ABHANumber"]) ?? NhcxFhir.Str(answer["ABHAProfile"]?["ABHANumber"]));
            if (matched.Length == 14) row.AbhaNumber = matched;
            row.Message = NhcxFhir.Str(answer["message"]);
            row.VerifiedAt = now;
            row.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return new NhcxBioStep(Shape(row, now), null, null, $"Beneficiary verified by {MethodWords[row.Method]}.");
        }

        public async Task<NhcxBioStep> RefreshAsync(NhcxClaim claim, int id, CancellationToken ct)
        {
            var row = await FindAsync(claim, id, ct);
            await RefreshRowAsync(_db, _gateway.Options, _service, row, _now(), ct);
            return new NhcxBioStep(Shape(row, _now()), null, null, "Token refreshed.");
        }

        /// <summary>Linking the admission hands the case's own attempts to the patient (called where the admission is linked).</summary>
        public static async Task OnAdmissionLinkedAsync(AppDbContext db, NhcxClaim claim, Guid patientId, CancellationToken ct)
        {
            var rows = await db.NhcxBiometricAuths.Where(r => r.ClaimId == claim.Id && r.PatientId == null).ToListAsync(ct);
            foreach (var r in rows) { r.PatientId = patientId; r.UpdatedAt = DateTimeOffset.UtcNow; }
            if (rows.Count > 0) await db.SaveChangesAsync(ct);
        }

        // ================= what every send calls =================

        /// <summary>
        /// The headers a send to any payer carries for this stage: the current authentication's user token under the configured
        /// header and the beneficiary's ABHA beside it, refreshed first when the user token has lapsed. Empty when none is held or
        /// the refresh fails: the send then goes out as it always did (and a required case falls back on the consent form).
        /// </summary>
        public static async Task<Dictionary<string, string>> SendHeadersAsync(AppDbContext db, NhcxOptions options, INhcxBioService? service,
            NhcxClaim claim, string stage, ILogger? logger, CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            var rows = await Owned(db, claim).Where(r => r.Stage == stage && r.Status == "verified").OrderByDescending(r => r.VerifiedAt).ToListAsync(ct);
            var row = Pick(rows, claim.PayerId, stage, now);
            if (row == null) return new();
            if (row.TokenExpiresAt == null || row.TokenExpiresAt <= now)
            {
                if (service == null) return new();
                try { await RefreshRowAsync(db, options, service, row, now, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("NHCX beneficiary token for case {Claim} could not be refreshed: {Why}", claim.ClaimNo, ex.Message);
                    return new();
                }
            }
            var headers = new Dictionary<string, string> { [options.BiometricTokenHeader] = row.UserToken! };
            var abha = NhcxFhir.HyphenatedAbha(row.AbhaNumber ?? claim.AbhaNumber);
            if (abha != null) headers["x-hcx-ben-abha-id"] = abha;
            return headers;
        }

        /// <summary>Whether a token (live or refreshable) is held for the stage: such a case sends no consent form.</summary>
        public static async Task<bool> HoldsTokenAsync(AppDbContext db, NhcxClaim claim, string stage, CancellationToken ct)
        {
            var rows = await Owned(db, claim).AsNoTracking().Where(r => r.Stage == stage && r.Status == "verified").ToListAsync(ct);
            return Pick(rows, claim.PayerId, stage, DateTimeOffset.UtcNow) != null;
        }

        // ================= helpers =================

        private static IQueryable<NhcxBiometricAuth> Owned(AppDbContext db, NhcxClaim claim)
            => claim.PatientId is { } patient
                ? db.NhcxBiometricAuths.Where(r => r.PatientId == patient)
                : db.NhcxBiometricAuths.Where(r => r.ClaimId == claim.Id && r.PatientId == null);

        /// <summary>D31 current: the newest verified row for the payer and stage with a live user token, else with a live refresh token.</summary>
        private static NhcxBiometricAuth? Pick(IEnumerable<NhcxBiometricAuth> rows, string? payer, string stage, DateTimeOffset now)
        {
            var mine = rows.Where(r => r.Stage == stage && r.Status == "verified" && SamePayer(r.PayerCode, payer))
                .OrderByDescending(r => r.VerifiedAt ?? r.CreatedAt).ToList();
            return mine.FirstOrDefault(r => r.UserToken != null && r.TokenExpiresAt > now)
                   ?? mine.FirstOrDefault(r => r.RefreshToken != null && r.RefreshExpiresAt > now);
        }

        /// <summary>Payer codes compared by their numeric part, so "1000003538@hcx" and "1000003538" match.</summary>
        public static bool SamePayer(string? a, string? b)
        {
            string Key(string? s) { var head = (s ?? string.Empty).Split('@')[0].Trim(); var d = Digits(head); return d.Length > 0 ? d : head.ToLowerInvariant(); }
            return Key(a).Length > 0 && Key(a) == Key(b);
        }

        private static async Task RefreshRowAsync(AppDbContext db, NhcxOptions options, INhcxBioService service, NhcxBiometricAuth row,
            DateTimeOffset now, CancellationToken ct)
        {
            if (row.Status != "verified" || string.IsNullOrWhiteSpace(row.RefreshToken))
                throw new NhcxSettingsException("Only a verified authentication has a token to refresh.");
            if (row.RefreshExpiresAt == null || row.RefreshExpiresAt <= now)
                throw new NhcxSettingsException("The refresh token has lapsed; authenticate the beneficiary again.");
            var host = options.BiometricUrl;
            if (string.IsNullOrWhiteSpace(host)) throw new NhcxSettingsException("The ABDM biometric service address is not set for this environment (Nhcx:Urls:Biometric).");
            var headers = new Dictionary<string, string> { ["process"] = row.Stage, ["payerid"] = row.PayerCode, ["R-token"] = "Bearer " + row.RefreshToken };
            var answer = Answer(await service.SendAsync(HttpMethod.Get, host.TrimEnd('/') + "/auth/refresh/token", null, headers, ct));
            var tokens = answer["tokens"] as JsonObject ?? answer;
            var token = NhcxFhir.Str(tokens["token"]);
            if (string.IsNullOrWhiteSpace(token)) throw new NhcxSettingsException("The biometric service answered without a user token.", 502);
            row.UserToken = token;
            row.TokenExpiresAt = now.AddSeconds(Seconds(tokens["expiresIn"], 1800));
            if (NhcxFhir.Str(tokens["refreshToken"]) is { Length: > 0 } fresh)
            {
                row.RefreshToken = fresh;
                row.RefreshExpiresAt = now.AddSeconds(Seconds(tokens["refreshExpiresIn"], 1_296_000));
            }
            row.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }

        private async Task<NhcxBiometricAuth> FindAsync(NhcxClaim claim, int id, CancellationToken ct)
            => await Owned(_db, claim).FirstOrDefaultAsync(r => r.Id == id, ct)
               ?? throw new NhcxSettingsException("That authentication attempt was not found on this case.", 404);

        private async Task<JsonObject> CallAsync(HttpMethod method, string url, JsonNode body, Dictionary<string, string> headers, CancellationToken ct)
            => Answer(await _service.SendAsync(method, url, body, headers, ct));

        /// <summary>The service's answer, or its refusal in its own words.</summary>
        private static JsonObject Answer((int Status, string Body) res)
        {
            JsonObject? json = null;
            try { json = JsonNode.Parse(string.IsNullOrWhiteSpace(res.Body) ? "{}" : res.Body) as JsonObject; } catch (JsonException) { }
            if (res.Status is >= 200 and < 300 && json != null) return json;
            var why = NhcxFhir.Str(json?["error"]?["message"]) ?? NhcxFhir.Str(json?["message"]) ?? NhcxFhir.Str(json?["errorDetails"]?[0]?["message"])
                      ?? $"The biometric service refused the request (HTTP {res.Status}).";
            var code = NhcxFhir.Str(json?["error"]?["code"]) ?? NhcxFhir.Str(json?["code"]);
            var ex = new NhcxSettingsException(code != null && !why.Contains(code, StringComparison.Ordinal) ? $"{code}: {why}" : why, 502);
            ex.Data["service"] = true;
            throw ex;
        }

        private async Task FailAsync(NhcxBiometricAuth row, string why, CancellationToken ct)
        {
            row.Status = "failed";
            row.Message = why.Length > 1000 ? why[..1000] : why;
            row.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
        }

        private static Dictionary<string, string> Headers(NhcxBiometricAuth row, bool withProcess)
            => withProcess ? new() { ["process"] = row.Stage, ["payerid"] = row.PayerCode } : new();

        private static Dictionary<string, string> FaceHeaders(Dictionary<string, string> h)
        {
            h["REQUEST-ID"] = Guid.NewGuid().ToString();
            h["TIMESTAMP"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            return h;
        }

        private static JsonArray Scope(string method) => method == "IRIS"
            ? new JsonArray("abha-login", "aadhaar-iris-verify")
            : new JsonArray("abha-login", "aadhaar-bio-verify");

        /// <summary>The screen's stage, else the stay's: Discharge once the case has reached its discharge or claim, else Preauth.</summary>
        private static string StageFor(NhcxClaim claim, string? asked)
            => asked is Preauth or Discharge ? asked : claim.Stage is "discharge" or "claim" or "payment" ? Discharge : Preauth;

        private static string RequireHost(string url)
            => string.IsNullOrWhiteSpace(url)
                ? throw new NhcxSettingsException("The ABDM biometric service address is not set for this environment; add it from the onboarding letter.")
                : url.TrimEnd('/');

        private static double Seconds(JsonNode? n, double fallback)
            => double.TryParse(NhcxFhir.Str(n) ?? n?.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 ? s : fallback;

        private static string Digits(string? s) => new((s ?? string.Empty).Where(char.IsDigit).ToArray());

        private static string Capitalised(string method) => MethodWords[method] is var w ? char.ToUpperInvariant(w[0]) + w[1..] : method;

        private static NhcxBioAttempt Shape(NhcxBiometricAuth r, DateTimeOffset now) => new(r.Id, r.Stage, MethodWords.GetValueOrDefault(r.Method, r.Method),
            r.Status, r.CreatedAt, r.VerifiedAt,
            r.Status == "verified" && r.UserToken != null && r.TokenExpiresAt > now,
            r.Status == "verified" && r.RefreshToken != null && r.RefreshExpiresAt > now,
            r.TokenExpiresAt, r.RefreshExpiresAt, r.Status == "failed" ? r.Message : null);
    }
}
