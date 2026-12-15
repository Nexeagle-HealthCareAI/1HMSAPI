using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// The message archive (C1 archive_inbound): every inbound envelope as a file under &lt;dir&gt;/&lt;claim no or unmatched&gt;/,
    /// with one line per message and outcome in transactions.txt. Off when Nhcx:Archive:Dir is blank; the ledger table
    /// keeps every message either way. A disk failure is logged and never breaks the receive.
    /// </summary>
    public sealed class NhcxArchive
    {
        private static readonly object Gate = new();
        private readonly string? _dir;
        private readonly ILogger _logger;

        public NhcxArchive(string? dir, ILogger logger)
        {
            _dir = string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
            _logger = logger;
        }

        public bool Enabled => _dir != null;

        /// <summary>Writes the envelope and its line; returns (folder, file name) for the outcome note, or null.</summary>
        public (string Folder, string File)? Inbound(JsonObject envelope, string type, string? flow, string? correlationId,
            string? participant, bool redelivery, string? claimNo)
        {
            if (_dir == null) return null;
            try
            {
                var folder = Path.Combine(_dir, Safe(claimNo) ?? "unmatched");
                lock (Gate)
                {
                    Directory.CreateDirectory(folder);
                    var n = Directory.EnumerateFiles(folder, "*.json").Count() + 1;
                    var file = $"{n:000}-{(string.IsNullOrEmpty(type) ? "exchange" : type)}-in.json";
                    File.WriteAllText(Path.Combine(folder, file), envelope.ToJsonString(), Encoding.UTF8);
                    var h = envelope["jwe_headers"] as JsonObject;
                    var line = string.Join("  ", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"), n.ToString("000"), "IN", type,
                        flow ?? type, $"workflow={h?["x-hcx-workflow_id"]}", $"correlation={correlationId}",
                        $"api_call={h?["x-hcx-api_call_id"]}", $"txn={h?["x-hcx-txn_id"]}", $"participant={participant}",
                        $"redelivery={redelivery.ToString().ToLowerInvariant()}", $"file={file}");
                    File.AppendAllText(Path.Combine(folder, "transactions.txt"), line + Environment.NewLine, Encoding.UTF8);
                    return (folder, file);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NHCX archive write failed");
                return null;
            }
        }

        /// <summary>Writes an outbound envelope with its outcome ("accepted", "rejected", "failed: ...") beside its case.</summary>
        public void Outbound(JsonObject envelope, string path, string? correlationId, string? claimNo, string outcome)
        {
            if (_dir == null) return;
            try
            {
                var folder = Path.Combine(_dir, Safe(claimNo) ?? "unmatched");
                var kind = path.Trim('/').Replace("v1/", string.Empty).Replace('/', '-');
                lock (Gate)
                {
                    Directory.CreateDirectory(folder);
                    var n = Directory.EnumerateFiles(folder, "*.json").Count() + 1;
                    var file = $"{n:000}-{kind}-out.json";
                    File.WriteAllText(Path.Combine(folder, file), envelope.ToJsonString(), Encoding.UTF8);
                    var h = envelope["jwe_headers"] as JsonObject;
                    var line = string.Join("  ", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"), n.ToString("000"), "OUT", kind,
                        $"workflow={h?["x-hcx-workflow_id"]}", $"correlation={correlationId}", $"outcome={outcome}", $"file={file}");
                    File.AppendAllText(Path.Combine(folder, "transactions.txt"), line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "NHCX archive write failed"); }
        }

        public void Note((string Folder, string File)? archived, string outcome)
        {
            if (archived == null) return;
            try
            {
                lock (Gate)
                    File.AppendAllText(Path.Combine(archived.Value.Folder, "transactions.txt"),
                        $"    ↳ {archived.Value.File} outcome={outcome}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "NHCX archive note failed"); }
        }

        private static string? Safe(string? claimNo)
        {
            if (string.IsNullOrWhiteSpace(claimNo)) return null;
            var s = new string(claimNo.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            return s.Length == 0 ? null : s;
        }
    }
}
