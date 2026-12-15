using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// C3, the payer's ruling on the procedure set (an on_check whose correlation id no case's own check waits on), matched on
    /// the ruling row. Only a ruling still checking takes it, or one on record as a failed send. The reply is read and checked
    /// before any write, then the ruling, its lines and its requirements are replaced together. When the payer's configuration
    /// sends the check by itself and the lines changed while it was out, it goes again at once.
    /// </summary>
    public sealed class NhcxAuthCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly INhcxFollowUps? _followUps;
        private readonly ILogger<NhcxAuthCallback> _logger;

        public NhcxAuthCallback(AppDbContext db, ILogger<NhcxAuthCallback> logger, INhcxFollowUps? followUps = null)
        {
            _db = db;
            _logger = logger;
            _followUps = followUps;
        }

        public string Name => "C3";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimAuths.Where(a => a.CorrelationId == correlationId).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            if (row.Status != "checking" && !NhcxCallbackRules.FailedSend(row.Status, row.ErrorMessage)) return NhcxOutcome.Ignored;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                row.Status = "error";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                await _db.SaveChangesAsync(ct);
                return NhcxOutcome.Settled;
            }

            var body = NhcxCallbackRules.Payload(envelope);
            var ruling = NhcxFhir.ReadRuling(body); // rejects before any write

            await using var tx = _db.Database.IsRelational() && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(ct) : null;
            _db.NhcxClaimAuthItems.RemoveRange(_db.NhcxClaimAuthItems.Where(i => i.AuthId == row.Id));
            _db.NhcxClaimAuthRequirements.RemoveRange(_db.NhcxClaimAuthRequirements.Where(r => r.AuthId == row.Id));
            row.Status = "ready";
            row.Outcome = ruling.Outcome;
            row.Disposition = ruling.Disposition;
            row.Inforce = ruling.Inforce;
            row.SettledAt = DateTimeOffset.UtcNow;
            row.ErrorMessage = null;
            row.ResponseJson = body.ToJsonString();
            var seq = 0;
            _db.NhcxClaimAuthItems.AddRange(ruling.Items.Select(i => new NhcxClaimAuthItem
            {
                AuthId = row.Id, Seq = ++seq, Code = Cap(i.Code, 100) ?? string.Empty, Display = Cap(i.Display, 1000), CategoryCode = Cap(i.CategoryCode, 100),
                AuthRequired = i.AuthRequired, Excluded = i.Excluded, BenefitType = Cap(i.BenefitType, 100), AllowedAmount = i.AllowedAmount,
            }));
            seq = 0;
            _db.NhcxClaimAuthRequirements.AddRange(ruling.Requirements.Select(r => new NhcxClaimAuthRequirement
            {
                AuthId = row.Id, Seq = ++seq, Kind = r.Kind, Code = Cap(r.Code, 100), Display = Cap(r.Display, 1000), FormUrl = Cap(r.FormUrl, 1000),
                Stage = r.Stage, ForCode = Cap(r.ForCode, 100), AtPreauth = r.AtPreauth,
            }));
            await _db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            _logger.LogInformation("NHCX auth-requirements ruling applied on case {Claim}: {Items} line(s), {Reqs} requirement(s)",
                row.ClaimId, ruling.Items.Count, ruling.Requirements.Count);

            var claimId = row.ClaimId;
            _followUps?.Run("auth-requirements again", (sp, c) => sp.GetRequiredService<NhcxLines>().EnsureAuthRequirementsAsync(claimId, c));
            return NhcxOutcome.Settled;
        }

        private static string? Cap(string? s, int max) => s == null || s.Length <= max ? s : s[..max];
    }
}
