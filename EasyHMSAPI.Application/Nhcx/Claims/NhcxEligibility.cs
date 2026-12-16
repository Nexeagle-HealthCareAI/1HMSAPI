using System;
using System.Collections.Concurrent;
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
    /// <summary>One policy the beneficiary registry returned (A1), normalised.</summary>
    public sealed class NhcxPolicy
    {
        public string? MemberId { get; set; }
        public string? Name { get; set; }
        public string? PolicyCode { get; set; }
        public string? PayerId { get; set; }
        public string? ProcessingId { get; set; }
        public string? PayerName { get; set; }
        public string? ProductId { get; set; }
        public string? ProductName { get; set; }
        public string? AbhaNumber { get; set; }
        public string? MobileNumber { get; set; }
        public string? Photo { get; set; }
        public JsonObject? Raw { get; set; }
    }

    /// <summary>What a send left: the message for the desk, and whether it went.</summary>
    public sealed record NhcxCheckResult(bool Sent, string Message);

    /// <summary>
    /// Policy search (A1) and the coverage eligibility check (A2, purposes validation, benefits and discovery): opening a case
    /// around a chosen policy behind the validation gate, the discovery that opens a draft case for a payer, and the desk's
    /// choice of patient on a family cover. Every refusal is an <see cref="NhcxSettingsException"/> with the desk's words.
    /// </summary>
    public sealed class NhcxEligibility
    {
        public static readonly string[] IdTypes = { "MemberId", "MobileNo", "AbhaNumber" };
        private static readonly ConcurrentDictionary<string, string> RegistryNames = new(StringComparer.OrdinalIgnoreCase);
        private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxArchive _archive;
        private readonly ILogger _logger;
        private readonly Func<DateTimeOffset> _now;

        private readonly INhcxBioService? _bio;

        /// <summary>
        /// A18: the beneficiary's user token for the stage, with the ABHA beside it, for any payer. The eligibility checks carry
        /// it only once a patient is linked; the pre-authorisation and the claim carry it whenever one is held.
        /// </summary>
        public async Task<Dictionary<string, string>> BioHeadersAsync(NhcxClaim claim, string stage, bool eligibilityCheck, CancellationToken ct)
        {
            if (eligibilityCheck && claim.PatientId == null) return new();
            try { return await NhcxBiometrics.SendHeadersAsync(_db, _gateway.Options, _bio, claim, stage, _logger, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("NHCX beneficiary token lookup failed for case {Claim}: {Why}", claim.ClaimNo, ex.GetType().Name);
                return new();
            }
        }

        public NhcxEligibility(AppDbContext db, NhcxGateway gateway, NhcxSettingsService settings, NhcxArchive archive,
            ILogger<NhcxEligibility> logger, INhcxBioService? bio = null)
        {
            _bio = bio;
            _db = db;
            _gateway = gateway;
            _settings = settings;
            _archive = archive;
            _logger = logger;
            _now = () => DateTimeOffset.UtcNow;
        }

        // ================= A1 policy search =================

        /// <summary>The pre-send checks of A1; returns the value as it goes to the registry.</summary>
        public static string CleanIdentifier(string? idType, string? value)
        {
            if (!IdTypes.Contains(idType)) throw new NhcxSettingsException("Choose what kind of identifier you are searching with.");
            var v = (value ?? string.Empty).Trim();
            if (v.Length == 0) throw new NhcxSettingsException("Enter an identifier value to search for.");
            if (idType == "AbhaNumber")
            {
                v = v.Replace(" ", string.Empty).Replace("-", string.Empty);
                if (v.Length != 14 || !v.All(char.IsDigit)) throw new NhcxSettingsException("An ABHA number has 14 digits.");
            }
            if (idType == "MobileNo")
            {
                v = NhcxFhir.Mobile(v);
                if (v.Length != 10 || !v.All(char.IsDigit)) throw new NhcxSettingsException("A mobile number has 10 digits.");
            }
            return v;
        }

        public async Task<IReadOnlyList<NhcxPolicy>> SearchPoliciesAsync(string? idType, string? value, CancellationToken ct)
        {
            var clean = CleanIdentifier(idType, value);
            RequireGateway();
            int status;
            string body;
            try
            {
                (status, body) = await _gateway.Client!.PostRegistryAsync(_gateway.Profiles!.Default, "participant/get/policies",
                    new JsonObject { ["identifiertype"] = idType, ["identifiervalue"] = clean }, ct);
            }
            catch (NhcxGatewayException ex)
            {
                if (ex.Message.Contains("No policies found", StringComparison.OrdinalIgnoreCase)) return Array.Empty<NhcxPolicy>();
                throw new NhcxSettingsException("The beneficiary registry could not be searched: " + ex.Message, 502);
            }
            JsonNode? reply;
            try { reply = JsonNode.Parse(body); }
            catch (JsonException) { reply = new JsonObject { ["error"] = body }; }
            if (status < 200 || status > 299)
            {
                var message = RegistryError(reply) ?? $"HTTP {status}";
                if (message.Contains("No policies found", StringComparison.OrdinalIgnoreCase)) return Array.Empty<NhcxPolicy>();
                throw new NhcxSettingsException("The beneficiary registry could not be searched: " + message, 502);
            }
            JsonArray rows = reply switch
            {
                JsonArray a => a,
                JsonObject o => new[] { "policies", "result", "data" }.Select(k => o[k] as JsonArray).FirstOrDefault(a => a is { Count: > 0 }) ?? new JsonArray(),
                _ => new JsonArray(),
            };
            var list = new List<NhcxPolicy>();
            foreach (var row in rows.OfType<JsonObject>())
            {
                var p = Normalise(row);
                p.PayerName = await PayerNameAsync(p.PayerId, ct);
                list.Add(p);
            }
            return list;
        }

        public static NhcxPolicy Normalise(JsonObject row)
        {
            string? F(params string[] keys) => keys.Select(k => NhcxFhir.Str(row[k])).FirstOrDefault(s => s != null);
            return new NhcxPolicy
            {
                MemberId = F("memberid", "member_id", "memberId", "pmjayid"),
                Name = F("name", "membername", "patient_name", "patientName", "beneficiaryname", "beneficiaryName"),
                PolicyCode = F("policy_number", "policyNumber", "policyno", "policyNo", "policycode", "productid"),
                PayerId = F("payerid", "payerId", "insurer_code"),
                ProcessingId = F("processingid", "processingId", "processingID"),
                ProductId = F("productid", "productId"),
                ProductName = F("productname", "productName"),
                AbhaNumber = F("abhanumber", "abhaNumber", "abha_number"),
                MobileNumber = F("mobilenumber", "mobileNumber", "mobile"),
                Photo = F("photo", "photoUrl", "beneficiaryphoto", "memberphoto"),
                Raw = (JsonObject)row.DeepClone(),
            };
        }

        private static string? RegistryError(JsonNode? reply)
        {
            if (reply is not JsonObject o) return null;
            return NhcxFhir.Str(o["error"]?["message"]) ?? NhcxFhir.Str(o["message"]) ?? NhcxFhir.Str(o["error"]);
        }

        /// <summary>The payer's registered name: the participant master, else the registry (cached); null when the lookup failed.</summary>
        public async Task<string?> PayerNameAsync(string? payerId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(payerId)) return null;
            var digits = NhcxPayerConfigs.NumericPart(payerId);
            var listed = await _db.NhcxParticipants.AsNoTracking().Where(p => p.Code.StartsWith(digits + "@")).Select(p => p.Name).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(listed)) return listed;
            if (RegistryNames.TryGetValue(digits, out var cached)) return cached;
            if (!_gateway.IsOpen) return null;
            try
            {
                var rec = await _gateway.Client!.FetchParticipantAsync(_gateway.Profiles!.Default, payerId, ct);
                if (!string.IsNullOrWhiteSpace(rec.Name)) RegistryNames[digits] = rec.Name!;
                return rec.Name;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("NHCX payer name lookup for {Payer} failed: {Error}", payerId, ex.Message);
                return null;
            }
        }

        // ================= opening a case (S2 Select) =================

        /// <summary>Opens a provisional case around a chosen policy and sends the validation at once.</summary>
        public async Task<(NhcxClaim Claim, NhcxCheckResult Check)> OpenCaseAsync(Guid hospitalId, NhcxPolicy? policy, string? idType,
            string? idValue, string? patientUhid, CancellationToken ct)
        {
            policy ??= new NhcxPolicy();
            if (string.IsNullOrWhiteSpace(policy.MemberId))
                throw new NhcxSettingsException("That policy has no member ID; a claim cannot be raised without one.");
            var patientId = await PatientIdAsync(hospitalId, patientUhid, ct);
            var now = _now();
            var claim = new NhcxClaim
            {
                ExternalId = Guid.NewGuid(),
                HospitalId = hospitalId,
                ClaimNo = await NhcxClaimNumbers.NextClaimNoAsync(_db, hospitalId, now, ct),
                CreatedAt = now,
                UpdatedAt = now,
                Status = "draft",
                Provisional = true,
                SearchIdType = idType,
                SearchIdValue = idValue,
                MemberId = policy.MemberId!.Trim(),
                BeneficiaryName = policy.Name,
                PolicyCode = policy.PolicyCode,
                AbhaNumber = policy.AbhaNumber,
                MobileNumber = policy.MobileNumber,
                ProcessingId = policy.ProcessingId,
                PayerId = policy.PayerId,
                PayerName = await PayerNameAsync(policy.PayerId, ct),
                ProductId = policy.ProductId,
                ProductName = policy.ProductName,
                PolicyJson = JsonSerializer.Serialize(policy, Camel),
                PatientId = patientId,
                Stage = "eligibility",
                SubStage = "draft",
            };
            _db.NhcxClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return (claim, await OpenAndValidateAsync(claim, ct));
        }

        /// <summary>A2 open_and_validate: the case stays provisional and the validation goes at once.</summary>
        public async Task<NhcxCheckResult> OpenAndValidateAsync(NhcxClaim claim, CancellationToken ct)
        {
            claim.Provisional = true;
            await _db.SaveChangesAsync(ct);
            try
            {
                await RunCheckAsync(claim, "validation", claim.PolicyCode, claim.MemberId, null, null, ct);
                return new NhcxCheckResult(true, "Validating the policy with the payer.");
            }
            catch (NhcxSettingsException ex)
            {
                return new NhcxCheckResult(false, "The validation was not sent: " + ex.Message);
            }
        }

        // ================= A2 run_check =================

        public static bool InForce(NhcxClaim c)
            => c.Status == "eligible" || (!c.Provisional && c.Purpose == "benefits" && c.Status is "checking" or "error");

        /// <summary>A2 run_check for validation, benefits and discovery. Throws the refusal or the failed send's message.</summary>
        public async Task RunCheckAsync(NhcxClaim claim, string? purpose, string? policyCode, string? memberId,
            NhcxDiscoveryExtras? extras, string? payerCode, CancellationToken ct, IReadOnlyList<NhcxCheckItem>? items = null)
        {
            if (purpose is not ("validation" or "benefits" or "discovery"))
                throw new NhcxSettingsException("Choose whether this check is a validation, a benefits check or a discovery.");
            var policy = (policyCode ?? string.Empty).Trim();
            var member = (memberId ?? string.Empty).Trim();
            if (member.Length == 0 && !(purpose == "discovery" && policy.Length > 0))
                throw new NhcxSettingsException("Member ID is required for an eligibility check.");
            if (purpose is "validation" or "benefits" && policy.Length == 0)
                throw new NhcxSettingsException($"Policy code is required for a {(purpose == "validation" ? "validation" : "benefits")} check.");
            var (facility, senderCode) = await FacilityAsync(claim.HospitalId, ct);
            RequireGateway();

            var payer = (payerCode ?? string.Empty).Trim();
            var recipient = payer.Length > 0 ? payer
                : FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                  ?? throw new NhcxSettingsException("The case names no payer to ask.");
            var payerForBundle = new NhcxPayerRef(payer.Length > 0 ? payer : FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? recipient,
                payer.Length > 0 ? await PayerNameAsync(payer, ct) : claim.PayerName ?? await PayerNameAsync(claim.PayerId, ct));

            JsonObject bundle;
            try
            {
                bundle = NhcxFhir.EligibilityBundle(purpose, member, policy, facility, payerForBundle,
                    purpose == "benefits" ? items : null, purpose == "discovery" ? extras : null, _now());
            }
            catch (NhcxBundleException ex) { throw new NhcxSettingsException(ex.Message); }

            var headers = new Dictionary<string, string> { [NhcxProtocol.SenderCode] = senderCode };
            var abha = NhcxFhir.HyphenatedAbha(purpose == "discovery" && !string.IsNullOrWhiteSpace(extras?.AbhaNumber) ? extras!.AbhaNumber : claim.AbhaNumber);
            if (abha != null) headers["x-hcx-ben-abha-id"] = abha;
            foreach (var (k, v) in await BioHeadersAsync(claim, NhcxBiometrics.Preauth, true, ct)) headers[k] = v;
            var workflow = string.Equals(_gateway.Options.EligibilityWorkflowId, "case", StringComparison.OrdinalIgnoreCase) ? claim.ClaimNo : "11";

            var (txnId, correlationId, failed) = await SendAsync("v1/coverageeligibility/check", bundle, recipient, workflow, headers, claim, ct);

            claim.Status = failed == null ? "checking" : "error";
            claim.ErrorMessage = failed;
            claim.Purpose = purpose;
            if (policy.Length > 0) claim.PolicyCode = policy;
            if (member.Length > 0) claim.MemberId = member;
            claim.TxnId = txnId;
            claim.CorrelationId = correlationId;
            claim.CheckedAt = _now();
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
        }

        /// <summary>
        /// The shared send convention: archive the envelope, remember the thread, and return the ids with the failure's text
        /// when NHCX refused it. A send that failed before any id existed throws and writes nothing.
        /// </summary>
        public async Task<(string? TxnId, string? CorrelationId, string? Failed)> SendAsync(string path, JsonObject bundle, string recipient,
            string workflow, IDictionary<string, string> headers, NhcxClaim claim, CancellationToken ct,
            string status = NhcxProtocol.RequestInitiated, string? correlationId = null)
        {
            var jh = new JsonObject
            {
                [NhcxProtocol.RecipientCode] = recipient,
                [NhcxProtocol.WorkflowId] = workflow,
                [NhcxProtocol.Status] = status,
            };
            if (!string.IsNullOrWhiteSpace(correlationId)) jh[NhcxProtocol.CorrelationId] = correlationId;
            foreach (var (k, v) in headers) jh[k] = v;
            var envelope = new JsonObject { ["jwe_headers"] = jh, ["fhir"] = bundle };
            try
            {
                var result = await _gateway.SendFhirAsync(path, bundle, recipient, workflow, correlationId: correlationId, status: status,
                    extraHeaders: headers, ct: ct);
                _archive.Outbound(envelope, path, result.CorrelationId, claim.ClaimNo, result.Ok ? "accepted" : "rejected");
                await RememberThreadAsync(claim, result.CorrelationId, ct);
                if (!result.Ok) return (result.LedgerId, result.CorrelationId, Refusal(result.Response, result.GatewayStatus));
                return (result.LedgerId, result.CorrelationId, null);
            }
            catch (NhcxSendException ex)
            {
                _archive.Outbound(envelope, path, ex.CorrelationId, claim.ClaimNo, "failed: " + ex.Message);
                await RememberThreadAsync(claim, ex.CorrelationId, ct);
                if (!string.IsNullOrEmpty(ex.CorrelationId) || !string.IsNullOrEmpty(ex.LedgerId))
                    return (ex.LedgerId, ex.CorrelationId, ex.Message);
                throw new NhcxSettingsException(ex.Message, 502);
            }
        }

        private static string Refusal(JsonNode? response, int status)
        {
            var o = response as JsonObject;
            var e = o?["error"] as JsonObject;
            var code = NhcxFhir.Str(e?["code"]);
            var message = NhcxFhir.Str(e?["message"]) ?? NhcxFhir.Str(o?["message"]);
            return message == null ? $"NHCX did not accept the message (HTTP {status})." : (code == null ? message : $"{code}: {message}");
        }

        private async Task RememberThreadAsync(NhcxClaim claim, string? correlationId, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(correlationId)) return;
            try
            {
                var list = JsonSerializer.Deserialize<List<string>>(string.IsNullOrWhiteSpace(claim.CorrelationIdsJson) ? "[]" : claim.CorrelationIdsJson) ?? new();
                if (list.Contains(correlationId)) return;
                list.Add(correlationId);
                claim.CorrelationIdsJson = JsonSerializer.Serialize(list);
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("NHCX thread list not updated for {Claim}: {Error}", claim.ClaimNo, ex.Message);
            }
        }

        /// <summary>"Send again": the same check, the case's last purpose (default validation).</summary>
        public Task ResendAsync(NhcxClaim claim, CancellationToken ct)
            => RunCheckAsync(claim, string.IsNullOrEmpty(claim.Purpose) ? "validation" : claim.Purpose, claim.PolicyCode, claim.MemberId, null, null, ct);

        // ================= discovery (S17) =================

        public static NhcxDiscoveryExtras CleanExtras(string? aadhaar, string? mobile, string? abha)
        {
            string? a = null, m = null, h = null;
            if (!string.IsNullOrWhiteSpace(aadhaar))
            {
                a = aadhaar.Replace(" ", string.Empty).Replace("-", string.Empty);
                if (a.Length != 12 || !a.All(char.IsDigit)) throw new NhcxSettingsException("An Aadhaar number has 12 digits");
            }
            if (!string.IsNullOrWhiteSpace(mobile))
            {
                m = NhcxFhir.Mobile(mobile);
                if (m.Length != 10 || !m.All(char.IsDigit)) throw new NhcxSettingsException("A mobile number has 10 digits");
            }
            if (!string.IsNullOrWhiteSpace(abha))
            {
                h = abha.Replace(" ", string.Empty).Replace("-", string.Empty);
                if (h.Length != 14 || !h.All(char.IsDigit)) throw new NhcxSettingsException("An ABHA number has 14 digits");
            }
            return new NhcxDiscoveryExtras(a, m, h);
        }

        /// <summary>
        /// A2 discover: a discovery sent from the discovery page. Without a case it opens a provisional draft case for the
        /// payer first (after the facility guard, so a refusal leaves no case); with one, it goes on that case.
        /// </summary>
        public async Task<NhcxClaim> DiscoverAsync(Guid hospitalId, string? patientUhid, string? payerCode, string? policyNo,
            string? memberId, string? aadhaar, string? mobile, string? abha, Guid? caseId, CancellationToken ct)
        {
            var payer = (payerCode ?? string.Empty).Trim();
            if (payer.Length == 0) throw new NhcxSettingsException("Choose the payer to ask");
            var policy = (policyNo ?? string.Empty).Trim();
            var member = (memberId ?? string.Empty).Trim();
            if (policy.Length == 0 && member.Length == 0)
                throw new NhcxSettingsException("Enter the policy number or the member id; at least one is required.");
            var extras = CleanExtras(aadhaar, mobile, abha);

            if (caseId != null)
            {
                var existing = await _db.NhcxClaims.FirstOrDefaultAsync(c => c.ExternalId == caseId && c.HospitalId == hospitalId, ct)
                               ?? throw new NhcxSettingsException("Claim not found.", 404);
                await RunCheckAsync(existing, "discovery", policy, member, extras, payer, ct);
                return existing;
            }

            await FacilityAsync(hospitalId, ct); // the guard, before any case is created
            var now = _now();
            var code = NhcxProtocol.NormalizeCode(payer);
            var claim = new NhcxClaim
            {
                ExternalId = Guid.NewGuid(),
                HospitalId = hospitalId,
                ClaimNo = await NhcxClaimNumbers.NextClaimNoAsync(_db, hospitalId, now, ct),
                CreatedAt = now,
                UpdatedAt = now,
                Status = "draft",
                Provisional = true,
                PatientId = await PatientIdAsync(hospitalId, patientUhid, ct),
                PayerId = code,
                ProcessingId = code,
                PayerName = await PayerNameAsync(code, ct),
                MemberId = member,
                PolicyCode = policy.Length > 0 ? policy : null,
                AbhaNumber = extras.AbhaNumber,
                MobileNumber = extras.MobileNumber,
                SearchIdType = policy.Length > 0 ? "PolicyNo" : "MemberId",
                SearchIdValue = policy.Length > 0 ? policy : member,
                Stage = "eligibility",
                SubStage = "draft",
            };
            _db.NhcxClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            await RunCheckAsync(claim, "discovery", policy, member, extras, code, ct);
            return claim;
        }

        /// <summary>S17 choose a cover: its policy goes onto the case the discovery ran on, which is then validated (provisional).</summary>
        public async Task<NhcxCheckResult> UseCoverAsync(NhcxClaim claim, string? memberId, CancellationToken ct)
        {
            var people = Beneficiaries(claim);
            var b = people.FirstOrDefault(p => p.MemberId == memberId && !string.IsNullOrEmpty(memberId))
                    ?? (people.Count == 1 && string.IsNullOrEmpty(memberId) ? people[0] : null)
                    ?? throw new NhcxSettingsException("That member is not on the payer's answer.");
            if (!string.IsNullOrWhiteSpace(b.PolicyCode)) claim.PolicyCode = b.PolicyCode;
            if (!string.IsNullOrWhiteSpace(b.MemberId)) claim.MemberId = b.MemberId!;
            if (!string.IsNullOrWhiteSpace(b.PlanName)) { claim.PlanName = b.PlanName; claim.ProductName ??= b.PlanName; }
            if (!string.IsNullOrWhiteSpace(b.Name)) claim.BeneficiaryName = b.Name;
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            return await OpenAndValidateAsync(claim, ct);
        }

        // ================= the desk's choice of patient (S2.1, S3) =================

        public static List<NhcxBeneficiary> Beneficiaries(NhcxClaim claim)
        {
            if (string.IsNullOrWhiteSpace(claim.BeneficiariesJson)) return new();
            try { return JsonSerializer.Deserialize<List<NhcxBeneficiary>>(claim.BeneficiariesJson!, Camel) ?? new(); }
            catch (JsonException) { return new(); }
        }

        /// <summary>Writes the chosen member onto the case and, when the cover is in force, takes it out of provisional.</summary>
        public async Task<string> ChooseMemberAsync(NhcxClaim claim, string? memberId, CancellationToken ct)
        {
            var b = Beneficiaries(claim).FirstOrDefault(p => !string.IsNullOrEmpty(memberId) && p.MemberId == memberId)
                    ?? throw new NhcxSettingsException("That member is not on the payer's answer.");
            claim.BeneficiaryMemberId = b.MemberId;
            claim.MemberId = b.MemberId!;
            claim.BeneficiaryName = b.Name ?? claim.BeneficiaryName;
            claim.PatientGender = b.Gender ?? claim.PatientGender;
            claim.PatientDob = b.Dob ?? claim.PatientDob;
            claim.PatientAddress = b.Address ?? claim.PatientAddress;
            claim.AbhaNumber = b.AbhaNumber ?? claim.AbhaNumber;
            claim.PatientPhoto = b.Photo ?? claim.PatientPhoto;
            claim.Relationship = b.Relationship ?? claim.Relationship;
            claim.MemberChosenAt = _now();
            if (claim.Status == "eligible" && (claim.Purpose ?? "validation") == "validation") claim.Provisional = false;
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            return $"{(string.IsNullOrWhiteSpace(b.Name) ? "The member" : b.Name)} is the patient on this case.";
        }

        // ================= helpers =================

        /// <summary>The facility guard: its HFR id and participant code, else the Settings refusals of A2.</summary>
        public async Task<(NhcxFacilityRef Facility, string SenderCode)> FacilityAsync(Guid hospitalId, CancellationToken ct)
        {
            var view = await _settings.GetAsync(hospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId))
                throw new NhcxSettingsException("Set the facility's HFR ID under Settings before raising claims.");
            if (string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException("Set the facility's NHCX participant code under Settings before raising claims.");
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == hospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);
            return (new NhcxFacilityRef(view.EffectiveHfrId, name ?? view.EffectiveHfrId), view.EffectiveParticipantCode!);
        }

        public void RequireGateway()
        {
            if (!_gateway.IsOpen) throw new NhcxSettingsException("The NHCX gateway is not available: " + _gateway.OpenError, 503);
        }

        /// <summary>The patient register's id (RegistrationId) for a UHID in this hospital; null when none was given.</summary>
        private async Task<Guid?> PatientIdAsync(Guid hospitalId, string? uhid, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(uhid)) return null;
            var id = await _db.PatientRegistrations.AsNoTracking()
                .Where(p => p.HospitalId == hospitalId && p.PatientId == uhid.Trim() && p.MergedIntoPatientId == null)
                .Select(p => (Guid?)p.RegistrationId).FirstOrDefaultAsync(ct);
            return id ?? throw new NhcxSettingsException("That patient is not registered in this hospital.");
        }

        public static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}
