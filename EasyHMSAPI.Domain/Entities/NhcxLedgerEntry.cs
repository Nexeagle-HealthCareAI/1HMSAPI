using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>
    /// One NHCX message sent or received by the in-process gateway (spec G9, the ledger kept in the
    /// application's database). Written by the gateway alone, in a transaction of its own; the claim
    /// screens only read it to find a reply by polling. Ids are 8 characters, the UTC day then a counter,
    /// so they sort by time (7UMV0001 is the first message of 2026-08-31).
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxLedger")]
    public class NhcxLedgerEntry
    {
        [Key]
        public string Id { get; set; } = string.Empty;
        /// <summary>out (to NHCX) or in (from NHCX).</summary>
        public string Direction { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        /// <summary>The UTC date of CreatedAt, for pruning.</summary>
        public DateTime Day { get; set; }
        public string Path { get; set; } = string.Empty;
        public string? Entity { get; set; }
        public string? Action { get; set; }
        /// <summary>request or response.</summary>
        public string? Kind { get; set; }
        /// <summary>fhir; inbound also protocol, json, or unknown for a refused message.</summary>
        public string? Format { get; set; }
        public string? Sender { get; set; }
        public string? Recipient { get; set; }
        public string? CorrelationId { get; set; }
        public string? ApiCallId { get; set; }
        public string? RequestId { get; set; }
        public string? WorkflowId { get; set; }
        public string? HcxStatus { get; set; }
        /// <summary>accepted, rejected, failed (out); delivered, delivery_failed, rejected (in).</summary>
        public string Status { get; set; } = string.Empty;
        public string? ErrorJson { get; set; }
        public bool Redelivery { get; set; }
        public int DurationMs { get; set; }
        public string? PeerJson { get; set; }
        public string? HeadersJson { get; set; }
        public string? FhirJson { get; set; }
        public string? FhirSummaryJson { get; set; }
    }
}
