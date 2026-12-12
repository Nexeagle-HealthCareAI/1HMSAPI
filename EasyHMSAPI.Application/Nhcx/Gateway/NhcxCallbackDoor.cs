using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>What C1 answers for one delivered message (CORE.md rule 6).</summary>
    public static class NhcxOutcome
    {
        public const string Settled = "settled";
        public const string Unmatched = "unmatched";
        public const string Ignored = "ignored";
        public const string Rejected = "rejected";
        public const string Error = "error";
    }

    /// <summary>The delivery values G8 hands to C1 beside the envelope.</summary>
    public sealed record NhcxDelivery(string Path, string Type, string Flow, string PayloadKind, string? CorrelationId,
        string? ApiCallId, bool Redelivery, string? Participant);

    /// <summary>
    /// C1, the callback door: the one function every inbound message reaches. It routes by correlation id to the
    /// callback that owns the leg (C2 to C10) and answers settled, unmatched, ignored, rejected or error.
    /// </summary>
    public interface INhcxCallbackDoor
    {
        Task<string> ReceiveAsync(JsonObject envelope, NhcxDelivery delivery, CancellationToken ct);
    }

    /// <summary>
    /// Phase 1 door: the claim tables and callbacks C2 to C10 arrive in a later phase, so every message is kept on the
    /// ledger and answered unmatched (NHCX gets 202 and does not redeliver). Replaced when the callbacks are built.
    /// </summary>
    public sealed class NhcxPendingCallbackDoor : INhcxCallbackDoor
    {
        private readonly ILogger<NhcxPendingCallbackDoor> _logger;
        public NhcxPendingCallbackDoor(ILogger<NhcxPendingCallbackDoor> logger) => _logger = logger;

        public Task<string> ReceiveAsync(JsonObject envelope, NhcxDelivery delivery, CancellationToken ct)
        {
            _logger.LogInformation("NHCX message on {Path} (correlation {CorrelationId}) kept on the ledger; no callback handles it yet",
                delivery.Path, delivery.CorrelationId);
            return Task.FromResult(NhcxOutcome.Unmatched);
        }
    }
}
