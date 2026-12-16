using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// C1, the callback door. Every message NHCX delivers comes here from the gateway. It is archived under its claim number,
    /// then routed by type and correlation id to the leg callback that owns it (C2 to C10). A message this desk does not own
    /// ends "unmatched" fast, with nothing written but the archive line, because several desks may share a participant code.
    /// Polling (A10 to A13) applies a reply through RouteAsync too, so both paths match, dedupe and revive the same way.
    /// </summary>
    public sealed class NhcxCallbackDoor : INhcxCallbackDoor
    {
        private static readonly HashSet<string> Handled = new()
            { "coverage", "insurance", "preauth", "task", "claim", "payment", "communication", "status" };

        private readonly AppDbContext _db;
        private readonly NhcxArchive _archive;
        private readonly IReadOnlyDictionary<string, INhcxLegCallback> _callbacks;
        private readonly ILogger<NhcxCallbackDoor> _logger;

        public NhcxCallbackDoor(AppDbContext db, NhcxArchive archive, IEnumerable<INhcxLegCallback> callbacks, ILogger<NhcxCallbackDoor> logger)
        {
            _db = db;
            _archive = archive;
            _callbacks = callbacks.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            _logger = logger;
        }

        public async Task<string> ReceiveAsync(JsonObject envelope, NhcxDelivery delivery, CancellationToken ct)
        {
            try
            {
                if (delivery.PayloadKind == "json" || !Handled.Contains(delivery.Type)) return NhcxOutcome.Ignored;

                var corr = (envelope["jwe_headers"] as JsonObject)?["x-hcx-correlation_id"]?.ToString();
                if (string.IsNullOrWhiteSpace(corr)) corr = null;

                string? claimNo = null;
                if (_archive.Enabled)
                {
                    try { claimNo = (await ClaimForCorrelationAsync(corr, ct))?.ClaimNo ?? await ClaimNamedInAsync(envelope, ct); }
                    catch (Exception ex) { _logger.LogWarning(ex, "NHCX archive: could not find the claim for the message"); }
                }
                var archived = _archive.Inbound(envelope, delivery.Type, delivery.Flow, corr, delivery.Participant, delivery.Redelivery, claimNo);

                var outcome = await RouteAsync(delivery.Type, envelope, corr, ct);
                _archive.Note(archived, outcome);
                return outcome;
            }
            catch (NhcxRejectedException why)
            {
                _logger.LogWarning("NHCX message on {Path} rejected: {Why}", delivery.Path, why.Message);
                return NhcxOutcome.Rejected;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception why)
            {
                _logger.LogError(why, "NHCX message on {Path} could not be applied", delivery.Path);
                return NhcxOutcome.Error;
            }
        }

        /// <summary>The routing of C1P route(): one place for the callback and for replies found by polling.</summary>
        public async Task<string> RouteAsync(string type, JsonObject envelope, string? corr, CancellationToken ct)
        {
            if (type == "payment") return await Call("C10", envelope, corr, ct);
            if (type == "communication") return await Call("C9", envelope, corr, ct);
            if (string.IsNullOrEmpty(corr)) return NhcxOutcome.Unmatched;
            if (type is "status" or "task" && await _db.NhcxClaimEnquiries.AsNoTracking().AnyAsync(e => e.CorrelationId == corr, ct))
                return await Call("C8", envelope, corr, ct);
            if (type == "status") return NhcxOutcome.Unmatched;
            if (type == "insurance") return await Call("C4", envelope, corr, ct);
            if (type == "preauth") return await Call("C5", envelope, corr, ct);
            if (type == "task") return await Call("C7", envelope, corr, ct);
            if (type == "claim") return await Call("C6", envelope, corr, ct);
            if (await _db.NhcxClaims.AsNoTracking().AnyAsync(c => c.CorrelationId == corr, ct))
                return await Call("C2", envelope, corr, ct);
            return await Call("C3", envelope, corr, ct);
        }

        private async Task<string> Call(string name, JsonObject envelope, string? corr, CancellationToken ct)
        {
            if (_callbacks.TryGetValue(name, out var cb)) return await cb.HandleAsync(envelope, corr, ct);
            // Callbacks arrive phase by phase. Until one is built nothing here sends on its route, so nothing is waiting.
            _logger.LogInformation("NHCX {Callback} is not built yet; message on correlation {Corr} kept on the ledger", name, corr);
            return NhcxOutcome.Unmatched;
        }

        /// <summary>The case a correlation id belongs to: the case's own check first, then every leg that sends or replies on one.</summary>
        public Task<NhcxClaim?> ClaimForCorrelationAsync(string? corr, CancellationToken ct) => ClaimForCorrelationAsync(_db, corr, ct);

        /// <summary>The same lookup for a callback that cannot take the door itself (C9).</summary>
        public static async Task<NhcxClaim?> ClaimForCorrelationAsync(AppDbContext _db, string? corr, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(corr)) return null;
            var direct = await _db.NhcxClaims.AsNoTracking().Where(c => c.CorrelationId == corr)
                .OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);
            if (direct != null) return direct;

            var lookups = new Func<Task<int?>>[]
            {
                () => _db.NhcxClaimPreauths.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimPreauths.Where(x => x.CancelCorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimSubmissions.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimPlans.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimAuths.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimQueries.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimQueries.Where(x => x.ReplyCorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimEnquiries.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimPayments.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimPayments.Where(x => x.AckCorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimPredeterminations.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
                () => _db.NhcxClaimAdjudications.Where(x => x.CorrelationId == corr).OrderByDescending(x => x.Id).Select(x => (int?)x.ClaimId).FirstOrDefaultAsync(ct),
            };
            foreach (var lookup in lookups)
            {
                var claimId = await lookup();
                if (claimId != null) return await _db.NhcxClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId, ct);
            }
            return null;
        }

        /// <summary>
        /// The claim number a payer's own message names: a CLN identifier, or a display or reference whose last segment is a
        /// claim number this desk holds. Never a patient, a payer or a workflow id. Folder choice only; never raises.
        /// </summary>
        public async Task<string?> ClaimNamedInAsync(JsonObject envelope, CancellationToken ct)
        {
            var candidates = ClaimNumberCandidates(envelope["fhir"]);
            if (candidates.Count == 0) return null;
            var held = await _db.NhcxClaims.AsNoTracking().Where(c => candidates.Contains(c.ClaimNo)).Select(c => c.ClaimNo).ToListAsync(ct);
            return candidates.FirstOrDefault(held.Contains);
        }

        /// <summary>Every value a message could name a claim by, in document order.</summary>
        public static List<string> ClaimNumberCandidates(JsonNode? node)
        {
            var found = new List<string>();
            void Add(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return;
                var last = v.Trim().TrimEnd('/');
                var slash = last.LastIndexOf('/');
                if (slash >= 0) last = last[(slash + 1)..];
                if (last.Length > 0 && !found.Contains(last)) found.Add(last);
            }
            void Walk(JsonNode? n)
            {
                switch (n)
                {
                    case JsonObject o:
                        if (o["type"] is JsonObject t && t["coding"] is JsonArray coding && coding.Count > 0
                            && coding[0]?["code"]?.ToString() == "CLN" && o["value"] is JsonValue v)
                            Add(v.ToString());
                        foreach (var (k, child) in o)
                        {
                            if ((k == "display" || k == "reference") && child is JsonValue sv) Add(sv.ToString());
                            else Walk(child);
                        }
                        break;
                    case JsonArray a:
                        foreach (var child in a) Walk(child);
                        break;
                }
            }
            try { Walk(node); } catch (Exception) { /* folder choice only */ }
            return found;
        }
    }
}
