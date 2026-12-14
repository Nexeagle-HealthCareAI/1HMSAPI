using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>One identity the gateway sends and receives as (G2): a participant code with its ABDM credentials and keys.</summary>
    public sealed class NhcxProfile
    {
        public string Code { get; init; } = string.Empty;
        public string? Name { get; init; }
        public bool IsDefault { get; init; }
        public string ClientId { get; init; } = string.Empty;
        public string ClientSecret { get; init; } = string.Empty;
        /// <summary>True when the client id is the 1HMS ABDM client's, so the session is the ABDM module's own (one session per client id).</summary>
        public bool SharesAbdmSession { get; init; }
        /// <summary>The active private key; switched in memory when a staged key is activated (G2 rotate_key).</summary>
        public RSA? Key { get; internal set; }
        public RSA? PreviousKey { get; internal set; }
        public string? KeyFingerprint { get; internal set; }
    }

    /// <summary>The default participant and the hosted ones, built once when the gateway opens.</summary>
    public sealed class NhcxProfiles
    {
        private readonly List<NhcxProfile> _all;
        private volatile HashSet<string> _ownFingerprints;

        public NhcxProfile Default { get; }
        public IReadOnlyList<NhcxProfile> All => _all;

        private NhcxProfiles(List<NhcxProfile> all)
        {
            _all = all;
            Default = all[0];
            _ownFingerprints = Fingerprints(all);
        }

        private static HashSet<string> Fingerprints(IEnumerable<NhcxProfile> all) => new(
            all.SelectMany(p => new[] { p.Key, p.PreviousKey }).Where(k => k != null).Select(k => NhcxJwe.Fingerprint(k!)),
            StringComparer.Ordinal);

        /// <summary>
        /// Activation (G2 rotate_key 'activate'): every profile whose active key is <paramref name="oldFingerprint"/> takes
        /// <paramref name="newKey"/>, keeping the old key as its previous one, so inbound messages open with either.
        /// </summary>
        public void SwitchKey(string oldFingerprint, RSA newKey)
        {
            lock (_all)
            {
                foreach (var p in _all.Where(p => p.KeyFingerprint == oldFingerprint))
                {
                    p.PreviousKey = p.Key;
                    p.Key = newKey;
                    p.KeyFingerprint = NhcxJwe.Fingerprint(newKey);
                }
                _ownFingerprints = Fingerprints(_all);
            }
        }

        /// <summary>Sets or drops the previous key of every profile sharing the active key <paramref name="activeFingerprint"/>.</summary>
        public void SetPreviousKey(string activeFingerprint, RSA? previous)
        {
            lock (_all)
            {
                foreach (var p in _all.Where(p => p.KeyFingerprint == activeFingerprint)) p.PreviousKey = previous;
                _ownFingerprints = Fingerprints(_all);
            }
        }

        public NhcxProfile? ByCode(string? code)
            => _all.FirstOrDefault(p => NhcxProtocol.SameCode(p.Code, code));

        public bool IsLocal(string? code) => ByCode(code) != null;

        public bool OwnsKey(RSA key) => _ownFingerprints.Contains(NhcxJwe.Fingerprint(key));

        public string Codes => string.Join(", ", _all.Select(p => p.Code));

        /// <summary>
        /// Builds the profiles from configuration. Blank default credentials take the 1HMS ABDM client (Abdm:ABDM_ClientId_Dev
        /// or _Prod); blank hosted credentials or key take the default's. Throws with every problem joined, one per line.
        /// </summary>
        public static NhcxProfiles Build(NhcxOptions options, string? abdmClientId, string? abdmClientSecret, string? contentRoot = null)
        {
            var errors = new List<string>();
            var list = new List<NhcxProfile>();

            var d = options.Participant ?? new NhcxParticipantOptions();
            var defaultCode = NhcxProtocol.NormalizeCode(d.ParticipantId);
            if (defaultCode.Length == 0) errors.Add("participant.participantId is required");
            var useAbdm = string.IsNullOrWhiteSpace(d.ClientId);
            var clientId = useAbdm ? (abdmClientId ?? string.Empty).Trim() : d.ClientId!.Trim();
            var secret = useAbdm ? (abdmClientSecret ?? string.Empty).Trim() : (d.ClientSecret ?? string.Empty).Trim();
            if (clientId.Length == 0) errors.Add("participant.clientId is required (or set the ABDM client id)");
            if (secret.Length == 0) errors.Add("participant.clientSecret is required (or set the ABDM client secret)");
            if (string.IsNullOrWhiteSpace(d.PrivateKey)) errors.Add("participant.privateKey is required");

            RSA? key = null, prev = null;
            try { if (!string.IsNullOrWhiteSpace(d.PrivateKey)) key = NhcxJwe.ParsePrivateKey(ReadKey(d.PrivateKey!, contentRoot)); }
            catch (Exception ex) { errors.Add("participant.privateKey: " + ex.Message); }
            try { if (!string.IsNullOrWhiteSpace(d.PreviousPrivateKey)) prev = NhcxJwe.ParsePrivateKey(ReadKey(d.PreviousPrivateKey!, contentRoot)); }
            catch (Exception ex) { errors.Add("participant.previousPrivateKey: " + ex.Message); }

            if (errors.Count == 0)
            {
                list.Add(new NhcxProfile
                {
                    Code = defaultCode, Name = d.Name, IsDefault = true, ClientId = clientId, ClientSecret = secret,
                    SharesAbdmSession = string.Equals(clientId, (abdmClientId ?? string.Empty).Trim(), StringComparison.Ordinal),
                    Key = key, PreviousKey = prev, KeyFingerprint = key == null ? null : NhcxJwe.Fingerprint(key),
                });
            }

            var i = 0;
            foreach (var p in options.Participants ?? new List<NhcxParticipantOptions>())
            {
                var code = NhcxProtocol.NormalizeCode(p.ParticipantId);
                if (code.Length == 0) { errors.Add($"participants[{i}].participantId is required"); i++; continue; }
                if (list.Any(x => NhcxProtocol.SameCode(x.Code, code)) || NhcxProtocol.SameCode(defaultCode, code)) { i++; continue; }
                var hasId = !string.IsNullOrWhiteSpace(p.ClientId);
                var hasSecret = !string.IsNullOrWhiteSpace(p.ClientSecret);
                if (hasId != hasSecret) errors.Add($"participants[{i}]: clientId and clientSecret are both set or both blank");
                RSA? pk = null;
                try { if (!string.IsNullOrWhiteSpace(p.PrivateKey)) pk = NhcxJwe.ParsePrivateKey(ReadKey(p.PrivateKey!, contentRoot)); }
                catch (Exception ex) { errors.Add($"participants[{i}].privateKey: " + ex.Message); }
                if (errors.Count == 0)
                {
                    var cid = hasId ? p.ClientId!.Trim() : clientId;
                    list.Add(new NhcxProfile
                    {
                        Code = code, Name = p.Name, ClientId = cid,
                        ClientSecret = hasSecret ? p.ClientSecret!.Trim() : secret,
                        SharesAbdmSession = string.Equals(cid, (abdmClientId ?? string.Empty).Trim(), StringComparison.Ordinal),
                        Key = pk ?? key, KeyFingerprint = (pk ?? key) == null ? null : NhcxJwe.Fingerprint((pk ?? key)!),
                    });
                }
                i++;
            }

            if (!options.IsProduction && !string.Equals(options.Env?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                errors.Add($"env must be sandbox or production, not '{options.Env}'");
            if (options.IsProduction && string.IsNullOrWhiteSpace(options.Urls.Nhcx))
                errors.Add("urls.nhcx must be set in production (from the onboarding letter)");

            if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
            return new NhcxProfiles(list);
        }

        /// <summary>The file an @path key value names (relative to the content root), or null for an inline key.</summary>
        public static string? KeyFilePath(string? value, string? contentRoot)
        {
            var v = (value ?? string.Empty).Trim();
            if (!v.StartsWith('@')) return null;
            var path = v[1..].Trim();
            if (!Path.IsPathRooted(path) && contentRoot != null) path = Path.Combine(contentRoot, path);
            return Path.GetFullPath(path);
        }

        /// <summary>@path reads the key from a file (relative paths from the API's content root); anything else is the key text.</summary>
        public static string ReadKey(string value, string? contentRoot)
        {
            var v = value.Trim();
            if (!v.StartsWith('@')) return v;
            var path = v[1..].Trim();
            if (!Path.IsPathRooted(path) && contentRoot != null) path = Path.Combine(contentRoot, path);
            return File.ReadAllText(path);
        }
    }
}
