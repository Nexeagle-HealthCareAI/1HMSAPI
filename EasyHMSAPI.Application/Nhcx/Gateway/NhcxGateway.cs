using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>The result of a send that reached NHCX (G7S). ok=false means NHCX refused it; the ids are the ones it went out under.</summary>
    public sealed record NhcxSendResult(bool Ok, string Path, string Url, IReadOnlyDictionary<string, JsonNode?> Headers,
        int GatewayStatus, JsonNode? Response, int DurationMs, string LedgerId, string CorrelationId, string ApiCallId, string RequestId)
    {
        public string TxnId => LedgerId;

        /// <summary>The message to show when ok is false: NHCX's own error code and message when present.</summary>
        public string FailureMessage
        {
            get
            {
                if (Response?["error"] is JsonObject e)
                {
                    var code = e["code"]?.ToString();
                    var msg = e["message"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(msg)) return $"{code}: {msg}".Trim(' ', ':');
                }
                return $"GATEWAY_HTTP_{GatewayStatus}: NHCX did not accept the message";
            }
        }
    }

    /// <summary>What the inbound route answers NHCX (G8S).</summary>
    public sealed record NhcxInboundAnswer(int Status, JsonObject Body, string? LedgerId);

    /// <summary>
    /// The NHCX gateway inside the API process (G1): one way out (SendAsync) and one way in (ReceiveAsync, which hands
    /// every accepted message to the callback door C1). A bad or missing configuration never stops 1HMS: the gateway
    /// stays closed, sends are refused with a clear message and the inbound routes answer 202 "unmatched".
    /// </summary>
    public sealed class NhcxGateway
    {
        private readonly NhcxOptions _options;
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxProfiles? Profiles { get; }
        public NhcxAbdmClient? Client { get; }
        public NhcxLedger Ledger { get; }
        /// <summary>The key slots (G2 rotate_key); null while the gateway is closed.</summary>
        public NhcxKeyStore? Keys { get; }
        public string? OpenError { get; }
        public bool IsOpen => OpenError == null;
        public NhcxOptions Options => _options;
        /// <summary>The HTTP clients the gateway uses (also for the endpoint probe, G11).</summary>
        public Func<HttpClient> Http { get; }
        public string Version { get; }

        public NhcxGateway(NhcxOptions options, Func<HttpClient> http, IServiceScopeFactory scopes, ILogger logger,
            string? abdmClientId, string? abdmClientSecret, INhcxSharedSession? shared, string? contentRoot = null,
            Func<DateTimeOffset>? now = null, string version = "embedded")
        {
            _options = options;
            _scopes = scopes;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.Now);
            Version = version;
            Http = http;
            Ledger = new NhcxLedger(scopes, options, logger);

            if (!options.Enabled) { OpenError = "NHCX is not enabled (Nhcx:Enabled is false)"; return; }
            try
            {
                Profiles = NhcxProfiles.Build(options, abdmClientId, abdmClientSecret, contentRoot);
                Client = new NhcxAbdmClient(http, options, Profiles, shared, logger, () => _now().ToUniversalTime());
                Keys = new NhcxKeyStore(options, Profiles, logger, contentRoot, () => _now().ToUniversalTime());
                Keys.LoadPrevious();
            }
            catch (Exception ex)
            {
                OpenError = ex.Message;
                _logger.LogError("nhcx gateway not open: {Cause}", ex.Message);
            }
        }

        public void LogStartup()
        {
            if (!IsOpen) { _logger.LogWarning("nhcx gateway not open: {Cause}", OpenError); return; }
            _logger.LogInformation("nhcx gateway open: exchange {Url}, {Count} participant(s)", _options.NhcxUrl, Profiles!.All.Count);
            foreach (var p in Profiles.All)
                _logger.LogInformation("nhcx participant {Code} ({Name}){Default}", p.Code, p.Name ?? "-", p.IsDefault ? " default" : "");
            if (_options.Guests) _logger.LogInformation("nhcx guests on");
        }

        // ================= G7 send =================

        /// <summary>
        /// Encrypts one FHIR payload to the recipient and posts it, synchronously. Never call inside a database transaction:
        /// the ledger row is the only record of the ids the message went out under.
        /// </summary>
        public async Task<NhcxSendResult> SendAsync(string path, JsonObject envelope, CancellationToken ct = default)
        {
            if (!IsOpen) throw new NhcxSendException("GATEWAY_UNAVAILABLE", "The NHCX gateway is not available: " + OpenError);

            // parse_outbound
            var headers = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            if (envelope.TryGetPropertyValue("jwe_headers", out var jh) && jh != null)
            {
                if (jh is not JsonObject jo) throw new NhcxSendException("INVALID_ENVELOPE", "jwe_headers must be an object");
                foreach (var (k, v) in jo) headers[k] = v?.DeepClone();
            }
            foreach (var k in NhcxProtocol.HeaderKeys)
                if (envelope.TryGetPropertyValue(k, out var v) && v != null) headers[k] = AsString(v);
            var aliases = new Dictionary<string, string>
            {
                ["sender"] = NhcxProtocol.SenderCode, ["recipient"] = NhcxProtocol.RecipientCode,
                ["correlation_id"] = NhcxProtocol.CorrelationId, ["request_id"] = NhcxProtocol.RequestId,
                ["api_call_id"] = NhcxProtocol.ApiCallId, ["workflow_id"] = NhcxProtocol.WorkflowId, ["status"] = NhcxProtocol.Status,
            };
            foreach (var (alias, k) in aliases)
                if (envelope.TryGetPropertyValue(alias, out var v) && v != null) headers[k] = AsString(v);

            var cleanPath = NhcxProtocol.CleanPath(path);
            if (cleanPath.Length == 0) throw new NhcxSendException("NO_PATH", "path is required");
            var isPosition = cleanPath == "v1/status";

            JsonNode? fhir = null;
            if (envelope.TryGetPropertyValue("fhir", out var f) && !IsBlank(f)) fhir = f;
            else if (envelope.TryGetPropertyValue("payload", out var pl) && !IsBlank(pl)) fhir = pl;
            string fhirText;
            if (fhir == null)
            {
                if (!isPosition) throw new NhcxSendException("INVALID_ENVELOPE", "body needs a \"fhir\" object or must itself be a FHIR resource");
                fhirText = string.Empty;
            }
            else fhirText = fhir.ToJsonString();

            // Threading a response that came without a correlation id.
            if (Ledger.Enabled && NhcxProtocol.IsResponsePath(cleanPath) && !NhcxProtocol.IsId(NhcxProtocol.GetString(headers, NhcxProtocol.CorrelationId)))
            {
                var prev = await Ledger.LastInboundRequestAsync(NhcxProtocol.EntityType(cleanPath),
                    NhcxProtocol.GetString(headers, NhcxProtocol.RecipientCode), NhcxProtocol.GetString(headers, NhcxProtocol.WorkflowId), ct);
                if (prev != null)
                {
                    headers[NhcxProtocol.CorrelationId] = prev.CorrelationId;
                    if (!string.IsNullOrEmpty(prev.WorkflowId) && NhcxProtocol.GetString(headers, NhcxProtocol.WorkflowId).Length == 0)
                        headers[NhcxProtocol.WorkflowId] = prev.WorkflowId;
                }
            }

            var built = NhcxProtocol.BuildProtectedHeaders(headers, cleanPath, _now);
            if (NhcxProtocol.GetString(built, NhcxProtocol.SenderCode).Length == 0)
                built[NhcxProtocol.SenderCode] = Profiles!.Default.Code;
            var sender = Profiles!.ByCode(NhcxProtocol.GetString(built, NhcxProtocol.SenderCode)) ?? Profiles.Default;
            var recipient = NhcxProtocol.GetString(built, NhcxProtocol.RecipientCode);

            var start = _now();
            var sw = Stopwatch.StartNew();
            var entry = new NhcxLedgerRecord
            {
                Direction = "out", CreatedAt = start, Path = cleanPath, Format = "fhir",
                Sender = NhcxProtocol.GetString(built, NhcxProtocol.SenderCode), Recipient = recipient,
                CorrelationId = NhcxProtocol.GetString(built, NhcxProtocol.CorrelationId),
                ApiCallId = NhcxProtocol.GetString(built, NhcxProtocol.ApiCallId),
                RequestId = NhcxProtocol.GetString(built, NhcxProtocol.RequestId),
                WorkflowId = NullIfEmpty(NhcxProtocol.GetString(built, NhcxProtocol.WorkflowId)),
                HcxStatus = NhcxProtocol.GetString(built, NhcxProtocol.Status),
                Headers = NhcxProtocol.ToJsonObject(built),
                Fhir = fhirText.Length == 0 ? null : fhirText,
            };

            async Task<NhcxSendException> Fail(NhcxGatewayException err)
            {
                entry.Status = "failed";
                entry.ErrorCode = err.Code;
                entry.ErrorMessage = err.Message;
                entry.DurationMs = (int)sw.ElapsedMilliseconds;
                var id = await Ledger.RecordAsync(entry, CancellationToken.None);
                return new NhcxSendException(err)
                {
                    LedgerId = id, Headers = built, CorrelationId = entry.CorrelationId,
                    ApiCallId = entry.ApiCallId, RequestId = string.IsNullOrEmpty(entry.RequestId) ? null : entry.RequestId,
                };
            }

            if (recipient.Length == 0) throw await Fail(new NhcxGatewayException("NO_RECIPIENT", "x-hcx-recipient_code is required"));

            NhcxCertificate cert;
            try { cert = await Client!.CertificateAsync(sender, recipient, ct); }
            catch (NhcxGatewayException ex) { throw await Fail(ex); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw await Fail(new NhcxGatewayException("INTERNAL", ex.Message, cause: ex)); }

            string jwe;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(fhirText);
                jwe = bytes.Length == 0 && isPosition
                    ? NhcxJwe.EncryptAllowEmpty(bytes, cert.Key, built)
                    : NhcxJwe.Encrypt(bytes, cert.Key, built);
            }
            catch (Exception ex) { throw await Fail(new NhcxGatewayException("ENCRYPT_ERROR", "encrypt payload", cause: ex)); }

            var url = NhcxProtocol.TargetUrl(_options.NhcxUrl, cleanPath);
            var body = new JsonObject { ["payload"] = jwe };
            if (NhcxProtocol.IsResponsePath(cleanPath)) body["type"] = "JWEPayload";
            int status;
            string raw;
            var dsw = Stopwatch.StartNew();
            try { (status, raw) = await Client.PostWithTokenAsync(sender, url, body, "GATEWAY", ct); }
            catch (NhcxGatewayException ex) { throw await Fail(ex); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw await Fail(new NhcxGatewayException("INTERNAL", ex.Message, cause: ex)); }
            var duration = (int)dsw.ElapsedMilliseconds;

            var response = ParseBody(raw);
            entry.DurationMs = duration;
            entry.Peer = new JsonObject { ["url"] = url, ["status_code"] = status, ["response"] = response?.DeepClone() };
            var ok = status >= 200 && status < 300;
            if (ok) entry.Status = "accepted";
            else
            {
                entry.Status = "rejected";
                entry.ErrorCode = "GATEWAY_HTTP_" + status;
                entry.ErrorMessage = "NHCX did not accept the message";
            }
            var ledgerId = await Ledger.RecordAsync(entry, CancellationToken.None) ?? string.Empty;
            return new NhcxSendResult(ok, cleanPath, url, built, status, response, duration, ledgerId,
                entry.CorrelationId!, entry.ApiCallId!, entry.RequestId!);
        }

        /// <summary>A convenience over SendAsync for the claim services: the bundle, the recipient and the headers they set.</summary>
        public Task<NhcxSendResult> SendFhirAsync(string path, JsonNode fhir, string recipient, string? workflowId = null,
            string? correlationId = null, string? status = null, IDictionary<string, string>? extraHeaders = null, CancellationToken ct = default)
        {
            var jh = new JsonObject { [NhcxProtocol.RecipientCode] = recipient };
            if (!string.IsNullOrWhiteSpace(workflowId)) jh[NhcxProtocol.WorkflowId] = workflowId;
            if (!string.IsNullOrWhiteSpace(correlationId)) jh[NhcxProtocol.CorrelationId] = correlationId;
            if (!string.IsNullOrWhiteSpace(status)) jh[NhcxProtocol.Status] = status;
            if (extraHeaders != null) foreach (var (k, v) in extraHeaders) jh[k] = v;
            return SendAsync(path, new JsonObject { ["fhir"] = fhir.DeepClone(), ["jwe_headers"] = jh }, ct);
        }

        // ================= G8 receive =================

        /// <summary>Takes one inbound POST from NHCX, hands it to C1 and says what to answer.</summary>
        public async Task<NhcxInboundAnswer> ReceiveAsync(string path, byte[] body, string? remoteIp, string? requestId, CancellationToken ct = default)
        {
            var cleanPath = NhcxProtocol.CleanPath(path);
            var receivedAt = _now();
            if (!IsOpen)
            {
                // Never 503: another desk behind the same participant code may own the message.
                return new NhcxInboundAnswer(202, Acceptance(cleanPath, new Dictionary<string, JsonNode?>(), "gateway not open"), null);
            }

            Dictionary<string, JsonNode?> headers;
            string kind;
            JsonNode? payload;
            NhcxProfile? profile = null;
            string? guest = null;

            try
            {
                JsonObject obj;
                try { obj = JsonNode.Parse(body) as JsonObject ?? throw new JsonException("not an object"); }
                catch (JsonException) { throw new NhcxGatewayException("INVALID_BODY", "body must be a JSON object"); }

                if (obj.TryGetPropertyValue("payload", out var pv))
                {
                    var jwe = pv is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
                    if (!NhcxJwe.IsCompactJwe(jwe)) throw new NhcxGatewayException("INVALID_JWE", "\"payload\" must be a compact JWE string");
                    JsonObject hdr;
                    try { hdr = NhcxJwe.ParseHeader(jwe!); }
                    catch (Exception) { throw new NhcxGatewayException("INVALID_JWE", "unreadable JWE protected header"); }
                    var hdrMap = hdr.ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);
                    var rc = NhcxProtocol.GetString(hdrMap, NhcxProtocol.RecipientCode);
                    var isGuest = rc.Length > 0 && !Profiles!.IsLocal(rc);
                    if (isGuest && !_options.Guests)
                        throw new RefusedException(hdrMap, new NhcxGatewayException("WRONG_RECIPIENT",
                            $"message is addressed to {NhcxProtocol.NormalizeCode(rc)}, this adapter holds {Profiles!.Codes}"));

                    byte[] plain;
                    try { (profile, plain) = DecryptFor(rc, jwe!); }
                    catch (NhcxGatewayException ex) when (ex.Code == "DECRYPT_FAILED")
                    {
                        if (isGuest)
                            throw new RefusedException(hdrMap, new NhcxGatewayException("WRONG_RECIPIENT",
                                $"message is addressed to {NhcxProtocol.NormalizeCode(rc)}, none of its keys opens it; a guest is served once its registry record carries this adapter's certificate"));
                        throw new RefusedException(hdrMap, ex);
                    }
                    if (isGuest) guest = NhcxProtocol.NormalizeCode(rc);
                    try { payload = JsonNode.Parse(plain); }
                    catch (JsonException) { payload = JsonValue.Create(Encoding.UTF8.GetString(plain)); }
                    kind = "fhir";
                    headers = NhcxProtocol.NormaliseInbound(hdrMap);
                }
                else
                {
                    payload = obj.DeepClone();
                    var top = obj.Where(p => p.Key.StartsWith("x-hcx-", StringComparison.Ordinal))
                        .ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);
                    kind = top.Count > 0 || obj.ContainsKey("type") ? "protocol" : "json";
                    headers = NhcxProtocol.NormaliseInbound(top);
                }
            }
            catch (RefusedException rex)
            {
                var id = await RecordRefused(cleanPath, receivedAt, NhcxProtocol.NormaliseInbound(rex.Headers), rex.Error);
                return Refusal(rex.Error, requestId, id);
            }
            catch (NhcxGatewayException ex)
            {
                var id = await RecordRefused(cleanPath, receivedAt, new Dictionary<string, JsonNode?>(), ex);
                return Refusal(ex, requestId, id);
            }

            var apiCallId = NhcxProtocol.GetString(headers, NhcxProtocol.ApiCallId);
            bool redelivery;
            try { redelivery = await Ledger.SeenAsync("in", apiCallId, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "NHCX ledger seen() failed; treating the message as new"); redelivery = false; }

            var participant = guest ?? profile?.Code ?? NhcxProtocol.GetString(headers, NhcxProtocol.RecipientCode);
            var envelope = new JsonObject
            {
                ["meta"] = new JsonObject
                {
                    ["type"] = "in", ["payloadType"] = kind, ["path"] = cleanPath, ["ip"] = remoteIp,
                    ["time"] = receivedAt.ToString("O"), ["redelivery"] = redelivery, ["participant"] = participant,
                },
                ["jwe_headers"] = NhcxProtocol.ToJsonObject(headers),
                ["fhir"] = payload,
            };
            var delivery = new NhcxDelivery(cleanPath, KitType(cleanPath), KitFlow(cleanPath), kind,
                NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.CorrelationId)), NullIfEmpty(apiCallId), redelivery, participant);

            var sw = Stopwatch.StartNew();
            string outcome;
            string? detail = null;
            try
            {
                using var scope = _scopes.CreateScope();
                var door = scope.ServiceProvider.GetRequiredService<INhcxCallbackDoor>();
                outcome = await door.ReceiveAsync(envelope, delivery, ct);
            }
            catch (Exception ex)
            {
                outcome = NhcxOutcome.Error;
                detail = ex.Message;
                _logger.LogError(ex, "NHCX callback door failed on {Path}", cleanPath);
            }
            var failed = outcome == NhcxOutcome.Error;

            var rec = new NhcxLedgerRecord
            {
                Direction = "in", CreatedAt = receivedAt, Path = cleanPath, Format = kind,
                Sender = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.SenderCode)),
                Recipient = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.RecipientCode)),
                CorrelationId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.CorrelationId)),
                ApiCallId = NullIfEmpty(apiCallId),
                RequestId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.RequestId)),
                WorkflowId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.WorkflowId)),
                HcxStatus = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.Status)),
                Headers = NhcxProtocol.ToJsonObject(headers),
                Fhir = payload?.ToJsonString(),
                Redelivery = redelivery,
                DurationMs = (int)sw.ElapsedMilliseconds,
                Peer = new JsonObject { ["handler"] = "C1.receive", ["outcome"] = outcome, ["detail"] = detail },
                Status = failed ? "delivery_failed" : "delivered",
                ErrorCode = failed ? "RECEIVE_FAILED" : null,
                ErrorMessage = failed ? "C1 could not apply the message" : null,
            };
            var ledgerId = await Ledger.RecordAsync(rec, CancellationToken.None);

            if (failed)
            {
                var err = new NhcxGatewayException("RECEIVE_FAILED", "C1 could not apply the message", true);
                var answer = Refusal(err, requestId, ledgerId);
                answer.Body["upstream_status"] = 500;
                answer.Body["upstream_body"] = new JsonObject { ["outcome"] = outcome };
                return answer;
            }
            return new NhcxInboundAnswer(202, Acceptance(cleanPath, headers, null), ledgerId);
        }

        private (NhcxProfile Profile, byte[] Plain) DecryptFor(string code, string jwe)
        {
            var tried = new HashSet<string>(StringComparer.Ordinal);
            var order = new List<NhcxProfile>();
            var addressed = Profiles!.ByCode(code);
            if (addressed != null) order.Add(addressed);
            order.AddRange(Profiles.All);
            foreach (var p in order)
            {
                foreach (var key in new[] { p.Key, p.PreviousKey })
                {
                    if (key == null) continue;
                    var fp = NhcxJwe.Fingerprint(key);
                    if (!tried.Add(fp)) continue;
                    try { return (p, NhcxJwe.Decrypt(jwe, key)); }
                    catch (Exception) { /* try the next key */ }
                }
            }
            throw new NhcxGatewayException("DECRYPT_FAILED", "payload could not be decrypted with any configured participant's private key");
        }

        private async Task<string?> RecordRefused(string path, DateTimeOffset at, Dictionary<string, JsonNode?> headers, NhcxGatewayException err)
        {
            return await Ledger.RecordAsync(new NhcxLedgerRecord
            {
                Direction = "in", CreatedAt = at, Path = path, Format = "unknown", Status = "rejected",
                Sender = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.SenderCode)),
                Recipient = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.RecipientCode)),
                CorrelationId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.CorrelationId)),
                ApiCallId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.ApiCallId)),
                RequestId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.RequestId)),
                WorkflowId = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.WorkflowId)),
                HcxStatus = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.Status)),
                Headers = NhcxProtocol.ToJsonObject(headers),
                ErrorCode = err.Code, ErrorMessage = err.Message,
            }, CancellationToken.None);
        }

        public static int StatusFor(string code) => code switch
        {
            "BODY_TOO_LARGE" => 413,
            "BODY_READ" or "INVALID_BODY" or "INVALID_JWE" or "WRONG_RECIPIENT" => 400,
            "DECRYPT_FAILED" => 422,
            "RECEIVE_FAILED" => 502,
            _ => 500,
        };

        public static NhcxInboundAnswer Refusal(NhcxGatewayException err, string? requestId, string? ledgerId)
        {
            var body = new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject { ["code"] = err.Code, ["message"] = err.Message, ["retryable"] = err.Retryable },
                ["request_id"] = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString() : requestId,
            };
            return new NhcxInboundAnswer(StatusFor(err.Code), body, ledgerId);
        }

        private JsonObject Acceptance(string path, IDictionary<string, JsonNode?> headers, string? unmatchedReason)
        {
            var o = new JsonObject
            {
                ["timestamp"] = NhcxProtocol.AckTimestamp(_now()),
                ["api_call_id"] = NhcxProtocol.EnsureId(NhcxProtocol.GetString(headers, NhcxProtocol.ApiCallId)),
                ["correlation_id"] = NhcxProtocol.EnsureId(NhcxProtocol.GetString(headers, NhcxProtocol.CorrelationId)),
                ["result"] = new JsonObject
                {
                    ["sender_code"] = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.SenderCode)),
                    ["recipient_code"] = NullIfEmpty(NhcxProtocol.GetString(headers, NhcxProtocol.RecipientCode)),
                    ["entity_type"] = NhcxProtocol.EntityType(path),
                    ["protocol_status"] = "request.queued",
                },
                ["error"] = null,
            };
            if (unmatchedReason != null) { o["ok"] = true; o["outcome"] = NhcxOutcome.Unmatched; o["reason"] = unmatchedReason; }
            return o;
        }

        public static string KitType(string path)
        {
            var e = NhcxProtocol.EntityType(path);
            return e switch { "insuranceplan" => "insurance", "coverageeligibility" => "coverage", _ => e };
        }

        public static string KitFlow(string path) => NhcxProtocol.IsResponsePath(path) ? "request" : "on_request";

        // ================= health =================

        public JsonObject Health(string? probeNonce = null)
        {
            var o = new JsonObject
            {
                ["status"] = "ok",
                ["service"] = "nhcx-adapter",
                ["gateway"] = IsOpen ? "open" : "unavailable",
                ["error"] = OpenError,
                ["version"] = Version,
                ["env"] = _options.Env,
                ["participant"] = Profiles?.Default.Code,
            };
            // G11 endpoint probe: proves the answer comes from this gateway with this configuration.
            if (IsOpen && !string.IsNullOrEmpty(probeNonce) && probeNonce.Length <= 128)
                o["probe_ack"] = NhcxChecks.Ack(NhcxChecks.ProbeKey(Profiles!.Default), probeNonce);
            return o;
        }

        public bool Ready => IsOpen && Client!.TokenValid(Profiles!.Default);

        // ================= helpers =================

        private sealed class RefusedException : Exception
        {
            public Dictionary<string, JsonNode?> Headers { get; }
            public NhcxGatewayException Error { get; }
            public RefusedException(Dictionary<string, JsonNode?> headers, NhcxGatewayException error) : base(error.Message)
            { Headers = headers; Error = error; }
        }

        private static JsonNode AsString(JsonNode v)
            => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? JsonValue.Create(s)! : JsonValue.Create(v.ToJsonString().Trim('"'))!;

        private static bool IsBlank(JsonNode? n)
            => n == null || (n is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length == 0)
               || (n is JsonObject o && o.Count == 0);

        private static JsonNode? ParseBody(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            try { return JsonNode.Parse(raw); }
            catch (JsonException) { return JsonValue.Create(raw); }
        }

        private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }
}
