using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>One key slot as the settings screen shows it. The private key itself is never part of it.</summary>
    public sealed record NhcxKeySlot(string Name, string? Fingerprint, DateTimeOffset? CertificateValidUntil, DateTimeOffset? Since)
    {
        public bool Empty => Fingerprint == null;
    }

    /// <summary>
    /// G2 key slots and rotate_key. The gateway holds up to three keys: the active one (participant.privateKey, which must be
    /// an @file reference to be replaced in place), a staged one and the previous one. Staged and previous keys and every
    /// certificate are files in the key store directory (Nhcx:KeyStore:Dir, else the active key file's directory), named by
    /// slots.json there; nothing goes to the database and the private key is never returned or logged.
    /// </summary>
    public sealed class NhcxKeyStore
    {
        public const string Refusal = "KEY_ROTATION";
        private static readonly object Gate = new();

        private readonly NhcxOptions _options;
        private readonly NhcxProfiles _profiles;
        private readonly ILogger _logger;
        private readonly Func<DateTimeOffset> _now;

        public string? ActiveKeyFile { get; }
        public string? Dir { get; }

        public NhcxKeyStore(NhcxOptions options, NhcxProfiles profiles, ILogger logger, string? contentRoot, Func<DateTimeOffset>? now = null)
        {
            _options = options;
            _profiles = profiles;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            ActiveKeyFile = NhcxProfiles.KeyFilePath(options.Participant?.PrivateKey, contentRoot);
            var dir = options.KeyStore?.Dir;
            if (!string.IsNullOrWhiteSpace(dir))
                Dir = Path.GetFullPath(Path.IsPathRooted(dir!.Trim()) || contentRoot == null ? dir.Trim() : Path.Combine(contentRoot, dir.Trim()));
            else if (ActiveKeyFile != null) Dir = Path.GetDirectoryName(ActiveKeyFile);
        }

        /// <summary>True when the active key is inline PEM, so a staged key cannot replace it in place.</summary>
        public bool ActiveKeyInline => ActiveKeyFile == null;

        /// <summary>At open: a previous key held in the store (left by an activation before a restart) opens messages again.</summary>
        public void LoadPrevious()
        {
            try
            {
                var slots = ReadSlots();
                var prev = slots?["previous"] as JsonObject;
                var file = prev?["key"]?.ToString();
                var active = _profiles.Default;
                if (file == null || Dir == null || active.KeyFingerprint == null || active.PreviousKey != null) return;
                var path = Path.Combine(Dir, file);
                if (!File.Exists(path)) return;
                _profiles.SetPreviousKey(active.KeyFingerprint, NhcxJwe.ParsePrivateKey(File.ReadAllText(path)));
            }
            catch (Exception ex) { _logger.LogWarning("NHCX previous key could not be loaded from the key store: {Error}", ex.Message); }
        }

        /// <summary>G2 slots(): active, staged, previous; fingerprints are SHA-256 of the public key, pairs of hex with colons.</summary>
        public NhcxKeySlot[] Slots()
        {
            var slots = ReadSlots() ?? new JsonObject();
            var p = _profiles.Default;
            var activeCert = CertInfo(slots["active"] as JsonObject);
            var active = new NhcxKeySlot("active", p.Key == null ? null : Pretty(NhcxJwe.Fingerprint(p.Key)),
                activeCert.ValidUntil, activeCert.Since);
            NhcxKeySlot Other(string name)
            {
                var o = slots[name] as JsonObject;
                var file = o?["key"]?.ToString();
                if (file == null || Dir == null || !File.Exists(Path.Combine(Dir, file))) return new NhcxKeySlot(name, null, null, null);
                try
                {
                    using var key = NhcxJwe.ParsePrivateKey(File.ReadAllText(Path.Combine(Dir, file)));
                    var c = CertInfo(o);
                    return new NhcxKeySlot(name, Pretty(NhcxJwe.Fingerprint(key)), c.ValidUntil, c.Since);
                }
                catch (Exception) { return new NhcxKeySlot(name, null, null, null); }
            }
            return new[] { active, Other("staged"), Other("previous") };
        }

        /// <summary>Stage: parse the key and its certificate (which must carry the key's public half) into the staged slot.</summary>
        public void Stage(string? privateKeyPem, string? certificatePem)
        {
            if (string.IsNullOrWhiteSpace(privateKeyPem)) throw Refuse("Paste the new private key (PEM).");
            if (Dir == null) throw Refuse("participant.privateKey is inline PEM, not an @file reference, so the active key cannot be replaced in place; move it to a file first");
            RSA key;
            try { key = NhcxJwe.ParsePrivateKey(privateKeyPem); }
            catch (Exception ex) { throw Refuse("the private key could not be read: " + ex.Message); }
            using (key)
            {
                if (string.IsNullOrWhiteSpace(certificatePem)) throw Refuse("no certificate is staged; stage the key with its certificate first");
                X509Certificate2 cert;
                try { cert = ParseCertificate(certificatePem!); }
                catch (Exception ex) { throw Refuse("the certificate could not be read: " + ex.Message); }
                using (cert)
                {
                    using var certKey = cert.GetRSAPublicKey();
                    if (certKey == null || NhcxJwe.Fingerprint(certKey) != NhcxJwe.Fingerprint(key))
                        throw Refuse("the staged certificate does not carry the staged key's public half");
                    if (_profiles.Default.Key != null && NhcxJwe.Fingerprint(key) == NhcxJwe.Fingerprint(_profiles.Default.Key))
                        throw Refuse("that is the active key already");
                    lock (Gate)
                    {
                        Directory.CreateDirectory(Dir);
                        WritePrivate(Path.Combine(Dir, "staged.key"), privateKeyPem!.Trim() + "\n");
                        File.WriteAllText(Path.Combine(Dir, "staged.crt"), cert.ExportCertificatePem() + "\n");
                        var slots = ReadSlots() ?? new JsonObject();
                        slots["staged"] = new JsonObject { ["key"] = "staged.key", ["cert"] = "staged.crt", ["since"] = _now().ToString("O") };
                        WriteSlots(slots);
                    }
                }
            }
            _logger.LogInformation("NHCX key staged");
        }

        /// <summary>The staged certificate's PEM, for Register (published to the registry as the participant's encryption_cert).</summary>
        public string StagedCertificatePem()
        {
            var o = ReadSlots()?["staged"] as JsonObject;
            if (o?["key"] == null || Dir == null) throw Refuse("no key is staged");
            var cert = o["cert"]?.ToString();
            if (cert == null || !File.Exists(Path.Combine(Dir, cert))) throw Refuse("no certificate is staged; stage the key with its certificate first");
            return File.ReadAllText(Path.Combine(Dir, cert)).Trim();
        }

        /// <summary>Activate: the staged key overwrites the active key file, the old one moves to previous, and every profile switches.</summary>
        public void Activate()
        {
            if (ActiveKeyInline)
                throw Refuse("participant.privateKey is inline PEM, not an @file reference, so the active key cannot be replaced in place; move it to a file first");
            lock (Gate)
            {
                var slots = ReadSlots() ?? new JsonObject();
                if (slots["staged"] is not JsonObject staged || Dir == null || !File.Exists(Path.Combine(Dir, staged["key"]!.ToString())))
                    throw Refuse("no key is staged");
                var stagedKeyText = File.ReadAllText(Path.Combine(Dir, staged["key"]!.ToString()));
                var newKey = NhcxJwe.ParsePrivateKey(stagedKeyText);
                var old = _profiles.Default;
                if (old.KeyFingerprint == NhcxJwe.Fingerprint(newKey)) throw Refuse("that is the active key already");

                // The old active key and its certificate become the previous slot.
                WritePrivate(Path.Combine(Dir, "previous.key"), File.ReadAllText(ActiveKeyFile!));
                var prevCert = (slots["active"] as JsonObject)?["cert"]?.ToString();
                var previous = new JsonObject { ["key"] = "previous.key", ["since"] = _now().ToString("O") };
                if (prevCert != null && File.Exists(Path.Combine(Dir, prevCert)))
                {
                    File.Copy(Path.Combine(Dir, prevCert), Path.Combine(Dir, "previous.crt"), true);
                    previous["cert"] = "previous.crt";
                }
                WritePrivate(ActiveKeyFile!, stagedKeyText);
                File.Copy(Path.Combine(Dir, staged["cert"]!.ToString()), Path.Combine(Dir, "active.crt"), true);
                slots["active"] = new JsonObject { ["cert"] = "active.crt", ["since"] = _now().ToString("O") };
                slots["previous"] = previous;
                slots.Remove("staged");
                File.Delete(Path.Combine(Dir, "staged.key"));
                File.Delete(Path.Combine(Dir, "staged.crt"));
                WriteSlots(slots);
                _profiles.SwitchKey(old.KeyFingerprint!, newKey);
            }
            _logger.LogInformation("NHCX key activated; the previous key still opens inbound messages");
        }

        /// <summary>Retire: empty the previous slot. Messages still encrypted to it can no longer be opened.</summary>
        public void Retire()
        {
            lock (Gate)
            {
                var slots = ReadSlots() ?? new JsonObject();
                var hasFile = slots["previous"] is JsonObject;
                if (!hasFile && _profiles.Default.PreviousKey == null) throw Refuse("no previous key is held");
                if (Dir != null)
                {
                    foreach (var f in new[] { "previous.key", "previous.crt" })
                        if (File.Exists(Path.Combine(Dir, f))) File.Delete(Path.Combine(Dir, f));
                }
                slots.Remove("previous");
                if (Dir != null) WriteSlots(slots);
                _profiles.SetPreviousKey(_profiles.Default.KeyFingerprint!, null);
            }
            _logger.LogInformation("NHCX previous key retired");
        }

        public static string Pretty(string hex)
            => string.Join(":", Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2))).ToLowerInvariant();

        public static X509Certificate2 ParseCertificate(string text)
        {
            var pem = NhcxJwe.DecodeKeyMaterial(text);
            return X509Certificate2.CreateFromPem(pem);
        }

        private (DateTimeOffset? ValidUntil, DateTimeOffset? Since) CertInfo(JsonObject? slot)
        {
            DateTimeOffset? since = DateTimeOffset.TryParse(slot?["since"]?.ToString(), out var s) ? s : null;
            var file = slot?["cert"]?.ToString();
            if (file == null || Dir == null || !File.Exists(Path.Combine(Dir, file))) return (null, since);
            try
            {
                using var c = ParseCertificate(File.ReadAllText(Path.Combine(Dir, file)));
                return (new DateTimeOffset(c.NotAfter.ToUniversalTime(), TimeSpan.Zero), since);
            }
            catch (Exception) { return (null, since); }
        }

        private JsonObject? ReadSlots()
        {
            if (Dir == null) return null;
            var path = Path.Combine(Dir, "slots.json");
            if (!File.Exists(path)) return null;
            try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
            catch (JsonException) { return null; }
        }

        private void WriteSlots(JsonObject slots)
        {
            var path = Path.Combine(Dir!, "slots.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, slots.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
        }

        private static void WritePrivate(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path, true);
        }

        private static NhcxGatewayException Refuse(string message) => new(Refusal, message);
    }
}
