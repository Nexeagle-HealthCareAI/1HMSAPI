using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    /// <summary>A fake NHCX: session endpoint, registry certificates and the exchange, all in process (no network).</summary>
    public sealed class FakeNhcx : HttpMessageHandler
    {
        public readonly Dictionary<string, string> Certs = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentQueue<(string Url, string Body, string? Bearer)> Posts = new();
        public int SessionCalls;
        public int TokenCounter;
        public int ExchangeStatus = 202;
        public string ExchangeBody = "{\"timestamp\":\"x\",\"result\":{}}";
        public int FailNextExchangeWith401;
        /// <summary>Answers a request before the defaults: return null to fall through.</summary>
        public Func<string, string, (int Status, string Body)?>? Route;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            request.Headers.TryGetValues("bearer_auth", out var bearer);
            Posts.Enqueue((url, body, bearer == null ? null : string.Join(",", bearer)));

            if (Route?.Invoke(url, body) is { } routed) return Json(routed.Status, routed.Body);
            if (url.EndsWith("/sessions", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref SessionCalls);
                var n = Interlocked.Increment(ref TokenCounter);
                return Json(200, $"{{\"accessToken\":\"tok-{n}\",\"expiresIn\":1200}}");
            }
            if (url.EndsWith("/fetch/certs", StringComparison.Ordinal))
            {
                var code = JsonNode.Parse(body)!["participantid"]!.GetValue<string>();
                return Certs.TryGetValue(code, out var pem)
                    ? Json(200, new JsonObject { ["encryption_cert"] = pem }.ToJsonString())
                    : Json(200, "{\"encryption_cert\":\"Invalid Certificate Found\"}");
            }
            if (FailNextExchangeWith401 > 0)
            {
                FailNextExchangeWith401--;
                return Json(401, "{\"error\":{\"code\":\"UNAUTHORIZED\"}}");
            }
            return Json(ExchangeStatus, ExchangeBody);
        }

        private static HttpResponseMessage Json(int status, string body)
            => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>Records what C1 was given, and answers with a chosen outcome.</summary>
    public sealed class RecordingDoor : INhcxCallbackDoor
    {
        public static readonly List<(JsonObject Envelope, NhcxDelivery Delivery)> Calls = new();
        public static string Outcome = NhcxOutcome.Settled;
        public static bool Throw;

        public Task<string> ReceiveAsync(JsonObject envelope, NhcxDelivery delivery, CancellationToken ct)
        {
            lock (Calls) Calls.Add((envelope, delivery));
            if (Throw) throw new InvalidOperationException("boom");
            return Task.FromResult(Outcome);
        }
    }

    public sealed class NhcxTestKit : IDisposable
    {
        public const string Hospital = "1000012345@hcx";
        public const string Payer = "1000098765@hcx";

        public RSA HospitalKey { get; } = RSA.Create(2048);
        public RSA PayerKey { get; } = RSA.Create(2048);
        public FakeNhcx Fake { get; } = new();
        public ServiceProvider Services { get; }
        public NhcxOptions Options { get; }
        public NhcxGateway Gateway { get; }
        public DateTimeOffset Now = new(2026, 12, 11, 10, 30, 0, TimeSpan.FromHours(5.5));

        public NhcxTestKit(Action<NhcxOptions>? configure = null, bool enabled = true)
        {
            RecordingDoor.Calls.Clear();
            RecordingDoor.Outcome = NhcxOutcome.Settled;
            RecordingDoor.Throw = false;

            var dbName = "nhcx-" + Guid.NewGuid();
            var sc = new ServiceCollection();
            sc.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
            sc.AddScoped<INhcxCallbackDoor, RecordingDoor>();
            Services = sc.BuildServiceProvider();

            Options = new NhcxOptions
            {
                Enabled = enabled,
                Env = "sandbox",
                Participant = new NhcxParticipantOptions
                {
                    ParticipantId = "1000012345", Name = "GLISAN Hospital", ClientId = "SBX_TEST", ClientSecret = "secret",
                    PrivateKey = HospitalKey.ExportPkcs8PrivateKeyPem(),
                },
                Urls = new NhcxUrlOptions
                {
                    Nhcx = "https://nhcx.test/hcx/v1",
                    Participant = "https://registry.test/participanthcxservice",
                    Sessions = "https://abdm.test/api/hiecm/gateway/v3/sessions",
                },
            };
            configure?.Invoke(Options);
            Fake.Certs[Payer] = CertificatePem(PayerKey, "payer");
            Fake.Certs[Hospital] = CertificatePem(HospitalKey, "hospital");

            Gateway = new NhcxGateway(Options, () => new HttpClient(Fake, disposeHandler: false),
                Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
                abdmClientId: "ABDM_OTHER", abdmClientSecret: "x", shared: null, now: () => Now);
        }

        public static string CertificatePem(RSA key, string cn)
        {
            var req = new CertificateRequest("CN=" + cn, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            return cert.ExportCertificatePem();
        }

        public static JsonObject Bundle(string type = "Claim") => new()
        {
            ["resourceType"] = "Bundle",
            ["type"] = "collection",
            ["entry"] = new JsonArray(new JsonObject { ["resource"] = new JsonObject { ["resourceType"] = type, ["id"] = "c1" } }),
        };

        /// <summary>What the payer would post to us: the bundle encrypted to the hospital's key.</summary>
        public byte[] InboundBody(JsonObject fhir, string? recipient = Hospital, string? apiCallId = null, string? correlationId = null, RSA? toKey = null)
        {
            var headers = new Dictionary<string, JsonNode?>
            {
                [NhcxProtocol.SenderCode] = Payer,
                [NhcxProtocol.ApiCallId] = apiCallId ?? Guid.NewGuid().ToString(),
                [NhcxProtocol.CorrelationId] = correlationId ?? Guid.NewGuid().ToString(),
                [NhcxProtocol.RequestId] = Guid.NewGuid().ToString(),
                [NhcxProtocol.Status] = NhcxProtocol.ResponseComplete,
                [NhcxProtocol.Timestamp] = "2026-12-11T10:31:00+0530",
                [NhcxProtocol.WorkflowId] = "21",
            };
            if (recipient != null) headers[NhcxProtocol.RecipientCode] = recipient;
            var jwe = NhcxJwe.Encrypt(Encoding.UTF8.GetBytes(fhir.ToJsonString()), toKey ?? HospitalKey, headers);
            return Encoding.UTF8.GetBytes(new JsonObject { ["payload"] = jwe }.ToJsonString());
        }

        public AppDbContext Db() => Services.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

        public void Dispose()
        {
            Services.Dispose();
            HospitalKey.Dispose();
            PayerKey.Dispose();
            Fake.Dispose();
        }
    }
}
