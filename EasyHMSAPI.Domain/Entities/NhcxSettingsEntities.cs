using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;

// NHCX settings tables (NHA nhcx-full skill, specs D32 and D33). Schema is owned by 1HMSDatabase
// (create_nhcx_settings_2026_12.sql).
namespace EasyHMSAPI.Domain.Entities
{
    /// <summary>
    /// D32: one payer or TPA as the NHCX participant registry lists it. Shared by every hospital, since the registry is one
    /// list for the whole exchange. Refreshed daily; a code the list stops carrying is retired (Active false), never deleted.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxParticipant")]
    public class NhcxParticipant
    {
        [Key] public int Id { get; set; }
        /// <summary>Participant code, normalised with @hcx.</summary>
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>PAYER or TPA.</summary>
        public string Role { get; set; } = "PAYER";
        /// <summary>gov (listed under Gov) or pvt (listed under Pvt).</summary>
        public string EntityType { get; set; } = "pvt";
        public string Address { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string? RawJson { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset FetchedAt { get; set; }
        public bool Active { get; set; } = true;
        /// <summary>When an insurance plan was first fetched from this payer: "In network" from then on. Never moved by a refresh.</summary>
        public DateTimeOffset? PlanFetchedAt { get; set; }
    }

    /// <summary>
    /// D33: how the claims desk behaves towards a payer. Per hospital: each hospital has its own GOV and PVT default rows
    /// (Kind "default", PayerCode null, every behaviour set) and any number of payer rows (Kind "payer") that store only what
    /// differs from the default of their Base; a null behaviour on a payer row reads as the default's.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [Table("NhcxPayerConfig")]
    public class NhcxPayerConfig
    {
        [Key] public int Id { get; set; }
        public Guid HospitalId { get; set; }
        /// <summary>default (the GOV or PVT row) or payer.</summary>
        public string Kind { get; set; } = "payer";
        /// <summary>Normalised with @hcx; null on the two default rows.</summary>
        public string? PayerCode { get; set; }
        /// <summary>gov or pvt: the default a payer row inherits from; on a default row, its own kind.</summary>
        public string Base { get; set; } = "pvt";
        public bool Active { get; set; } = true;
        public string? Note { get; set; }
        public string? PayerSystem { get; set; }
        public string? ProgrammeCode { get; set; }
        public string? ProgrammeDisplay { get; set; }
        public string? AuthRequirements { get; set; }
        public string? CoverageBenefits { get; set; }
        public int? CheckPollSeconds { get; set; }
        public string? ProofOfPresence { get; set; }
        public string? PreauthDocumentStages { get; set; }
        public bool? RecordsAsFhir { get; set; }
        public bool? PackageMaster { get; set; }
        public string? ProcedureFactors { get; set; }
        public string? QueryMode { get; set; }
        public string? TaskCaseInput { get; set; }
        public bool? StatusEnquiry { get; set; }
        public bool? ClaimSearch { get; set; }
        public bool? DischargeStep { get; set; }
        public string? LamaDamaProcedure { get; set; }
        public string? CommunicationReply { get; set; }
        public bool? CustomLines { get; set; }
        public string? ReprocessReasons { get; set; }
        public string? ReprocessMemberType { get; set; }
        public string? AdjudicationDesk { get; set; }
        public string? WorkflowIdsJson { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
