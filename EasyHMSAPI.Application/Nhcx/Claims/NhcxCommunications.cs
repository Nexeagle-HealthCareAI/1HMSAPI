using System;
using System.Collections.Generic;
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
    public sealed record NhcxMessageRow(int Id, string Stage, string Kind, string Status, DateTimeOffset ReceivedAt, string? SenderCode,
        string? ClaimRef, string? ReasonCode, string? ReasonWords, IReadOnlyList<string> Questions, string? Remarks, string? ReplyText,
        IReadOnlyList<NhcxDocumentRow> ReplyDocuments, IReadOnlyList<NhcxLineNote> ReplyItems, DateTimeOffset? AnsweredAt,
        DateTimeOffset? AcknowledgedAt, string? ErrorMessage);

    public sealed record NhcxLegItem(int Sequence, string? Code, string? Display);

    /// <summary>The Communication tab (S10): the messages per leg, and what a reply can carry.</summary>
    public sealed record NhcxCommunicationView(IReadOnlyList<NhcxMessageRow> Preauth, IReadOnlyList<NhcxMessageRow> Claim, int OpenQueries,
        IReadOnlyList<NhcxDocumentRow> Documents, IReadOnlyList<NhcxNamedDocument> Named, IReadOnlyList<NhcxLegItem> PreauthItems,
        IReadOnlyList<NhcxLegItem> ClaimItems, IReadOnlyDictionary<string, string> Codes, bool ResubmitMode, string? PayerName);

    /// <summary>What the desk sends with a reply.</summary>
    public sealed class NhcxReplyInput
    {
        public string? Text { get; set; }
        public List<int> DocumentIds { get; } = new();
        public List<NhcxUpload> Files { get; } = new();
        public string? FilesCode { get; set; }
        public string? FilesLabel { get; set; }
        public Dictionary<string, NhcxUpload> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, string> Notes { get; } = new();
    }

    /// <summary>
    /// A7: the answer to a payer's question (a Communication on the request's own thread, with the files and line notes) and the
    /// acknowledgement of a notification (the payer's bundle sent back with its Task completed). Both go on
    /// communication/on_request as response.complete. Refusals are <see cref="NhcxSettingsException"/>s with the desk's words.
    /// </summary>
    public sealed class NhcxCommunications
    {
        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly NhcxPreauthDraft _draft;
        private readonly ILogger<NhcxCommunications> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxCommunications(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings,
            NhcxPayerConfigs payers, NhcxPreauthDraft draft, ILogger<NhcxCommunications> logger, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _draft = draft;
            _logger = logger;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        // ================= the tab =================

        public async Task<NhcxCommunicationView> ViewAsync(NhcxClaim claim, CancellationToken ct)
        {
            var rows = await _db.NhcxClaimQueries.AsNoTracking().Where(q => q.ClaimId == claim.Id)
                .OrderByDescending(q => q.ReceivedAt).ThenByDescending(q => q.Id).ToListAsync(ct);
            var docs = await _db.NhcxClaimDocuments.AsNoTracking().Where(d => d.ClaimId == claim.Id).OrderBy(d => d.Id)
                .Select(d => new NhcxDocumentRow(d.Id, d.Filename, d.ContentType, d.Label, d.Code, d.Stage, d.Size, d.UploadedAt, d.Source, d.SentAt, d.SentKind))
                .ToListAsync(ct);
            var byId = docs.ToDictionary(d => d.Id);
            NhcxMessageRow Shape(NhcxClaimQuery q) => new(q.Id, q.Stage, q.Kind, q.Status, q.ReceivedAt, q.SenderCode, q.ClaimRef, q.ReasonCode,
                q.ReasonCode == null ? null : NhcxFhir.ReasonWords.TryGetValue(q.ReasonCode, out var w) ? w : q.ReasonCode,
                ReadList<string>(q.QuestionsJson), q.Remarks, q.ReplyText,
                ReadList<int>(q.ReplyDocumentsJson).Where(byId.ContainsKey).Select(i => byId[i]).ToList(),
                ReadList<NhcxLineNote>(q.ReplyItemsJson), q.AnsweredAt, q.AcknowledgedAt, q.ErrorMessage);
            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            return new NhcxCommunicationView(
                rows.Where(r => r.Stage != "claim").Select(Shape).ToList(),
                rows.Where(r => r.Stage == "claim").Select(Shape).ToList(),
                rows.Count(NhcxCaseStage.IsOpenQuery),
                docs, await _draft.NamedDocumentsAsync(claim, ct),
                await LegItemsAsync(claim, "preauth", ct), await LegItemsAsync(claim, "claim", ct),
                NhcxFhir.CommonDocumentCodes,
                string.Equals(behaviour.QueryMode, "resubmit", StringComparison.OrdinalIgnoreCase), claim.PayerName);
        }

        /// <summary>The queried leg's items as last sent (Claim.item), else the case's lines in order.</summary>
        public async Task<List<NhcxLegItem>> LegItemsAsync(NhcxClaim claim, string stage, CancellationToken ct)
        {
            var sent = await LegBundleAsync(claim, stage, ct);
            var claimRes = (sent?["entry"] as JsonArray)?.OfType<JsonObject>().Select(e => e["resource"] as JsonObject)
                .FirstOrDefault(r => NhcxFhir.Str(r?["resourceType"]) == "Claim");
            if (claimRes?["item"] is JsonArray items)
                return items.OfType<JsonObject>().Select(i => new NhcxLegItem(
                    int.TryParse(i["sequence"]?.ToString(), out var n) ? n : 0,
                    NhcxFhir.Str(i["productOrService"]?["coding"]?[0]?["code"]),
                    NhcxFhir.Str(i["productOrService"]?["coding"]?[0]?["display"]) ?? NhcxFhir.Str(i["productOrService"]?["text"])))
                    .Where(i => i.Sequence > 0).ToList();
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ThenBy(l => l.Id).ToListAsync(ct);
            return lines.Select((l, i) => new NhcxLegItem(i + 1, l.Code, l.Display)).ToList();
        }

        private async Task<JsonObject?> LegBundleAsync(NhcxClaim claim, string stage, CancellationToken ct)
        {
            var claimJson = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.RequestJson).FirstOrDefaultAsync(ct);
            var preauthJson = await _db.NhcxClaimPreauths.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.RequestJson).FirstOrDefaultAsync(ct);
            JsonObject? Parse(string? j) { try { return string.IsNullOrWhiteSpace(j) ? null : JsonNode.Parse(j) as JsonObject; } catch (JsonException) { return null; } }
            bool HasClaim(JsonObject? b) => (b?["entry"] as JsonArray)?.Any(e => NhcxFhir.Str(e?["resource"]?["resourceType"]) == "Claim") == true;
            var (first, second) = stage == "claim" ? (Parse(claimJson), Parse(preauthJson)) : (Parse(preauthJson), Parse(claimJson));
            return HasClaim(first) ? first : HasClaim(second) ? second : null;
        }

        // ================= reply =================

        public async Task<string> ReplyAsync(NhcxClaim claim, int queryId, NhcxReplyInput input, CancellationToken ct)
        {
            var asked = await _db.NhcxClaimQueries.FirstOrDefaultAsync(q => q.Id == queryId, ct)
                        ?? throw new NhcxSettingsException("Query not found.", 404);
            if (asked.ClaimId != claim.Id) throw new NhcxSettingsException("That query is not on this claim.", 404);
            if (asked.Kind != "query")
                throw new NhcxSettingsException("That message is not a question: a notification is acknowledged and a note is read, neither takes an answer.");

            // new files are filed on the claim first, at the queried leg's stage; one bad file refuses the whole reply
            var general = string.IsNullOrWhiteSpace(input.FilesCode) ? "CD" : input.FilesCode!.Trim().ToUpperInvariant();
            if (input.Files.Count > 0 && !NhcxFhir.CommonDocumentCodes.ContainsKey(general)) throw new NhcxSettingsException("Choose what the file is filed as.");
            var named = input.Named.Count == 0 ? new Dictionary<string, NhcxNamedDocument>(StringComparer.OrdinalIgnoreCase)
                : (await _draft.NamedDocumentsAsync(claim, ct)).ToDictionary(n => n.Code, StringComparer.OrdinalIgnoreCase);
            foreach (var (code, file) in input.Named)
            {
                if (!named.ContainsKey(code)) throw new NhcxSettingsException("That is not a document the payer named on this claim.");
                NhcxPreauthDraft.CheckFile(file);
            }
            foreach (var f in input.Files) NhcxPreauthDraft.CheckFile(f);
            var fresh = new List<NhcxClaimDocument>();
            foreach (var (code, file) in input.Named)
                fresh.Add(_draft.NewDocument(claim, file, named[code].Display ?? named[code].Code, named[code].Code, "INV", asked.Stage));
            foreach (var f in input.Files)
                fresh.Add(_draft.NewDocument(claim, f, string.IsNullOrWhiteSpace(input.FilesLabel) ? NhcxFhir.CommonDocumentCodes[general] : input.FilesLabel!.Trim(), general, null, asked.Stage));
            if (fresh.Count > 0)
            {
                _db.NhcxClaimDocuments.AddRange(fresh);
                await _db.SaveChangesAsync(ct);
            }
            var documentIds = input.DocumentIds.Concat(fresh.Select(d => d.Id)).Distinct().ToList();

            var (facility, sender) = await PartiesAsync(claim, "Set the facility's HFR ID and NHCX participant code under Settings before answering a query.", ct);
            var items = await LegItemsAsync(claim, asked.Stage, ct);
            var notes = new List<NhcxLineNote>();
            foreach (var (seq, note) in input.Notes.OrderBy(n => n.Key))
            {
                if (string.IsNullOrWhiteSpace(note)) continue;
                var item = items.FirstOrDefault(i => i.Sequence == seq) ?? throw new NhcxSettingsException("A line note names an item the payer was not sent.");
                notes.Add(new NhcxLineNote(seq, item.Code, item.Display, note.Trim()));
            }
            var text = (input.Text ?? string.Empty).Trim();
            if (text.Length == 0 && documentIds.Count == 0 && notes.Count == 0)
                throw new NhcxSettingsException("Write a reply or attach a document, an empty answer tells the payer nothing.");
            var docs = await _db.NhcxClaimDocuments.Where(d => documentIds.Contains(d.Id)).ToListAsync(ct);
            if (docs.Count != documentIds.Count || docs.Any(d => d.ClaimId != claim.Id))
                throw new NhcxSettingsException("One of the chosen documents is not on this claim.");
            var files = documentIds.Select(id => docs.First(d => d.Id == id))
                .Select(d => new NhcxReplyFile(d.ContentType, d.Label ?? d.Filename, d.UploadedAt, d.Data, d.Code)).ToList();

            var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            var message = NhcxFhir.ReadPayerMessage(Parse(asked.RequestJson) ?? new JsonObject());
            var payer = Payer(claim);
            var now = _now();
            var bundle = string.Equals(behaviour.CommunicationReply, "pmjay", StringComparison.OrdinalIgnoreCase)
                ? NhcxFhir.PmjayReply(message, Parse(asked.RequestJson), claim.ClaimNo, asked.ClaimRef, behaviour.PayerSystem ?? NhcxFhir.Base,
                    text, files, notes, facility, payer, asked.Stage, now)
                : NhcxFhir.GenericReply(message, Parse(asked.RequestJson), await LegBundleAsync(claim, asked.Stage, ct), claim.ClaimNo, asked.ClaimRef,
                    asked.Id, behaviour.PayerSystem ?? NhcxFhir.Base, asked.ReasonCode, text, files, notes, facility, payer, asked.Stage, now);

            var configured = NhcxPayerConfigs.WorkflowIdOrNull(behaviour, asked.Stage == "claim" ? "communication_claim" : "communication_preauth");
            var workflow = !string.IsNullOrWhiteSpace(configured) ? configured : await FallbackWorkflowAsync(asked, claim, ct);
            asked.ReplyText = text.Length == 0 ? null : text;
            asked.ReplyDocumentsJson = JsonSerializer.Serialize(documentIds);
            asked.ReplyItemsJson = notes.Count == 0 ? null : JsonSerializer.Serialize(notes);
            asked.ReplyWorkflowId = workflow;
            var (txn, corr, failed) = await SendAsync(asked, claim, bundle, workflow, sender, ct);
            asked.ReplyTxnId = txn ?? asked.ReplyTxnId;
            asked.ReplyCorrelationId = corr ?? asked.ReplyCorrelationId;
            if (failed != null)
            {
                asked.Status = "error";
                asked.ErrorMessage = failed;
                await _db.SaveChangesAsync(ct);
                await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
                throw new NhcxSettingsException(failed, 502);
            }
            asked.Status = "answered";
            asked.ErrorMessage = null;
            asked.AnsweredAt = now;
            asked.ReplyJson = bundle.ToJsonString();
            foreach (var d in docs) { d.SentAt = now; d.SentKind = "communication"; d.SentCorrelationId = asked.CorrelationId; }
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            var fromClaim = documentIds.Count - fresh.Count;
            return documentIds.Count == 0 ? "Reply sent to the payer."
                : $"Reply sent to the payer. Sent with {fromClaim} document(s) from the claim and {fresh.Count} new document(s).";
        }

        // ================= acknowledgement =================

        public async Task<string> AcknowledgeAsync(int queryId, NhcxClaim? onClaim, CancellationToken ct)
        {
            var asked = await _db.NhcxClaimQueries.FirstOrDefaultAsync(q => q.Id == queryId, ct)
                        ?? throw new NhcxSettingsException("Query not found.", 404);
            if (onClaim != null && asked.ClaimId != onClaim.Id) throw new NhcxSettingsException("That message is not on this claim.", 404);
            if (asked.Kind != "notification")
                throw new NhcxSettingsException("Only a notification is acknowledged; a query is answered from the communication tab.");
            var claim = onClaim ?? await _db.NhcxClaims.FirstAsync(c => c.Id == asked.ClaimId, ct);
            string? failed;
            JsonObject? bundle = null;
            try
            {
                var (facility, sender) = await PartiesAsync(claim, "Set the facility's HFR ID and NHCX participant code under Settings first.", ct);
                var behaviour = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
                bundle = NhcxFhir.Acknowledgement(Parse(asked.RequestJson) ?? new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray() },
                    claim.ClaimNo, asked.Id, behaviour.PayerSystem ?? NhcxFhir.Base, asked.ReasonCode, facility, Payer(claim), _now());
                var (txn, corr, sendFailed) = await SendAsync(asked, claim, bundle, await FallbackWorkflowAsync(asked, claim, ct), sender, ct);
                asked.ReplyTxnId = txn ?? asked.ReplyTxnId;
                asked.ReplyCorrelationId = corr ?? asked.ReplyCorrelationId;
                failed = sendFailed;
            }
            catch (NhcxSettingsException ex) { failed = ex.Message; }
            if (failed != null)
            {
                asked.Status = "error";
                asked.ErrorMessage = failed;
                await _db.SaveChangesAsync(ct);
                throw new NhcxSettingsException(failed, 502);
            }
            asked.Status = "acknowledged";
            asked.ErrorMessage = null;
            asked.AcknowledgedAt = _now();
            asked.ReplyJson = bundle!.ToJsonString();
            await _db.SaveChangesAsync(ct);
            return "Acknowledgement sent to the payer.";
        }

        // ================= helpers =================

        /// <summary>The request's own workflow id, else the queried leg's thread, else the claim number.</summary>
        private async Task<string> FallbackWorkflowAsync(NhcxClaimQuery asked, NhcxClaim claim, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(asked.WorkflowId)) return asked.WorkflowId!;
            var leg = asked.Stage == "claim"
                ? await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.CorrelationId).FirstOrDefaultAsync(ct)
                : await _db.NhcxClaimPreauths.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.CorrelationId).FirstOrDefaultAsync(ct);
            return string.IsNullOrWhiteSpace(leg) ? claim.ClaimNo : leg!;
        }

        private async Task<(string? Txn, string? Corr, string? Failed)> SendAsync(NhcxClaimQuery asked, NhcxClaim claim, JsonObject bundle,
            string workflow, string sender, CancellationToken ct)
        {
            _eligibility.RequireGateway();
            var recipient = NhcxEligibility.FirstNonEmpty(asked.SenderCode, claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to answer.");
            try
            {
                return await _eligibility.SendAsync("v1/communication/on_request", bundle, recipient, workflow,
                    new Dictionary<string, string> { [NhcxProtocol.SenderCode] = sender }, claim, ct,
                    status: NhcxProtocol.ResponseComplete, correlationId: asked.CorrelationId);
            }
            catch (NhcxSettingsException ex) { return (null, null, ex.Message); }
        }

        private async Task<(NhcxFacilityRef Facility, string Sender)> PartiesAsync(NhcxClaim claim, string refusal, CancellationToken ct)
        {
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId) || string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException(refusal);
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == claim.HospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);
            return (new NhcxFacilityRef(view.EffectiveHfrId!, name ?? view.EffectiveHfrId!), view.EffectiveParticipantCode!);
        }

        private NhcxPayerRef Payer(NhcxClaim claim)
            => new(NhcxEligibility.FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? string.Empty, claim.PayerName);

        private static JsonObject? Parse(string? json)
        {
            try { return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject; }
            catch (JsonException) { return null; }
        }

        private static List<T> ReadList<T>(string? json)
        {
            try { return string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<List<T>>(json) ?? new(); }
            catch (JsonException) { return new(); }
        }
    }

    /// <summary>
    /// C9: a payer speaking first on communication/request. A CommunicationRequest is filed as a query (the desk answers it) or a
    /// notification (acknowledged at once); a bare Communication is a note. Matched to the case by the numbers it names, then a
    /// request already held, then its thread, then its workflow id against a leg's thread.
    /// </summary>
    public sealed class NhcxCommunicationCallback : INhcxLegCallback
    {
        private readonly AppDbContext _db;
        private readonly NhcxPayerConfigs _payers;
        private readonly NhcxCommunications _communications;
        private readonly ILogger<NhcxCommunicationCallback> _logger;

        public NhcxCommunicationCallback(AppDbContext db, NhcxPayerConfigs payers, NhcxCommunications communications, ILogger<NhcxCommunicationCallback> logger)
        {
            _db = db;
            _payers = payers;
            _communications = communications;
            _logger = logger;
        }

        public string Name => "C9";

        public async Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
        {
            if (NhcxCallbackRules.IsProtocolResponse(envelope)) return NhcxOutcome.Ignored;
            var body = NhcxCallbackRules.Payload(envelope);
            var headers = envelope["jwe_headers"] as JsonObject;
            var sender = NhcxFhir.Str(headers?[NhcxProtocol.SenderCode]);
            var workflow = NhcxFhir.Str(headers?[NhcxProtocol.WorkflowId]);
            var m = NhcxFhir.ReadPayerMessage(body);
            if (m.Request != null) return await RecordQueryAsync(m, body, correlationId, sender, workflow, ct);
            if (m.Note != null) return await RecordNoteAsync(m, body, correlationId, sender, workflow, ct);
            return NhcxOutcome.Ignored;
        }

        private async Task<string> RecordQueryAsync(NhcxPayerMessage m, JsonObject body, string? corr, string? sender, string? workflow, CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(corr) && await _db.NhcxClaimQueries.AnyAsync(q => q.CorrelationId == corr, ct)) return NhcxOutcome.Ignored;
            var (claim, stage) = await MatchAsync(m.References, corr, workflow, ct);
            if (claim == null) return NhcxOutcome.Unmatched;
            var sendersAdapter = await _payers.ResolveAsync(claim.HospitalId, string.IsNullOrWhiteSpace(sender) ? claim.PayerId : sender, ct);
            var resubmit = string.Equals(sendersAdapter.QueryMode, "resubmit", StringComparison.OrdinalIgnoreCase);
            if (resubmit && workflow is "24" or "241") stage = "preauth";
            if (resubmit && workflow is "27" or "263") stage = "claim";
            stage ??= await LegAskedAboutAsync(claim.Id, ct);
            var kind = NhcxFhir.Classify(sendersAdapter.QueryMode, m.Reason, m.Intent);
            var row = new NhcxClaimQuery
            {
                ClaimId = claim.Id, Stage = stage, Kind = kind, ReasonCode = m.Reason,
                CorrelationId = string.IsNullOrEmpty(corr) ? null : corr, RequestId = m.Id, ClaimRef = m.ClaimRef,
                SenderCode = sender, WorkflowId = workflow, ReceivedAt = DateTimeOffset.UtcNow, Status = "open",
                Remarks = m.Questions.Count == 0 ? null : string.Join("\n", m.Questions),
                QuestionsJson = JsonSerializer.Serialize(m.Questions), RequestJson = body.ToJsonString(),
            };
            _db.NhcxClaimQueries.Add(row);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.Entry(row).State = EntityState.Detached; return NhcxOutcome.Ignored; }
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            if (kind == "notification")
            {
                try { await _communications.AcknowledgeAsync(row.Id, null, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("NHCX notification {Query} on case {Claim} not acknowledged: {Why}", row.Id, claim.ClaimNo, ex.Message);
                }
            }
            return NhcxOutcome.Settled;
        }

        private async Task<string> RecordNoteAsync(NhcxPayerMessage m, JsonObject body, string? corr, string? sender, string? workflow, CancellationToken ct)
        {
            var (claim, stage) = await MatchAsync(m.References, corr, workflow, ct);
            if (claim == null) return NhcxOutcome.Unmatched;
            if (m.Id != null && await _db.NhcxClaimQueries.AnyAsync(q => q.ClaimId == claim.Id && q.Kind == "note" && q.RequestId == m.Id, ct))
                return NhcxOutcome.Ignored;
            var thread = !string.IsNullOrEmpty(corr) && !await _db.NhcxClaimQueries.AnyAsync(q => q.CorrelationId == corr, ct) ? corr : null;
            _db.NhcxClaimQueries.Add(new NhcxClaimQuery
            {
                ClaimId = claim.Id, Stage = stage ?? await LegAskedAboutAsync(claim.Id, ct), Kind = "note", ReasonCode = m.Reason,
                CorrelationId = thread, RequestId = m.Id, ClaimRef = m.ClaimRef, SenderCode = sender, WorkflowId = workflow,
                ReceivedAt = DateTimeOffset.UtcNow, Status = "noted",
                Remarks = m.Questions.Count == 0 ? null : string.Join("\n", m.Questions),
                QuestionsJson = JsonSerializer.Serialize(m.Questions), RequestJson = body.ToJsonString(),
            });
            await _db.SaveChangesAsync(ct);
            return NhcxOutcome.Settled;
        }

        /// <summary>C9 matching, first hit wins; the workflow id still names the leg when an earlier step found the case.</summary>
        private async Task<(NhcxClaim? Claim, string? Stage)> MatchAsync(IReadOnlyList<string> refs, string? corr, string? workflow, CancellationToken ct)
        {
            NhcxClaim? claim = null;
            string? stage = null;
            foreach (var r in refs)
            {
                claim = await _db.NhcxClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimNo == r, ct);
                if (claim != null) break;
            }
            if (claim == null)
                foreach (var r in refs)
                {
                    var id = await _db.NhcxClaimSubmissions.Where(s => s.ClaimRef == r).Select(s => (int?)s.ClaimId).FirstOrDefaultAsync(ct)
                             ?? await _db.NhcxClaimPreauths.Where(s => s.ClaimRef == r).Select(s => (int?)s.ClaimId).FirstOrDefaultAsync(ct);
                    if (id != null) { claim = await _db.NhcxClaims.AsNoTracking().FirstAsync(c => c.Id == id, ct); break; }
                }
            if (claim == null)
                foreach (var r in refs)
                {
                    var held = await _db.NhcxClaimQueries.AsNoTracking().Where(q => q.RequestId == r).OrderByDescending(q => q.Id).FirstOrDefaultAsync(ct);
                    if (held != null) { claim = await _db.NhcxClaims.AsNoTracking().FirstAsync(c => c.Id == held.ClaimId, ct); stage = held.Stage; break; }
                }
            claim ??= await NhcxCallbackDoor.ClaimForCorrelationAsync(_db, corr, ct);
            if (!string.IsNullOrWhiteSpace(workflow))
            {
                var sub = await _db.NhcxClaimSubmissions.AsNoTracking().FirstOrDefaultAsync(s => s.CorrelationId == workflow, ct);
                var pre = sub == null ? await _db.NhcxClaimPreauths.AsNoTracking().FirstOrDefaultAsync(s => s.CorrelationId == workflow, ct) : null;
                var legClaimId = sub?.ClaimId ?? pre?.ClaimId;
                if (legClaimId != null && (claim == null || claim.Id == legClaimId))
                {
                    claim ??= await _db.NhcxClaims.AsNoTracking().FirstAsync(c => c.Id == legClaimId, ct);
                    stage = sub != null ? "claim" : "preauth";
                }
            }
            return (claim, stage);
        }

        private async Task<string> LegAskedAboutAsync(int claimId, CancellationToken ct)
        {
            var status = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claimId).Select(s => s.Status).FirstOrDefaultAsync(ct);
            return !string.IsNullOrEmpty(status) && status != "draft" ? "claim" : "preauth";
        }
    }
}
