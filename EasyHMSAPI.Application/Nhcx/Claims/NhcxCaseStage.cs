using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// Where a case stands (S5 "Stage and sub-stage"), read off its legs, never typed in. The pair is stored on the case
    /// (NhcxClaim.Stage, SubStage) and restamped by every leg write, so the lists and the dashboard are current without
    /// anyone opening a case.
    /// </summary>
    public static class NhcxCaseStage
    {
        public static readonly IReadOnlyDictionary<string, string> StageLabels = new Dictionary<string, string>
        {
            ["eligibility"] = "Draft", ["preauth"] = "Preauth", ["enhancement"] = "Preauth (enhancement)",
            ["discharge"] = "Discharge", ["claim"] = "Claim", ["payment"] = "Payment",
        };

        public static readonly IReadOnlyDictionary<string, string> SubStageLabels = new Dictionary<string, string>
        {
            ["draft"] = "Create", ["checking"] = "Validating", ["eligible"] = "Validated", ["not-eligible"] = "Not covered",
            ["requested"] = "Submitted", ["resubmitted"] = "Resubmitted", ["answered"] = "Query answered", ["queried"] = "Queried",
            ["approved"] = "Approved", ["partial"] = "Partially approved", ["rejected"] = "Rejected",
            ["cancelling"] = "Withdrawing", ["cancelled"] = "Withdrawn", ["refused"] = "Refused at the door",
            ["noticed"] = "Payment initiated", ["paid"] = "Paid",
        };

        private static readonly HashSet<string> WithPayer = new() { "requested", "answered", "resubmitted" };

        /// <summary>Money has settled: a notice cleared, or paid with a real UTR.</summary>
        public static bool IsPaid(NhcxClaimPayment p)
            => string.Equals(p.PaymentStatus, "cleared", StringComparison.OrdinalIgnoreCase)
               || (string.Equals(p.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.Utr));

        /// <summary>A leg's sub-stage from its status. A send in flight reads by what it went out as; a send in error is refused at the door.</summary>
        public static string LegSubStage(string? status, string? submissionKind)
        {
            switch (status)
            {
                case "submitting":
                    var kind = submissionKind ?? string.Empty;
                    if (kind.EndsWith("query_response", StringComparison.Ordinal)) return "answered";
                    if (kind.EndsWith("resubmit", StringComparison.Ordinal)) return "resubmitted";
                    return "requested";
                case "error": return "refused";
                case null or "": return "draft";
                default: return status;
            }
        }

        public static bool IsOpenQuery(NhcxClaimQuery q)
            => q.Kind == "query" && (q.Status == "open" || q.Status == "error");

        public static (string Stage, string SubStage) Compute(NhcxClaim claim, NhcxClaimPreauth? preauth,
            NhcxClaimSubmission? submission, IEnumerable<NhcxClaimPayment> payments, IEnumerable<NhcxClaimQuery> queries)
        {
            var payList = payments.ToList();
            if (payList.Count > 0) return ("payment", payList.Any(IsPaid) ? "paid" : "noticed");

            var openQueries = queries.Where(IsOpenQuery).ToList();
            string WithQuery(string sub, string stage)
                => WithPayer.Contains(sub) && openQueries.Any(q => q.Stage == stage) ? "queried" : sub;

            if (submission != null && submission.Status != "draft")
                return ("claim", WithQuery(LegSubStage(submission.Status, submission.SubmissionKind), "claim"));

            if (submission != null && !string.IsNullOrEmpty(submission.DischargeStatus))
                return ("discharge", WithQuery(LegSubStage(submission.DischargeStatus, "discharge"), "claim"));

            if (preauth != null)
            {
                var stage = (preauth.SubmissionKind ?? string.Empty).StartsWith("enhancement", StringComparison.Ordinal) ? "enhancement" : "preauth";
                return (stage, WithQuery(LegSubStage(preauth.Status, preauth.SubmissionKind), "preauth"));
            }

            if (claim.PreauthSavedAt != null) return ("preauth", "draft");

            var s = claim.Status == "error" ? "draft" : claim.Status;
            return ("eligibility", string.IsNullOrEmpty(s) ? "draft" : s);
        }

        /// <summary>Recomputes and stores the case's stage from its legs (the restamp every leg write does).</summary>
        public static async Task RestampAsync(AppDbContext db, int claimId, CancellationToken ct = default)
        {
            var claim = await db.NhcxClaims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
            if (claim == null) return;
            var preauth = await db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claimId, ct);
            var submission = await db.NhcxClaimSubmissions.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claimId, ct);
            var payments = await db.NhcxClaimPayments.AsNoTracking().Where(p => p.ClaimId == claimId).ToListAsync(ct);
            var queries = await db.NhcxClaimQueries.AsNoTracking().Where(q => q.ClaimId == claimId).ToListAsync(ct);
            var (stage, sub) = Compute(claim, preauth, submission, payments, queries);
            if (claim.Stage != stage || claim.SubStage != sub)
            {
                claim.Stage = stage;
                claim.SubStage = sub;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }
    }
}
