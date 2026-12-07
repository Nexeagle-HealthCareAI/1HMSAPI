using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Implementations
{
    /// <summary>What happened to one push.</summary>
    public enum WebPushOutcome { Sent, Gone, Failed, NotConfigured }

    /// <summary>A device as the browser described it when notifications were turned on.</summary>
    public sealed record WebPushTarget(string Endpoint, string P256dh, string Auth);

    public interface IWebPushSender
    {
        bool IsConfigured { get; }
        string? PublicKey { get; }
        Task<WebPushOutcome> SendAsync(WebPushTarget target, string payloadJson, bool urgent, CancellationToken ct);
    }

    /// <summary>
    /// The two pieces of the Web Push standard: the payload encryption of RFC 8291 (aes128gcm, RFC 8188)
    /// and the VAPID signature of RFC 8292. Written with .NET's own cryptography, so no package is needed.
    /// </summary>
    public static class WebPushCrypto
    {
        private const uint RecordSize = 4096;

        public static byte[] FromBase64Url(string s)
        {
            var t = s.Trim().Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
        }

        public static string ToBase64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static ECParameters PublicPoint(byte[] uncompressed)
        {
            if (uncompressed.Length != 65 || uncompressed[0] != 0x04) throw new ArgumentException("Not an uncompressed P-256 public key.");
            return new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = uncompressed[1..33], Y = uncompressed[33..65] },
            };
        }

        private static byte[] Uncompressed(ECParameters p) => [0x04, .. p.Q.X!, .. p.Q.Y!];

        /// <summary>Encrypts a payload for one device. Salt and the server key are fresh each time unless given (for tests).</summary>
        public static byte[] Encrypt(byte[] plaintext, string p256dh, string auth, byte[]? salt = null, ECDiffieHellman? serverKey = null)
        {
            var uaPublic = FromBase64Url(p256dh);
            var authSecret = FromBase64Url(auth);
            salt ??= RandomNumberGenerator.GetBytes(16);
            if (plaintext.Length > RecordSize - 17 - 86) throw new ArgumentException("Payload too large for one push.");

            using var server = serverKey ?? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var ua = ECDiffieHellman.Create(PublicPoint(uaPublic));
            var asPublic = Uncompressed(server.ExportParameters(false));
            var shared = server.DeriveRawSecretAgreement(ua.PublicKey);

            // RFC 8291 section 3.4
            var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
            var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
            var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

            // RFC 8188 section 2.2 and 2.3
            var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
            var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
            var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

            var record = new byte[plaintext.Length + 1];
            plaintext.CopyTo(record, 0);
            record[^1] = 0x02; // last record, no padding
            var cipher = new byte[record.Length];
            var tag = new byte[16];
            using (var gcm = new AesGcm(cek, 16)) gcm.Encrypt(nonce, record, cipher, tag);

            var header = new byte[16 + 4 + 1 + asPublic.Length];
            salt.CopyTo(header, 0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16, 4), RecordSize);
            header[20] = (byte)asPublic.Length;
            asPublic.CopyTo(header, 21);
            return Concat(header, cipher, tag);
        }

        /// <summary>The Authorization header value for one push service: "vapid t=..., k=...".</summary>
        public static string VapidAuthorization(string endpoint, string subject, string publicKey, string privateKey, DateTimeOffset now)
        {
            var audience = new Uri(endpoint).GetLeftPart(UriPartial.Authority);
            var header = ToBase64Url(Encoding.UTF8.GetBytes("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"));
            var claims = ToBase64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["aud"] = audience,
                ["exp"] = now.AddHours(12).ToUnixTimeSeconds(),
                ["sub"] = subject,
            }));
            var p = PublicPoint(FromBase64Url(publicKey));
            p.D = FromBase64Url(privateKey);
            using var ecdsa = ECDsa.Create(p);
            var signature = ecdsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return $"vapid t={header}.{claims}.{ToBase64Url(signature)}, k={publicKey}";
        }

        /// <summary>A new VAPID key pair as base64url (public: 65-byte point; private: 32-byte scalar).</summary>
        public static (string PublicKey, string PrivateKey) NewVapidKeys()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var p = key.ExportParameters(true);
            return (ToBase64Url(Uncompressed(p)), ToBase64Url(p.D!));
        }

        private static byte[] Concat(params byte[][] parts)
        {
            var all = new byte[parts.Sum(p => p.Length)];
            var at = 0;
            foreach (var part in parts) { part.CopyTo(all, at); at += part.Length; }
            return all;
        }
    }

    /// <summary>Sends pushes using the Push:VapidPublicKey, Push:VapidPrivateKey and Push:Subject settings.</summary>
    public sealed class WebPushSender : IWebPushSender
    {
        private readonly IHttpClientFactory _http;
        private readonly ILogger<WebPushSender> _log;
        private readonly string? _public, _private, _subject;

        public WebPushSender(IHttpClientFactory http, IConfiguration config, ILogger<WebPushSender> log)
        {
            _http = http;
            _log = log;
            _public = config["Push:VapidPublicKey"]?.Trim();
            _private = config["Push:VapidPrivateKey"]?.Trim();
            _subject = config["Push:Subject"]?.Trim();
            if (string.IsNullOrEmpty(_subject)) _subject = "mailto:support@nexeagle.com";
        }

        public bool IsConfigured => !string.IsNullOrEmpty(_public) && !string.IsNullOrEmpty(_private);
        public string? PublicKey => IsConfigured ? _public : null;

        public async Task<WebPushOutcome> SendAsync(WebPushTarget target, string payloadJson, bool urgent, CancellationToken ct)
        {
            if (!IsConfigured) return WebPushOutcome.NotConfigured;
            try
            {
                var body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes(payloadJson), target.P256dh, target.Auth);
                using var req = new HttpRequestMessage(HttpMethod.Post, target.Endpoint) { Content = new ByteArrayContent(body) };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                req.Content.Headers.ContentEncoding.Add("aes128gcm");
                req.Headers.TryAddWithoutValidation("Authorization", WebPushCrypto.VapidAuthorization(target.Endpoint, _subject!, _public!, _private!, DateTimeOffset.UtcNow));
                req.Headers.TryAddWithoutValidation("TTL", urgent ? "86400" : "21600");
                req.Headers.TryAddWithoutValidation("Urgency", urgent ? "high" : "normal");

                using var res = await _http.CreateClient("webpush").SendAsync(req, ct);
                if (res.IsSuccessStatusCode) return WebPushOutcome.Sent;
                if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return WebPushOutcome.Gone;
                _log.LogWarning("Push to {Host} refused: {Status}", new Uri(target.Endpoint).Host, (int)res.StatusCode);
                return WebPushOutcome.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Push to {Host} failed", SafeHost(target.Endpoint));
                return WebPushOutcome.Failed;
            }
        }

        private static string SafeHost(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? u.Host : "unknown";
    }
}
