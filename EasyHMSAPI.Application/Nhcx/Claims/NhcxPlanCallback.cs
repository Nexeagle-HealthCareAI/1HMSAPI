using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// C4, the payer's package master answering A3, matched on the plan row's correlation id. Only a plan still fetching takes
    /// it, or one on record as a failed send, or the T13 seed; a settled plan answers ignored, so the payer's redeliveries of the
    /// same master are harmless. A bundle with no InsurancePlan settles the plan as empty, never rejected. The bundle is read
    /// once and stored once; it is never logged.
    /// </summary>
    public sealed class NhcxPlanCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly NhcxPlans _plans;
        private readonly ILogger<NhcxPlanCallback> _logger;

        public NhcxPlanCallback(AppDbContext db, NhcxPlans plans, ILogger<NhcxPlanCallback> logger)
        {
            _db = db;
            _plans = plans;
            _logger = logger;
        }

        public string Name => "C4";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPlans.Where(p => p.CorrelationId == correlationId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            var seed = row.Status == "ready" && (row.ErrorMessage ?? string.Empty).Contains(NhcxPlans.SeedNote, StringComparison.Ordinal);
            if (row.Status != "fetching" && !NhcxCallbackRules.FailedSend(row.Status, row.ErrorMessage) && !seed) return NhcxOutcome.Ignored;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                row.Status = "error";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                await _db.SaveChangesAsync(ct);
                return NhcxOutcome.Settled;
            }

            var body = NhcxCallbackRules.Payload(envelope);
            NhcxPlanRead? parsed;
            try { parsed = NhcxFhir.ReadPlan(body); }
            catch (NhcxNoPlanException) { parsed = null; }
            await _plans.ApplyAsync(row, parsed, body, ct);
            _logger.LogInformation("NHCX package master applied on plan {Plan}: {Status}, {Count} package(s), {Forms} form(s)",
                row.Id, row.Status, parsed?.Benefits.Count ?? 0, parsed?.Forms.Count ?? 0);
            return NhcxOutcome.Settled;
        }
    }
}
