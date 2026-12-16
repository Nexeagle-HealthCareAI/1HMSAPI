using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// The NHCX claims desk (NHA nhcx-full phases 4 and 5): the claim list (S5), the policy search and the opening of a case
    /// behind the validation gate (S1, S2, S2.1), one case's overview (S6, S3), the discovery page (S17), the insurance plan
    /// (S7) and the line items with the benefits and authorisation-requirements checks (S8). Every route takes the
    /// hospitalId, which the hospital access filter checks against the user's memberships.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [Authorize]
    [Route("claims")]
    public class ClaimsController : ControllerBase
    {
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxClaimQueries _queries;
        private readonly NhcxParticipantMaster _participants;
        private readonly NhcxPlans _plans;
        private readonly NhcxLines _lines;
        private readonly NhcxPreauthDraft _draft;
        private readonly NhcxPreauths _preauths;
        private readonly NhcxCancels _cancels;
        private readonly NhcxBiometrics _bio;
        private readonly NhcxCommunications _communications;
        private readonly NhcxClaimLeg _claimLeg;
        private readonly NhcxPayments _payments;
        private readonly EasyHMSAPI.Application.Services.Interfaces.IAbdmEncryptionService _abhaKey;
        private readonly ILogger<ClaimsController> _logger;

        public ClaimsController(NhcxEligibility eligibility, NhcxClaimQueries queries, NhcxParticipantMaster participants,
            NhcxPlans plans, NhcxLines lines, NhcxPreauthDraft draft, NhcxPreauths preauths, NhcxCancels cancels, NhcxBiometrics bio, NhcxCommunications communications, NhcxClaimLeg claimLeg, NhcxPayments payments,
            EasyHMSAPI.Application.Services.Interfaces.IAbdmEncryptionService abhaKey, ILogger<ClaimsController> logger)
        {
            _bio = bio;
            _communications = communications;
            _claimLeg = claimLeg;
            _payments = payments;
            _abhaKey = abhaKey;
            _cancels = cancels;
            _draft = draft;
            _preauths = preauths;
            _eligibility = eligibility;
            _queries = queries;
            _participants = participants;
            _plans = plans;
            _lines = lines;
            _logger = logger;
        }

        public sealed class OpenRequest
        {
            public string? IdType { get; set; }
            public string? IdValue { get; set; }
            public string? Patient { get; set; }
            public NhcxPolicy? Policy { get; set; }
        }

        public sealed class MemberRequest { public string? MemberId { get; set; } }

        public sealed class FetchRequest { public bool Refresh { get; set; } }

        public sealed class LinesRequest { public List<NhcxLineUpdate> Lines { get; set; } = new(); }

        public sealed class SubmitRequest { public string? Reply { get; set; } }
        public sealed class BioInitRequest { public string? Stage { get; set; } public string? Method { get; set; } }
        public sealed class BioVerifyRequest { public string? Pid { get; set; } public string? AadhaarEncrypted { get; set; } public string? Mobile { get; set; } }
        public sealed class LinkRequest { public Guid AdmissionId { get; set; } }
        public sealed class CancelRequest { public string? Reason { get; set; } public string? Note { get; set; } }

        public sealed class DismissRequest { public string? Code { get; set; } public bool Restore { get; set; } }

        public sealed class DiscoverRequest
        {
            public string? Patient { get; set; }
            public string? PayerCode { get; set; }
            public string? PolicyNo { get; set; }
            public string? MemberId { get; set; }
            public string? Aadhaar { get; set; }
            public string? Mobile { get; set; }
            public string? Abha { get; set; }
            public Guid? CaseId { get; set; }
        }

        // ---------- S5 ----------

        [HttpGet]
        public Task<IActionResult> List([FromQuery] Guid hospitalId, [FromQuery] string? tab, [FromQuery] string? status, [FromQuery] string? payer,
            [FromQuery] string? search, [FromQuery] int page, [FromQuery] string? patient, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _queries.ListAsync(hospitalId, tab, status, payer, search, page <= 0 ? 1 : page, patient, ct)));

        // ---------- S1, S2 ----------

        [HttpGet("patient")]
        public Task<IActionResult> Patient([FromQuery] Guid hospitalId, [FromQuery] string? uhid, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var p = await _queries.PatientAsync(hospitalId, uhid, ct);
            return p == null ? NotFound(new { Success = false, Message = "That patient is not registered in this hospital." }) : Ok(p);
        });

        [HttpGet("policies")]
        public Task<IActionResult> Policies([FromQuery] Guid hospitalId, [FromQuery] string? idType, [FromQuery] string? idValue, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _eligibility.SearchPoliciesAsync(idType, idValue, ct)));

        [HttpPost]
        public Task<IActionResult> Open([FromQuery] Guid hospitalId, [FromBody] OpenRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var (claim, check) = await _eligibility.OpenCaseAsync(hospitalId, body.Policy, body.IdType, body.IdValue, body.Patient, ct);
            return Ok(new { Success = true, Id = claim.ExternalId, Sent = check.Sent, check.Message });
        });

        // ---------- S6, S2.1, S3 ----------

        [HttpGet("{id:guid}")]
        public Task<IActionResult> Get([FromQuery] Guid hospitalId, Guid id, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var claim = await _queries.FindAsync(hospitalId, id, ct);
            if (claim == null) return NotFound(new { Success = false, Message = "Claim not found." });
            await _plans.ReuseOnOpenAsync(claim, ct);
            return Ok(await _queries.ViewAsync(claim, ct));
        });

        [HttpPost("{id:guid}/validate")]
        public Task<IActionResult> Validate([FromQuery] Guid hospitalId, Guid id, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var claim = await _queries.FindAsync(hospitalId, id, ct);
            if (claim == null) return NotFound(new { Success = false, Message = "Claim not found." });
            if (claim.Provisional && claim.Purpose != "discovery")
            {
                var check = await _eligibility.OpenAndValidateAsync(claim, ct);
                return check.Sent ? Ok(new { Success = true, check.Message }) : StatusCode(502, new { Success = false, check.Message });
            }
            if (claim.Purpose == "discovery") await _eligibility.RunCheckAsync(claim, "validation", claim.PolicyCode, claim.MemberId, null, null, ct);
            else await _eligibility.ResendAsync(claim, ct);
            return Ok(new { Success = true, Message = "Eligibility request queued to the payer." });
        });

        [HttpPost("{id:guid}/member")]
        public Task<IActionResult> Member([FromQuery] Guid hospitalId, Guid id, [FromBody] MemberRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var claim = await _queries.FindAsync(hospitalId, id, ct);
            if (claim == null) return NotFound(new { Success = false, Message = "Claim not found." });
            var message = await _eligibility.ChooseMemberAsync(claim, body.MemberId, ct);
            var plan = await _plans.PlanOnCaseCreatedAsync(claim.Id, ct);
            return Ok(new { Success = true, Message = plan == null ? message : $"{message} {plan}" });
        });

        // ---------- S7 insurance plan ----------

        [HttpPost("{id:guid}/plan/fetch")]
        public Task<IActionResult> FetchPlan([FromQuery] Guid hospitalId, Guid id, [FromBody] FetchRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _plans.FetchAsync(claim, body?.Refresh == true, ct) }));

        [HttpGet("{id:guid}/plan")]
        public Task<IActionResult> Plan([FromQuery] Guid hospitalId, Guid id, CancellationToken ct) => OnCase(hospitalId, id, async claim =>
        {
            await _plans.ReuseOnOpenAsync(claim, ct);
            return Ok(await _plans.SummaryAsync(claim, ct));
        });

        [HttpGet("{id:guid}/plan/benefits")]
        public Task<IActionResult> Benefits([FromQuery] Guid hospitalId, Guid id, [FromQuery] string? search, [FromQuery] string? category,
            [FromQuery] string? kind, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _plans.SearchAsync(claim, search, category, kind, 20, ct)));

        [HttpGet("{id:guid}/plan/benefits/{benefitId:int}")]
        public Task<IActionResult> Benefit([FromQuery] Guid hospitalId, Guid id, int benefitId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _plans.BenefitAsync(claim, benefitId, ct)));

        [HttpGet("{id:guid}/plan/forms")]
        public Task<IActionResult> Forms([FromQuery] Guid hospitalId, Guid id, [FromQuery] string? search, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _plans.FormsAsync(claim, search, ct)));

        [HttpGet("{id:guid}/plan/forms/{formId:int}")]
        public Task<IActionResult> Form([FromQuery] Guid hospitalId, Guid id, int formId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _plans.FormAsync(claim, formId, ct)));

        // ---------- S8 line items and the two checks ----------

        [HttpGet("{id:guid}/preauth")]
        public Task<IActionResult> Preauth([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _lines.DeskAsync(claim, ct)));

        [HttpPost("{id:guid}/lines")]
        public Task<IActionResult> AddLine([FromQuery] Guid hospitalId, Guid id, [FromBody] NhcxLineInput body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _lines.AddAsync(claim, body, ct) }));

        [HttpPut("{id:guid}/lines")]
        public Task<IActionResult> UpdateLines([FromQuery] Guid hospitalId, Guid id, [FromBody] LinesRequest body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _lines.UpdateAsync(claim, body.Lines, ct) }));

        [HttpDelete("{id:guid}/lines/{lineId:int}")]
        public Task<IActionResult> RemoveLine([FromQuery] Guid hospitalId, Guid id, int lineId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _lines.RemoveAsync(claim, lineId, ct) }));

        [HttpPost("{id:guid}/auth-requirements")]
        public Task<IActionResult> AuthRequirements([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _lines.RequestAuthAsync(claim, ct) }));

        [HttpPost("{id:guid}/benefits-check")]
        public Task<IActionResult> BenefitsCheck([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _lines.BenefitsCheckAsync(claim, ct) }));

        // ---------- S17 ----------

        [HttpPost("discover")]
        public Task<IActionResult> Discover([FromQuery] Guid hospitalId, [FromBody] DiscoverRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var claim = await _eligibility.DiscoverAsync(hospitalId, body.Patient, body.PayerCode, body.PolicyNo, body.MemberId,
                body.Aadhaar, body.Mobile, body.Abha, body.CaseId, ct);
            return Ok(new { Success = true, Id = claim.ExternalId, Message = "Eligibility request queued to the payer." });
        });

        [HttpPost("{id:guid}/cover")]
        public Task<IActionResult> Cover([FromQuery] Guid hospitalId, Guid id, [FromBody] MemberRequest body, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var claim = await _queries.FindAsync(hospitalId, id, ct);
            if (claim == null) return NotFound(new { Success = false, Message = "Claim not found." });
            var check = await _eligibility.UseCoverAsync(claim, body.MemberId, ct);
            return Ok(new { Success = true, Id = claim.ExternalId, check.Sent, check.Message });
        });

        [HttpGet("discoveries")]
        public Task<IActionResult> Discoveries([FromQuery] Guid hospitalId, [FromQuery] string? patient, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _queries.DiscoveriesAsync(hospitalId, patient, ct)));

        [HttpGet("payers")]
        public Task<IActionResult> Payers([FromQuery] Guid hospitalId, [FromQuery] string? search, CancellationToken ct) => Run(hospitalId, async () =>
        {
            await _participants.EnsureFreshAsync(DateTimeOffset.UtcNow, ct);
            var payers = await _participants.SummaryAsync("PAYER", null, search, DateTimeOffset.UtcNow, ct);
            var tpas = await _participants.SummaryAsync("TPA", null, search, DateTimeOffset.UtcNow, ct);
            return Ok(payers.Rows.Concat(tpas.Rows).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(50));
        });

        [HttpGet("payers/check")]
        public Task<IActionResult> InNetwork([FromQuery] Guid hospitalId, [FromQuery] string? code, CancellationToken ct) => Run(hospitalId, async () =>
        {
            var (on, at) = await _queries.InNetworkAsync(hospitalId, code, ct);
            return Ok(new { OnNetwork = on, PlanFetchedAt = at });
        });

        // ---------- S4 details, S9 forms, documents and the send ----------

        [HttpGet("{id:guid}/preauth/details")]
        public Task<IActionResult> Details([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _draft.DetailsAsync(claim, ct)));

        [HttpPut("{id:guid}/preauth/details")]
        public Task<IActionResult> SaveDetails([FromQuery] Guid hospitalId, Guid id, [FromBody] NhcxDetailsInput body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _draft.SaveDetailsAsync(claim, body, ct) }));

        [HttpGet("icd10")]
        public Task<IActionResult> Icd10([FromQuery] Guid hospitalId, [FromQuery] string? search, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _draft.SearchIcd10Async(search, ct)));

        [HttpGet("doctors")]
        public Task<IActionResult> Doctors([FromQuery] Guid hospitalId, [FromQuery] string? search, CancellationToken ct)
            => Run(hospitalId, async () => Ok(await _draft.DoctorsAsync(hospitalId, search, null, ct)));

        [HttpGet("{id:guid}/{leg:regex(^(preauth|claim)$)}/forms")]
        public Task<IActionResult> LegForms([FromQuery] Guid hospitalId, Guid id, string leg, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new
            {
                Forms = await _draft.LegFormsAsync(claim, ct, leg),
                RulingAsked = await _draft.RulingAsync(claim, ct) != null,
                ProofRequired = await _draft.RequiresProofAsync(claim, ct),
            }));

        [HttpPost("{id:guid}/{leg:regex(^(preauth|claim)$)}/forms")]
        [RequestSizeLimit(64 * 1024 * 1024)]
        public Task<IActionResult> SaveForm([FromQuery] Guid hospitalId, Guid id, string leg, CancellationToken ct) => OnCase(hospitalId, id, async claim =>
        {
            var form = await Request.ReadFormAsync(ct);
            var answers = form.Keys.Where(k => k.StartsWith("qa_", StringComparison.Ordinal))
                .ToDictionary(k => k[3..], k => (string?)form[k].ToString());
            var files = new Dictionary<string, NhcxUpload>();
            foreach (var f in form.Files.Where(f => f.Name.StartsWith("qa_", StringComparison.Ordinal) && f.Length > 0))
                files[f.Name[3..]] = await ReadUpload(f, ct);
            return Ok(new { Success = true, Message = await _draft.SaveAnswersAsync(claim, form["form_url"].ToString(), answers, files, ct, leg) });
        });

        [HttpGet("{id:guid}/{leg:regex(^(preauth|claim)$)}/documents")]
        public Task<IActionResult> Documents([FromQuery] Guid hospitalId, Guid id, string leg, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new
            {
                Named = await _draft.NamedDocumentsAsync(claim, ct, leg),
                Attached = await _draft.DocumentRowsAsync(claim, NhcxPreauthDraft.Leg(leg), ct),
                Codes = NhcxFhir.CommonDocumentCodes.Select(c => new { Code = c.Key, Label = c.Value }),
                RulingAsked = await _draft.RulingAsync(claim, ct) != null,
            }));

        [HttpPost("{id:guid}/{leg:regex(^(preauth|claim)$)}/documents")]
        [RequestSizeLimit(64 * 1024 * 1024)]
        public Task<IActionResult> Attach([FromQuery] Guid hospitalId, Guid id, string leg, CancellationToken ct) => OnCase(hospitalId, id, async claim =>
        {
            var form = await Request.ReadFormAsync(ct);
            var named = form.Files.Where(f => f.Name.StartsWith("req_", StringComparison.Ordinal) && f.Length > 0).ToList();
            if (named.Count > 0 || form["named"] == "1")
            {
                var byCode = new Dictionary<string, NhcxUpload>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in named) byCode[f.Name[4..]] = await ReadUpload(f, ct);
                return Ok(new { Success = true, Message = await _draft.AttachNamedAsync(claim, byCode, ct, leg) });
            }
            var files = new List<NhcxUpload>();
            foreach (var f in form.Files.Where(f => f.Name == "files")) files.Add(await ReadUpload(f, ct));
            return Ok(new { Success = true, Message = await _draft.AttachAsync(claim, files, form["code"].ToString(), form["label"].ToString(), ct, leg) });
        });

        [HttpGet("{id:guid}/documents/{docId:int}")]
        public Task<IActionResult> Document([FromQuery] Guid hospitalId, Guid id, int docId, CancellationToken ct) => OnCase(hospitalId, id, async claim =>
        {
            var d = await _draft.DocumentAsync(claim, docId, ct);
            Response.Headers["Content-Disposition"] = $"inline; filename=\"{d.Filename.Replace("\"", string.Empty)}\"";
            return File(d.Data, d.ContentType);
        });

        [HttpDelete("{id:guid}/documents/{docId:int}")]
        public Task<IActionResult> RemoveDocument([FromQuery] Guid hospitalId, Guid id, int docId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _draft.RemoveDocumentAsync(claim, docId, ct) }));

        [HttpPost("{id:guid}/{leg:regex(^(preauth|claim)$)}/documents/dismiss")]
        public Task<IActionResult> Dismiss([FromQuery] Guid hospitalId, Guid id, string leg, [FromBody] DismissRequest body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _draft.DismissAsync(claim, body.Code, body.Restore, ct, leg) }));

        // ---------- A8 payments (S12) ----------

        [HttpGet("{id:guid}/payments")]
        public Task<IActionResult> Payments([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _payments.ViewAsync(claim, ct)));

        [HttpPost("{id:guid}/payments/{paymentId:int}/acknowledge")]
        public Task<IActionResult> AcknowledgePayment([FromQuery] Guid hospitalId, Guid id, int paymentId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _payments.AcknowledgeAsync(claim, paymentId, ct) }));

        [HttpPost("{id:guid}/payments/{paymentId:int}/post")]
        public Task<IActionResult> PostPayment([FromQuery] Guid hospitalId, Guid id, int paymentId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim =>
            {
                var user = HttpContext != null ? await EasyHMSAPI.Api.Common.UserContextHelper.GetCurrentUserFullNameAsync(HttpContext, ct) : null;
                return Ok(new { Success = true, Message = await _payments.PostToBillAsync(claim, paymentId, user, ct) });
            });

        // ---------- A5 the claim (S11) ----------

        [HttpGet("{id:guid}/claim")]
        public Task<IActionResult> ClaimCard([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _claimLeg.ViewAsync(claim, ct)));

        [HttpPost("{id:guid}/claim/link")]
        public Task<IActionResult> LinkAdmission([FromQuery] Guid hospitalId, Guid id, [FromBody] LinkRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _claimLeg.LinkAsync(claim, body?.AdmissionId ?? Guid.Empty, ct) }));

        [HttpPost("{id:guid}/claim/unlink")]
        public Task<IActionResult> UnlinkAdmission([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _claimLeg.UnlinkAsync(claim, ct) }));

        [HttpPut("{id:guid}/claim/discharge")]
        public Task<IActionResult> SaveDischarge([FromQuery] Guid hospitalId, Guid id, [FromBody] NhcxDischargeInput? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _claimLeg.SaveDischargeAsync(claim, body ?? new NhcxDischargeInput(), ct) }));

        [HttpPost("{id:guid}/claim/submit")]
        public Task<IActionResult> SubmitClaim([FromQuery] Guid hospitalId, Guid id, [FromBody] SubmitRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _claimLeg.SubmitAsync(claim, body?.Reply, ct) }));

        [HttpGet("{id:guid}/preauth/send")]
        public Task<IActionResult> SendCard([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _preauths.ViewAsync(claim, ct)));

        [HttpPost("{id:guid}/preauth/submit")]
        public Task<IActionResult> Submit([FromQuery] Guid hospitalId, Guid id, [FromBody] SubmitRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _preauths.SubmitAsync(claim, body?.Reply, ct) }));

        [HttpGet("{id:guid}/preauth/cancel")]
        public Task<IActionResult> CancelCard([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _cancels.ViewAsync(claim, ct)));

        [HttpPost("{id:guid}/preauth/cancel")]
        public Task<IActionResult> Cancel([FromQuery] Guid hospitalId, Guid id, [FromBody] CancelRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _cancels.CancelAsync(claim, body?.Reason, body?.Note, ct) }));

        [HttpPost("{id:guid}/preauth/status")]
        public Task<IActionResult> AskStatus([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _cancels.AskStatusAsync(claim, ct) }));

        // ---------- A7 payer communication (S10) ----------

        [HttpGet("{id:guid}/communication")]
        public Task<IActionResult> Communication([FromQuery] Guid hospitalId, Guid id, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _communications.ViewAsync(claim, ct)));

        /// <summary>Multipart: text, document_ids (repeated), files with files_code and files_label, req_CODE per named document, note_SEQ per line.</summary>
        [HttpPost("{id:guid}/queries/{queryId:int}/reply")]
        [RequestSizeLimit(60_000_000)]
        public Task<IActionResult> Reply([FromQuery] Guid hospitalId, Guid id, int queryId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim =>
            {
                var input = new NhcxReplyInput();
                if (Request.HasFormContentType)
                {
                    var form = await Request.ReadFormAsync(ct);
                    input.Text = form["text"].ToString();
                    input.FilesCode = form["files_code"].ToString();
                    input.FilesLabel = form["files_label"].ToString();
                    foreach (var v in form["document_ids"]) if (int.TryParse(v, out var d)) input.DocumentIds.Add(d);
                    foreach (var (key, value) in form)
                        if (key.StartsWith("note_", StringComparison.Ordinal) && int.TryParse(key[5..], out var seq)) input.Notes[seq] = value.ToString();
                    foreach (var f in form.Files)
                    {
                        if (f.Length == 0 && string.IsNullOrEmpty(f.FileName)) continue;
                        var upload = await ReadUpload(f, ct);
                        if (f.Name.StartsWith("req_", StringComparison.Ordinal)) input.Named[f.Name[4..]] = upload;
                        else if (f.Name == "files") input.Files.Add(upload);
                    }
                }
                return Ok(new { Success = true, Message = await _communications.ReplyAsync(claim, queryId, input, ct) });
            });

        [HttpPost("{id:guid}/queries/{queryId:int}/acknowledge")]
        public Task<IActionResult> Acknowledge([FromQuery] Guid hospitalId, Guid id, int queryId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(new { Success = true, Message = await _communications.AcknowledgeAsync(queryId, claim, ct) }));

        // ---------- A18 beneficiary verification (S18) ----------

        [HttpGet("{id:guid}/biometric")]
        public Task<IActionResult> Biometric([FromQuery] Guid hospitalId, Guid id, [FromQuery] string? stage, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _bio.ViewAsync(claim, stage, ct)));

        [HttpPost("{id:guid}/biometric/init")]
        public Task<IActionResult> BiometricInit([FromQuery] Guid hospitalId, Guid id, [FromBody] BioInitRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim =>
            {
                var user = HttpContext != null ? await EasyHMSAPI.Api.Common.UserContextHelper.GetCurrentUserFullNameAsync(HttpContext, ct) : null;
                return Ok(await _bio.InitAsync(claim, body?.Stage, body?.Method, user, ct));
            });

        [HttpPost("{id:guid}/biometric/{attemptId:int}/capture")]
        public Task<IActionResult> BiometricCapture([FromQuery] Guid hospitalId, Guid id, int attemptId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _bio.CaptureAsync(claim, attemptId, ct)));

        [HttpPost("{id:guid}/biometric/{attemptId:int}/verify")]
        public Task<IActionResult> BiometricVerify([FromQuery] Guid hospitalId, Guid id, int attemptId, [FromBody] BioVerifyRequest? body, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _bio.VerifyAsync(claim, attemptId, body?.Pid, body?.AadhaarEncrypted, body?.Mobile, ct)));

        [HttpPost("{id:guid}/biometric/{attemptId:int}/refresh")]
        public Task<IActionResult> BiometricRefresh([FromQuery] Guid hospitalId, Guid id, int attemptId, CancellationToken ct)
            => OnCase(hospitalId, id, async claim => Ok(await _bio.RefreshAsync(claim, attemptId, ct)));

        /// <summary>The ABHA service's public key, for the page to seal the Aadhaar number before it leaves the browser.</summary>
        [HttpGet("abha/certificate")]
        public Task<IActionResult> AbhaCertificate([FromQuery] Guid hospitalId, CancellationToken ct)
            => Run(hospitalId, async () =>
            {
                var (spki, algorithm) = await _abhaKey.PublicKeyAsync(ct);
                return Ok(new { PublicKey = spki, Algorithm = algorithm });
            });

        private static async Task<NhcxUpload> ReadUpload(IFormFile f, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await f.CopyToAsync(ms, ct);
            return new NhcxUpload(Path.GetFileName(f.FileName), f.ContentType ?? string.Empty, ms.ToArray());
        }

        // ---------- helpers ----------

        private Task<IActionResult> OnCase(Guid hospitalId, Guid id, Func<EasyHMSAPI.Domain.Entities.NhcxClaim, Task<IActionResult>> action)
            => Run(hospitalId, async () =>
            {
                var claim = await _queries.FindAsync(hospitalId, id, HttpContext?.RequestAborted ?? default);
                if (claim == null) return NotFound(new { Success = false, Message = "Claim not found." });
                return await action(claim);
            });

        private async Task<IActionResult> Run(Guid hospitalId, Func<Task<IActionResult>> action)
        {
            if (hospitalId == Guid.Empty) return BadRequest(new { Success = false, Message = "HospitalId is required." });
            try { return await action(); }
            catch (NhcxSettingsException ex) { return StatusCode(ex.Status, new { Success = false, ex.Message }); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Claims request failed for hospital {HospitalId}", hospitalId);
                return StatusCode(500, new { Success = false, Message = "Something went wrong on the claims desk." });
            }
        }
    }
}
