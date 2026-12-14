using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    public sealed record NhcxEnquiryRow(int Id, string Kind, string? Stage, string Status, DateTimeOffset RequestedAt, DateTimeOffset? AnsweredAt,
        string? Answer, string? Detail, string? ErrorMessage);

    /// <summary>The withdrawal and status part of the send card (S9): what can be done now, and what was asked.</summary>
    public sealed record NhcxCancelView(bool CanCancel, string? CancelRefusal, bool CanAskStatus, string? StatusRefusal, string? CancelReason,
        string? CancelReasonLabel, string? CancelNote, DateTimeOffset? CancelRequestedAt, string? WithdrawnNumber, string? WithdrawnRef,
        bool Automatic, int AutoCancelHours, DateTimeOffset? AutoCancelAt, IReadOnlyList<NhcxEnquiryRow> Enquiries,
        IReadOnlyDictionary<string, string> Reasons);

    /// <summary>
    /// A6 for the pre-authorisation: withdrawing it (cancel, answered on C7), asking the payer where it stands (status, answered
    /// on C8), and the automatic withdrawal of an approval the patient was never admitted against (preauth.autoCancelHours).
    /// Refusals are <see cref="NhcxSettingsException"/>s with the desk's words.
    /// </summary>
    public sealed class NhcxCancels
    {
        public const string AutoNotePrefix = "Patient not admitted within ";
        private static readonly IReadOnlyDictionary<string, string> StatusWords = new Dictionary<string, string>
        {
            ["submitting"] = "awaiting payer", ["approved"] = "approved", ["partial"] = "partially approved", ["queried"] = "query raised",
            ["rejected"] = "rejected", ["cancelling"] = "cancelling", ["cancelled"] = "cancelled", ["error"] = "in error",
        };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly ILogger<NhcxCancels> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxCancels(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings,
            NhcxPayerConfigs payers, ILogger<NhcxCancels> logger, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private int AutoHours => Math.Max(0, _gateway.Options.PreauthAutoCancelHours);

        // ================= cancel =================

        public async Task<string> CancelAsync(NhcxClaim claim, string? reason, string? note, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPreauths.FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct)
                      ?? throw new NhcxSettingsException("There is no pre-authorisation to cancel.");
            await CheckCancellableAsync(claim, row, ct);
            if (reason == null || !NhcxFhir.CancelReasons.ContainsKey(reason)) throw new NhcxSettingsException("Choose why the pre-authorisation is being cancelled.");
            var text = (note ?? string.Empty).Trim();
            if (reason == "other" && text.Length == 0)
                throw new NhcxSettingsException("Describe the reason, with “Other reason” the note is the only thing the payer can read.");
            var (facility, sender) = await PartiesAsync(claim, ct);
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            var bundle = NhcxFhir.TaskBundle("cancel", claim.ClaimNo, behaviour.TaskCaseInput, reason, text, facility, Payer(claim), _now());
            var (txnId, correlationId, failed) = await SendAsync(claim, bundle, NhcxPayerConfigs.WorkflowId(behaviour, "cancel"), sender, ct);

            row.PreCancelStatus = row.Status;
            row.Status = failed == null ? "cancelling" : "error";
            row.CancelTxnId = txnId;
            row.CancelCorrelationId = correlationId;
            row.CancelRequestedAt = _now();
            row.CancelReason = reason;
            row.CancelNote = text.Length == 0 ? null : text;
            row.ErrorMessage = failed;
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return "Cancellation sent to the payer.";
        }

        private async Task CheckCancellableAsync(NhcxClaim claim, NhcxClaimPreauth row, CancellationToken ct)
        {
            if (row.Status is not ("submitting" or "approved" or "partial" or "queried"))
                throw new NhcxSettingsException($"A pre-authorisation that is {StatusWords.GetValueOrDefault(row.Status, row.Status)} cannot be cancelled.");
            var claimStatus = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.Status).FirstOrDefaultAsync(ct);
            if (claimStatus is "approved" or "partial" or "rejected")
                throw new NhcxSettingsException("The payer has decided the claim; the pre-authorisation can no longer be cancelled.");
        }

        /// <summary>
        /// preauth.autoCancelHours: an approved pre-authorisation whose case has no admission linked within that many hours of the
        /// approval is withdrawn. Each case is tried once; a refusal or failed send leaves the leg for the desk. Returns how many went.
        /// </summary>
        public async Task<int> WithdrawUnadmittedAsync(CancellationToken ct)
        {
            if (AutoHours == 0 || !_gateway.IsOpen) return 0;
            var cutoff = _now().AddHours(-AutoHours);
            var due = await (from p in _db.NhcxClaimPreauths
                             join c in _db.NhcxClaims on p.ClaimId equals c.Id
                             where (p.Status == "approved" || p.Status == "partial") && p.SettledAt != null && p.SettledAt <= cutoff
                                   && c.AdmissionId == null && p.CancelCorrelationId == null
                             select c).ToListAsync(ct);
            var sent = 0;
            foreach (var claim in due)
            {
                try
                {
                    await CancelAsync(claim, "other", $"{AutoNotePrefix}{AutoHours} hours of the approval.", ct);
                    sent++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("NHCX automatic withdrawal of case {Claim} not sent: {Why}", claim.ClaimNo, ex.Message);
                }
            }
            return sent;
        }

        // ================= status =================

        public async Task<string> AskStatusAsync(NhcxClaim claim, CancellationToken ct)
        {
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            if (behaviour.StatusEnquiry != true)
                throw new NhcxSettingsException($"{claim.PayerName ?? "This payer"} answers no status enquiry over NHCX; read where the case stands on its own desk, and the verdict arrives on this thread.");
            var row = await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct)
                      ?? throw new NhcxSettingsException("No pre-authorisation has been sent yet.");
            var (facility, sender) = await PartiesAsync(claim, ct);
            var bundle = NhcxFhir.TaskBundle("status", row.ClaimRef ?? claim.ClaimNo, null, null, null, facility, Payer(claim), _now());
            var (txnId, correlationId, failed) = await SendAsync(claim, bundle, "1", sender, ct);
            _db.NhcxClaimEnquiries.Add(new NhcxClaimEnquiry
            {
                ClaimId = claim.Id, Kind = "status", Stage = "preauth", TxnId = txnId, CorrelationId = correlationId, RequestedAt = _now(),
                Status = failed == null ? "asking" : "error", ErrorMessage = failed, RequestJson = bundle.ToJsonString(),
            });
            await _db.SaveChangesAsync(ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return "Status enquiry sent to the payer.";
        }

        // ================= the card =================

        public async Task<NhcxCancelView> ViewAsync(NhcxClaim claim, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            string? cancelRefusal = null, statusRefusal = null;
            if (row == null) cancelRefusal = "There is no pre-authorisation to cancel.";
            else try { await CheckCancellableAsync(claim, row, ct); } catch (NhcxSettingsException ex) { cancelRefusal = ex.Message; }
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            if (behaviour.StatusEnquiry != true) statusRefusal = $"{claim.PayerName ?? "This payer"} answers no status enquiry over NHCX.";
            else if (row?.Status != "submitting") statusRefusal = "Offered while the pre-authorisation is waiting for the payer.";
            var enquiries = await _db.NhcxClaimEnquiries.AsNoTracking().Where(e => e.ClaimId == claim.Id && e.Stage == "preauth")
                .OrderByDescending(e => e.Id).Take(5)
                .Select(e => new NhcxEnquiryRow(e.Id, e.Kind, e.Stage, e.Status, e.RequestedAt, e.AnsweredAt, e.Answer, e.Detail, e.ErrorMessage)).ToListAsync(ct);
            var automatic = row?.CancelNote?.StartsWith(AutoNotePrefix, StringComparison.Ordinal) == true;
            DateTimeOffset? autoAt = AutoHours > 0 && row is { Status: "approved" or "partial", SettledAt: not null } && claim.AdmissionId == null
                ? row.SettledAt!.Value.AddHours(AutoHours) : null;
            return new NhcxCancelView(cancelRefusal == null, cancelRefusal, statusRefusal == null, statusRefusal, row?.CancelReason,
                row?.CancelReason != null && NhcxFhir.CancelReasons.TryGetValue(row.CancelReason, out var label) ? label : null,
                row?.CancelNote, row?.CancelRequestedAt, row?.Status == "cancelled" ? row.ClaimRef : null, row?.CancelledPreauthRef,
                automatic, AutoHours, autoAt, enquiries, NhcxFhir.CancelReasons);
        }

        // ================= helpers =================

        private async Task<(NhcxFacilityRef Facility, string Sender)> PartiesAsync(NhcxClaim claim, CancellationToken ct)
        {
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId) || string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException("Set the facility's HFR ID and NHCX participant code under Settings first.");
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == claim.HospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);
            return (new NhcxFacilityRef(view.EffectiveHfrId!, name ?? view.EffectiveHfrId!), view.EffectiveParticipantCode!);
        }

        private NhcxPayerRef Payer(NhcxClaim claim)
            => new(NhcxEligibility.FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? string.Empty, claim.PayerName);

        private async Task<(string? TxnId, string? CorrelationId, string? Failed)> SendAsync(NhcxClaim claim, JsonObject bundle, string workflow,
            string sender, CancellationToken ct)
        {
            _eligibility.RequireGateway();
            var recipient = NhcxEligibility.FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to ask.");
            return await _eligibility.SendAsync("v1/task/submit", bundle, recipient, workflow,
                new Dictionary<string, string> { [NhcxProtocol.SenderCode] = sender }, claim, ct);
        }
    }

    /// <summary>
    /// C7, the payer's answer to a cancel Task, matched on the leg's cancel correlation id. Accepted: the pre-authorisation is
    /// withdrawn and the case carries on under a fresh claim number. Refused, or a refusal at the door: the leg goes back to
    /// where it stood so a corrected cancel can be sent.
    /// </summary>
    public sealed class NhcxCancelCallback : INhcxLegCallback
    {
        public const string Refused = "The payer did not accept the cancellation.";
        private readonly AppDbContext _db;

        public NhcxCancelCallback(AppDbContext db) => _db = db;

        public string Name => "C7";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPreauths.Where(p => p.CancelCorrelationId == correlationId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            var refused = row.Status != "cancelling" && row.ErrorMessage == Refused;
            var failedSend = row.Status == "error";
            if (row.Status != "cancelling" && !refused && !failedSend) return NhcxOutcome.Ignored;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                if (refused) return NhcxOutcome.Ignored;
                row.Status = row.PreCancelStatus ?? "approved";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            var body = NhcxCallbackRules.Payload(envelope);
            var parsed = NhcxFhir.ReadTaskReply(body);
            var ok = NhcxFhir.CancelAccepted(parsed);
            if (refused && !ok) return NhcxOutcome.Ignored;

            row.Status = ok ? "cancelled" : row.PreCancelStatus ?? "approved";
            row.SettledAt = DateTimeOffset.UtcNow;
            row.Outcome = parsed.Response?.Outcome ?? row.Outcome;
            row.Disposition = parsed.Response?.Disposition ?? parsed.Description ?? row.Disposition;
            row.ErrorMessage = ok ? null : Refused;
            row.ResponseJson = body.ToJsonString();
            if (ok) await RetireAsync(_db, row, ct);
            await SaveAsync(row, ct);
            return NhcxOutcome.Settled;
        }

        /// <summary>
        /// A withdrawn pre-authorisation: its number stays on the leg, the episode carries on under a fresh one, and the payer's
        /// reference retires so no claim ever quotes it.
        /// </summary>
        public static async Task RetireAsync(AppDbContext db, NhcxClaimPreauth row, CancellationToken ct)
        {
            var claim = await db.NhcxClaims.FirstAsync(c => c.Id == row.ClaimId, ct);
            row.ClaimRef ??= claim.ClaimNo;
            row.CancelledPreauthRef = row.PreauthRef ?? row.CancelledPreauthRef;
            row.PreauthRef = null;
            claim.ClaimNo = await NhcxClaimNumbers.NextClaimNoAsync(db, claim.HospitalId, DateTimeOffset.UtcNow, ct);
            claim.UpdatedAt = DateTimeOffset.UtcNow;
        }

        private async Task SaveAsync(NhcxClaimPreauth row, CancellationToken ct)
        {
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, row.ClaimId, ct);
        }
    }

    /// <summary>C8, the payer's answer to a status enquiry (and, from phase 8, a reprocess or release), matched on the enquiry row.</summary>
    public sealed class NhcxEnquiryCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;

        public NhcxEnquiryCallback(AppDbContext db) => _db = db;

        public string Name => "C8";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimEnquiries.Where(e => e.CorrelationId == correlationId).OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            if (row.Status != "asking" && row.Status != "error") return NhcxOutcome.Ignored;
            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                row.Status = "error";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                await _db.SaveChangesAsync(ct);
                return NhcxOutcome.Settled;
            }
            var body = NhcxCallbackRules.Payload(envelope);
            if (row.Kind == "status")
            {
                var (answer, detail) = NhcxFhir.StatusAnswer(envelope["jwe_headers"] as JsonObject, body);
                row.Answer = answer;
                row.Detail = detail;
            }
            else
            {
                var parsed = NhcxFhir.ReadTaskReply(body);
                var reopened = parsed.TaskStatus is "completed" or "accepted" or "in-progress";
                row.Answer = reopened ? "reopened" : "refused";
                row.Detail = reopened ? parsed.Response?.Disposition ?? parsed.Description ?? string.Empty
                    : parsed.Reason ?? parsed.Response?.Disposition ?? parsed.Description ?? string.Empty;
            }
            row.Status = "answered";
            row.AnsweredAt = DateTimeOffset.UtcNow;
            row.ErrorMessage = null;
            row.ResponseJson = body.ToJsonString();
            await _db.SaveChangesAsync(ct);
            return NhcxOutcome.Settled;
        }
    }
}
