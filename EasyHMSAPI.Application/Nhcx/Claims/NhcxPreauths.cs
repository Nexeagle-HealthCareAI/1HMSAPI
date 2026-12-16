using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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
    public sealed record NhcxAddedLine(string Code, string? Display, decimal Quantity, decimal Amount);

    /// <summary>The send card (S9): where the pre-authorisation stands and what the next send would be.</summary>
    public sealed record NhcxPreauthView(string? Status, string? NextKind, string? NextLabel, string? Refusal, bool DetailsSaved,
        DateTimeOffset? SubmittedAt, DateTimeOffset? SettledAt, string? ErrorMessage, string? PreauthRef, string? Outcome, string? Adjudication,
        string? Disposition, decimal? RequestedAmount, decimal? ApprovedAmount, decimal? EligibleAmount, int? EnhancementNo,
        string? SubmissionKind, string? ReplyText, string? QueryNote, JsonNode? Items, IReadOnlyList<string> PayerErrors,
        IReadOnlyList<string> PayerNotes, JsonNode? Letters, IReadOnlyList<NhcxAddedLine> Added, bool Acknowledged, string? QueryMode,
        string? PayerName, decimal LinesTotal, int LineCount);

    /// <summary>
    /// The pre-authorisation leg (A4 send, C5 reply, the S9 send card): the four send kinds, the dossier gathered from the
    /// case's own draft, lines, forms and documents, and the reply applied however many times the payer answers on the thread.
    /// </summary>
    public sealed class NhcxPreauths
    {
        public static readonly IReadOnlyDictionary<string, string> UseCase = new Dictionary<string, string>
        {
            ["preauth"] = "New", ["enhancement"] = "Enhancement", ["preauth_query_response"] = "Resubmit",
            ["enhancement_resubmit"] = "Resubmit", ["preauth_resubmit"] = "Resubmit",
        };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly NhcxPreauthDraft _draft;
        private readonly NhcxLines _lines;
        private readonly ILogger<NhcxPreauths> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxPreauths(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings,
            NhcxPayerConfigs payers, NhcxPreauthDraft draft, NhcxLines lines, ILogger<NhcxPreauths> logger)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _draft = draft;
            _lines = lines;
            _logger = logger;
            _now = () => DateTimeOffset.UtcNow;
        }

        // ================= send kind =================

        public static string Label(string kind, decimal added) => kind switch
        {
            "preauth_query_response" => "Answer the query",
            "enhancement_resubmit" => "Answer the enhancement query",
            "enhancement" => $"Submit enhancement (₹{Math.Round(added).ToString("N0", new CultureInfo("en-IN"))})",
            _ => "Submit to payer",
        };

        /// <summary>A4 preauth_send_kind. Throws the refusal when no send is open.</summary>
        public async Task<string> SendKindAsync(NhcxClaim claim, NhcxClaimPreauth? existing, CancellationToken ct)
        {
            await _draft.EnsureOpenAsync(claim, ct);
            if (existing == null || existing.Status is "cancelled" or "error" or "rejected") return "preauth";
            if (existing.Status is "submitting" or "cancelling")
                throw new NhcxSettingsException("The pre-authorisation is with the payer; wait for its answer before sending again.");
            if (existing.Status is "approved" or "partial")
            {
                if ((await AddedAsync(claim, existing, ct)).Count == 0)
                    throw new NhcxSettingsException("The pre-authorisation is already decided; add a line to ask for an enhancement.");
                return "enhancement";
            }
            if (existing.Status == "queried")
                return existing.EnhancementNo > 0 && existing.SubmissionKind is "enhancement" or "enhancement_resubmit"
                    ? "enhancement_resubmit" : "preauth_query_response";
            return "preauth";
        }

        /// <summary>Lines whose (code, cycle) is not in the last bundle sent: items counted once each, tier modifiers too (F8 read back).</summary>
        public async Task<IReadOnlyList<NhcxAddedLine>> AddedAsync(NhcxClaim claim, NhcxClaimPreauth existing, CancellationToken ct)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var modifiers = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var bundle = string.IsNullOrWhiteSpace(existing.RequestJson) ? null : JsonNode.Parse(existing.RequestJson!) as JsonObject;
                var claimRes = (bundle?["entry"] as JsonArray)?.OfType<JsonObject>().Select(e => e["resource"] as JsonObject)
                    .FirstOrDefault(r => NhcxFhir.Str(r?["resourceType"]) == "Claim");
                foreach (var item in (claimRes?["item"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var code = NhcxFhir.Str(item["productOrService"]?["coding"]?[0]?["code"]);
                    if (code != null) counts[code] = counts.TryGetValue(code, out var n) ? n + 1 : 1;
                    foreach (var m in (item["modifier"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                        if (NhcxFhir.Str(m["coding"]?[0]?["code"]) is { } mc) modifiers.Add(mc);
                }
            }
            catch (JsonException) { }
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            return lines.Where(l => l.Kind == "Stratification"
                    ? !modifiers.Contains(l.Code) && !counts.ContainsKey(l.Code)
                    : (counts.TryGetValue(l.Code, out var n) ? n : 0) < l.Cycle)
                .Select(l => new NhcxAddedLine(l.Code, l.Display, l.Quantity, l.Amount)).ToList();
        }

        // ================= A4 submit =================

        public async Task<string> SubmitAsync(NhcxClaim claim, string? reply, CancellationToken ct)
        {
            if (!NhcxEligibility.InForce(claim))
                throw new NhcxSettingsException("Submit a preauth only after the payer has confirmed the policy is eligible.");
            var existing = await _db.NhcxClaimPreauths.FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            var kind = await SendKindAsync(claim, existing, ct);
            if (kind == "preauth" && claim.AdmissionDate != null && claim.AdmissionDate.Value.Date < NhcxPreauthDraft.TodayInIndia(_now()))
                throw new NhcxSettingsException("The admission date cannot be before today; a pre-authorisation is not raised back-dated.");
            string? answer = null;
            if (kind is "preauth_query_response" or "enhancement_resubmit")
            {
                answer = (reply ?? string.Empty).Trim();
                if (answer.Length == 0) throw new NhcxSettingsException("Write the reply to the payer's query before answering it.");
            }

            await _lines.EnsureAuthRequirementsAsync(claim.Id, ct); // fire and forget: never raises, never waited on
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            var bio = await _eligibility.BioHeadersAsync(claim, NhcxBiometrics.Preauth, false, ct);
            var (input, sender, carried) = await GatherAsync(claim, kind, answer, behaviour, holdsToken: bio.Count > 0, ct);
            var bundle = NhcxFhir.ClaimBundle(input);
            var workflow = NhcxPayerConfigs.WorkflowId(behaviour, kind);
            _eligibility.RequireGateway();
            var recipient = NhcxEligibility.FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to ask.");
            var headers = new Dictionary<string, string> { [NhcxProtocol.SenderCode] = sender, ["x-hcx-use_case"] = UseCase[kind] };
            var abha = NhcxFhir.HyphenatedAbha(claim.AbhaNumber);
            if (abha != null) headers["x-hcx-ben-abha-id"] = abha;
            foreach (var (k, v) in bio) headers[k] = v;

            var (txnId, correlationId, failed) = await _eligibility.SendAsync("v1/preauth/submit", bundle, recipient, workflow, headers, claim, ct);

            var total = Math.Round(input.Lines.Sum(l => l.Amount), 2);
            var row = existing;
            if (row == null) _db.NhcxClaimPreauths.Add(row = new NhcxClaimPreauth { ClaimId = claim.Id });
            if (failed != null && existing != null && kind is "preauth_query_response" or "enhancement_resubmit")
            {
                row.Status = "queried"; // the question stays open
                row.ErrorMessage = failed;
            }
            else if (failed != null && kind is "enhancement" or "enhancement_resubmit")
            {
                // the approval stands; the failed send writes only its own ids
                row.Status = "approved";
                row.ErrorMessage = failed;
                row.TxnId = txnId;
                row.CorrelationId = correlationId;
                row.SubmittedAt = _now();
                row.SubmissionKind = kind;
                row.WorkflowId = workflow;
                if (kind == "enhancement") row.EnhancementNo = (existing?.EnhancementNo ?? 0) + 1;
            }
            else
            {
                var keepRef = existing != null && kind is "enhancement" or "enhancement_resubmit" or "preauth_query_response" or "preauth_resubmit";
                row.Status = failed == null ? "submitting" : "error";
                row.TxnId = txnId;
                row.CorrelationId = correlationId;
                row.ThreadCorrelationId = correlationId;
                row.SubmittedAt = _now();
                row.SettledAt = null;
                row.ErrorMessage = failed;
                row.ClaimRef = claim.ClaimNo;
                row.PreauthRef = keepRef ? existing!.PreauthRef : null;
                row.Outcome = row.Adjudication = row.Disposition = row.ItemsJson = row.ApiCallId = row.QueryNote = row.ResponseJson = null;
                row.ApprovedAmount = row.EligibleAmount = row.SubmittedAmount = null;
                row.RequestedAmount = total;
                row.SubmissionKind = kind;
                row.ReplyText = answer;
                row.WorkflowId = workflow;
                row.RequestJson = bundle.ToJsonString();
                row.EnhancementNo = kind == "enhancement" ? (existing?.EnhancementNo ?? 0) + 1 : keepRef ? existing!.EnhancementNo : null;
            }
            if (failed == null)
                foreach (var doc in carried)
                {
                    doc.SentAt = _now();
                    doc.SentKind = kind;
                    doc.SentCorrelationId = correlationId;
                }
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return "Pre-authorisation submitted to the payer.";
        }

        /// <summary>A4 gather: the dossier, refusals in this order. Returns the bundle input, the sender code and the documents it carries.</summary>
        public async Task<(NhcxClaimInput Input, string Sender, List<NhcxClaimDocument> Carried)> GatherAsync(NhcxClaim claim, string kind, string? reply,
            NhcxPayerBehaviour behaviour, bool holdsToken, CancellationToken ct, string leg = "preauth")
        {
            leg = NhcxPreauthDraft.Leg(leg);
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId) || string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException("Set the facility's HFR ID and NHCX participant code under Settings before submitting.");
            if (claim.AdmissionDate == null) throw new NhcxSettingsException("Enter the planned admission date on the pre-authorisation.");
            var dx = await _db.NhcxClaimDiagnoses.AsNoTracking().Where(d => d.ClaimId == claim.Id && d.Icd10Code != "").OrderBy(d => d.Seq).ToListAsync(ct);
            if (dx.Count == 0) throw new NhcxSettingsException("Quote at least one ICD-10 diagnosis.");
            var team = await _db.NhcxClaimCareTeams.AsNoTracking().Where(t => t.ClaimId == claim.Id).OrderBy(t => t.Seq).ToListAsync(ct);
            var doctors = (await _draft.DoctorsAsync(claim.HospitalId, null, team.Select(t => t.DoctorId).ToList(), ct)).ToDictionary(d => d.Id);
            var quals = await _db.Doctors.AsNoTracking().Where(d => team.Select(t => t.DoctorId).Contains(d.DoctorID))
                .Select(d => new { d.DoctorID, d.Qualification }).ToDictionaryAsync(d => d.DoctorID, d => d.Qualification, ct);
            var care = team.Where(t => doctors.ContainsKey(t.DoctorId)).Select(t =>
            {
                var d = doctors[t.DoctorId];
                return new NhcxCareMember(string.IsNullOrWhiteSpace(d.HprId) ? d.Id.ToString() : d.HprId!.Trim(), d.Name,
                    quals.TryGetValue(t.DoctorId, out var q) ? q : null, null, d.Specialty);
            }).ToList();
            if (care.Count == 0) throw new NhcxSettingsException("Add at least one doctor to the care team.");
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            if (lines.Count == 0) throw new NhcxSettingsException("Add at least one line, the procedure being done.");
            var unpriced = lines.FirstOrDefault(l => l.Custom && l.Amount <= 0);
            if (unpriced != null) throw new NhcxSettingsException($"{unpriced.Display} ({unpriced.Code}) has no price: enter its price in the line items.");

            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);
            var benefits = plan == null ? new List<NhcxClaimPlanBenefit>()
                : await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id && lines.Select(l => l.Code).Contains(b.Code)).ToListAsync(ct);
            string? ProcedureType(NhcxClaimLine l)
            {
                var b = benefits.FirstOrDefault(x => x.Code == l.Code && x.CategoryCode == l.CategoryCode) ?? benefits.FirstOrDefault(x => x.Code == l.Code);
                var c = NhcxPlans.Read<Dictionary<string, string>>(b?.ConditionsJson);
                return c != null && c.TryGetValue("ProcedureType", out var t) ? t : null;
            }

            // forms: the leg's, answers saved for it; the consent form filled when proof is required and no token is held
            var requiresProof = await _draft.RequiresProofAsync(claim, ct);
            var forms = new List<NhcxFormIn>();
            var formDocIds = new HashSet<int>();
            var allDocs = await _db.NhcxClaimDocuments.Where(d => d.ClaimId == claim.Id).ToListAsync(ct);
            foreach (var f in await _draft.LegFormsAsync(claim, ct, leg))
            {
                if (f.Missing) continue;
                if (f.Consent && (holdsToken || !requiresProof)) continue;
                var answers = new List<NhcxAnswerIn>();
                foreach (var q in f.Items.Where(i => i.LinkId != null))
                {
                    f.Answers.TryGetValue(q.LinkId!, out var a);
                    if (string.IsNullOrWhiteSpace(a) && f.Consent)
                        a = q.Initial ?? q.Options.FirstOrDefault() ?? (string.Equals(q.Type, "boolean", StringComparison.OrdinalIgnoreCase) ? "yes" : null);
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    NhcxDocIn? file = null;
                    if (string.Equals(q.Type, "attachment", StringComparison.OrdinalIgnoreCase) && int.TryParse(a, out var docId)
                        && allDocs.FirstOrDefault(d => d.Id == docId) is { } doc)
                    {
                        file = new NhcxDocIn(doc.Code, doc.Category, doc.Label ?? doc.Filename, doc.ContentType, doc.Data);
                        formDocIds.Add(doc.Id);
                    }
                    answers.Add(new NhcxAnswerIn(q.LinkId!, q.Text, q.Type, a!, file));
                }
                forms.Add(new NhcxFormIn(f.Url, f.Title, f.Kind, answers));
            }

            // the pre-authorisation carries what it has not sent yet; the claim carries its whole stage, and a query answer what is new
            var answering = kind.EndsWith("_query_response", StringComparison.Ordinal);
            var carried = allDocs.Where(d => d.Stage == leg && !formDocIds.Contains(d.Id) && (leg == "claim" && !answering || d.SentAt == null))
                .OrderBy(d => d.Id).ToList();
            var known = new HashSet<string>(NhcxFhir.CommonDocumentCodes.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var n in await _draft.NamedDocumentsAsync(claim, ct, leg)) known.Add(n.Code);

            PatientRegistration? reg = claim.PatientId == null ? null
                : await _db.PatientRegistrations.AsNoTracking().FirstOrDefaultAsync(p => p.RegistrationId == claim.PatientId, ct);
            var gov = !string.IsNullOrWhiteSpace(behaviour.ProgrammeCode);
            var factors = (behaviour.ProcedureFactors ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : (decimal?)null)
                .Where(v => v.HasValue).Select(v => v!.Value).ToList();
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == claim.HospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);

            var input = new NhcxClaimInput
            {
                Kind = kind,
                ClaimNo = claim.ClaimNo,
                AdmissionDate = claim.AdmissionDate.Value.Date,
                EndDate = claim.ExpectedDischargeDate?.Date,
                Created = _now(),
                Patient = new NhcxClaimPatient(claim.MemberId, claim.AbhaNumber ?? reg?.AbhaId, claim.BeneficiaryName ?? reg?.FullName,
                    claim.MobileNumber ?? reg?.Mobile, claim.PatientGender ?? reg?.Sex,
                    claim.PatientDob ?? reg?.DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                Facility = new NhcxFacilityRef(view.EffectiveHfrId!, name ?? view.EffectiveHfrId!),
                Payer = new NhcxPayerRef(NhcxEligibility.FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? string.Empty, claim.PayerName),
                PolicyCode = claim.PolicyCode,
                Diagnoses = dx.Select(d => new NhcxDx(d.Icd10Code, d.Icd10Display, d.SnomedCode, d.SnomedDisplay, d.DxType)).ToList(),
                CareTeam = care,
                Lines = lines.Select(l => new NhcxClaimLineIn(l.Kind, l.Code, l.Display, l.CategoryCode, l.CategoryDisplay, l.Quantity, l.Amount,
                    l.ParentCode, l.Seq, l.Kind == "Procedure" ? ProcedureType(l) : null)).ToList(),
                ProgrammeCode = gov ? behaviour.ProgrammeCode : null,
                ProgrammeDisplay = gov ? behaviour.ProgrammeDisplay : null,
                Factors = factors,
                Documents = carried.Select(d => new NhcxDocIn(d.Code, d.Category, d.Label ?? d.Filename, d.ContentType, d.Data)).ToList(),
                KnownDocumentCodes = known,
                Forms = forms,
                Reply = reply,
            };
            return (input, view.EffectiveParticipantCode!, carried);
        }

        // ================= the send card =================

        public async Task<NhcxPreauthView> ViewAsync(NhcxClaim claim, CancellationToken ct)
        {
            var p = await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(x => x.ClaimId == claim.Id, ct);
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).ToListAsync(ct);
            string? kind = null, refusal = null;
            try { kind = await SendKindAsync(claim, p, ct); }
            catch (NhcxSettingsException ex) { refusal = ex.Message; }
            var added = p is { Status: "approved" or "partial" } ? await AddedAsync(claim, p, ct) : Array.Empty<NhcxAddedLine>();
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            NhcxClaimVerdict? verdict = null;
            if (!string.IsNullOrWhiteSpace(p?.ResponseJson))
                try { verdict = NhcxFhir.ReadClaimResponse((JsonNode.Parse(p!.ResponseJson!) as JsonObject)!); } catch (Exception) { }
            JsonNode? items = null;
            if (!string.IsNullOrWhiteSpace(p?.ItemsJson)) try { items = JsonNode.Parse(p!.ItemsJson!); } catch (JsonException) { }
            var acknowledged = p?.Status == "submitting" && p.ResponseJson != null;
            return new NhcxPreauthView(p?.Status, kind, kind == null ? null : Label(kind, added.Sum(a => a.Amount)), refusal, claim.PreauthSavedAt != null,
                p?.SubmittedAt, p?.SettledAt, p?.ErrorMessage, p?.PreauthRef, p?.Outcome, p?.Adjudication, p?.Disposition, p?.RequestedAmount,
                p?.ApprovedAmount, p?.EligibleAmount, p?.EnhancementNo, p?.SubmissionKind, p?.ReplyText, p?.QueryNote, items,
                verdict?.Errors ?? new List<string>(), verdict?.Notes ?? new List<string>(), verdict?.Letters, added, acknowledged,
                behaviour.QueryMode, claim.PayerName, Math.Round(lines.Sum(l => l.Amount), 2), lines.Count(l => l.Kind != "Stratification"));
        }
    }

    /// <summary>
    /// C5, the payer's replies to a pre-authorisation on its thread: an acknowledgement, perhaps a query, then the decision.
    /// Every reply the leg has not already taken in is applied; a redelivery (same api call id) is ignored. A cancelled leg
    /// ignores everything; while a cancel is out, only a ClaimResponse adjudicated cancelled is applied.
    /// </summary>
    public sealed class NhcxPreauthCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly ILogger<NhcxPreauthCallback> _logger;

        public NhcxPreauthCallback(AppDbContext db, ILogger<NhcxPreauthCallback> logger)
        {
            _db = db;
            _logger = logger;
        }

        public string Name => "C5";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPreauths.Where(p => p.CorrelationId == correlationId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
            if (row == null) return await QuoteAsync(envelope, correlationId, ct);
            if (row.Status == "cancelled") return NhcxOutcome.Ignored;
            var headers = envelope["jwe_headers"] as JsonObject;
            var apiCallId = NhcxFhir.Str(headers?[NhcxProtocol.ApiCallId]) ?? string.Empty;

            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                DoorRefusal(row, NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject()));
                await UnmarkAsync(correlationId, ct);
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            var body = NhcxCallbackRules.Payload(envelope);
            var parsed = NhcxFhir.ReadClaimResponse(body); // rejects before any write

            if (row.Status == "cancelling")
            {
                if (parsed.Adjudication != "cancelled") return NhcxOutcome.Ignored;
                row.Status = "cancelled";
                row.SettledAt = DateTimeOffset.UtcNow;
                row.ErrorMessage = null;
                row.Outcome = parsed.Outcome;
                row.Adjudication = parsed.Adjudication;
                row.Disposition = parsed.Disposition;
                row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
                row.ResponseJson = body.ToJsonString();
                await NhcxCancelCallback.RetireAsync(_db, row, ct);
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            if (NhcxCallbackRules.AlreadyApplied(row.ApiCallId, row.Status, row.Outcome, row.Adjudication, apiCallId, parsed.Outcome, parsed.Adjudication))
                return NhcxOutcome.Ignored;

            var status = NhcxFhir.StatusOn(NhcxFhir.Str(headers?[NhcxProtocol.WorkflowId]), NhcxFhir.Str(headers?[NhcxProtocol.Status]), parsed);
            if (status == "error")
            {
                DoorRefusal(row, NhcxFhir.ErrorText(parsed));
                row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
                row.ResponseJson = body.ToJsonString();
                await UnmarkAsync(correlationId, ct);
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            if (status == "rejected" && row.SubmissionKind is "enhancement" or "enhancement_resubmit")
            {
                // the payer denies the enhancement only: the approved pre-authorisation and its amounts stand
                row.Status = "approved";
                row.ErrorMessage = parsed.QueryNote ?? parsed.Disposition ?? NhcxFhir.ErrorText(parsed);
                row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
                row.SettledAt = DateTimeOffset.UtcNow;
                row.ResponseJson = body.ToJsonString();
                await SaveAsync(row, ct);
                return NhcxOutcome.Settled;
            }
            row.Status = status;
            row.Outcome = parsed.Outcome;
            row.Adjudication = parsed.Adjudication;
            row.Disposition = parsed.Disposition;
            if (!string.IsNullOrWhiteSpace(parsed.PreauthRef)) row.PreauthRef = parsed.PreauthRef;
            row.ApprovedAmount = parsed.ApprovedAmount;
            row.EligibleAmount = parsed.EligibleAmount;
            row.SubmittedAmount = parsed.SubmittedAmount;
            row.ItemsJson = parsed.Items.Count == 0 ? null : parsed.Items.ToJsonString();
            row.QueryNote = parsed.QueryNote;
            row.ApiCallId = apiCallId.Length > 0 ? apiCallId : null;
            row.SettledAt = status == "submitting" ? null : DateTimeOffset.UtcNow;
            row.ErrorMessage = null;
            row.ResponseJson = body.ToJsonString();
            row.ThreadCorrelationId = row.CorrelationId;
            await SaveAsync(row, ct);
            _logger.LogInformation("NHCX pre-authorisation reply on case {Claim}: {Status}", row.ClaimId, status);
            return NhcxOutcome.Settled;
        }

        private static void DoorRefusal(NhcxClaimPreauth row, string message)
        {
            row.Status = row.SubmissionKind is "enhancement" or "enhancement_resubmit" ? "approved" : "error";
            row.ErrorMessage = message;
            if (!string.IsNullOrEmpty(row.ThreadCorrelationId)) row.CorrelationId = row.ThreadCorrelationId;
        }

        /// <summary>A refused send delivered nothing: its documents go with the next send (D28).</summary>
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

        private async Task SaveAsync(NhcxClaimPreauth row, CancellationToken ct)
        {
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, row.ClaimId, ct);
        }

        /// <summary>A reply to a quote written before predetermination was retired (D19): applied once.</summary>
        private async Task<string> QuoteAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            var row = await _db.NhcxClaimPredeterminations.Where(p => p.CorrelationId == correlationId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct);
            if (row == null) return NhcxOutcome.Unmatched;
            if (row.Status != "asking" && !NhcxCallbackRules.FailedSend(row.Status, row.ErrorMessage)) return NhcxOutcome.Ignored;
            if (NhcxCallbackRules.IsProtocolResponse(envelope))
            {
                row.Status = "error";
                row.ErrorMessage = NhcxCallbackRules.Rejection(envelope["fhir"] as JsonObject ?? new JsonObject());
                await _db.SaveChangesAsync(ct);
                return NhcxOutcome.Settled;
            }
            var parsed = NhcxFhir.ReadClaimResponse(NhcxCallbackRules.Payload(envelope));
            row.Status = "answered";
            row.AnsweredAt = DateTimeOffset.UtcNow;
            row.ErrorMessage = null;
            row.Outcome = parsed.Outcome;
            row.Adjudication = parsed.Adjudication;
            await _db.SaveChangesAsync(ct);
            return NhcxOutcome.Settled;
        }
    }
}
