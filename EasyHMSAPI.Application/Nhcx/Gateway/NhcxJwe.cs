using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>
    /// Compact JWE for NHCX payloads (spec G6), built on the .NET primitives directly rather than a JOSE library,
    /// so a ciphertext of tens of megabytes (a PMJAY package master is about 45 MB) has no per-segment cap.
    /// Outbound: RSA-OAEP-256 + A256GCM. Inbound: RSA-OAEP-256 or RSA-OAEP, with A128/A192/A256GCM or
    /// A128CBC-HS256, A192CBC-HS384, A256CBC-HS512.
    /// </summary>
    public static class NhcxJwe
    {
        public const string NotCompact = "payload is not a compact JWE (expected five dot-separated parts)";
        private static readonly string[] Reserved = { "alg", "enc", "typ" };

        public static bool IsCompactJwe(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Trim().Split('.');
            return parts.Length == 5 && parts[0].Length > 0;
        }

        /// <summary>Encrypts <paramref name="payload"/> to the recipient's key with the x-hcx-* headers in the protected header.</summary>
        public static string Encrypt(byte[] payload, RSA? recipientPublicKey, IDictionary<string, JsonNode?> headers)
        {
            if (recipientPublicKey == null) throw new InvalidOperationException("no recipient public key");
            if (payload == null || payload.Length == 0) throw new InvalidOperationException("payload is empty");
            return EncryptAllowEmpty(payload, recipientPublicKey, headers);
        }

        /// <summary>The v1/status position check seals an empty payload (G7); every other route refuses one.</summary>
        public static string EncryptAllowEmpty(byte[] payload, RSA recipientPublicKey, IDictionary<string, JsonNode?> headers)
        {
            var header = new JsonObject { ["alg"] = "RSA-OAEP-256", ["enc"] = "A256GCM" };
            foreach (var (k, v) in headers.Where(p => !Reserved.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
                header[k] = v?.DeepClone();

            var protectedB64 = B64Url(Encoding.UTF8.GetBytes(header.ToJsonString()));
            var aad = Encoding.ASCII.GetBytes(protectedB64);

            var cek = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(12);
            byte[] encryptedKey;
            try { encryptedKey = recipientPublicKey.Encrypt(cek, RSAEncryptionPadding.OaepSHA256); }
            catch (Exception ex) { throw new InvalidOperationException("create encrypter: " + ex.Message, ex); }

            var cipher = new byte[payload.Length];
            var tag = new byte[16];
            try
            {
                using var gcm = new AesGcm(cek, 16);
                gcm.Encrypt(iv, payload, cipher, tag, aad);
            }
            catch (Exception ex) { throw new InvalidOperationException("encrypt: " + ex.Message, ex); }
            finally { CryptographicOperations.ZeroMemory(cek); }

            var sb = new StringBuilder(protectedB64.Length + (cipher.Length * 4 / 3) + 512);
            sb.Append(protectedB64).Append('.').Append(B64Url(encryptedKey)).Append('.').Append(B64Url(iv))
              .Append('.').Append(B64Url(cipher)).Append('.').Append(B64Url(tag));
            return sb.ToString();
        }

        /// <summary>Opens an inbound compact JWE with one private key; throws on any failure.</summary>
        public static byte[] Decrypt(string compact, RSA? privateKey)
        {
            if (privateKey == null) throw new InvalidOperationException("no private key");
            if (!IsCompactJwe(compact)) throw new InvalidOperationException(NotCompact);
            var parts = compact.Trim().Split('.');

            JsonObject header;
            try { header = ParseHeader(compact); }
            catch (Exception ex) { throw new InvalidOperationException("parse JWE: " + ex.Message, ex); }

            var alg = header["alg"]?.GetValue<string>() ?? string.Empty;
            var enc = header["enc"]?.GetValue<string>() ?? string.Empty;
            var padding = alg switch
            {
                "RSA-OAEP-256" => RSAEncryptionPadding.OaepSHA256,
                "RSA-OAEP" => RSAEncryptionPadding.OaepSHA1,
                _ => throw new InvalidOperationException($"parse JWE: unsupported key algorithm '{alg}'")
            };

            byte[] encryptedKey, iv, cipher, tag;
            try
            {
                encryptedKey = B64UrlDecode(parts[1]);
                iv = B64UrlDecode(parts[2]);
                cipher = B64UrlDecode(parts[3]);
                tag = B64UrlDecode(parts[4]);
            }
            catch (Exception ex) { throw new InvalidOperationException("parse JWE: " + ex.Message, ex); }

            var aad = Encoding.ASCII.GetBytes(parts[0]);
            byte[] cek;
            try { cek = privateKey.Decrypt(encryptedKey, padding); }
            catch (Exception ex) { throw new InvalidOperationException("decrypt: " + ex.Message, ex); }

            try
            {
                switch (enc)
                {
                    case "A128GCM": case "A192GCM": case "A256GCM":
                        {
                            var want = enc == "A128GCM" ? 16 : enc == "A192GCM" ? 24 : 32;
                            if (cek.Length != want) throw new InvalidOperationException("decrypt: content key has the wrong length");
                            var plain = new byte[cipher.Length];
                            using var gcm = new AesGcm(cek, tag.Length);
                            gcm.Decrypt(iv, cipher, tag, plain, aad);
                            return plain;
                        }
                    case "A128CBC-HS256": return DecryptCbcHmac(cek, 32, HashAlgorithmName.SHA256, iv, cipher, tag, aad);
                    case "A192CBC-HS384": return DecryptCbcHmac(cek, 48, HashAlgorithmName.SHA384, iv, cipher, tag, aad);
                    case "A256CBC-HS512": return DecryptCbcHmac(cek, 64, HashAlgorithmName.SHA512, iv, cipher, tag, aad);
                    default: throw new InvalidOperationException($"parse JWE: unsupported content encryption '{enc}'");
                }
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex) { throw new InvalidOperationException("decrypt: " + ex.Message, ex); }
            finally { CryptographicOperations.ZeroMemory(cek); }
        }

        private static byte[] DecryptCbcHmac(byte[] cek, int keyLen, HashAlgorithmName hash, byte[] iv, byte[] cipher, byte[] tag, byte[] aad)
        {
            if (cek.Length != keyLen) throw new InvalidOperationException("decrypt: content key has the wrong length");
            var half = keyLen / 2;
            var macKey = cek[..half];
            var encKey = cek[half..];
            var al = new byte[8];
            var bits = (ulong)aad.Length * 8;
            for (var i = 0; i < 8; i++) al[7 - i] = (byte)(bits >> (8 * i));

            byte[] mac;
            using (var h = IncrementalHash.CreateHMAC(hash, macKey))
            {
                h.AppendData(aad); h.AppendData(iv); h.AppendData(cipher); h.AppendData(al);
                mac = h.GetHashAndReset();
            }
            var expected = mac[..half];
            if (tag.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(tag, expected))
                throw new InvalidOperationException("decrypt: authentication tag mismatch");

            using var aes = Aes.Create();
            aes.Key = encKey;
            return aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
        }

        /// <summary>The protected header, read without the key (padding tolerated).</summary>
        public static JsonObject ParseHeader(string compact)
        {
            if (!IsCompactJwe(compact)) throw new InvalidOperationException(NotCompact);
            var first = compact.Trim().Split('.')[0].TrimEnd('=');
            byte[] raw;
            try { raw = B64UrlDecode(first); }
            catch (Exception ex) { throw new InvalidOperationException("decode JWE header: " + ex.Message, ex); }
            try
            {
                var node = JsonNode.Parse(raw);
                if (node is JsonObject o) return o;
                throw new JsonException("not an object");
            }
            catch (Exception ex) { throw new InvalidOperationException("JWE header is not a JSON object: " + ex.Message, ex); }
        }

        /// <summary>PEM as given, or the PEM inside base64 text (std or url alphabet, padded or not).</summary>
        public static string DecodeKeyMaterial(string? text)
        {
            var t = (text ?? string.Empty).Trim();
            if (t.Contains("-----BEGIN", StringComparison.Ordinal)) return t;
            foreach (var candidate in new[] { t, t.Replace('-', '+').Replace('_', '/') })
            {
                var c = candidate.Replace("\n", string.Empty).Replace("\r", string.Empty).TrimEnd('=');
                c = c.PadRight(c.Length + ((4 - c.Length % 4) % 4), '=');
                try
                {
                    var s = Encoding.UTF8.GetString(Convert.FromBase64String(c));
                    if (s.Contains("-----BEGIN", StringComparison.Ordinal)) return s.Trim();
                }
                catch (FormatException) { }
            }
            return t;
        }

        private static (string Label, byte[] Der)? FirstPemBlock(string pem)
        {
            var begin = pem.IndexOf("-----BEGIN ", StringComparison.Ordinal);
            if (begin < 0) return null;
            var labelEnd = pem.IndexOf("-----", begin + 11, StringComparison.Ordinal);
            if (labelEnd < 0) return null;
            var label = pem[(begin + 11)..labelEnd];
            var bodyStart = labelEnd + 5;
            var end = pem.IndexOf("-----END " + label + "-----", bodyStart, StringComparison.Ordinal);
            if (end < 0) return null;
            var body = new string(pem[bodyStart..end].Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            try { return (label, Convert.FromBase64String(body)); }
            catch (FormatException) { return null; }
        }

        /// <summary>An RSA private key, PKCS#8 first then PKCS#1.</summary>
        public static RSA ParsePrivateKey(string? text)
        {
            var block = FirstPemBlock(DecodeKeyMaterial(text))
                        ?? throw new InvalidOperationException("no PEM block found in private key material");
            var rsa = RSA.Create();
            try
            {
                rsa.ImportPkcs8PrivateKey(block.Der, out _);
                return rsa;
            }
            catch (CryptographicException pkcs8)
            {
                if (block.Label == "PRIVATE KEY" && !IsRsaPkcs8(block.Der))
                {
                    rsa.Dispose();
                    throw new InvalidOperationException("private key is not an RSA key", pkcs8);
                }
                try
                {
                    rsa.ImportRSAPrivateKey(block.Der, out _);
                    return rsa;
                }
                catch (CryptographicException pkcs1)
                {
                    rsa.Dispose();
                    throw new InvalidOperationException("private key is neither PKCS#8 nor PKCS#1: " + pkcs1.Message, pkcs1);
                }
            }
        }

        private static bool IsRsaPkcs8(byte[] der)
        {
            // rsaEncryption OID 1.2.840.113549.1.1.1 inside the AlgorithmIdentifier.
            var oid = new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01 };
            for (var i = 0; i + oid.Length <= Math.Min(der.Length, 64); i++)
                if (der.AsSpan(i, oid.Length).SequenceEqual(oid)) return true;
            return false;
        }

        /// <summary>An RSA public key from a certificate, a PUBLIC KEY or an RSA PUBLIC KEY block.</summary>
        public static RSA ParsePublicKey(string? text)
        {
            var block = FirstPemBlock(DecodeKeyMaterial(text))
                        ?? throw new InvalidOperationException("no PEM block found in certificate material");
            if (block.Label == "PUBLIC KEY")
            {
                var rsa = RSA.Create();
                try { rsa.ImportSubjectPublicKeyInfo(block.Der, out _); return rsa; }
                catch (CryptographicException ex) { rsa.Dispose(); throw new InvalidOperationException("parse public key: " + ex.Message, ex); }
            }
            if (block.Label == "RSA PUBLIC KEY")
            {
                var rsa = RSA.Create();
                try { rsa.ImportRSAPublicKey(block.Der, out _); return rsa; }
                catch (CryptographicException ex) { rsa.Dispose(); throw new InvalidOperationException("parse public key: " + ex.Message, ex); }
            }
            X509Certificate2 cert;
            try { cert = new X509Certificate2(block.Der); }
            catch (CryptographicException ex) { throw new InvalidOperationException("parse certificate: " + ex.Message, ex); }
            using (cert)
            {
                return cert.GetRSAPublicKey() ?? throw new InvalidOperationException("certificate public key is not an RSA key");
            }
        }

        /// <summary>SHA-256 of the key's SubjectPublicKeyInfo, used to compare our own keys with what the registry returns.</summary>
        public static string Fingerprint(RSA key) => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

        public static string B64Url(byte[] data)
            => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static byte[] B64UrlDecode(string s)
        {
            var t = s.Trim().TrimEnd('=').Replace('-', '+').Replace('_', '/');
            t = t.PadRight(t.Length + ((4 - t.Length % 4) % 4), '=');
            return Convert.FromBase64String(t);
        }
    }
}
