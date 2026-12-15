using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    public sealed record NhcxClaimRow(Guid Id, string ClaimNo, string? BeneficiaryName, string MemberId, string? ProductName, string? PlanName,
        string? PolicyCode, string? PayerName, string? PayerId, string Stage, string SubStage, string Status, DateTimeOffset CreatedAt,
        decimal? PreauthTotal);

    public sealed record NhcxClaimList(int Total, int Page, int Pages, IReadOnlyList<NhcxClaimRow> Rows, IReadOnlyDictionary<string, int> Tabs,
        IReadOnlyList<NhcxPayerOption> Payers);

    public sealed record NhcxPayerOption(string Code, string Name);

    public sealed record NhcxNextAction(string Label, string Tab, bool Primary);

    public sealed record NhcxCaseView(Guid Id, string ClaimNo, bool Provisional, string Status, string? Purpose, string Stage, string SubStage,
        string? BeneficiaryName, string MemberId, string? BeneficiaryMemberId, string? AbhaNumber, string? MobileNumber, string? Gender,
        string? Dob, string? Address, string? Photo, string? Relationship, string? FoundBy, string? PolicyCode, string? ProductId,
        string? ProductName, string? PayerId, string? PayerName, string? PlanName, DateTime? PlanPeriodStart, DateTime? PlanPeriodEnd,
        bool? Inforce, string? Outcome, string? Disposition, bool? AuthRequired, decimal? SumInsured, decimal? Used, decimal? Balance,
        DateTimeOffset? CheckedAt, string? ErrorMessage, IReadOnlyList<NhcxBeneficiary> Beneficiaries, bool MustChooseMember,
        JsonNode? BenefitItems, IReadOnlyList<NhcxNextAction> Next, int OpenQueries, NhcxPatientSummary? Patient, DateTimeOffset CreatedAt,
        NhcxPlanRow? Plan, bool InForce, int ResponsePollSeconds);

    /// <summary>The insurance plan row at the foot of the Validation card (S7).</summary>
    public sealed record NhcxPlanRow(string Status, DateTimeOffset? RequestedAt, DateTimeOffset? FetchedAt, string? ErrorMessage);

    public sealed record NhcxPatientSummary(string Uhid, string Name, string? Age, string? Gender, string? Mobile, string? AbhaNumber);

    public sealed record NhcxDiscoveryRow(Guid Id, string Status, string? PayerId, string? PayerName, DateTimeOffset? SentAt,
        string? ErrorMessage, string? MemberId, string? PolicyNo, string? Mobile, string? AadhaarLast4, int Covers);

    /// <summary>
    /// The read side of the claims desk: the claim list (S5 Claim management) with its quick tabs, filters and payer options,
    /// one case as the case screen and the validation gate draw it (S6 shell, S3, S2.1), and the lookups the new-claim and
    /// discovery pages need. No NHCX call is made here.
    /// </summary>
    public sealed class NhcxClaimQueries
    {
        public const int PageSize = 14;
        public static readonly string[] Statuses = { "draft", "checking", "eligible", "not-eligible", "error" };
        private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly AppDbContext _db;
        private readonly int _pollSeconds;

        private readonly EasyHMSAPI.Application.Nhcx.Settings.NhcxPayerConfigs? _payers;

        public NhcxClaimQueries(AppDbContext db, EasyHMSAPI.Application.Nhcx.Gateway.NhcxOptions? options = null,
            EasyHMSAPI.Application.Nhcx.Settings.NhcxPayerConfigs? payers = null)
        {
            _db = db;
            _payers = payers;
            _pollSeconds = Math.Max(15, options?.ResponsePollSeconds ?? 60);
        }

        // ================= S5 Claim management =================

        public async Task<NhcxClaimList> ListAsync(Guid hospitalId, string? tab, string? status, string? payer, string? search, int page,
            string? patientUhid, CancellationToken ct)
        {
            var all = _db.NhcxClaims.AsNoTracking().Where(c => c.HospitalId == hospitalId && !c.Provisional);
            if (!string.IsNullOrWhiteSpace(patientUhid))
            {
                var regId = await _db.PatientRegistrations.AsNoTracking().Where(p => p.HospitalId == hospitalId && p.PatientId == patientUhid.Trim())
                    .Select(p => (Guid?)p.RegistrationId).FirstOrDefaultAsync(ct);
                all = all.Where(c => c.PatientId == regId);
            }

            // Payer options: one per payer on the hospital's cases, matched on the part before @.
            var payerRows = await all.Where(c => c.PayerId != null).Select(c => new { c.PayerId, c.PayerName }).Distinct().ToListAsync(ct);
            var payers = payerRows.GroupBy(p => NhcxPayerConfigs.NumericPart(p.PayerId))
                .Select(g => new NhcxPayerOption(g.Key, g.Select(x => x.PayerName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.First().PayerId!))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var payerDigits = NhcxPayerConfigs.NumericPart(payer);
            if (payerDigits.Length > 0)
            {
                if (payers.All(p => p.Code != payerDigits)) payers.Add(new NhcxPayerOption(payerDigits, payer!.Trim()));
                var codes = payerRows.Where(p => NhcxPayerConfigs.NumericPart(p.PayerId) == payerDigits).Select(p => p.PayerId).ToList();
                all = all.Where(c => codes.Contains(c.PayerId));
            }

            var tabs = new Dictionary<string, int>
            {
                ["all"] = await all.CountAsync(ct),
                ["draft"] = await all.CountAsync(c => c.Stage == "eligibility", ct),
                ["preauth"] = await all.CountAsync(c => c.Stage == "preauth" || c.Stage == "enhancement", ct),
                ["queried"] = await all.CountAsync(c => c.SubStage == "queried", ct),
                ["claim"] = await all.CountAsync(c => c.Stage == "claim" || c.Stage == "discharge", ct),
                ["rejected"] = await all.CountAsync(c => c.SubStage == "rejected", ct),
                ["paid"] = await all.CountAsync(c => c.Stage == "payment", ct),
            };

            var q = all;
            q = tab switch
            {
                "draft" => q.Where(c => c.Stage == "eligibility"),
                "preauth" => q.Where(c => c.Stage == "preauth" || c.Stage == "enhancement"),
                "queried" => q.Where(c => c.SubStage == "queried"),
                "claim" => q.Where(c => c.Stage == "claim" || c.Stage == "discharge"),
                "rejected" => q.Where(c => c.SubStage == "rejected"),
                "paid" => q.Where(c => c.Stage == "payment"),
                _ => q,
            };
            if (Statuses.Contains(status)) q = q.Where(c => c.Status == status);
            var term = search?.Trim();
            if (!string.IsNullOrEmpty(term))
            {
                var low = term.ToLower();
                q = q.Where(c => (c.BeneficiaryName != null && c.BeneficiaryName.ToLower().Contains(low)) || c.MemberId.ToLower().Contains(low)
                                 || c.ClaimNo.ToLower().Contains(low) || (c.PolicyCode != null && c.PolicyCode.ToLower().Contains(low))
                                 || (c.AbhaNumber != null && c.AbhaNumber.Contains(term)));
            }

            var total = await q.CountAsync(ct);
            var pages = Math.Max(1, (int)Math.Ceiling(total / (double)PageSize));
            page = Math.Clamp(page, 1, pages);
            var rows = await q.OrderByDescending(c => c.Id).Skip((page - 1) * PageSize).Take(PageSize)
                .Select(c => new NhcxClaimRow(c.ExternalId, c.ClaimNo, c.BeneficiaryName, c.MemberId, c.ProductName, c.PlanName, c.PolicyCode,
                    c.PayerName, c.PayerId, c.Stage, c.SubStage, c.Status, c.CreatedAt, c.PreauthTotal))
                .ToListAsync(ct);
            return new NhcxClaimList(total, page, pages, rows, tabs, payers);
        }

        // ================= one case =================

        public async Task<NhcxClaim?> FindAsync(Guid hospitalId, Guid id, CancellationToken ct)
            => await _db.NhcxClaims.FirstOrDefaultAsync(c => c.ExternalId == id && c.HospitalId == hospitalId, ct);

        public async Task<NhcxCaseView> ViewAsync(NhcxClaim c, CancellationToken ct)
        {
            var people = NhcxEligibility.Beneficiaries(c);
            var mustChoose = people.Count > 1 && string.IsNullOrEmpty(c.BeneficiaryMemberId);
            var openQueries = await _db.NhcxClaimQueries.CountAsync(q => q.ClaimId == c.Id && (q.Status == "open" || q.Status == "error"), ct);
            var planRow = await _db.NhcxClaimPlans.AsNoTracking().Where(p => p.ClaimId == c.Id)
                .Select(p => new NhcxPlanRow(p.Status, p.RequestedAt, p.FetchedAt, p.ErrorMessage)).FirstOrDefaultAsync(ct);
            var hasPlan = planRow?.Status == "ready";
            var hasLines = c.PreauthTotal is > 0;
            NhcxPatientSummary? patient = null;
            if (c.PatientId != null)
            {
                var reg = await _db.PatientRegistrations.AsNoTracking().FirstOrDefaultAsync(p => p.RegistrationId == c.PatientId, ct);
                if (reg != null) patient = await SummaryAsync(reg, ct);
            }
            JsonNode? items = null;
            if (!string.IsNullOrWhiteSpace(c.BenefitItemsJson))
            {
                try { items = JsonNode.Parse(c.BenefitItemsJson!); } catch (JsonException) { }
            }
            // A18: a case that needs proof of presence asks for the beneficiary's authentication before its pre-authorisation
            var beforePreauth = (c.Stage == "eligibility" && c.Status == "eligible")
                || (c.Stage is "preauth" or "enhancement" && c.SubStage is "draft" or "refused");
            var needsBeneficiary = _payers != null && beforePreauth && hasLines
                && await NhcxPreauthDraft.RequiresProofAsync(_db, _payers, c, ct)
                && !await NhcxBiometrics.HoldsTokenAsync(_db, c, NhcxBiometrics.Preauth, ct);
            var foundBy = string.IsNullOrEmpty(c.SearchIdType) ? null : $"{IdLabel(c.SearchIdType)} · {c.SearchIdValue}";
            return new NhcxCaseView(c.ExternalId, c.ClaimNo, c.Provisional, c.Status, c.Purpose, c.Stage, c.SubStage, c.BeneficiaryName,
                c.MemberId, c.BeneficiaryMemberId, c.AbhaNumber, c.MobileNumber, c.PatientGender, c.PatientDob, c.PatientAddress, c.PatientPhoto,
                c.Relationship, foundBy, c.PolicyCode, c.ProductId, c.ProductName, c.PayerId, c.PayerName, c.PlanName, c.PlanPeriodStart,
                c.PlanPeriodEnd, c.Inforce, c.Outcome, c.Disposition, c.AuthRequired, c.AllowedAmount, c.UsedAmount,
                c.AllowedAmount.HasValue ? c.AllowedAmount - (c.UsedAmount ?? 0) : null, c.CheckedAt, c.ErrorMessage,
                people, mustChoose, items, NextActions(c, openQueries, hasPlan, hasLines, mustChoose, needsBeneficiary), openQueries, patient, c.CreatedAt,
                planRow, NhcxEligibility.InForce(c), _pollSeconds);
        }

        public static string IdLabel(string? idType) => idType switch
        {
            "MemberId" => "Member ID",
            "MobileNo" => "Mobile number",
            "AbhaNumber" => "ABHA number",
            "PolicyNo" => "Policy number",
            _ => idType ?? string.Empty,
        };

        /// <summary>
        /// S6 next actions for what this phase can do: the payer's open queries first, then the eligibility stage's steps.
        /// Later legs are added with their phases.
        /// </summary>
        public static IReadOnlyList<NhcxNextAction> NextActions(NhcxClaim c, int openQueries, bool hasPlan, bool hasLines, bool mustChoose,
            bool needsBeneficiary = false)
        {
            var list = new List<NhcxNextAction>();
            if (openQueries > 0) list.Add(new($"Answer the payer ({openQueries})", "communication", true));
            if (mustChoose) list.Add(new("Choose the patient", "eligibility", list.Count == 0));
            else if (c.Stage == "eligibility")
            {
                if (c.Status is "draft" or "error" or "not-eligible") list.Add(new("Send the validation", "eligibility", list.Count == 0));
                else if (c.Status == "eligible" && !hasPlan) list.Add(new("Get the package list", "preauth", list.Count == 0));
                else if (c.Status == "eligible" && !hasLines) list.Add(new("Quote the treatment", "preauth", list.Count == 0));
                else if (c.Status == "eligible" && needsBeneficiary) list.Add(new("Authenticate the beneficiary", "preauth", list.Count == 0));
                else if (c.Status == "eligible") list.Add(new("Send the pre-authorisation", "preauth", list.Count == 0));
            }
            else if (needsBeneficiary) list.Add(new("Authenticate the beneficiary", "preauth", list.Count == 0));
            return list;
        }

        // ================= patient lookups =================

        public async Task<NhcxPatientSummary?> PatientAsync(Guid hospitalId, string? uhid, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(uhid)) return null;
            var reg = await _db.PatientRegistrations.AsNoTracking()
                .FirstOrDefaultAsync(p => p.HospitalId == hospitalId && p.PatientId == uhid.Trim() && p.MergedIntoPatientId == null, ct);
            return reg == null ? null : await SummaryAsync(reg, ct);
        }

        private async Task<NhcxPatientSummary> SummaryAsync(PatientRegistration p, CancellationToken ct)
        {
            // The ABHA number: the registration's when it is a 14-digit number, else a linked ABHA account's.
            var abha = NhcxFhir.Digits(p.AbhaId);
            if (abha.Length != 14)
            {
                abha = await _db.Set<AbhaAccount>().AsNoTracking().Where(a => a.HospitalId == p.HospitalId && a.LinkedPatientId == p.PatientId)
                    .OrderByDescending(a => a.CreatedAt).Select(a => a.AbhaNumber).FirstOrDefaultAsync(ct) ?? string.Empty;
                abha = NhcxFhir.Digits(abha);
            }
            var age = p.Age.HasValue ? $"{p.Age} {(string.IsNullOrWhiteSpace(p.AgeUnit) || p.AgeUnit == "Y" ? "years" : p.AgeUnit)}" : null;
            return new NhcxPatientSummary(p.PatientId ?? string.Empty, p.FullName ?? string.Empty, age, p.Sex, p.Mobile,
                abha.Length == 14 ? abha : null);
        }

        /// <summary>S17 "Discoveries sent": every discovery for a patient, newest first; the Aadhaar as its last four digits only.</summary>
        public async Task<IReadOnlyList<NhcxDiscoveryRow>> DiscoveriesAsync(Guid hospitalId, string? uhid, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(uhid)) return Array.Empty<NhcxDiscoveryRow>();
            var regId = await _db.PatientRegistrations.AsNoTracking().Where(p => p.HospitalId == hospitalId && p.PatientId == uhid.Trim())
                .Select(p => (Guid?)p.RegistrationId).FirstOrDefaultAsync(ct);
            if (regId == null) return Array.Empty<NhcxDiscoveryRow>();
            var rows = await _db.NhcxClaims.AsNoTracking().Where(c => c.HospitalId == hospitalId && c.PatientId == regId && c.Purpose == "discovery")
                .OrderByDescending(c => c.Id).Take(50).ToListAsync(ct);
            return rows.Select(c =>
            {
                string? aadhaar = null;
                try
                {
                    var sent = c.ResponseJson != null ? JsonNode.Parse(c.ResponseJson) : null;
                    var patient = (sent?["entry"] as JsonArray)?.OfType<JsonObject>().Select(e => e["resource"] as JsonObject)
                        .FirstOrDefault(r => r?["resourceType"]?.ToString() == "Patient");
                    aadhaar = (patient?["identifier"] as JsonArray)?.OfType<JsonObject>()
                        .FirstOrDefault(i => i["type"]?["coding"]?[0]?["code"]?.ToString() == "ADN")?["value"]?.ToString();
                }
                catch (JsonException) { }
                var status = c.Status == "checking" ? "waiting" : c.Status == "error" ? "failed" : "answered";
                return new NhcxDiscoveryRow(c.ExternalId, status, c.PayerId, c.PayerName, c.CheckedAt, c.ErrorMessage, c.MemberId,
                    c.SearchIdType == "PolicyNo" ? c.SearchIdValue : null, c.MobileNumber,
                    aadhaar is { Length: >= 4 } ? "XXXX XXXX " + aadhaar[^4..] : null, NhcxEligibility.Beneficiaries(c).Count);
            }).ToList();
        }

        /// <summary>S17 "In network": the hospital has fetched an insurance plan from this payer (D32 plan_fetched_at, else its ready plans).</summary>
        public async Task<(bool OnNetwork, DateTimeOffset? PlanFetchedAt)> InNetworkAsync(Guid hospitalId, string? code, CancellationToken ct)
        {
            var digits = NhcxPayerConfigs.NumericPart(code);
            if (digits.Length == 0) return (false, null);
            var listed = await _db.NhcxParticipants.FirstOrDefaultAsync(p => p.Code.StartsWith(digits + "@"), ct);
            if (listed?.PlanFetchedAt != null) return (true, listed.PlanFetchedAt);
            var claimIds = await _db.NhcxClaims.AsNoTracking().Where(c => c.HospitalId == hospitalId && c.PayerId != null)
                .Select(c => new { c.Id, c.PayerId }).ToListAsync(ct);
            var ids = claimIds.Where(c => NhcxPayerConfigs.NumericPart(c.PayerId) == digits).Select(c => c.Id).ToList();
            var fetched = ids.Count == 0 ? null : await _db.NhcxClaimPlans.AsNoTracking().Where(p => ids.Contains(p.ClaimId) && p.Status == "ready")
                .OrderBy(p => p.FetchedAt).Select(p => p.FetchedAt).FirstOrDefaultAsync(ct);
            if (fetched == null) return (false, null);
            if (listed != null)
            {
                listed.PlanFetchedAt = fetched;
                await _db.SaveChangesAsync(ct);
            }
            return (true, fetched);
        }
    }
}
