using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>The 1HMS ABDM module's own session (one session per client id, G3 and SCAFFOLDING 4a).</summary>
    public interface INhcxSharedSession
    {
        Task<string> GetTokenAsync(CancellationToken ct);
        void Invalidate();
    }

    /// <summary>A recipient's encryption certificate, as cached (G4).</summary>
    public sealed record NhcxCertificate(RSA Key, string Pem, DateTimeOffset Expires);

    /// <summary>A participant record from the registry (G4 fetch_participant).</summary>
    public sealed record NhcxParticipantRecord(string Code, string? Name, string? Status, string? EndpointUrl,
        IReadOnlyList<string> Roles, JsonObject Raw);

    /// <summary>
    /// Session tokens (G3), the authenticated POST every registry and exchange call uses, and the registry with its
    /// certificate cache (G4). One instance for the gateway; caches are shared by every profile.
    /// </summary>
    public sealed class NhcxAbdmClient
    {
        private readonly Func<HttpClient> _http;
        private readonly NhcxOptions _options;
        private readonly NhcxProfiles _profiles;
        private readonly INhcxSharedSession? _shared;
        private readonly ILogger _logger;
        private readonly Func<DateTimeOffset> _now;
        private readonly SemaphoreSlim _tokenLock = new(1, 1);
        private readonly Dictionary<string, (string Token, DateTimeOffset Expires)> _tokens = new(StringComparer.Ordinal);
        private readonly ReaderWriterLockSlim _certLock = new();
        private readonly Dictionary<string, NhcxCertificate> _certs = new(StringComparer.Ordinal);

        public NhcxAbdmClient(Func<HttpClient> http, NhcxOptions options, NhcxProfiles profiles, INhcxSharedSession? shared,
            ILogger logger, Func<DateTimeOffset>? now = null)
        {
            _http = http;
            _options = options;
            _profiles = profiles;
            _shared = shared;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private static string CacheKey(NhcxProfile p) => p.ClientId.Length > 0 ? p.ClientId : "\0" + p.Code;

        // ---------- G3 session token ----------

        public async Task<string> TokenAsync(NhcxProfile p, CancellationToken ct)
            => (await TokenInfoAsync(p, ct)).Token;

        public async Task<(string Token, DateTimeOffset Expires)> TokenInfoAsync(NhcxProfile p, CancellationToken ct)
        {
            await _tokenLock.WaitAsync(ct);
            try
            {
                if (_tokens.TryGetValue(CacheKey(p), out var e) && e.Token.Length > 0 && e.Expires - _now() > TimeSpan.FromMinutes(1))
                    return e;
                return await FetchLockedAsync(p, refresh: false, ct);
            }
            finally { _tokenLock.Release(); }
        }

        public async Task<string> RefreshTokenAsync(NhcxProfile p, CancellationToken ct)
        {
            await _tokenLock.WaitAsync(ct);
            try { return (await FetchLockedAsync(p, refresh: true, ct)).Token; }
            finally { _tokenLock.Release(); }
        }

        public bool TokenValid(NhcxProfile p)
        {
            _tokenLock.Wait();
            try { return _tokens.TryGetValue(CacheKey(p), out var e) && e.Token.Length > 0 && _now() < e.Expires; }
            finally { _tokenLock.Release(); }
        }

        private async Task<(string Token, DateTimeOffset Expires)> FetchLockedAsync(NhcxProfile p, bool refresh, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            string token;
            var ttl = TimeSpan.FromSeconds(Math.Max(60, _options.Auth.TokenTtlSeconds));

            if (p.SharesAbdmSession && _shared != null)
            {
                // One client id, one session: the ABDM module holds it; NHCX only asks for it.
                if (refresh) _shared.Invalidate();
                try { token = (await _shared.GetTokenAsync(ct)).Trim(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new NhcxGatewayException("TOKEN_UNREACHABLE", "session endpoint unreachable", true, cause: ex); }
                if (token.Length == 0) throw new NhcxGatewayException("TOKEN_MISSING", "session response carried no access token");
            }
            else
            {
                HttpRequestMessage req;
                try
                {
                    req = new HttpRequestMessage(HttpMethod.Post, _options.SessionsUrl);
                    if (string.Equals(_options.Auth.Mode, "get-session", StringComparison.OrdinalIgnoreCase))
                    {
                        req.RequestUri = new Uri(string.IsNullOrWhiteSpace(_options.Urls.Sessions)
                            ? _options.ParticipantUrl.TrimEnd('/') + "/get/session" : _options.SessionsUrl);
                        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["client_id"] = p.ClientId, ["client_secret"] = p.ClientSecret, ["grant_type"] = "client_credentials",
                        });
                    }
                    else
                    {
                        var body = new JsonObject { ["clientId"] = p.ClientId, ["clientSecret"] = p.ClientSecret, ["grantType"] = "client_credentials" };
                        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                        req.Headers.TryAddWithoutValidation("REQUEST-ID", Guid.NewGuid().ToString());
                        req.Headers.TryAddWithoutValidation("TIMESTAMP", _now().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
                        req.Headers.TryAddWithoutValidation("X-CM-ID", _options.EffectiveCmId);
                    }
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                }
                catch (Exception ex) { throw new NhcxGatewayException("TOKEN_REQUEST", "build session request", cause: ex); }

                HttpResponseMessage res;
                try { res = await _http().SendAsync(req, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { throw new NhcxGatewayException("TOKEN_UNREACHABLE", "session endpoint unreachable", true, cause: ex); }
                using (res)
                {
                    var raw = await res.Content.ReadAsStringAsync(ct);
                    var status = (int)res.StatusCode;
                    if (status < 200 || status > 299)
                        throw new NhcxGatewayException("TOKEN_HTTP_" + status, "session endpoint rejected the credentials",
                            NhcxGatewayException.RetryableStatus(status), status, raw);
                    JsonObject? o;
                    try { o = JsonNode.Parse(raw) as JsonObject; }
                    catch (JsonException ex) { throw new NhcxGatewayException("TOKEN_BAD_JSON", "session response is not JSON", true, status, raw, ex); }
                    if (o == null) throw new NhcxGatewayException("TOKEN_BAD_JSON", "session response is not JSON", true, status, raw);
                    token = FirstString(o, "accessToken", "access_token");
                    if (token.Length == 0) throw new NhcxGatewayException("TOKEN_MISSING", "session response carried no access token");
                    var n = FirstNumber(o, "expiresIn", "expires_in");
                    if (n > 0) ttl = TimeSpan.FromSeconds(n);
                }
            }

            var entry = (token, _now() + ttl);
            _tokens[CacheKey(p)] = entry;
            _logger.LogInformation("NHCX session token refreshed for {Participant} in {Ms} ms", p.Code, sw.ElapsedMilliseconds);
            return entry;
        }

        /// <summary>The one authenticated JSON POST (G3 post_with_token): bearer_auth and Authorization headers, one refresh on 401.</summary>
        public async Task<(int Status, string Body)> PostWithTokenAsync(NhcxProfile p, string url, JsonNode body, string label, CancellationToken ct)
        {
            string payload;
            try { payload = body.ToJsonString(); }
            catch (Exception ex) { throw new NhcxGatewayException("MARSHAL_ERROR", "encode request body", cause: ex); }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await TokenAsync(p, ct);
                HttpRequestMessage req;
                try
                {
                    req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    req.Headers.TryAddWithoutValidation("bearer_auth", "Bearer " + token);
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                }
                catch (Exception ex) { throw new NhcxGatewayException(label + "_REQUEST", "build request", cause: ex); }

                HttpResponseMessage res;
                try { res = await _http().SendAsync(req, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { throw new NhcxGatewayException(label + "_UNREACHABLE", url + " unreachable", true, cause: ex); }

                using (res)
                {
                    string raw;
                    try { raw = await res.Content.ReadAsStringAsync(ct); }
                    catch (Exception ex) { throw new NhcxGatewayException(label + "_READ_ERROR", "read response", true, cause: ex); }
                    if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                    {
                        _logger.LogWarning("NHCX upstream answered 401, refreshing session token");
                        await RefreshTokenAsync(p, ct);
                        continue;
                    }
                    return ((int)res.StatusCode, raw);
                }
            }
            throw new NhcxGatewayException("INTERNAL", "unreachable");
        }

        // ---------- G4 registry and certificates ----------

        public async Task<NhcxCertificate> CertificateAsync(NhcxProfile sender, string? code, CancellationToken ct)
        {
            var c = NhcxProtocol.NormalizeCode(code);
            if (c.Length == 0) throw new NhcxGatewayException("NO_RECIPIENT", "participant code is empty");
            _certLock.EnterReadLock();
            try
            {
                if (_certs.TryGetValue(c.ToLowerInvariant(), out var e) && _now() < e.Expires) return e;
            }
            finally { _certLock.ExitReadLock(); }
            return await FetchCertificateAsync(sender, c, ct);
        }

        public async Task<NhcxCertificate> FetchCertificateAsync(NhcxProfile sender, string? code, CancellationToken ct)
        {
            var c = NhcxProtocol.NormalizeCode(code);
            if (c.Length == 0) throw new NhcxGatewayException("NO_RECIPIENT", "participant code is empty");
            var (status, raw) = await PostWithTokenAsync(sender, _options.ParticipantUrl.TrimEnd('/') + "/fetch/certs",
                new JsonObject { ["participantid"] = c }, "CERT_FETCH", ct);
            if (status < 200 || status > 299)
                throw new NhcxGatewayException("CERT_FETCH_HTTP_" + status, $"participant registry refused the certificate lookup for {c}",
                    NhcxGatewayException.RetryableStatus(status), status, raw);
            JsonObject? o;
            try { o = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException ex) { throw new NhcxGatewayException("CERT_FETCH_BAD_JSON", "registry response is not JSON", true, status, raw, ex); }
            if (o == null) throw new NhcxGatewayException("CERT_FETCH_BAD_JSON", "registry response is not JSON", true, status, raw);
            var pem = FirstString(o, "encryption_cert", "encryptionCert", "cert");
            if (pem.Length == 0) throw new NhcxGatewayException("CERT_NOT_FOUND", $"registry returned no encryption certificate for {c}");
            RSA key;
            try { key = NhcxJwe.ParsePublicKey(pem); }
            catch (Exception)
            {
                var head = pem.Length > 120 ? pem[..120] : pem;
                throw new NhcxGatewayException("CERT_NOT_FOUND", $"registry returned no usable certificate for {c}: \"{head}\"");
            }
            if (_profiles.OwnsKey(key) && !_profiles.IsLocal(c))
            {
                if (_options.RefusesSelfKey)
                    throw new NhcxGatewayException("SELF_ENCRYPTION_KEY",
                        $"registry certificate for {c} is this adapter's own key; a payload encrypted with it would be unreadable at the far end");
                _logger.LogWarning("NHCX registry certificate for {Participant} is this adapter's own key", c);
            }
            var entry = new NhcxCertificate(key, pem, _now() + TimeSpan.FromHours(Math.Max(1, _options.Certs.CacheHours)));
            _certLock.EnterWriteLock();
            try { _certs[c.ToLowerInvariant()] = entry; }
            finally { _certLock.ExitWriteLock(); }
            _logger.LogInformation("NHCX certificate fetched for {Participant}", c);
            return entry;
        }

        public void ForgetCertificate(string? code)
        {
            _certLock.EnterWriteLock();
            try { _certs.Remove(NhcxProtocol.NormalizeCode(code).ToLowerInvariant()); }
            finally { _certLock.ExitWriteLock(); }
        }

        public async Task<NhcxParticipantRecord> FetchParticipantAsync(NhcxProfile asker, string? code, CancellationToken ct)
        {
            var c = NhcxProtocol.NormalizeCode(code);
            var (status, raw) = await PostWithTokenAsync(asker, _options.ParticipantUrl.TrimEnd('/') + "/participant/search",
                new JsonObject { ["participant_code"] = c, ["participantcode"] = c, ["participantid"] = c }, "CERT_FETCH", ct);
            if (status < 200 || status > 299)
                throw new NhcxGatewayException("PARTICIPANT_HTTP_" + status, $"participant registry refused the search for {c}",
                    NhcxGatewayException.RetryableStatus(status), status, raw);
            JsonObject? o;
            try { o = JsonNode.Parse(raw) as JsonObject; }
            catch (JsonException ex) { throw new NhcxGatewayException("PARTICIPANT_BAD_JSON", "registry response is not JSON", false, status, raw, ex); }
            if (o == null) throw new NhcxGatewayException("PARTICIPANT_BAD_JSON", "registry response is not JSON", false, status, raw);

            var rec = o;
            if (o["participants"] is JsonArray list)
            {
                rec = list.OfType<JsonObject>().FirstOrDefault(x => NhcxProtocol.SameCode(RecordCode(x), c))
                      ?? list.OfType<JsonObject>().FirstOrDefault()!;
            }
            if (rec == null || RecordCode(rec).Length == 0) throw new NhcxGatewayException("PARTICIPANT_NOT_FOUND", $"registry has no record for {c}");
            var roles = StringItems(rec["roles"]);
            if (roles.Count == 0) roles = StringItems(rec["role_code"]);
            return new NhcxParticipantRecord(NhcxProtocol.NormalizeCode(RecordCode(rec)),
                NullIfEmpty(FirstString(rec, "participant_name", "participantname", "name")),
                NullIfEmpty(FirstString(rec, "status")),
                NullIfEmpty(FirstString(rec, "endpoint_url", "endpointurl", "endpointUrl")),
                roles, (JsonObject)rec.DeepClone());
        }

        /// <summary>A registry call the gateway does not model (policy search, ABHA link): status and body as sent.</summary>
        public Task<(int Status, string Body)> PostRegistryAsync(NhcxProfile asker, string path, JsonNode body, CancellationToken ct)
            => PostWithTokenAsync(asker, _options.ParticipantUrl.TrimEnd('/') + "/" + path.TrimStart('/'), body, "CERT_FETCH", ct);

        // ---------- helpers ----------

        private static string RecordCode(JsonObject o) => FirstString(o, "participant_code", "participantcode", "participantid");

        public static string FirstString(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
                if (o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0) return s.Trim();
            return string.Empty;
        }

        private static double FirstNumber(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (o[k] is not JsonValue v) continue;
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<long>(out var l)) return l;
                if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var p)) return p;
            }
            return 0;
        }

        private static List<string> StringItems(JsonNode? n)
            => n is JsonArray a ? a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() : new List<string>();

        private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
    }
}
