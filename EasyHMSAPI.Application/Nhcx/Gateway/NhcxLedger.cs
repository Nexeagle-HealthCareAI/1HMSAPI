using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>What G7 and G8 hand to the ledger for one message.</summary>
    public sealed class NhcxLedgerRecord
    {
        public string Direction { get; set; } = "out";
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        public string Path { get; set; } = string.Empty;
        public string? Format { get; set; }
        public string? Sender { get; set; }
        public string? Recipient { get; set; }
        public string? CorrelationId { get; set; }
        public string? ApiCallId { get; set; }
        public string? RequestId { get; set; }
        public string? WorkflowId { get; set; }
        public string? HcxStatus { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public bool Redelivery { get; set; }
        public int DurationMs { get; set; }
        public JsonObject? Peer { get; set; }
        public JsonObject? Headers { get; set; }
        /// <summary>The payload as compact JSON text.</summary>
        public string? Fhir { get; set; }
    }

    /// <summary>One element of related() and list() (G9S Row).</summary>
    public sealed record NhcxLedgerRow(string Id, string Direction, string Status, string? Sender, string? Recipient,
        string? CorrelationId, string? ApiCallId, string? Type, string? Flow, DateTimeOffset CreatedAt);

    /// <summary>dispatch(txn_id): what became of one send.</summary>
    public sealed record NhcxDispatchState(string TxnId, string Status, string? ErrorCode, string? ErrorMessage);

    /// <summary>
    /// The gateway's record of every message (spec G9), kept in the 1HMS database rather than in files [REF]:
    /// every API instance reads the same rows. Each write commits in its own scope and transaction, never inside
    /// a caller's, and a write failure is logged, never raised into the send or the delivery.
    /// </summary>
    public sealed class NhcxLedger
    {
        private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
        private static readonly SemaphoreSlim LocalLock = new(1, 1);
        private readonly IServiceScopeFactory _scopes;
        private readonly NhcxOptions _options;
        private readonly ILogger _logger;

        public NhcxLedger(IServiceScopeFactory scopes, NhcxOptions options, ILogger logger)
        {
            _scopes = scopes;
            _options = options;
            _logger = logger;
        }

        public bool Enabled => _options.Ledger.Enabled;

        /// <summary>The day part of an id: the UTC date as YYMMDD in the ordered base 32 alphabet.</summary>
        public static string DayPrefix(DateTime utcDay)
        {
            var n = (utcDay.Year % 100) * 10000 + utcDay.Month * 100 + utcDay.Day;
            return Encode(n, 4);
        }

        public static string Encode(int n, int width)
        {
            var chars = new char[width];
            for (var i = width - 1; i >= 0; i--) { chars[i] = Alphabet[n % 32]; n /= 32; }
            return new string(chars);
        }

        public static int Decode(string s)
        {
            var n = 0;
            foreach (var ch in s) n = n * 32 + Alphabet.IndexOf(ch);
            return n;
        }

        /// <summary>Writes one entry and returns its id; null when the ledger is off or the write failed (logged).</summary>
        public async Task<string?> RecordAsync(NhcxLedgerRecord r, CancellationToken ct = default)
        {
            if (!Enabled) return null;
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var day = r.CreatedAt.UtcDateTime.Date;
                var prefix = DayPrefix(day);
                var storeBodies = _options.Ledger.StoreBodies;
                var entity = NhcxProtocol.EntityType(r.Path);
                var action = NhcxProtocol.Action(r.Path);
                var peer = r.Peer?.DeepClone() as JsonObject;
                if (!storeBodies && peer != null) peer.Remove("response");

                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var relational = db.Database.IsRelational();
                    if (!relational) await LocalLock.WaitAsync(ct);
                    try
                    {
                        await using var tx = relational ? await db.Database.BeginTransactionAsync(ct) : null;
                        if (relational)
                        {
                            await db.Database.ExecuteSqlRawAsync(
                                "EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000",
                                new object[] { "nhcx-ledger-" + prefix }, ct);
                        }
                        var last = await db.NhcxLedger.AsNoTracking()
                            .Where(e => e.Day == day && e.Id.StartsWith(prefix))
                            .OrderByDescending(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct);
                        var counter = (last == null ? 0 : Decode(last[4..])) + 1 + attempt;
                        var id = prefix + Encode(counter, 4);

                        db.NhcxLedger.Add(new NhcxLedgerEntry
                        {
                            Id = id,
                            Direction = r.Direction,
                            CreatedAt = r.CreatedAt,
                            Day = day,
                            Path = NhcxProtocol.CleanPath(r.Path),
                            Entity = entity,
                            Action = action,
                            Kind = action.StartsWith("on_", StringComparison.Ordinal) ? "response" : "request",
                            Format = r.Format,
                            Sender = r.Sender,
                            Recipient = r.Recipient,
                            CorrelationId = r.CorrelationId,
                            ApiCallId = r.ApiCallId,
                            RequestId = r.RequestId,
                            WorkflowId = r.WorkflowId,
                            HcxStatus = r.HcxStatus,
                            Status = r.Status,
                            ErrorJson = r.ErrorCode == null ? null
                                : new JsonObject { ["code"] = r.ErrorCode, ["message"] = r.ErrorMessage }.ToJsonString(),
                            Redelivery = r.Redelivery,
                            DurationMs = r.DurationMs,
                            PeerJson = peer?.ToJsonString(),
                            HeadersJson = r.Headers?.ToJsonString(),
                            FhirJson = storeBodies ? r.Fhir : null,
                            FhirSummaryJson = Summarise(r.Fhir)?.ToJsonString(),
                        });
                        await db.SaveChangesAsync(ct);
                        if (tx != null) await tx.CommitAsync(ct);
                        return id;
                    }
                    catch (DbUpdateException) when (attempt < 7)
                    {
                        db.ChangeTracker.Clear();
                    }
                    finally
                    {
                        if (!relational) LocalLock.Release();
                    }
                }
                _logger.LogError("NHCX ledger: could not allocate a ledger id");
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NHCX ledger write failed for {Direction} {Path}", r.Direction, r.Path);
                return null;
            }
        }

        /// <summary>fhir_summary: the shape of a payload, kept even when bodies are not stored.</summary>
        public static JsonObject? Summarise(string? fhir)
        {
            if (string.IsNullOrWhiteSpace(fhir)) return null;
            try
            {
                using var doc = JsonDocument.Parse(fhir);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var summary = new JsonObject();
                if (root.TryGetProperty("resourceType", out var rt)) summary["resource_type"] = rt.GetString();
                if (root.TryGetProperty("type", out var bt) && bt.ValueKind == JsonValueKind.String) summary["bundle_type"] = bt.GetString();
                if (root.TryGetProperty("entry", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    summary["entries"] = entries.GetArrayLength();
                    var types = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var e in entries.EnumerateArray())
                    {
                        if (!e.TryGetProperty("resource", out var res) || !res.TryGetProperty("resourceType", out var t)) continue;
                        var name = t.GetString() ?? string.Empty;
                        types.Add(name);
                        if (name is "ClaimResponse" or "CoverageEligibilityResponse" && res.TryGetProperty("outcome", out var o))
                            summary["outcome"] = o.GetString();
                    }
                    summary["resource_types"] = new JsonArray(types.Select(t => (JsonNode)t).ToArray());
                }
                return summary;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>Whether a message with this api call id was already recorded (the redelivery flag of G8).</summary>
        public async Task<bool> SeenAsync(string direction, string? apiCallId, CancellationToken ct = default)
        {
            if (!Enabled || string.IsNullOrWhiteSpace(apiCallId)) return false;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.NhcxLedger.AsNoTracking().AnyAsync(e => e.Direction == direction && e.ApiCallId == apiCallId, ct);
        }

        /// <summary>The newest inbound request of an entity from a sender, used to thread a response that came without a correlation id.</summary>
        public async Task<NhcxLedgerEntry?> LastInboundRequestAsync(string entity, string? from, string? workflowId, CancellationToken ct = default)
        {
            if (!Enabled) return null;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var q = db.NhcxLedger.AsNoTracking().Where(e => e.Direction == "in" && e.Kind == "request" && e.Entity == entity);
            var sender = NhcxProtocol.NormalizeCode(from);
            if (sender.Length > 0) q = q.Where(e => e.Sender == sender);
            if (!string.IsNullOrWhiteSpace(workflowId)) q = q.Where(e => e.WorkflowId == workflowId);
            return await q.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).FirstOrDefaultAsync(ct);
        }

        public async Task<NhcxLedgerEntry?> GetAsync(string id, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.NhcxLedger.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
        }

        private async Task<NhcxLedgerEntry> RequireAsync(string? txnId, CancellationToken ct)
        {
            if (!Enabled) throw new NhcxGatewayException("LEDGER_DISABLED", "the ledger is off");
            if (string.IsNullOrWhiteSpace(txnId)) throw new NhcxGatewayException("NO_TXN_ID", "txn_id is required");
            return await GetAsync(txnId.Trim(), ct) ?? throw new NhcxGatewayException("TXN_NOT_FOUND", $"no ledger entry {txnId}");
        }

        private static NhcxLedgerRow ToRow(NhcxLedgerEntry e)
            => new(e.Id, e.Direction, e.Status, e.Sender, e.Recipient, e.CorrelationId, e.ApiCallId, e.Entity, e.Action, e.CreatedAt);

        /// <summary>A10: every entry on the same correlation thread, newest first, at most 500.</summary>
        public async Task<IReadOnlyList<NhcxLedgerRow>> RelatedAsync(string? txnId, CancellationToken ct = default)
        {
            var e = await RequireAsync(txnId, ct);
            if (string.IsNullOrEmpty(e.CorrelationId)) return new[] { ToRow(e) };
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.NhcxLedger.AsNoTracking().Where(x => x.CorrelationId == e.CorrelationId)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(500).ToListAsync(ct);
            return rows.Select(ToRow).ToList();
        }

        /// <summary>A12: one entry's envelope, the same shape the callback door receives.</summary>
        public async Task<JsonObject> FhirAsync(string? txnId, CancellationToken ct = default)
        {
            var e = await RequireAsync(txnId, ct);
            return new JsonObject
            {
                ["meta"] = new JsonObject
                {
                    ["type"] = e.Direction,
                    ["payloadType"] = e.Format,
                    ["path"] = e.Path,
                    ["time"] = e.CreatedAt.ToString("O"),
                },
                ["jwe_headers"] = e.HeadersJson == null ? new JsonObject() : JsonNode.Parse(e.HeadersJson),
                ["fhir"] = e.FhirJson == null ? null : JsonNode.Parse(e.FhirJson),
            };
        }

        /// <summary>A11: what became of one send. Dispatch is synchronous, so its fate is already decided.</summary>
        public async Task<NhcxDispatchState> DispatchAsync(string? txnId, CancellationToken ct = default)
        {
            var e = await RequireAsync(txnId, ct);
            var status = e.Status switch
            {
                "failed" or "rejected" => "dispatch_failed",
                "accepted" or "delivered" => "dispatched",
                _ => e.Status,
            };
            string? code = null, message = null;
            if (e.ErrorJson != null)
            {
                var err = JsonNode.Parse(e.ErrorJson);
                code = err?["code"]?.GetValue<string>();
                message = err?["message"]?.GetValue<string>();
            }
            return new NhcxDispatchState(e.Id, status, code, message);
        }

        /// <summary>A13: the newest rows of the whole ledger.</summary>
        public async Task<IReadOnlyList<NhcxLedgerRow>> ListAsync(int limit = 200, CancellationToken ct = default)
        {
            if (!Enabled) return Array.Empty<NhcxLedgerRow>();
            if (limit < 1 || limit > 500) limit = 200;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.NhcxLedger.AsNoTracking().OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .Take(limit).ToListAsync(ct);
            return rows.Select(ToRow).ToList();
        }

        /// <summary>Deletes days older than the retention period; 0 keeps everything. Returns the rows removed.</summary>
        public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct = default)
        {
            var days = Math.Max(0, _options.Ledger.RetentionDays);
            if (!Enabled || days == 0) return 0;
            var cutoff = now.UtcDateTime.Date.AddDays(-days);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var removed = 0;
            while (true)
            {
                var batch = await db.NhcxLedger.Where(e => e.Day < cutoff).OrderBy(e => e.Id).Take(500).ToListAsync(ct);
                if (batch.Count == 0) break;
                db.NhcxLedger.RemoveRange(batch);
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                removed += batch.Count;
            }
            return removed;
        }
    }
}
