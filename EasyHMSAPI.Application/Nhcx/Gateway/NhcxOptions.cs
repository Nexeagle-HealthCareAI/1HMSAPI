using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>
    /// The NHCX gateway configuration (spec G2), read from the "Nhcx" section of appsettings and
    /// environment variables (Nhcx__Participant__ClientSecret and so on). Secrets never sit in the
    /// repository: the client secret and the private key come from the environment or a key file.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public sealed class NhcxOptions
    {
        public const string Section = "Nhcx";

        /// <summary>false leaves the gateway closed: sends are refused and the inbound routes answer 202 "unmatched".</summary>
        public bool Enabled { get; set; }

        /// <summary>sandbox or production; picks the default URL table.</summary>
        public string Env { get; set; } = "sandbox";

        /// <summary>How NHCX reaches this application, the value registered as the participant's endpoint_url.</summary>
        public string? PublicUrl { get; set; }

        public NhcxParticipantOptions Participant { get; set; } = new();

        /// <summary>Extra hosted identities; blank credentials or key inherit the default participant's.</summary>
        public List<NhcxParticipantOptions> Participants { get; set; } = new();

        /// <summary>Take in messages for participant codes this gateway does not list, when a held key opens them.</summary>
        public bool Guests { get; set; }

        public NhcxLedgerOptions Ledger { get; set; } = new();
        public NhcxCertOptions Certs { get; set; } = new();
        public NhcxAuthOptions Auth { get; set; } = new();
        public NhcxUrlOptions Urls { get; set; } = new();

        /// <summary>Where the staged and previous keys and the certificates live (G2 key slots); blank uses the active key file's folder.</summary>
        public NhcxKeyStoreOptions KeyStore { get; set; } = new();

        /// <summary>The participant master's registration window in years (D32): blank gives 10 in the sandbox, 1 in production.</summary>
        public int? ParticipantWindowYears { get; set; }

        /// <summary>Per-environment workflow id overrides (D33), kind to id, applied over every payer's merged ids.</summary>
        public Dictionary<string, string> WorkflowOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The payer a check goes to when the case names none (A2); blank leaves it required.</summary>
        public string? DefaultPayerCode { get; set; }

        /// <summary>The eligibility check's x-hcx-workflow_id: "11" (NHA's sample, the default) or "case" for the case number (A2).</summary>
        public string EligibilityWorkflowId { get; set; } = "11";

        /// <summary>The insurance plan request's x-hcx-workflow_id (A3): "1" by default; a legacy "case" reads as "1".</summary>
        public string PlanWorkflowId { get; set; } = "1";

        /// <summary>
        /// When a validation opens a case in force (A3 plan_on_case_created): "automatic" fetches the package master by itself
        /// (the integrator's answer to plan.trigger), "manual" waits for the desk's "Fetch insurance plan".
        /// </summary>
        public string PlanTrigger { get; set; } = "automatic";

        /// <summary>
        /// While a pre-authorisation is approved and no admission is linked, the hours after which it is withdrawn (integrator's
        /// answer to preauth.autoCancelHours, used from phase 6). 0 never withdraws.
        /// </summary>
        public int PreauthAutoCancelHours { get; set; } = 72;

        /// <summary>How often, in seconds, an open case re-reads itself while something is with the payer (responses.check).</summary>
        public int ResponsePollSeconds { get; set; } = 60;

        public int WindowYears => ParticipantWindowYears is > 0 ? ParticipantWindowYears.Value : (IsProduction ? 1 : 10);

        /// <summary>X-CM-ID on the session call; sbx in the sandbox, abdm in production.</summary>
        public string? CmId { get; set; }

        public int OutboundTimeoutSeconds { get; set; } = 30;

        /// <summary>Body cap on the NHCX-facing routes. A package master reply is about 45 MB.</summary>
        public long MaxBodyBytes { get; set; } = 104_857_600;

        public bool IsProduction => string.Equals(Env?.Trim(), "production", StringComparison.OrdinalIgnoreCase);

        public string EffectiveCmId => !string.IsNullOrWhiteSpace(CmId) ? CmId!.Trim() : (IsProduction ? "abdm" : "sbx");

        public bool RefusesSelfKey => Certs.RefuseSelfKey ?? IsProduction;

        /// <summary>The URL table of CORE.md section 1. Production URLs are never made by swapping sandbox host names.</summary>
        public string NhcxUrl => Pick(Urls.Nhcx, IsProduction ? null : "https://apisbx.abdm.gov.in/hcx/v1");
        public string ParticipantUrl => Pick(Urls.Participant, IsProduction
            ? "https://apisprod.nha.gov.in/pmjay/hcx/participanthcxservice"
            : "https://apisbx.abdm.gov.in/pmjay/sbxhcx/participanthcxservice");
        public string SessionsUrl => Pick(Urls.Sessions, IsProduction
            ? "https://live.abdm.gov.in/api/hiecm/gateway/v3/sessions"
            : "https://dev.abdm.gov.in/api/hiecm/gateway/v3/sessions");
        /// <summary>A18 hosts. Production publishes none: they stay empty until set from the onboarding letter.</summary>
        public string BiometricUrl => Pick(Urls.Biometric, IsProduction ? null : "https://apisbx.abdm.gov.in/hcx/abha/biometric");
        public string FaceUrl => Pick(Urls.Face, IsProduction ? null : "https://apisbx.abdm.gov.in/pmjay/sbxhcx/abdmproxy/abha/biometric");
        public string FaceQrUrl => Pick(Urls.FaceQr, IsProduction ? null : "https://phrsbx.abdm.gov.in/face-auth");

        /// <summary>The JWE header the beneficiary's user token travels under. NHA has not published it; correct from the onboarding letter.</summary>
        public string BiometricTokenHeader { get; set; } = "x-hcx-user-token";

        /// <summary>claim.dischargeStep: where-payer-requires (the payer row decides), always or never.</summary>
        public string ClaimDischargeStep { get; set; } = "where-payer-requires";

        private static string Pick(string? configured, string? fallback)
            => !string.IsNullOrWhiteSpace(configured) ? configured!.Trim() : (fallback ?? string.Empty);
    }

    [ExcludeFromCodeCoverage]
    public sealed class NhcxParticipantOptions
    {
        public string ParticipantId { get; set; } = string.Empty;
        public string? Name { get; set; }
        /// <summary>Blank on the default participant means the 1HMS ABDM client id (Abdm:ABDM_ClientId_Dev / _Prod) and its session.</summary>
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        /// <summary>The active RSA private key: PEM, base64 of PEM, or @/path/to/key.pem.</summary>
        public string? PrivateKey { get; set; }
        /// <summary>The key kept after a rotation, tried after the active key on inbound messages.</summary>
        public string? PreviousPrivateKey { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public sealed class NhcxKeyStoreOptions
    {
        public string? Dir { get; set; }
    }

    public sealed class NhcxLedgerOptions
    {
        public bool Enabled { get; set; } = true;
        /// <summary>Days of ledger rows kept; 0 keeps everything.</summary>
        public int RetentionDays { get; set; } = 90;
        public bool StoreBodies { get; set; } = true;
    }

    [ExcludeFromCodeCoverage]
    public sealed class NhcxCertOptions
    {
        public int CacheHours { get; set; } = 24;
        /// <summary>Unset: true in production, false in the sandbox.</summary>
        public bool? RefuseSelfKey { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public sealed class NhcxAuthOptions
    {
        /// <summary>sessions (JSON to the HIECM sessions endpoint) or get-session (form post to the registry).</summary>
        public string Mode { get; set; } = "sessions";
        public int TokenTtlSeconds { get; set; } = 1200;
    }

    [ExcludeFromCodeCoverage]
    public sealed class NhcxUrlOptions
    {
        public string? Nhcx { get; set; }
        public string? Participant { get; set; }
        public string? Sessions { get; set; }
        /// <summary>ABDM's biometric service, fingerprint and iris (A18). Production: from the onboarding letter.</summary>
        public string? Biometric { get; set; }
        /// <summary>ABDM's face authentication service (A18). Production: from the onboarding letter.</summary>
        public string? Face { get; set; }
        /// <summary>The page the patient's ABHA app opens from the QR code, face authentication.</summary>
        public string? FaceQr { get; set; }
    }
}
