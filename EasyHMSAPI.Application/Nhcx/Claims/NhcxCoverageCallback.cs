using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// C2, the payer's verdict on an eligibility check (validation, benefits, discovery), matched on the case's own
    /// correlation id. Only a case still checking (or on record as a failed send) takes it; a settled case answers ignored,
    /// which makes a redelivery harmless. A bundle with no CoverageEligibilityResponse is rejected before anything is written.
    /// </summary>
    public sealed class NhcxCoverageCallback : INhcxLegCallback
    {
        private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private readonly AppDbContext _db;
        private readonly ILogger<NhcxCoverageCallback> _logger;
        private readonly INhcxFollowUps? _followUps;

        public NhcxCoverageCallback(AppDbContext db, ILogger<NhcxCoverageCallback> logger, INhcxFollowUps? followUps = null)
        {
            _db = db;
            _logger = logger;
            _followUps = followUps;
        }

        public string Name => "C2";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaims.Where(c => c.CorrelationId == correlationId).OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            if (row.Status != "checking" && !NhcxCallbackRules.FailedSend(row.Status, row.ErrorMessage)) return NhcxOutcome.Ignored;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                row.Status = "error";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                row.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return NhcxOutcome.Settled;
            }

            var body = NhcxCallbackRules.Payload(envelope);
            var v = NhcxFhir.ReadEligibility(body); // rejects before any write

            if (v.AuthRequired.HasValue) row.AuthRequired = v.AuthRequired;
            if (v.AllowedAmount.HasValue) { row.AllowedAmount = v.AllowedAmount; row.UsedAmount = v.UsedAmount; }
            row.Inforce = v.Inforce;
            if (v.Outcome != null) row.Outcome = v.Outcome;
            if (v.Disposition != null) row.Disposition = v.Disposition;
            if (v.PlanName != null) row.PlanName = v.PlanName;
            if (v.PlanPeriodStart.HasValue) row.PlanPeriodStart = v.PlanPeriodStart;
            if (v.PlanPeriodEnd.HasValue) row.PlanPeriodEnd = v.PlanPeriodEnd;

            var people = v.Beneficiaries;
            row.BeneficiariesJson = JsonSerializer.Serialize(people, Camel);
            var storedHasPackages = HasNonWalletItem(row.BenefitItemsJson);
            if (v.HasNonWalletItem || !storedHasPackages) row.BenefitItemsJson = v.Items.ToJsonString();

            var chooseFirst = row.Provisional && people.Count > 1;
            var chosen = people.Count == 1 ? people[0]
                : chooseFirst ? null
                : people.FirstOrDefault(p => p.MemberId != null && (p.MemberId == row.MemberId || p.MemberId == row.BeneficiaryMemberId));
            if (chosen != null)
            {
                if (chosen.MemberId != null) row.BeneficiaryMemberId = chosen.MemberId;
                if (chosen.Name != null) row.BeneficiaryName = chosen.Name;
                if (chosen.Gender != null) row.PatientGender = chosen.Gender;
                if (chosen.Dob != null) row.PatientDob = chosen.Dob;
                if (chosen.Address != null) row.PatientAddress = chosen.Address;
                if (chosen.AbhaNumber != null) row.AbhaNumber = chosen.AbhaNumber;
                if (chosen.Photo != null) row.PatientPhoto = chosen.Photo;
                if (chosen.Relationship != null) row.Relationship = chosen.Relationship;
            }
            else if (people.Count > 0) row.BeneficiaryMemberId = null;

            row.Status = v.Outcome == "error" ? "error" : v.Inforce == true ? "eligible" : "not-eligible";
            row.ErrorMessage = v.Outcome == "error" ? (v.Disposition ?? "The payer answered with an error.") : null;
            if (row.Status == "eligible" && !chooseFirst && (row.Purpose ?? "validation") == "validation") row.Provisional = false;
            row.ResponseJson = body.ToJsonString();
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, row.Id, ct);
            _logger.LogInformation("NHCX eligibility verdict on {Claim}: {Status}, {People} member(s)", row.ClaimNo, row.Status, people.Count);

            // Beside the answer, never inside it: the package master once a validation leaves an open case in force (A3
            // plan_on_case_created), and the benefits check again when the quoted lines changed while it was out (A2).
            var claimId = row.Id;
            if (row.Status == "eligible" && !row.Provisional)
                _followUps?.Run("plan fetch", (sp, c) => sp.GetRequiredService<NhcxPlans>().PlanOnCaseCreatedAsync(claimId, c));
            if (row.Purpose == "benefits")
                _followUps?.Run("benefits again", (sp, c) => sp.GetRequiredService<NhcxLines>().EnsureBenefitsAsync(claimId, c));
            return NhcxOutcome.Settled;
        }

        private static bool HasNonWalletItem(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                return (JsonNode.Parse(json) as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .Any(i => !(i["wallet"] is JsonValue w && w.TryGetValue<bool>(out var b) && b));
            }
            catch (JsonException) { return false; }
        }
    }
}
