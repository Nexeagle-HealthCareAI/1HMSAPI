using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>F13: what a payment notice says, flattened from its PaymentNotice, PaymentReconciliation and Task.</summary>
    public sealed class NhcxNotice
    {
        public string? ClaimRef { get; set; }
        public string? NoticeId { get; set; }
        public decimal? Amount { get; set; }
        public string? Currency { get; set; }
        public string? PaymentStatus { get; set; }
        public string? Disposition { get; set; }
        public DateTime? PaymentDate { get; set; }
        public string? Utr { get; set; }
        public List<NhcxClaimPaymentDetail> Lines { get; } = new();
    }

    public sealed record NhcxPaymentLine(string? Reference, string? Type, string? Date, decimal? Amount);

    public sealed record NhcxPaymentRow(int Id, string Title, string? PaymentStatus, bool Initiated, decimal? Amount, string? Currency, DateTime? PaymentDate,
        string? Utr, string? ClaimRef, DateTimeOffset ReceivedAt, string AckStatus, DateTimeOffset? AcknowledgedAt, string? AckError, string? BillingStatus,
        string? BillingError, DateTimeOffset? BillingPostedAt, IReadOnlyList<NhcxPaymentLine> Lines);

    /// <summary>The Payments tab (S12).</summary>
    public sealed record NhcxPaymentsView(int Notices, decimal? Shortfall, decimal PaidTotal, decimal? Approved, IReadOnlyList<NhcxPaymentRow> Payments);

    public static partial class NhcxFhir
    {
        /// <summary>F13 read: refuses a bundle with neither a PaymentNotice nor a PaymentReconciliation.</summary>
        public static NhcxNotice ReadNotice(JsonObject bundle)
        {
            var entries = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(e => e["resource"] as JsonObject).Where(r => r != null).ToList();
            JsonObject? First(string type) => entries.FirstOrDefault(r => Str(r!["resourceType"]) == type);
            var notice = First("PaymentNotice");
            var recon = First("PaymentReconciliation");
            var task = First("Task");
            if (notice == null && recon == null) throw new NhcxRejectedException("That is not a payment notice.");

            var n = new NhcxNotice
            {
                ClaimRef = ClaimNumberOf(notice) ?? ClaimNumberOf(recon) ?? ClaimNumberOf(task) ?? ClaimNumberOf(entries.FirstOrDefault()),
                Amount = Num(notice?["amount"]?["value"]) ?? Num(recon?["paymentAmount"]?["value"]),
                Currency = Str(notice?["amount"]?["currency"]) ?? Str(recon?["paymentAmount"]?["currency"]),
                PaymentStatus = Str(notice?["paymentStatus"]?["coding"]?[0]?["code"]),
                Disposition = Str(recon?["disposition"]) ?? Str(task?["description"]) ?? Str(notice?["paymentStatus"]?["coding"]?[0]?["display"])
                              ?? Str(notice?["paymentStatus"]?["text"]) ?? Str(recon?["outcome"]) ?? "Payment notice",
                Utr = Str(recon?["paymentIdentifier"]?["value"]),
            };
            var date = Str(recon?["paymentDate"]) ?? Str(notice?["created"]);
            if (date != null && date.Length >= 10 && DateTime.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                n.PaymentDate = d;
            var seq = 0;
            foreach (var line in (recon?["detail"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                n.Lines.Add(new NhcxClaimPaymentDetail
                {
                    Seq = ++seq,
                    Reference = Str(line["id"]) ?? Str(line["identifier"]?["value"]),
                    TypeCode = Str(line["type"]?["coding"]?[0]?["code"]),
                    TypeDisplay = Str(line["type"]?["coding"]?[0]?["display"]) ?? Str(line["type"]?["text"]),
                    Date = Str(line["date"]),
                    Amount = Num(line["amount"]?["value"]),
                });
            // the payment's identity: PaymentNotice.id, else the <paymentId>/Payment placer on a detail line
            n.NoticeId = Str(notice?["id"]);
            if (n.NoticeId == null)
                foreach (var line in (recon?["detail"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var placer = Str(line["identifier"]?["value"]);
                    if (placer != null && placer.EndsWith("/Payment", StringComparison.OrdinalIgnoreCase) && placer.Length > 8)
                    {
                        n.NoticeId = placer[..placer.IndexOf('/')];
                        break;
                    }
                }
            return n;
        }

        /// <summary>A resource's claim number: the identifier typed CLN, else the first identifier with no type at all.</summary>
        private static string? ClaimNumberOf(JsonObject? r)
        {
            var ids = (r?["identifier"] as JsonArray)?.OfType<JsonObject>().ToList() ?? (r?["identifier"] is JsonObject one ? new List<JsonObject> { one } : new());
            var cln = ids.FirstOrDefault(i => (i["type"]?["coding"] as JsonArray)?.OfType<JsonObject>().Any(c => Str(c["code"]) == "CLN") == true);
            return Str(cln?["value"]) ?? Str(ids.FirstOrDefault(i => i["type"] == null)?["value"]);
        }

        /// <summary>F14: the acknowledgement, a completed status Task with the paymentack output and the claim number.</summary>
        public static JsonObject PaymentAck(string claimNo, NhcxFacilityRef facility, NhcxPayerRef payer, DateTimeOffset now)
        {
            var task = new JsonObject
            {
                ["resourceType"] = "Task",
                ["meta"] = Profile("Task"),
                ["status"] = "completed",
                ["intent"] = "order",
                ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskcode", ["code"] = "status" }) },
                ["authoredOn"] = Instant(now),
                ["requester"] = Ref("/provider"),
                ["owner"] = Ref("/payer"),
                ["description"] = $"Received the payment for claim {claimNo}",
                ["output"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-task-output-type", ["code"] = "status", ["display"] = "Status" }) },
                        ["valueCodeableConcept"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-task-output-value", ["code"] = "paymentack", ["display"] = "Payment is acknowledged" }) },
                    },
                    new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-task-input-type-code", ["code"] = "claimNumber", ["display"] = "ClaimNumber" }) },
                        ["valueString"] = claimNo,
                    }),
            };
            return new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["id"] = "payment-notice-ack-generic",
                ["meta"] = Profile("TaskBundle"),
                ["type"] = "collection",
                ["entry"] = new JsonArray(Entry("/payment/notice-ack", task), Entry("/provider", Provider(facility)), Entry("/payer", Payer(payer))),
            };
        }
    }

    /// <summary>
    /// D21 / A8 / S12: the payment leg the payer starts. A notice is recorded (C10), posted to the stay's bill when it reports
    /// money that moved, and acknowledged back at once. Refusals are <see cref="NhcxSettingsException"/>s with the desk's words.
    /// </summary>
    public sealed class NhcxPayments
    {
        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly IMediator _mediator;
        private readonly ILogger<NhcxPayments> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxPayments(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings, NhcxPayerConfigs payers,
            IMediator mediator, ILogger<NhcxPayments> logger, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _mediator = mediator;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>D21 money that moved: cleared; paid, complete or completed with a UTR; or an amount and a UTR not still on its way.</summary>
        public static bool MoneyMoved(NhcxClaimPayment p)
        {
            var s = (p.PaymentStatus ?? string.Empty).Trim().ToLowerInvariant();
            var utr = HasUtr(p.Utr);
            if (s == "cleared") return true;
            if (s is "paid" or "complete" or "completed") return utr;
            return p.Amount != null && utr && s is not ("initiated" or "pending" or "queued");
        }

        /// <summary>A UTR worth the name: PMJAY may write "Not available".</summary>
        public static bool HasUtr(string? utr) => !string.IsNullOrWhiteSpace(utr) && !utr.Trim().Equals("Not available", StringComparison.OrdinalIgnoreCase);

        // ================= A8 acknowledgement =================

        public async Task<string> AcknowledgeAsync(NhcxClaim claim, int paymentId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPayments.FirstOrDefaultAsync(p => p.Id == paymentId && p.ClaimId == claim.Id, ct)
                      ?? throw new NhcxSettingsException("Payment notice not found.", 404);
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId) || string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException("Set the facility's HFR ID and NHCX participant code under Settings first.");
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == claim.HospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);
            var claimNo = row.ClaimRef ?? claim.ClaimNo;
            var bundle = NhcxFhir.PaymentAck(claimNo, new NhcxFacilityRef(view.EffectiveHfrId!, name ?? view.EffectiveHfrId!),
                new NhcxPayerRef(NhcxEligibility.FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? string.Empty, claim.PayerName), _now());
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            var configured = NhcxPayerConfigs.WorkflowIdOrNull(behaviour, "payment_ack");
            var workflow = NhcxEligibility.FirstNonEmpty(configured, row.WorkflowId, row.ClaimRef, claim.ClaimNo)!;
            var recipient = NhcxEligibility.FirstNonEmpty(row.SenderCode, claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to acknowledge.");
            _eligibility.RequireGateway();
            var (txn, corr, failed) = await _eligibility.SendAsync("v1/paymentnotice/on_request", bundle, recipient, workflow,
                new Dictionary<string, string> { [NhcxProtocol.SenderCode] = view.EffectiveParticipantCode! }, claim, ct,
                status: NhcxProtocol.ResponseComplete, correlationId: row.CorrelationId);
            row.AckTxnId = txn ?? row.AckTxnId;
            row.AckCorrelationId = corr ?? row.AckCorrelationId;
            if (failed != null)
            {
                row.AckStatus = "error";
                row.AckError = string.IsNullOrWhiteSpace(failed) ? "The acknowledgement was not accepted." : failed;
                await _db.SaveChangesAsync(ct);
                throw new NhcxSettingsException(row.AckError, 502);
            }
            row.AckStatus = "sent";
            row.AckError = null;
            row.AcknowledgedAt = _now();
            await _db.SaveChangesAsync(ct);
            return "Payment acknowledged to the payer.";
        }

        // ================= posting to the HMIS's bill =================

        /// <summary>
        /// D21 billing.post_payer_payment: an insurer receipt on the linked admission's billing account (else the patient's open
        /// one) for the amount, under the UTR, through 1HMS's own payment handler. A row already on the bill is not posted twice.
        /// </summary>
        public async Task<string> PostToBillAsync(NhcxClaim claim, int paymentId, string? user, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPayments.FirstOrDefaultAsync(p => p.Id == paymentId && p.ClaimId == claim.Id, ct)
                      ?? throw new NhcxSettingsException("Payment notice not found.", 404);
            if (!MoneyMoved(row) || row.Amount is not > 0) throw new NhcxSettingsException("Nothing has been paid on this notice yet; there is no payment to post.");

            // already on the bill: the same receipt stands (never money twice)
            if (Guid.TryParse(row.BillingRef, out var posted))
            {
                var existing = await _db.BillingPayment.FirstOrDefaultAsync(b => b.PaymentId == posted, ct);
                if (existing != null)
                {
                    if (existing.Amount != row.Amount)
                        return await FailAsync(row, $"it is already on the bill for {existing.Amount:0.00}; correct the receipt on the billing screen", ct);
                    if (HasUtr(row.Utr) && existing.TransactionId != row.Utr) { existing.TransactionId = row.Utr; existing.UpdatedAt = DateTime.UtcNow; }
                    row.BillingStatus = "posted";
                    row.BillingError = null;
                    await _db.SaveChangesAsync(ct);
                    return $"Already on the hospital bill (receipt {existing.ReceiptNo ?? existing.PaymentId.ToString()}).";
                }
            }

            var (encounterId, patientId, account) = await AccountAsync(claim, ct);
            if (encounterId == null)
            {
                row.BillingStatus = "failed";
                row.BillingError = "The case is not on an encounter with a billing account; open the account first.";
                await _db.SaveChangesAsync(ct);
                throw new NhcxSettingsException(row.BillingError);
            }
            var claimNo = row.ClaimRef ?? claim.ClaimNo;
            var res = await _mediator.Send(new AddPaymentEventRequestModel
            {
                HospitalId = claim.HospitalId,
                PatientId = patientId,
                EncounterId = encounterId.Value,
                LoggedInUserName = user ?? "NHCX",
                Payment = new PaymentDetail
                {
                    PaymentType = BillingConstants.PaymentType.Payment,
                    PaymentMode = "INSURANCE",
                    Amount = row.Amount!.Value,
                    TransactionId = HasUtr(row.Utr) ? row.Utr : null,
                    Description = $"{(string.IsNullOrWhiteSpace(row.Disposition) ? $"NHCX payment on claim {claimNo}" : row.Disposition)} (claim {claimNo}, {claim.PayerName ?? "insurer"})",
                },
            }, ct);
            if (res.Success != true || res.Data == null)
                return await FailAsync(row, res.PendingApproval ? "the billing desk must approve it first" : res.Message ?? "the billing module refused it", ct);
            row.BillingStatus = "posted";
            row.BillingRef = res.Data.PaymentId.ToString();
            row.BillingError = null;
            row.BillingPostedAt = _now();
            await _db.SaveChangesAsync(ct);
            return $"Posted to the hospital bill (account {account}).";
        }

        private async Task<string> FailAsync(NhcxClaimPayment row, string why, CancellationToken ct)
        {
            row.BillingStatus = "failed";
            row.BillingError = why;
            await _db.SaveChangesAsync(ct);
            throw new NhcxSettingsException($"The payment could not be posted to the bill: {why}");
        }

        /// <summary>The linked admission's encounter, else the patient's newest open encounter at the facility.</summary>
        private async Task<(Guid? Encounter, string? Patient, string Account)> AccountAsync(NhcxClaim claim, CancellationToken ct)
        {
            if (claim.AdmissionId is { } admissionId)
            {
                var a = await _db.Admission.AsNoTracking().Where(x => x.AdmissionId == admissionId)
                    .Select(x => new { x.EncounterId, x.PatientId, x.AdmissionNo }).FirstOrDefaultAsync(ct);
                if (a?.EncounterId != null) return (a.EncounterId, a.PatientId, a.AdmissionNo);
            }
            if (claim.PatientId is { } reg)
            {
                var uhid = await _db.PatientRegistrations.AsNoTracking().Where(r => r.RegistrationId == reg).Select(r => r.PatientId).FirstOrDefaultAsync(ct);
                if (uhid != null)
                {
                    var e = await _db.Encounter.AsNoTracking()
                        .Where(x => x.HospitalId == claim.HospitalId && x.PatientId == uhid && x.StatusCode == BillingConstants.EncounterStatus.Open)
                        .OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.EncounterId).FirstOrDefaultAsync(ct);
                    if (e != null) return (e, uhid, uhid);
                }
            }
            return (null, null, string.Empty);
        }

        // ================= the tab =================

        public async Task<NhcxPaymentsView> ViewAsync(NhcxClaim claim, CancellationToken ct)
        {
            var rows = await _db.NhcxClaimPayments.AsNoTracking().Where(p => p.ClaimId == claim.Id).OrderByDescending(p => p.ReceivedAt).ThenByDescending(p => p.Id).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var lines = await _db.NhcxClaimPaymentDetails.AsNoTracking().Where(d => ids.Contains(d.PaymentId)).OrderBy(d => d.Seq).ToListAsync(ct);
            var submission = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id)
                .Select(s => new { s.ApprovedAmount, s.SubmissionKind, s.Status }).FirstOrDefaultAsync(ct);
            // a discharge's approval is not the claim's
            var approved = submission == null || submission.SubmissionKind is "discharge" or "discharge_query_response" || submission.Status is not ("approved" or "partial")
                ? null : submission.ApprovedAmount;
            var paid = PaidTotal(rows);
            decimal? shortfall = null;
            if (approved != null && rows.Count > 0)
            {
                var accounted = rows.GroupBy(r => r.NoticeId ?? "#" + r.Id).Select(g => g.OrderByDescending(r => r.ReceivedAt).ThenByDescending(r => r.Id).First())
                    .Sum(r => lines.Where(l => l.PaymentId == r.Id).ToList() is { Count: > 0 } mine ? mine.Sum(l => l.Amount ?? 0) : r.Amount ?? 0);
                shortfall = accounted == approved ? 0 : Math.Max(0, approved.Value - accounted);
            }
            return new NhcxPaymentsView(rows.Count, shortfall, paid, approved, rows.Select(r => new NhcxPaymentRow(r.Id,
                string.IsNullOrWhiteSpace(r.Disposition) ? "Payment notice" : r.Disposition!, r.PaymentStatus,
                !HasUtr(r.Utr) && !string.Equals(r.PaymentStatus, "cleared", StringComparison.OrdinalIgnoreCase),
                r.Amount, r.Currency, r.PaymentDate, r.Utr, r.ClaimRef, r.ReceivedAt, r.AckStatus, r.AcknowledgedAt, r.AckError, r.BillingStatus,
                r.BillingError, r.BillingPostedAt,
                lines.Where(l => l.PaymentId == r.Id).Select(l => new NhcxPaymentLine(l.Reference, l.TypeDisplay ?? l.TypeCode, l.Date, l.Amount)).ToList())).ToList());
        }

        /// <summary>D21 paid total: cleared, or paid with a UTR; each UTR once, newest row winning.</summary>
        public static decimal PaidTotal(IEnumerable<NhcxClaimPayment> rows)
            => rows.Where(NhcxCaseStage.IsPaid).GroupBy(r => HasUtr(r.Utr) ? r.Utr!.Trim() : "#" + r.Id)
                .Select(g => g.OrderByDescending(r => r.ReceivedAt).ThenByDescending(r => r.Id).First().Amount ?? 0).Sum();
    }

    /// <summary>
    /// C10: a payment notice, matched by the claim number inside it. Recorded (a later notice about the same payment updates its
    /// row), posted to the bill when money moved, then acknowledged; neither failure fails the callback.
    /// </summary>
    public sealed class NhcxPaymentCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly NhcxPayments _payments;
        private readonly ILogger<NhcxPaymentCallback> _logger;

        public NhcxPaymentCallback(AppDbContext db, NhcxPayments payments, ILogger<NhcxPaymentCallback> logger)
        {
            _db = db;
            _payments = payments;
            _logger = logger;
        }

        public string Name => "C10";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            if (NhcxCallbackRules.IsProtocolResponse(envelope)) return NhcxOutcome.Ignored;
            if (!string.IsNullOrEmpty(correlationId) && await _db.NhcxClaimPayments.AnyAsync(p => p.CorrelationId == correlationId, ct)) return NhcxOutcome.Ignored;
            var body = NhcxCallbackRules.Payload(envelope);
            var n = NhcxFhir.ReadNotice(body);
            var claim = await MatchAsync(n.ClaimRef, ct);
            if (claim == null) return NhcxOutcome.Unmatched;
            var headers = envelope["jwe_headers"] as JsonObject;

            NhcxClaimPayment? row = null;
            if (n.NoticeId != null)
                row = await _db.NhcxClaimPayments.Where(p => p.ClaimId == claim.Id && p.NoticeId == n.NoticeId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
            else
                row = (await _db.NhcxClaimPayments.Where(p => p.ClaimId == claim.Id && p.PaymentStatus == "paid" && p.Amount == n.Amount && p.PaymentDate == n.PaymentDate)
                        .OrderByDescending(p => p.Id).ToListAsync(ct)).FirstOrDefault(p => !NhcxPayments.HasUtr(p.Utr));
            if (row == null)
            {
                row = new NhcxClaimPayment { ClaimId = claim.Id };
                _db.NhcxClaimPayments.Add(row);
            }
            else
            {
                _db.NhcxClaimPaymentDetails.RemoveRange(_db.NhcxClaimPaymentDetails.Where(d => d.PaymentId == row.Id));
                row.AckTxnId = row.AckCorrelationId = row.AckError = null;
                row.AcknowledgedAt = null;
            }
            row.ClaimRef = n.ClaimRef;
            row.NoticeId = n.NoticeId;
            row.CorrelationId = string.IsNullOrEmpty(correlationId) ? null : correlationId;
            row.SenderCode = NhcxFhir.Str(headers?[NhcxProtocol.SenderCode]);
            row.WorkflowId = NhcxFhir.Str(headers?[NhcxProtocol.WorkflowId]);
            row.ReceivedAt = DateTimeOffset.UtcNow;
            row.Disposition = n.Disposition;
            row.PaymentStatus = n.PaymentStatus;
            row.PaymentDate = n.PaymentDate;
            row.Amount = n.Amount;
            row.Currency = n.Currency;
            row.Utr = n.Utr;
            row.NoticeJson = body.ToJsonString();
            row.AckStatus = "pending";
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.Entry(row).State = EntityState.Detached; return NhcxOutcome.Ignored; }
            foreach (var l in n.Lines) { l.PaymentId = row.Id; _db.NhcxClaimPaymentDetails.Add(l); }
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);

            if (NhcxPayments.MoneyMoved(row))
            {
                try { await _payments.PostToBillAsync(claim, row.Id, "NHCX", ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("NHCX payment {Payment} on case {Claim} not posted to the bill: {Why}", row.Id, claim.ClaimNo, ex.Message);
                }
            }
            try { await _payments.AcknowledgeAsync(claim, row.Id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("NHCX payment {Payment} on case {Claim} not acknowledged: {Why}", row.Id, claim.ClaimNo, ex.Message);
            }
            return NhcxOutcome.Settled;
        }

        /// <summary>The notice's claim number against the case's, then the numbers the claim and pre-authorisation went under.</summary>
        private async Task<NhcxClaim?> MatchAsync(string? number, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(number)) return null;
            var claim = await _db.NhcxClaims.FirstOrDefaultAsync(c => c.ClaimNo == number, ct);
            if (claim != null) return claim;
            var id = await _db.NhcxClaimSubmissions.Where(s => s.ClaimRef == number).Select(s => (int?)s.ClaimId).FirstOrDefaultAsync(ct)
                     ?? await _db.NhcxClaimPreauths.Where(s => s.ClaimRef == number).Select(s => (int?)s.ClaimId).FirstOrDefaultAsync(ct);
            return id == null ? null : await _db.NhcxClaims.FirstOrDefaultAsync(c => c.Id == id, ct);
        }
    }
}
