using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    public sealed record NhcxStayRow(Guid AdmissionId, Guid PatientId, string? PatientName, string? Mrn, string AdmissionNo, DateTime AdmittedAt,
        DateTime? DischargedAt, string Status, string? Doctor);

    /// <summary>The Claim tab's admission card (S4 link card): the linked stay, or the stays that may be linked, or why none can.</summary>
    public sealed record NhcxAdmissionCard(NhcxStayRow? Linked, IReadOnlyList<NhcxStayRow> Candidates, string? Blocked, string? Who, string? Abha);

    public sealed class NhcxDischargeInput
    {
        public string? Mode { get; set; }
        public string? Stage { get; set; }
        public string? Date { get; set; }
        public string? SurgeryDate { get; set; }
        /// <summary>Date and time of death, "yyyy-MM-ddTHH:mm" in the facility's time.</summary>
        public string? Death { get; set; }
    }

    public sealed record NhcxDischargeRow(string? Mode, string? Stage, DateTime? Date, DateTime? SurgeryDate, DateTimeOffset? Death);

    /// <summary>The Claim tab (S11): what can be done, what the claim will quote, and where it stands.</summary>
    public sealed record NhcxClaimView(bool Open, string? Closed, NhcxAdmissionCard Admission, NhcxDischargeRow Discharge, string? DischargeMin,
        string DischargeMax, string? LamaProcedure, bool Collapsed, bool DischargeStep, string? Status, string? StatusLabel, string? NextKind,
        string? NextLabel, string? Refusal, IReadOnlyList<NhcxClaimLineIn> Quote, decimal QuoteTotal, decimal? RequestedAmount, decimal? ApprovedAmount,
        decimal? EligibleAmount, decimal? SubmittedAmount, string? Outcome, string? Adjudication, string? Disposition, string? QueryNote, string? ReplyText,
        string? ErrorMessage, DateTimeOffset? SubmittedAt, DateTimeOffset? SettledAt, string? ClaimRef, string? SentAs, JsonArray? Items,
        bool Acknowledged, string? DischargeStatus, string? DischargeDisposition, decimal? DischargeApproved, int OpenQueries);

    /// <summary>
    /// A5, D20, S11: the claim leg. The admission it bills, how the stay ended, the send (discharge first where the payer validates
    /// it, then the final claim, and the answers to their queries) and the card. Refusals are <see cref="NhcxSettingsException"/>s.
    /// </summary>
    public sealed class NhcxClaimLeg
    {
        public const string DecidedMessage = "The payer has decided this claim; it goes back for another look as a reprocess request, not as a claim sent again.";
        public const string WithPayerMessage = "The claim is with the payer; wait for its answer before sending again.";
        public static readonly IReadOnlyDictionary<string, string> StatusLabels = new Dictionary<string, string>
        {
            ["draft"] = "Draft", ["submitting"] = "Awaiting payer", ["approved"] = "Final approval", ["partial"] = "Final approval",
            ["queried"] = "Query raised", ["rejected"] = "Rejected", ["error"] = "Error",
        };
        private static readonly IReadOnlyDictionary<string, string> KindLabels = new Dictionary<string, string>
        {
            ["discharge"] = "Submit discharge", ["discharge_query_response"] = "Answer the discharge query",
            ["claim"] = "Submit claim", ["claim_query_response"] = "Answer the query", ["claim_resubmit"] = "Submit claim",
        };
        private static readonly string[] Modes = { "normal", "lama", "dama", "death" };
        private static readonly string[] Stages = { "Before Surgery", "During Surgery", "After Surgery" };
        private static readonly string[] DischargeKinds = { "discharge", "discharge_query_response" };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxPayerConfigs _payers;
        private readonly NhcxPreauths _preauths;
        private readonly ILogger<NhcxClaimLeg> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxClaimLeg(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxPayerConfigs payers, NhcxPreauths preauths,
            ILogger<NhcxClaimLeg> logger, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _payers = payers;
            _preauths = preauths;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        // ================= the admission =================

        /// <summary>
        /// S4 matching: the facility's IPD stays of every patient whose ABHA has the case's digits, newest first. Current stays, and
        /// (a deviation, for a claim filed after the patient left) stays that ended in the last 30 days.
        /// </summary>
        public async Task<NhcxAdmissionCard> AdmissionAsync(NhcxClaim claim, CancellationToken ct)
        {
            var who = claim.BeneficiaryName ?? claim.MemberId;
            var abha = NhcxFhir.HyphenatedAbha(claim.AbhaNumber);
            if (claim.AdmissionId is { } linked)
            {
                var row = (await StaysAsync(claim.HospitalId, null, linked, ct)).FirstOrDefault();
                return new NhcxAdmissionCard(row, Array.Empty<NhcxStayRow>(), null, who, abha);
            }
            if (await MustChooseAsync(claim, ct))
                return new NhcxAdmissionCard(null, Array.Empty<NhcxStayRow>(),
                    "Choose which member of the policy is the patient on the Overview tab first; the admission is linked to that member, never to whoever the payer listed first.", who, abha);
            var digits = Digits(claim.AbhaNumber);
            if (digits.Length == 0)
                return new NhcxAdmissionCard(null, Array.Empty<NhcxStayRow>(),
                    "This policy carries no ABHA number, so it cannot be matched to an admission. Re-run the eligibility check - the payer's reply usually carries the beneficiary's ABHA.", who, abha);
            return new NhcxAdmissionCard(null, await StaysAsync(claim.HospitalId, digits, null, ct), null, who, abha);
        }

        private async Task<List<NhcxStayRow>> StaysAsync(Guid hospitalId, string? abhaDigits, Guid? admissionId, CancellationToken ct)
        {
            var since = _now().UtcDateTime.AddDays(-30);
            var q = from a in _db.Admission.AsNoTracking()
                    join r in _db.PatientRegistrations.AsNoTracking() on a.PatientId equals r.PatientId
                    where a.HospitalId == hospitalId && r.HospitalId == hospitalId
                    select new { a, r };
            if (admissionId != null) q = q.Where(x => x.a.AdmissionId == admissionId);
            else
            {
                var active = IpdConstants.AdmissionStatus.Active;
                q = q.Where(x => x.r.AbhaId != null && x.a.StatusCode != IpdConstants.AdmissionStatus.Cancelled
                                 && (active.Contains(x.a.StatusCode) || (x.a.DischargedAt != null && x.a.DischargedAt >= since)));
            }
            var rows = await q.OrderByDescending(x => x.a.AdmittedAt).Take(200).ToListAsync(ct);
            if (abhaDigits != null) rows = rows.Where(x => Digits(x.r.AbhaId) == abhaDigits).ToList();
            var doctorIds = rows.Where(x => x.a.PrimaryDoctorId != null).Select(x => x.a.PrimaryDoctorId!.Value).Distinct().ToList();
            var names = doctorIds.Count == 0 ? new Dictionary<Guid, string?>()
                : await (from d in _db.Doctors.AsNoTracking()
                         join u in _db.UserProfiles.AsNoTracking() on d.UserID equals u.UserID into us
                         from u in us.DefaultIfEmpty()
                         where doctorIds.Contains(d.DoctorID)
                         select new { d.DoctorID, Name = u != null ? u.FullName : null }).ToDictionaryAsync(x => x.DoctorID, x => x.Name, ct);
            return rows.Select(x => new NhcxStayRow(x.a.AdmissionId, x.r.RegistrationId, x.r.FullName, x.r.PatientId, x.a.AdmissionNo, x.a.AdmittedAt,
                x.a.DischargedAt, x.a.StatusCode, x.a.PrimaryDoctorId is { } d && names.TryGetValue(d, out var n) ? n : null)).ToList();
        }

        public async Task<string> LinkAsync(NhcxClaim claim, Guid admissionId, CancellationToken ct)
        {
            if (await MustChooseAsync(claim, ct)) throw new NhcxSettingsException("Choose which member of the policy is the patient on the Overview tab first.");
            if (!NhcxEligibility.InForce(claim)) throw new NhcxSettingsException("Link an admission only after the payer has confirmed the policy is eligible.");
            var digits = Digits(claim.AbhaNumber);
            var stay = digits.Length == 0 ? null : (await StaysAsync(claim.HospitalId, digits, null, ct)).FirstOrDefault(s => s.AdmissionId == admissionId);
            if (stay == null) throw new NhcxSettingsException("That admission is not a current IPD stay of a patient with this claim's ABHA number.");
            claim.AdmissionId = stay.AdmissionId;
            claim.PatientId = stay.PatientId;
            claim.AdmissionDate ??= stay.AdmittedAt.Date;
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            await NhcxBiometrics.OnAdmissionLinkedAsync(_db, claim, stay.PatientId, ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            return "Admission linked to the claim.";
        }

        public async Task<string> UnlinkAsync(NhcxClaim claim, CancellationToken ct)
        {
            var status = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.Status).FirstOrDefaultAsync(ct);
            if (status is "submitting" or "queried" or "approved" or "partial" or "rejected")
                throw new NhcxSettingsException("The claim has gone to the payer against this admission; it can no longer be detached.");
            claim.AdmissionId = null;
            claim.PatientId = null;
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            return "Admission unlinked.";
        }

        private static Task<bool> MustChooseAsync(NhcxClaim claim, CancellationToken ct)
            => Task.FromResult(string.IsNullOrEmpty(claim.BeneficiaryMemberId) && NhcxEligibility.Beneficiaries(claim).Count > 1);

        // ================= the discharge =================

        public async Task<string> SaveDischargeAsync(NhcxClaim claim, NhcxDischargeInput input, CancellationToken ct)
        {
            var row = await _db.NhcxClaimSubmissions.FirstOrDefaultAsync(s => s.ClaimId == claim.Id, ct);
            if (row?.Status == "submitting") throw new NhcxSettingsException("The claim is with the payer; wait for its answer before changing the discharge.");
            var mode = (input.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (!Modes.Contains(mode)) throw new NhcxSettingsException("Choose how the patient was discharged.");
            var stage = Stages.FirstOrDefault(s => s.Equals((input.Stage ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                        ?? throw new NhcxSettingsException("Choose whether that was before, during or after surgery.");
            if (!TryDate(input.Date, out var date)) throw new NhcxSettingsException("Enter the discharge date.");
            if (date > NhcxPreauthDraft.TodayInIndia(_now())) throw new NhcxSettingsException("The discharge date cannot be after today.");
            if (claim.AdmissionDate is { } admitted && date < admitted.Date) throw new NhcxSettingsException("The discharge date cannot be before the admission date.");
            var preauthSent = await _db.NhcxClaimPreauths.AsNoTracking().Where(p => p.ClaimId == claim.Id).Select(p => p.SubmittedAt).FirstOrDefaultAsync(ct);
            if (preauthSent is { } sent && date < NhcxPreauthDraft.TodayInIndia(sent)) throw new NhcxSettingsException("The discharge date cannot be before the pre-authorisation date.");
            DateTime? surgery = null;
            if (!string.IsNullOrWhiteSpace(input.SurgeryDate))
            {
                if (!TryDate(input.SurgeryDate, out var s)) throw new NhcxSettingsException("Enter the surgery date as a date.");
                if (claim.AdmissionDate is { } a2 && s < a2.Date) throw new NhcxSettingsException("The surgery date cannot be before the admission date.");
                if (date < s) throw new NhcxSettingsException("The discharge date cannot be before the surgery date.");
                surgery = s;
            }
            DateTimeOffset? death = null;
            if (mode == "death")
            {
                var text = (input.Death ?? string.Empty).Trim();
                if (text.Length == 0) throw new NhcxSettingsException("Enter the date and time of death.");
                if (text.Length <= 10) throw new NhcxSettingsException("Enter the time of death as well as the date.");
                if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
                    throw new NhcxSettingsException("Enter the date and time of death.");
                death = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromHours(5.5));
            }
            if (row == null)
            {
                row = new NhcxClaimSubmission { ClaimId = claim.Id, Status = "draft" };
                _db.NhcxClaimSubmissions.Add(row);
            }
            else if (row.Status == "error") row.Status = "draft";
            row.DischargeMode = mode;
            row.DischargeStage = stage;
            row.DischargeDate = date;
            row.SurgeryDate = surgery;
            row.DeathDate = death;
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            return "Discharge recorded.";
        }

        // ================= which send =================

        public async Task<string> SendKindAsync(NhcxClaim claim, NhcxClaimSubmission? row, CancellationToken ct)
        {
            if (row == null || row.Status == "draft") return await DischargeStepAsync(claim, ct) ? "discharge" : "claim";
            if (DischargeKinds.Contains(row.SubmissionKind))
                return row.Status switch
                {
                    "error" => row.SubmissionKind!,
                    "queried" => "discharge_query_response",
                    "rejected" => "discharge",
                    "approved" or "partial" => "claim",
                    _ => throw new NhcxSettingsException(WithPayerMessage),
                };
            return row.Status switch
            {
                "queried" => "claim_query_response",
                "approved" or "partial" or "rejected" => throw new NhcxSettingsException(DecidedMessage),
                "error" => row.SubmissionKind is "claim_query_response" or "claim_resubmit" ? row.SubmissionKind! : "claim",
                _ => throw new NhcxSettingsException(WithPayerMessage),
            };
        }

        private async Task<bool> DischargeStepAsync(NhcxClaim claim, CancellationToken ct)
        {
            var mode = (_gateway.Options.ClaimDischargeStep ?? "where-payer-requires").Trim().ToLowerInvariant();
            if (mode == "always") return true;
            if (mode == "never") return false;
            return (await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct)).DischargeStep != false;
        }

        // ================= the send =================

        public async Task<string> SubmitAsync(NhcxClaim claim, string? reply, CancellationToken ct)
        {
            var row = await _db.NhcxClaimSubmissions.FirstOrDefaultAsync(s => s.ClaimId == claim.Id, ct);
            var kind = await SendKindAsync(claim, row, ct);
            var discharge = DischargeKinds.Contains(kind);
            var answering = kind.EndsWith("_query_response", StringComparison.Ordinal);
            var question = answering && row != null ? row.QueryNote ?? row.Disposition : null;
            string? answer = null;
            if (answering)
            {
                answer = (reply ?? string.Empty).Trim();
                if (answer.Length == 0) throw new NhcxSettingsException("Write the reply to the payer's query before answering it.");
            }
            if (claim.AdmissionId == null) throw new NhcxSettingsException("Link the patient's IPD admission on the Claim tab before sending the claim.");
            if (row == null || string.IsNullOrEmpty(row.DischargeMode) || row.DischargeDate == null)
                throw new NhcxSettingsException("Record how the patient was discharged before claiming.");
            var granted = await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            if (granted == null || granted.Status is not ("approved" or "partial" or "queried"))
                throw new NhcxSettingsException("A claim goes in against an approved pre-authorisation.");

            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            var token = await _eligibility.BioHeadersAsync(claim, NhcxBiometrics.Discharge, false, ct);
            var (input, sender, carried) = await _preauths.GatherAsync(claim, kind, answer, behaviour, token.Count > 0, ct, "claim");
            input.PreAuthRef = granted.PreauthRef;
            var summary = await SummaryAsync(claim, ct);
            input.Documents = carried.Where(d => d.Id != summary?.Id && !string.Equals(d.Code, "HDS", StringComparison.OrdinalIgnoreCase)
                                                  && !string.Equals(d.Category, "HDS", StringComparison.OrdinalIgnoreCase))
                .Select(d => new NhcxDocIn(d.Code, d.Category, d.Label ?? d.Filename, d.ContentType, d.Data)).ToList();
            input.Discharge = new NhcxDischargeIn(row.DischargeMode!, row.DischargeStage, row.DischargeDate!.Value.Date, row.SurgeryDate?.Date, row.DeathDate,
                summary == null ? null : new NhcxDocIn("HDS", "HDS", summary.Label ?? summary.Filename, summary.ContentType, summary.Data));
            var collapsed = await CollapsedLineAsync(claim, row, behaviour, ct);
            if (collapsed != null) input.Lines = new[] { collapsed };

            var bundle = NhcxFhir.ClaimBundle(input);
            var workflow = NhcxPayerConfigs.WorkflowId(behaviour, kind == "claim_resubmit" ? "claim" : kind) ?? (discharge ? "14" : "15");
            var headers = new Dictionary<string, string>
            {
                [NhcxProtocol.SenderCode] = sender,
                ["x-hcx-use_case"] = answering ? "Resubmit" : "New",
            };
            var abha = NhcxFhir.HyphenatedAbha(claim.AbhaNumber);
            if (abha != null) headers["x-hcx-ben-abha-id"] = abha;
            foreach (var (k, v) in token) headers[k] = v;
            _eligibility.RequireGateway();
            var recipient = NhcxEligibility.FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to claim from.");
            var (txn, corr, failed) = await _eligibility.SendAsync("v1/claim/submit", bundle, recipient, workflow, headers, claim, ct);
            var now = _now();

            if (failed != null && kind == "claim" && DischargeKinds.Contains(row.SubmissionKind))
            {
                // the approved discharge stands; the final claim may be sent again
                row.ErrorMessage = failed;
                row.TxnId = txn ?? row.TxnId;
                await _db.SaveChangesAsync(ct);
                await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
                throw new NhcxSettingsException(failed, 502);
            }
            row.Status = "submitting";
            row.TxnId = txn;
            row.CorrelationId = corr;
            row.SubmittedAt = now;
            row.SettledAt = null;
            row.ErrorMessage = null;
            row.ClaimRef = claim.ClaimNo;
            row.PreauthRef = granted.PreauthRef;
            row.Outcome = row.Adjudication = row.Disposition = row.ItemsJson = row.ApiCallId = row.ResponseJson = null;
            row.ApprovedAmount = row.EligibleAmount = row.SubmittedAmount = null;
            row.RequestedAmount = NhcxFhir.Num((bundle["entry"]![0]!["resource"]!["total"] as JsonObject)?["value"]);
            row.SubmissionKind = kind;
            row.WorkflowId = workflow;
            row.RequestJson = bundle.ToJsonString();
            row.ReplyText = answer;
            if (question != null) row.QueryNote = question;
            if (discharge)
            {
                row.DischargeStatus = "submitting";
                row.DischargeCorrelationId = corr;
                row.DischargeSubmittedAt = now;
                row.DischargeSettledAt = null;
            }
            if (failed != null)
            {
                row.Status = "error";
                row.ErrorMessage = failed;
                if (answering) { row.Status = "queried"; row.Disposition = question; }
                if (discharge) row.DischargeStatus = row.Status;
            }
            else
                foreach (var d in carried) { d.SentAt = now; d.SentKind = kind; d.SentCorrelationId = corr; }
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return discharge ? "Discharge submitted to the payer." : "Claim submitted to the payer.";
        }

        /// <summary>F8: the discharge summary, the claim-stage document the payer named as one, else the newest HDS document.</summary>
        private async Task<NhcxClaimDocument?> SummaryAsync(NhcxClaim claim, CancellationToken ct)
        {
            var docs = await _db.NhcxClaimDocuments.Where(d => d.ClaimId == claim.Id && d.Stage == "claim").OrderByDescending(d => d.Id).ToListAsync(ct);
            return docs.FirstOrDefault(d => string.Equals(d.Code, "HDS", StringComparison.OrdinalIgnoreCase))
                   ?? docs.FirstOrDefault(d => string.Equals(d.Category, "HDS", StringComparison.OrdinalIgnoreCase))
                   ?? docs.FirstOrDefault(d => (d.Label ?? string.Empty).Contains("discharge summary", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A LAMA or DAMA discharge before or during surgery claims the payer's single procedure, for the days admitted.</summary>
        private async Task<NhcxClaimLineIn?> CollapsedLineAsync(NhcxClaim claim, NhcxClaimSubmission? row, NhcxPayerBehaviour behaviour, CancellationToken ct)
        {
            var code = behaviour.LamaDamaProcedure?.Trim();
            if (string.IsNullOrEmpty(code) || row == null || row.DischargeMode is not ("lama" or "dama")
                || row.DischargeStage is not ("Before Surgery" or "During Surgery")) return null;
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);
            var benefit = plan == null ? null : await _db.NhcxClaimPlanBenefits.AsNoTracking().FirstOrDefaultAsync(b => b.PlanId == plan.Id && b.Code == code, ct);
            var first = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).FirstOrDefaultAsync(ct);
            var days = Math.Max(1, ((row.DischargeDate ?? DateTime.Today).Date - (claim.AdmissionDate ?? row.DischargeDate ?? DateTime.Today).Date).Days);
            var rate = benefit?.Rate ?? 0m;
            return new NhcxClaimLineIn("Procedure", code!, benefit?.Display ?? "LAMA / DAMA procedure",
                benefit?.CategoryCode ?? first?.CategoryCode, benefit?.CategoryDisplay ?? first?.CategoryDisplay, days, Math.Round(rate * days, 2), null, 1, null);
        }

        // ================= the card =================

        public async Task<NhcxClaimView> ViewAsync(NhcxClaim claim, CancellationToken ct)
        {
            var granted = await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            var row = await _db.NhcxClaimSubmissions.AsNoTracking().FirstOrDefaultAsync(s => s.ClaimId == claim.Id, ct);
            var open = granted?.Status is "approved" or "partial" or "queried" || row != null && row.Status != "draft";
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            string? next = null, refusal = null;
            try { next = await SendKindAsync(claim, row, ct); } catch (NhcxSettingsException ex) { refusal = ex.Message; }
            var collapsed = await CollapsedLineAsync(claim, row, behaviour, ct);
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            var quote = collapsed != null ? new List<NhcxClaimLineIn> { collapsed }
                : lines.Select(l => new NhcxClaimLineIn(l.Kind, l.Code, l.Display, l.CategoryCode, l.CategoryDisplay, l.Quantity, l.Amount, l.ParentCode, l.Seq, null)).ToList();
            var min = new[] { claim.AdmissionDate?.Date, granted?.SubmittedAt is { } s ? NhcxPreauthDraft.TodayInIndia(s) : (DateTime?)null }.Max();
            JsonArray? items = null;
            if (!string.IsNullOrWhiteSpace(row?.ItemsJson)) try { items = JsonNode.Parse(row!.ItemsJson!) as JsonArray; } catch (System.Text.Json.JsonException) { }
            var openQueries = await _db.NhcxClaimQueries.AsNoTracking().CountAsync(q => q.ClaimId == claim.Id && q.Stage == "claim" && q.Kind == "query" && (q.Status == "open" || q.Status == "error"), ct);
            return new NhcxClaimView(open,
                open ? null : "A claim goes in against an approved pre-authorisation, once the patient has left. Get the pre-authorisation answered on the previous tab first.",
                await AdmissionAsync(claim, ct),
                new NhcxDischargeRow(row?.DischargeMode, row?.DischargeStage, row?.DischargeDate, row?.SurgeryDate, row?.DeathDate),
                min?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), NhcxPreauthDraft.TodayInIndia(_now()).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(behaviour.LamaDamaProcedure) ? null : behaviour.LamaDamaProcedure!.Trim(), collapsed != null,
                await DischargeStepAsync(claim, ct), row?.Status, row?.Status == null ? null : StatusLabels.GetValueOrDefault(row.Status, row.Status),
                next, next == null ? null : KindLabels[next], refusal, quote, quote.Sum(l => l.Amount),
                row?.RequestedAmount, row?.ApprovedAmount, row?.EligibleAmount, row?.SubmittedAmount, row?.Outcome, row?.Adjudication, row?.Disposition,
                row?.QueryNote, row?.ReplyText, row?.ErrorMessage, row?.SubmittedAt, row?.SettledAt, row?.ClaimRef,
                row?.SubmissionKind == null ? null : KindLabels.GetValueOrDefault(row.SubmissionKind), items,
                row?.Status == "submitting" && (row.Outcome is "queued" or "acknowledged" || row.ApiCallId != null),
                row?.DischargeStatus, row?.DischargeDisposition, row?.DischargeApprovedAmount, openQueries);
        }

        // ================= helpers =================

        private static bool TryDate(string? text, out DateTime date)
            => DateTime.TryParseExact((text ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        private static string Digits(string? s) => new((s ?? string.Empty).Where(char.IsDigit).ToArray());
    }

    /// <summary>
    /// C6: the payer's verdict on the claim, read exactly as C5 reads the pre-authorisation's; on a discharge row it is the discharge's
    /// verdict, copied to the discharge columns. No status gate: any reply not already applied is applied.
    /// </summary>
    public sealed class NhcxClaimCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly ILogger<NhcxClaimCallback> _logger;

        public NhcxClaimCallback(AppDbContext db, ILogger<NhcxClaimCallback> logger)
        {
            _db = db;
            _logger = logger;
        }

        public string Name => "C6";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimSubmissions.Where(s => s.CorrelationId == correlationId).OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
            if (row == null)
                return await _db.NhcxClaimSubmissions.AnyAsync(s => s.DischargeCorrelationId == correlationId, ct) ? NhcxOutcome.Ignored : NhcxOutcome.Unmatched;
            var discharge = row.SubmissionKind is "discharge" or "discharge_query_response";
            var answering = row.SubmissionKind is "claim_query_response" or "discharge_query_response";
            var headers = envelope["jwe_headers"] as JsonObject;
            var apiCallId = NhcxFhir.Str(headers?[NhcxProtocol.ApiCallId]) ?? string.Empty;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                Refuse(row, NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject()), answering, discharge);
                await UnmarkAsync(correlationId, ct);
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            var body = NhcxCallbackRules.Payload(envelope);
            var parsed = NhcxFhir.ReadClaimResponse(body);
            if (NhcxCallbackRules.AlreadyApplied(row.ApiCallId, row.Status, row.Outcome, row.Adjudication, apiCallId, parsed.Outcome, parsed.Adjudication))
                return NhcxOutcome.Ignored;
            var status = NhcxFhir.StatusOn(NhcxFhir.Str(headers?[NhcxProtocol.WorkflowId]), NhcxFhir.Str(headers?[NhcxProtocol.Status]), parsed);
            if (status == "error")
            {
                Refuse(row, NhcxFhir.ErrorText(parsed), answering, discharge);
                row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
                row.ResponseJson = body.ToJsonString();
                await UnmarkAsync(correlationId, ct);
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            var now = DateTimeOffset.UtcNow;
            row.Status = status;
            row.Outcome = parsed.Outcome;
            row.Adjudication = parsed.Adjudication;
            row.Disposition = parsed.Disposition;
            row.ApprovedAmount = parsed.ApprovedAmount;
            row.EligibleAmount = parsed.EligibleAmount;
            row.SubmittedAmount = parsed.SubmittedAmount;
            row.ItemsJson = parsed.Items.Count == 0 ? null : parsed.Items.ToJsonString();
            if (parsed.QueryNote != null || status == "queried") row.QueryNote = parsed.QueryNote ?? parsed.Disposition;
            row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
            row.SettledAt = status == "submitting" ? null : now;
            row.ErrorMessage = null;
            row.ResponseJson = body.ToJsonString();
            row.ThreadCorrelationId = row.CorrelationId;
            if (discharge)
            {
                row.DischargeStatus = status;
                row.DischargeSettledAt = status == "submitting" ? null : now;
                row.DischargeDisposition = status == "queried" ? row.QueryNote ?? parsed.Disposition : parsed.Disposition;
                row.DischargeApprovedAmount = parsed.ApprovedAmount;
                row.DischargeItemsJson = row.ItemsJson;
            }
            await SaveAsync(row, ct);
            _logger.LogInformation("NHCX {Leg} reply on case {Claim}: {Status}", discharge ? "discharge" : "claim", row.ClaimId, status);
            return NhcxOutcome.Settled;
        }

        private static void Refuse(NhcxClaimSubmission row, string message, bool answering, bool discharge)
        {
            row.Status = answering ? "queried" : "error";
            row.ErrorMessage = message;
            if (answering) row.Disposition = row.QueryNote ?? row.Disposition;
            if (discharge) row.DischargeStatus = row.Status;
            if (!string.IsNullOrEmpty(row.ThreadCorrelationId)) row.CorrelationId = row.ThreadCorrelationId;
        }

        private async Task UnmarkAsync(string? correlationId, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(correlationId)) return;
            foreach (var d in await _db.NhcxClaimDocuments.Where(d => d.SentCorrelationId == correlationId).ToListAsync(ct))
            {
                d.SentAt = null;
                d.SentKind = null;
                d.SentCorrelationId = null;
            }
        }

        private async Task SaveAsync(NhcxClaimSubmission row, CancellationToken ct)
        {
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, row.ClaimId, ct);
        }
    }
}
