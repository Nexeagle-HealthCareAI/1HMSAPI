using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>An unreadable payload: redelivery cannot help, so NHCX is accepted and nothing is applied (C1 "rejected").</summary>
    public sealed class NhcxRejectedException : Exception
    {
        public NhcxRejectedException(string message) : base(message) { }
    }

    /// <summary>
    /// One leg callback (C2 to C10), routed to by the door by name. Each one is safe to receive twice and answers settled,
    /// unmatched, ignored, or raises NhcxRejectedException for a payload it cannot read.
    /// </summary>
    public interface INhcxLegCallback
    {
        /// <summary>C2, C3, C4, C5, C6, C7, C8, C9 or C10.</summary>
        string Name { get; }
        Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct);
    }

    /// <summary>The rules C2 to C10 share (C1P "Shared rules").</summary>
    public static class NhcxCallbackRules
    {
        /// <summary>The payload as an object, else rejected.</summary>
        public static JsonObject Payload(JsonObject envelope)
            => envelope["fhir"] as JsonObject ?? throw new NhcxRejectedException("The callback carried no readable payload.");

        /// <summary>True when the payload is a ProtocolResponse (the exchange refusing the message), not a bundle.</summary>
        public static bool IsProtocolResponse(JsonObject envelope)
        {
            if (envelope["meta"]?["payloadType"]?.ToString() == "protocol") return true;
            var fhir = envelope["fhir"] as JsonObject;
            return fhir != null && fhir["resourceType"] == null && (fhir["x-hcx-error_details"] != null || fhir["x-hcx-status"] != null);
        }

        /// <summary>A ProtocolResponse as text: "&lt;code&gt;: &lt;message&gt;".</summary>
        public static string Rejection(JsonObject body)
        {
            var details = body["x-hcx-error_details"] as JsonObject;
            var code = details?["code"]?.ToString();
            var message = details?["message"]?.ToString();
            return $"{(string.IsNullOrWhiteSpace(code) ? "NHCX" : code)}: {(string.IsNullOrWhiteSpace(message) ? "The gateway rejected the request." : message)}";
        }

        /// <summary>The leg's last send is on record as failed: the payer answering proves it went, so the leg is reopened.</summary>
        public static bool FailedSend(string? status, string? errorMessage)
            => status == "error"
               || (!string.IsNullOrEmpty(errorMessage)
                   && errorMessage != "The payer did not accept the cancellation."
                   && status is "approved" or "partial" or "queried");

        /// <summary>C5 and C6: whether this reply was already applied to the leg.</summary>
        public static bool AlreadyApplied(string? rowApiCallId, string? rowStatus, string? rowOutcome, string? rowAdjudication,
            string? apiCallId, string? outcome, string? adjudication)
        {
            if (!string.IsNullOrEmpty(apiCallId)) return rowApiCallId == apiCallId;
            if (rowStatus == "submitting") return false;
            return rowOutcome == outcome && rowAdjudication == adjudication;
        }
    }
}
