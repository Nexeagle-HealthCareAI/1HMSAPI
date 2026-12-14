using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>One check outcome, as logged at startup and shown under the registry card.</summary>
    public sealed record NhcxCheck(string Name, bool Ok, string Detail);

    public sealed class NhcxCheckReport
    {
        public List<NhcxCheck> Checks { get; } = new();
        /// <summary>match, mismatch, missing or unknown: the registry certificate against the default participant's key.</summary>
        public string Cert { get; set; } = "unknown";
        public NhcxParticipantRecord? Participant { get; set; }
    }

    /// <summary>
    /// G11 startup checks and the endpoint probe: can this gateway work as its participant? Reports only. It never stops
    /// 1HMS and never writes to the registry.
    /// </summary>
    public static class NhcxChecks
    {
        /// <summary>Runs the checks and the probe once, in the background after the listener is up, and logs each outcome.</summary>
        public static async Task CheckAsync(NhcxGateway gateway, ILogger logger, CancellationToken ct)
        {
            if (!gateway.IsOpen) return;
            NhcxCheckReport report;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromMinutes(2));
                report = await RunAsync(gateway, cts.Token);
            }
            foreach (var c in report.Checks)
            {
                if (c.Ok) logger.LogInformation("NHCX setup check {Name}: {Detail}", c.Name, c.Detail);
                else logger.LogWarning("NHCX setup check failed {Name}: {Detail}", c.Name, c.Detail);
            }
            var endpoint = report.Participant?.EndpointUrl;
            if (string.IsNullOrWhiteSpace(endpoint)) return;
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(30));
            var probe = await TestEndpointAsync(gateway, endpoint!, probeCts.Token);
            if (probe.Ok) logger.LogInformation("NHCX registered endpoint verified: {Detail}", probe.Detail);
            else logger.LogWarning("NHCX registered endpoint check failed: {Detail}. NHCX cannot deliver callbacks until endpoint_url reaches this gateway", probe.Detail);
        }

        public static async Task<NhcxCheckReport> RunAsync(NhcxGateway gateway, CancellationToken ct)
        {
            var r = new NhcxCheckReport();
            var client = gateway.Client!;
            var d = gateway.Profiles!.Default;
            try
            {
                await client.RefreshTokenAsync(d, ct);
                r.Checks.Add(new("session token", true, "issued by " + gateway.Options.SessionsUrl));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                r.Checks.Add(new("session token", false, Explain(e) + " - check participant.clientId / clientSecret, auth.mode and urls.sessions"));
                return r;
            }

            try
            {
                var p = await client.FetchParticipantAsync(d, d.Code, ct);
                r.Participant = p;
                r.Checks.Add(new("participant record", true,
                    $"{p.Code} · {p.Name ?? "-"} · {p.Status ?? "-"} · " + (string.IsNullOrWhiteSpace(p.EndpointUrl) ? "no endpoint_url registered" : "endpoint " + p.EndpointUrl)));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                r.Checks.Add(new("participant record", false, Explain(e)));
            }

            (r.Cert, var certCheck) = await CertVerdictAsync(gateway, d, ct);
            r.Checks.Add(certCheck);

            if (gateway.Profiles.All.Count > 1)
            {
                foreach (var p in gateway.Profiles.All.Where(x => !x.IsDefault))
                {
                    var name = "participant " + p.Code;
                    try { await client.TokenAsync(p, ct); }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        r.Checks.Add(new(name, false, Explain(e) + " - check its clientId / clientSecret"));
                        continue;
                    }
                    var (verdict, _) = await CertVerdictAsync(gateway, p, ct);
                    r.Checks.Add(new(name, verdict == "match", verdict switch
                    {
                        "match" => "certificate matches · callback " + (gateway.Options.PublicUrl ?? "-"),
                        "missing" => "registry has no usable encryption certificate",
                        "mismatch" => "registry certificate does not match its key",
                        _ => "certificate could not be read",
                    }));
                }
            }
            return r;
        }

        /// <summary>The registry's certificate for a profile's code, compared with the profile's own key (bypasses the cache).</summary>
        public static async Task<(string Verdict, NhcxCheck Check)> CertVerdictAsync(NhcxGateway gateway, NhcxProfile p, CancellationToken ct)
        {
            try
            {
                var cert = await gateway.Client!.FetchCertificateAsync(p, p.Code, ct);
                if (p.Key != null && NhcxJwe.Fingerprint(cert.Key) == NhcxJwe.Fingerprint(p.Key))
                    return ("match", new("encryption certificate", true, "match"));
                return ("mismatch", new("encryption certificate", false,
                    "mismatch: the registry certificate does NOT match participant.privateKey, inbound messages could not be decrypted"));
            }
            catch (NhcxGatewayException e) when (e.Code == "CERT_NOT_FOUND")
            {
                return ("missing", new("encryption certificate", false, "missing: registry has no encryption certificate"));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return ("unknown", new("encryption certificate", false, Explain(e)));
            }
        }

        /// <summary>G11 test_endpoint: POST &lt;endpoint_url&gt;/healthz with a nonce and verify the acknowledgement.</summary>
        public static async Task<NhcxCheck> TestEndpointAsync(NhcxGateway gateway, string endpointUrl, CancellationToken ct)
        {
            const string name = "registered endpoint";
            if (string.IsNullOrWhiteSpace(endpointUrl)) return new(name, false, "NHCX has nowhere to deliver callbacks");
            var url = endpointUrl.Trim().TrimEnd('/') + "/healthz";
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            HttpResponseMessage res;
            string body;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(new JsonObject { ["probe"] = nonce }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                req.Headers.TryAddWithoutValidation("User-Agent", "nhcx-adapter-check");
                res = await gateway.Http().SendAsync(req, cts.Token);
                body = await res.Content.ReadAsStringAsync(cts.Token);
                if (body.Length > 65536) body = body[..65536];
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new(name, false, $"{url} unreachable from here: {e.Message}");
            }
            using (res)
            {
                string? ack = null;
                try { ack = (JsonNode.Parse(body) as JsonObject)?["probe_ack"]?.ToString(); }
                catch (JsonException) { }
                var status = (int)res.StatusCode;
                if (string.IsNullOrEmpty(ack))
                {
                    var server = res.Headers.Server.ToString();
                    var head = body.Length > 120 ? body[..120] : body;
                    return new(name, false, $"{url} answered {status} (Server: {(server.Length > 0 ? server : "-")}) without a probe acknowledgement: " +
                        $"the proxy at that URL is not forwarding to this adapter's listen address. Body: {head}");
                }
                if (!Verify(ProbeKey(gateway.Profiles!.Default), nonce, ack!))
                    return new(name, false, $"{url} is an nhcx-adapter, but not one running with this configuration (different participant or credentials)");
                if (status != 200) return new(name, false, $"{url} reaches this adapter but answered {status}");
                return new(name, true, $"{url} reaches this adapter (probe acknowledged)");
            }
        }

        public static byte[] ProbeKey(NhcxProfile p)
            => SHA256.HashData(Encoding.UTF8.GetBytes("nhcx-adapter probe v1\0" + p.Code + "\0" + p.ClientSecret + "\0" + string.Empty));

        public static string Ack(byte[] key, string nonce)
            => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();

        public static bool Verify(byte[] key, string nonce, string ack)
            => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Ack(key, nonce)), Encoding.ASCII.GetBytes(ack.Trim().ToLowerInvariant()));

        public static string Explain(Exception e) => e is NhcxGatewayException g ? $"{g.Code}: {g.Message}" : e.Message;
    }
}
