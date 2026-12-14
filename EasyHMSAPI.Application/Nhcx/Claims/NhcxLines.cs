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
    /// <summary>What the desk posts to add a line (S8.1): a plan match, a suggested implant or tier, a cover, or a custom line.</summary>
    public sealed class NhcxLineInput
    {
        public string? Kind { get; set; }
        public string? Code { get; set; }
        public string? CategoryCode { get; set; }
        public string? ParentCode { get; set; }
        public int? BenefitId { get; set; }
        public bool Custom { get; set; }
        public string? Display { get; set; }
        public string? UnitPrice { get; set; }
    }

    /// <summary>One row of the posted lines table: an empty value keeps what is stored.</summary>
    public sealed class NhcxLineUpdate
    {
        public int Id { get; set; }
        public string? Quantity { get; set; }
        public string? UnitPrice { get; set; }
    }

    public sealed record NhcxTierView(int Id, string Code, string? Display, decimal Amount);

    public sealed record NhcxLineView(int Id, int Seq, string Kind, string Code, string? Display, string? CategoryCode, string? CategoryDisplay,
        decimal UnitPrice, decimal Quantity, decimal Amount, string? ParentCode, int Cycle, bool Custom, bool Open, IReadOnlyList<NhcxTierView> Tiers);

    public sealed record NhcxImplantSuggestion(string Code, string? Display, decimal? Rate, string? CategoryCode, string ForCode);

    public sealed record NhcxTierSuggestion(string Code, string? Label, decimal? Rate, string ForCode, string? ForDisplay, string? CategoryCode);

    public sealed record NhcxBenefitsCheckView(bool Asked, string? Status, DateTimeOffset? CheckedAt, string? Outcome, string? Disposition,
        string? ErrorMessage, JsonNode? Items, bool Stale);

    public sealed record NhcxRulingView(string Status, DateTimeOffset? RequestedAt, DateTimeOffset? SettledAt, string? ErrorMessage,
        string? Outcome, string? Disposition, bool? Inforce, bool Stale, IReadOnlyList<NhcxClaimAuthItem> Items,
        IReadOnlyList<NhcxClaimAuthRequirement> Now, IReadOnlyList<NhcxClaimAuthRequirement> Later);

    public sealed record NhcxCheckModes(bool CustomLines, string AuthRequirements, string CoverageBenefits, int CheckPollSeconds);

    /// <summary>Everything the Pre-authorisation tab draws from in this phase (S7 card, S8 Line items, S8.2, Benefits check).</summary>
    public sealed record NhcxPreauthDesk(bool InForce, bool ReadOnly, NhcxPlanSummary? Plan, NhcxCheckModes Modes,
        IReadOnlyList<NhcxLineView> Lines, decimal Total, IReadOnlyList<NhcxImplantSuggestion> Implants,
        IReadOnlyList<NhcxTierSuggestion> Tiers, NhcxBenefitsCheckView Benefits, NhcxRulingView? Ruling, int ResponsePollSeconds);

    /// <summary>
    /// The procedure set of a case (D16) and the two checks asked about it: the authorisation-requirements ruling (A2 purpose
    /// auth-requirements, answered on C3) and the benefits check on the quoted lines (A2 benefits). Every line is quoted from the
    /// payer's plan at its rate, or is a custom line where the payer's configuration allows one. Refusals are
    /// <see cref="NhcxSettingsException"/>s with the desk's words.
    /// </summary>
    public sealed class NhcxLines
    {
        public static readonly string[] Kinds = { "Procedure", "Implant", "Stratification" };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly NhcxPlans _plans;
        private readonly ILogger<NhcxLines> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxLines(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings,
            NhcxPayerConfigs payers, NhcxPlans plans, ILogger<NhcxLines> logger)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _plans = plans;
            _logger = logger;
            _now = () => DateTimeOffset.UtcNow;
        }

        // ================= D16 writes =================

        public async Task<string> AddAsync(NhcxClaim claim, NhcxLineInput input, CancellationToken ct)
        {
            await GuardOpenAsync(claim, ct);
            string message;
            if (input.Custom) message = await AddCustomAsync(claim, input, ct);
            else if (input.Kind == "Benefit") message = await AddCoverAsync(claim, input, ct);
            else message = await AddPlanLineAsync(claim, input, ct);
            await AfterWriteAsync(claim, ct);
            return message;
        }

        private async Task<string> AddPlanLineAsync(NhcxClaim claim, NhcxLineInput input, CancellationToken ct)
        {
            var kind = (input.Kind ?? string.Empty).Trim();
            if (!Kinds.Contains(kind)) throw new NhcxSettingsException("That is not something a preauth can quote.");
            var code = (input.Code ?? string.Empty).Trim();
            if (code.Length == 0) throw new NhcxSettingsException("Nothing was selected.");
            var plan = await ReadyPlanAsync(claim, ct)
                       ?? throw new NhcxSettingsException("Fetch the payer's insurance plan first, the preauth quotes its packages and its rates.");
            var lines = await _db.NhcxClaimLines.Where(l => l.ClaimId == claim.Id).ToListAsync(ct);
            var seq = lines.Count == 0 ? 1 : lines.Max(l => l.Seq) + 1;

            if (kind == "Stratification")
            {
                var parentCode = (input.ParentCode ?? string.Empty).Trim();
                var parentLine = lines.FirstOrDefault(l => l.Kind == "Procedure" && l.Code == parentCode)
                                 ?? throw new NhcxSettingsException("Pick the procedure this ward tier belongs to.");
                var parent = await _db.NhcxClaimPlanBenefits.AsNoTracking()
                    .Where(b => b.PlanId == plan.Id && b.Code == parentLine.Code && b.CategoryCode == parentLine.CategoryCode).FirstOrDefaultAsync(ct);
                var tier = parent == null ? null : NhcxPlans.Extras(parent).FirstOrDefault(x => x.Type == "Stratification" && x.Code == code)
                           ?? throw new NhcxSettingsException("That ward tier is not offered for this package.");
                if (tier == null) throw new NhcxSettingsException("That ward tier is not offered for this package.");
                if (lines.Any(l => l.Kind == "Stratification" && l.Code == code && l.ParentCode == parentLine.Code))
                    throw new NhcxSettingsException($"{code} is already on this preauth.");
                var price = tier.Rate ?? 0;
                _db.NhcxClaimLines.Add(new NhcxClaimLine
                {
                    ClaimId = claim.Id, Seq = seq, Kind = kind, Code = code, Display = tier.Label, CategoryCode = parentLine.CategoryCode,
                    CategoryDisplay = parentLine.CategoryDisplay, UnitPrice = price, Quantity = 1, Amount = Round(price), ParentCode = parentLine.Code,
                });
                await _db.SaveChangesAsync(ct);
                return $"{code} added.";
            }

            var category = string.IsNullOrWhiteSpace(input.CategoryCode) ? null : input.CategoryCode.Trim();
            var ofKind = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id && b.Code == code && b.Kind == kind)
                .OrderBy(b => b.Seq).ToListAsync(ct);
            if (ofKind.Count == 0)
                throw new NhcxSettingsException($"{code} is not a {kind.ToLowerInvariant()} in this plan{(category == null ? "" : " under " + category)}.");
            NhcxClaimPlanBenefit row;
            if (category != null)
                row = ofKind.FirstOrDefault(b => b.CategoryCode == category)
                      ?? throw new NhcxSettingsException($"{code} is not listed under {category} in this plan.");
            else if (ofKind.Select(b => b.CategoryCode).Distinct().Count() > 1)
                throw new NhcxSettingsException($"Pick the category this package is quoted under: {code} is listed under " +
                    string.Join(", ", ofKind.Select(b => b.CategoryDisplay ?? b.CategoryCode).Distinct()) + ".");
            else row = ofKind[0];

            var cycle = 1;
            var same = lines.Where(l => !l.Custom && l.Kind == kind && l.Code == code && l.CategoryCode == row.CategoryCode).ToList();
            if (same.Count > 0)
            {
                var conditions = NhcxPlans.Read<Dictionary<string, string>>(row.ConditionsJson) ?? new();
                var cyclic = conditions.TryGetValue("CyclicProcedure", out var cy) && cy.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase);
                if (!cyclic) throw new NhcxSettingsException($"{code} is already on this preauth.");
                var max = conditions.TryGetValue("MaximumCyclesAllowed", out var m) && int.TryParse(m, out var n) ? n : 0;
                var highest = same.Max(l => l.Cycle);
                if (max > 0 && same.Count >= max) throw new NhcxSettingsException($"{code} allows {max} cycle(s); all are already on this preauth.");
                cycle = highest + 1;
            }
            var unit = NhcxPlans.IsOpenRate(row) ? 0 : row.Rate ?? 0;
            _db.NhcxClaimLines.Add(new NhcxClaimLine
            {
                ClaimId = claim.Id, Seq = seq, Kind = kind, Code = row.Code, Display = row.Display, CategoryCode = row.CategoryCode,
                CategoryDisplay = row.CategoryDisplay, UnitPrice = unit, Quantity = 1, Amount = Round(unit), Cycle = cycle,
            });
            await _db.SaveChangesAsync(ct);
            return cycle > 1 ? $"{code} added as cycle {cycle}." : $"{code} added.";
        }

        private async Task<string> AddCoverAsync(NhcxClaim claim, NhcxLineInput input, CancellationToken ct)
        {
            var plan = await ReadyPlanAsync(claim, ct)
                       ?? throw new NhcxSettingsException("Fetch the payer's insurance plan first, the preauth quotes its packages and its rates.");
            if (await _db.NhcxClaimPlanBenefits.AnyAsync(b => b.PlanId == plan.Id && (b.Kind == "Procedure" || b.Kind == "Implant"), ct))
                throw new NhcxSettingsException("This plan lists packages: quote a package.");
            var cover = await _db.NhcxClaimPlanBenefits.AsNoTracking()
                .FirstOrDefaultAsync(b => b.PlanId == plan.Id && b.Id == input.BenefitId && b.Kind == "Benefit", ct)
                ?? throw new NhcxSettingsException("That cover is not in this plan.");
            var name = cover.Display ?? cover.Code;
            await InsertCustomAsync(claim, "Procedure", cover.Code, name, cover.CategoryCode, cover.CategoryDisplay, 0, ct);
            return $"{name} added.";
        }

        private async Task<string> AddCustomAsync(NhcxClaim claim, NhcxLineInput input, CancellationToken ct)
        {
            var modes = await ModesAsync(claim, ct);
            if (!modes.CustomLines) throw new NhcxSettingsException("This payer takes only lines from its insurance plan.");
            var kind = input.Kind == "Implant" ? "Implant" : "Procedure";
            var code = (input.Code ?? string.Empty).Trim();
            if (code.Length == 0) throw new NhcxSettingsException("Enter a code for the custom line.");
            var name = (input.Display ?? string.Empty).Trim();
            if (name.Length == 0) throw new NhcxSettingsException("Enter a name for the custom line.");
            decimal price = 0;
            if (!string.IsNullOrWhiteSpace(input.UnitPrice)
                && (!decimal.TryParse(input.UnitPrice.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out price) || price < 0))
                throw new NhcxSettingsException("Enter the custom line's price as a number, zero or more.");
            var category = string.IsNullOrWhiteSpace(input.CategoryCode) ? null : input.CategoryCode.Trim();
            string? categoryDisplay = null;
            if (category != null)
            {
                var plan = await ReadyPlanAsync(claim, ct);
                if (plan != null)
                    categoryDisplay = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id && b.CategoryCode == category)
                        .Select(b => b.CategoryDisplay).FirstOrDefaultAsync(ct);
            }
            await InsertCustomAsync(claim, kind, code, name, category, categoryDisplay, price, ct);
            return $"{code} added as a custom line.";
        }

        private async Task InsertCustomAsync(NhcxClaim claim, string kind, string code, string name, string? category, string? categoryDisplay,
            decimal price, CancellationToken ct)
        {
            var lines = await _db.NhcxClaimLines.Where(l => l.ClaimId == claim.Id).ToListAsync(ct);
            if (lines.Any(l => l.Kind == kind && l.Code == code && l.CategoryCode == category && l.Display == name))
                throw new NhcxSettingsException($"{name} ({code}) is already on this preauth.");
            _db.NhcxClaimLines.Add(new NhcxClaimLine
            {
                ClaimId = claim.Id, Seq = lines.Count == 0 ? 1 : lines.Max(l => l.Seq) + 1, Kind = kind, Code = code, Display = name,
                CategoryCode = category, CategoryDisplay = categoryDisplay, UnitPrice = price, Quantity = 1, Amount = Round(price), Custom = true,
            });
            await _db.SaveChangesAsync(ct);
        }

        /// <summary>"Update lines": every posted row checked first, then all written together.</summary>
        public async Task<string> UpdateAsync(NhcxClaim claim, IReadOnlyList<NhcxLineUpdate> rows, CancellationToken ct)
        {
            await GuardOpenAsync(claim, ct);
            var lines = await _db.NhcxClaimLines.Where(l => l.ClaimId == claim.Id).ToListAsync(ct);
            var plan = await ReadyPlanAsync(claim, ct);
            var benefits = plan == null ? new List<NhcxClaimPlanBenefit>()
                : await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id && lines.Select(l => l.Code).Contains(b.Code)).ToListAsync(ct);
            foreach (var row in rows)
            {
                var line = lines.FirstOrDefault(l => l.Id == row.Id);
                if (line == null) continue;
                if (!string.IsNullOrWhiteSpace(row.Quantity))
                {
                    if (!decimal.TryParse(row.Quantity.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var q))
                        throw new NhcxSettingsException($"Enter a quantity for {line.Code}.");
                    if (q != decimal.Truncate(q)) throw new NhcxSettingsException($"The quantity of {line.Code} must be a whole number.");
                    if (q <= 0) throw new NhcxSettingsException($"Enter a quantity for {line.Code}.");
                    line.Quantity = q;
                }
                if (IsOpen(line, benefits) && row.UnitPrice != null)
                {
                    if (!decimal.TryParse(row.UnitPrice.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var p))
                        throw new NhcxSettingsException($"Enter a price for {line.Code}.");
                    if (p < 0) throw new NhcxSettingsException($"The price of {line.Code} cannot be negative.");
                    line.UnitPrice = p;
                }
                line.Amount = Round(line.UnitPrice * line.Quantity);
            }
            await _db.SaveChangesAsync(ct);
            await AfterWriteAsync(claim, ct);
            return "Lines updated.";
        }

        public async Task<string> RemoveAsync(NhcxClaim claim, int lineId, CancellationToken ct)
        {
            await GuardOpenAsync(claim, ct);
            var line = await _db.NhcxClaimLines.FirstOrDefaultAsync(l => l.ClaimId == claim.Id && l.Id == lineId, ct)
                       ?? throw new NhcxSettingsException("That line is not on this preauth.", 404);
            _db.NhcxClaimLines.Remove(line);
            await _db.SaveChangesAsync(ct);
            await AfterWriteAsync(claim, ct);
            return "Line removed.";
        }

        private async Task GuardOpenAsync(NhcxClaim claim, CancellationToken ct)
        {
            if (await _db.NhcxClaimSubmissions.AnyAsync(s => s.ClaimId == claim.Id, ct))
                throw new NhcxSettingsException("The claim has gone to the payer, so the pre-authorisation is read only: no enhancement or change " +
                                                "can be made. It can only be cancelled while the payer is deciding the claim.");
        }

        /// <summary>The claim's total follows its lines; then the automatic checks run. Nothing here fails the write.</summary>
        private async Task AfterWriteAsync(NhcxClaim claim, CancellationToken ct)
        {
            claim.PreauthTotal = await _db.NhcxClaimLines.Where(l => l.ClaimId == claim.Id).SumAsync(l => (decimal?)l.Amount, ct) ?? 0;
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            await OnLinesChangedAsync(claim.Id, ct);
        }

        public async Task OnLinesChangedAsync(int claimId, CancellationToken ct)
        {
            await EnsureAuthRequirementsAsync(claimId, ct);
            await EnsureBenefitsAsync(claimId, ct);
        }

        // ================= A2 auth-requirements =================

        public async Task<string> RequestAuthAsync(NhcxClaim claim, CancellationToken ct)
        {
            if (!NhcxEligibility.InForce(claim))
                throw new NhcxSettingsException("Check the policy's eligibility before validating a procedure set against it.");
            var modes = await ModesAsync(claim, ct);
            if (modes.AuthRequirements == "off") throw new NhcxSettingsException("This payer does not take that check.");
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            if (lines.Count == 0) throw new NhcxSettingsException("Choose the line items first, this checks the procedure set, so there has to be one.");
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            if (string.IsNullOrWhiteSpace(view.EffectiveHfrId) || string.IsNullOrWhiteSpace(view.EffectiveParticipantCode))
                throw new NhcxSettingsException("Set the facility's HFR ID and NHCX participant code under Settings before checking requirements.");
            _eligibility.RequireGateway();

            var items = await CheckItemsAsync(claim, lines, ct);
            var recipient = NhcxEligibility.FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to ask.");
            var payer = new NhcxPayerRef(NhcxEligibility.FirstNonEmpty(claim.PayerId, _gateway.Options.DefaultPayerCode) ?? recipient, claim.PayerName);
            var name = await _db.Hospitals.AsNoTracking().Where(h => h.HospitalID == claim.HospitalId).Select(h => h.Name).FirstOrDefaultAsync(ct);
            JsonObject bundle;
            try
            {
                bundle = NhcxFhir.EligibilityBundle("auth-requirements", claim.MemberId, claim.PolicyCode,
                    new NhcxFacilityRef(view.EffectiveHfrId!, name ?? view.EffectiveHfrId!), payer, items, null, _now());
            }
            catch (NhcxBundleException ex) { throw new NhcxSettingsException(ex.Message); }
            var headers = new Dictionary<string, string> { [NhcxProtocol.SenderCode] = view.EffectiveParticipantCode! };
            var abha = NhcxFhir.HyphenatedAbha(claim.AbhaNumber);
            if (abha != null) headers["x-hcx-ben-abha-id"] = abha;
            foreach (var (k, v) in await _eligibility.BioHeadersAsync(claim, NhcxBiometrics.Preauth, true, ct)) headers[k] = v;
            var workflow = string.Equals(_gateway.Options.EligibilityWorkflowId, "case", StringComparison.OrdinalIgnoreCase) ? claim.ClaimNo : "11";

            var (txnId, correlationId, failed) = await _eligibility.SendAsync("v1/coverageeligibility/check", bundle, recipient, workflow, headers, claim, ct);

            var auth = await _db.NhcxClaimAuths.FirstOrDefaultAsync(a => a.ClaimId == claim.Id, ct);
            if (auth == null) _db.NhcxClaimAuths.Add(auth = new NhcxClaimAuth { ClaimId = claim.Id });
            else
            {
                _db.NhcxClaimAuthItems.RemoveRange(_db.NhcxClaimAuthItems.Where(i => i.AuthId == auth.Id));
                _db.NhcxClaimAuthRequirements.RemoveRange(_db.NhcxClaimAuthRequirements.Where(r => r.AuthId == auth.Id));
            }
            auth.Status = failed == null ? "checking" : "error";
            auth.ErrorMessage = failed;
            auth.TxnId = txnId;
            auth.CorrelationId = correlationId;
            auth.RequestedAt = _now();
            auth.SettledAt = null;
            auth.Outcome = auth.Disposition = auth.ResponseJson = null;
            auth.Inforce = null;
            auth.AskedCodes = Fingerprint(lines);
            await _db.SaveChangesAsync(ct);
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return "Procedure set sent to the payer for validation.";
        }

        /// <summary>A2 ensure_auth_requirements: sends only under auto, in force, with lines, a changed set and nothing out. Never raises.</summary>
        public async Task<bool> EnsureAuthRequirementsAsync(int claimId, CancellationToken ct)
        {
            try
            {
                var claim = await _db.NhcxClaims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
                if (claim == null || !NhcxEligibility.InForce(claim)) return false;
                var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claimId).ToListAsync(ct);
                if (lines.Count == 0) return false;
                if ((await ModesAsync(claim, ct)).AuthRequirements != "auto") return false;
                var ruling = await _db.NhcxClaimAuths.AsNoTracking().FirstOrDefaultAsync(a => a.ClaimId == claimId, ct);
                if (ruling?.Status == "checking") return false; // re-sent by C3 when it lands, if the set changed meanwhile
                if (ruling != null && ruling.Status != "error" && ruling.AskedCodes == Fingerprint(lines)) return false;
                await RequestAuthAsync(claim, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("NHCX automatic auth-requirements check for case {Claim} not sent: {Why}", claimId, ex.Message);
                return false;
            }
        }

        // ================= A2 benefits on the quoted set =================

        /// <summary>The Benefits check card's "Ask what the policy covers".</summary>
        public async Task<string> BenefitsCheckAsync(NhcxClaim claim, CancellationToken ct)
        {
            var modes = await ModesAsync(claim, ct);
            if (modes.CoverageBenefits == "off") throw new NhcxSettingsException("This payer does not take that check.");
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            await _eligibility.RunCheckAsync(claim, "benefits", claim.PolicyCode, claim.MemberId, null, null, ct, await CheckItemsAsync(claim, lines, ct));
            claim.BenefitsCodes = Fingerprint(lines);
            await _db.SaveChangesAsync(ct);
            return "Eligibility request queued to the payer.";
        }

        /// <summary>A2 ensure_benefits. Never raises.</summary>
        public async Task<bool> EnsureBenefitsAsync(int claimId, CancellationToken ct)
        {
            try
            {
                var claim = await _db.NhcxClaims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
                if (claim == null || !NhcxEligibility.InForce(claim)) return false;
                var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claimId).ToListAsync(ct);
                if (lines.Count == 0) return false;
                if ((await ModesAsync(claim, ct)).CoverageBenefits != "auto") return false;
                if (claim.Status == "checking") return false;
                if (claim.Purpose == "benefits" && claim.BenefitsCodes == Fingerprint(lines)) return false;
                await BenefitsCheckAsync(claim, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("NHCX automatic benefits check for case {Claim} not sent: {Why}", claimId, ex.Message);
                return false;
            }
        }

        // ================= the procedure set =================

        /// <summary>D13 asked_codes: sorted "&lt;code&gt;x&lt;quantity&gt;[&lt;tier codes&gt;]" entries of the non-tier lines, joined by "|".</summary>
        public static string Fingerprint(IReadOnlyCollection<NhcxClaimLine> lines)
        {
            var tiers = lines.Where(l => l.Kind == "Stratification").ToList();
            return string.Join("|", lines.Where(l => l.Kind != "Stratification").Select(l =>
            {
                var own = tiers.Where(t => t.ParentCode == l.Code).Select(t => t.Code).OrderBy(c => c, StringComparer.Ordinal);
                return $"{l.Code}x{l.Quantity.ToString("0.##", CultureInfo.InvariantCulture)}[{string.Join(",", own)}]";
            }).OrderBy(s => s, StringComparer.Ordinal));
        }

        /// <summary>F2 items: one per procedure or implant line; a ward tier rides as a modifier on the procedure it was quoted through.</summary>
        public async Task<IReadOnlyList<NhcxCheckItem>> CheckItemsAsync(NhcxClaim claim, IReadOnlyList<NhcxClaimLine> lines, CancellationToken ct)
        {
            var plan = await ReadyPlanAsync(claim, ct);
            var offers = plan == null ? new List<NhcxClaimPlanBenefit>()
                : await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id && b.ExtrasJson != null).ToListAsync(ct);
            var main = lines.Where(l => l.Kind != "Stratification").OrderBy(l => l.Seq).ToList();
            var riders = main.ToDictionary(l => l, _ => new List<(string, string)>());
            var loose = new List<NhcxClaimLine>();
            foreach (var t in lines.Where(l => l.Kind == "Stratification").OrderBy(l => l.Seq))
            {
                var host = main.FirstOrDefault(l => l.Kind == "Procedure" && l.Code == t.ParentCode)
                           ?? main.FirstOrDefault(l => l.Kind == "Procedure"
                                && offers.Any(b => b.Code == l.Code && NhcxPlans.Extras(b).Any(x => x.Type == "Stratification" && x.Code == t.Code)))
                           ?? main.FirstOrDefault(l => l.Kind == "Procedure");
                if (host != null) riders[host].Add((t.Code, t.Display ?? t.Code));
                else loose.Add(t);
            }
            var items = main.Select(l => new NhcxCheckItem(l.Code, l.Display ?? l.Code, l.Quantity, l.CategoryCode, l.CategoryDisplay,
                riders[l].Count == 0 ? null : riders[l])).ToList();
            items.AddRange(loose.Select(t => new NhcxCheckItem(t.Code, t.Display ?? t.Code, t.Quantity, t.CategoryCode, t.CategoryDisplay)));
            return items;
        }

        // ================= the Pre-authorisation tab =================

        public async Task<NhcxPreauthDesk> DeskAsync(NhcxClaim claim, CancellationToken ct)
        {
            await _plans.ReuseOnOpenAsync(claim, ct);
            var plan = await _plans.SummaryAsync(claim, ct);
            var modes = await ModesAsync(claim, ct);
            var readOnly = await _db.NhcxClaimSubmissions.AnyAsync(s => s.ClaimId == claim.Id, ct);
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            var planRow = plan?.Status == "ready" ? await ReadyPlanAsync(claim, ct) : null;
            var codes = lines.Select(l => l.Code).Concat(lines.Select(l => l.ParentCode ?? string.Empty)).Distinct().ToList();
            var benefits = planRow == null ? new List<NhcxClaimPlanBenefit>()
                : await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == planRow.Id && codes.Contains(b.Code)).ToListAsync(ct);

            var main = lines.Where(l => l.Kind != "Stratification").ToList();
            var tiersOf = main.ToDictionary(l => l.Id, _ => new List<NhcxTierView>());
            var orphanRows = new List<NhcxClaimLine>();
            foreach (var t in lines.Where(l => l.Kind == "Stratification"))
            {
                var host = main.FirstOrDefault(l => l.Kind == "Procedure" && l.Code == t.ParentCode) ?? main.FirstOrDefault(l => l.Kind == "Procedure");
                if (host != null) tiersOf[host.Id].Add(new NhcxTierView(t.Id, t.Code, t.Display, t.Amount));
                else orphanRows.Add(t);
            }
            var view = main.Concat(orphanRows).OrderBy(l => l.Seq).Select(l => new NhcxLineView(l.Id, l.Seq, l.Kind, l.Code, l.Display, l.CategoryCode,
                l.CategoryDisplay, l.UnitPrice, l.Quantity, l.Amount, l.ParentCode, l.Cycle, l.Custom, IsOpen(l, benefits),
                tiersOf.TryGetValue(l.Id, out var tv) ? tv : Array.Empty<NhcxTierView>())).ToList();

            // suggestions from the quoted procedures' plan entries, codes already quoted left out, each code once
            var implants = new List<NhcxImplantSuggestion>();
            var tierSuggestions = new List<NhcxTierSuggestion>();
            if (planRow != null)
            {
                var implantRows = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == planRow.Id && b.Kind == "Implant").ToListAsync(ct);
                foreach (var l in main.Where(l => l.Kind == "Procedure" && !l.Custom))
                {
                    var b = benefits.FirstOrDefault(x => x.Code == l.Code && x.CategoryCode == l.CategoryCode) ?? benefits.FirstOrDefault(x => x.Code == l.Code);
                    if (b == null) continue;
                    foreach (var x in NhcxPlans.Extras(b))
                    {
                        if (x.Code == null) continue;
                        if (x.Type == "Implant" && !lines.Any(q => q.Kind == "Implant" && q.Code == x.Code) && implants.All(i => i.Code != x.Code))
                        {
                            var own = implantRows.FirstOrDefault(r => r.Code == x.Code && r.CategoryCode == l.CategoryCode) ?? implantRows.FirstOrDefault(r => r.Code == x.Code);
                            implants.Add(new NhcxImplantSuggestion(x.Code, own?.Display ?? x.Label, own?.Rate ?? x.Rate, own?.CategoryCode ?? l.CategoryCode, l.Code));
                        }
                        if (x.Type == "Stratification" && !lines.Any(q => q.Kind == "Stratification" && q.Code == x.Code && q.ParentCode == l.Code)
                            && tierSuggestions.All(s => !(s.Code == x.Code && s.ForCode == l.Code)))
                            tierSuggestions.Add(new NhcxTierSuggestion(x.Code, x.Label, x.Rate, l.Code, l.Display, l.CategoryCode));
                    }
                }
            }

            var benefitsView = new NhcxBenefitsCheckView(claim.Purpose == "benefits", claim.Purpose == "benefits" ? claim.Status : null,
                claim.Purpose == "benefits" ? claim.CheckedAt : null, claim.Purpose == "benefits" ? claim.Outcome : null,
                claim.Purpose == "benefits" ? claim.Disposition : null, claim.Purpose == "benefits" ? claim.ErrorMessage : null,
                claim.Purpose == "benefits" && !string.IsNullOrWhiteSpace(claim.BenefitItemsJson) ? Parse(claim.BenefitItemsJson) : null,
                claim.Purpose == "benefits" && lines.Count > 0 && claim.BenefitsCodes != Fingerprint(lines));

            NhcxRulingView? ruling = null;
            var auth = await _db.NhcxClaimAuths.AsNoTracking().FirstOrDefaultAsync(a => a.ClaimId == claim.Id, ct);
            if (auth != null)
            {
                var items = await _db.NhcxClaimAuthItems.AsNoTracking().Where(i => i.AuthId == auth.Id).OrderBy(i => i.Seq).ToListAsync(ct);
                var reqs = await _db.NhcxClaimAuthRequirements.AsNoTracking().Where(r => r.AuthId == auth.Id)
                    .OrderBy(r => r.Kind).ThenBy(r => r.Seq).ToListAsync(ct);
                var quoted = main.Select(l => l.Code).Distinct().OrderBy(c => c, StringComparer.Ordinal);
                var ruled = items.Select(i => i.Code).Where(c => c.Length > 0).Distinct().OrderBy(c => c, StringComparer.Ordinal);
                var stale = auth.Status == "ready" && !quoted.SequenceEqual(ruled);
                ruling = new NhcxRulingView(auth.Status, auth.RequestedAt, auth.SettledAt, auth.ErrorMessage, auth.Outcome, auth.Disposition,
                    auth.Inforce, stale, items, reqs.Where(r => r.AtPreauth).ToList(), reqs.Where(r => !r.AtPreauth).ToList());
            }
            return new NhcxPreauthDesk(NhcxEligibility.InForce(claim), readOnly, plan, modes, view, view.Sum(l => l.Amount + l.Tiers.Sum(t => t.Amount)),
                implants, tierSuggestions, benefitsView, ruling, Math.Max(15, _gateway.Options.ResponsePollSeconds));
        }

        // ================= helpers =================

        private async Task<NhcxCheckModes> ModesAsync(NhcxClaim claim, CancellationToken ct)
        {
            var b = await _payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            return new NhcxCheckModes(b.CustomLines == true, b.AuthRequirements ?? "manual", b.CoverageBenefits ?? "manual", b.CheckPollSeconds ?? 0);
        }

        private Task<NhcxClaimPlan?> ReadyPlanAsync(NhcxClaim claim, CancellationToken ct)
            => _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);

        /// <summary>D16: a custom line's price is always open; a plan line's only where the plan names no rate, or 0 with no ward tier.</summary>
        private static bool IsOpen(NhcxClaimLine line, IReadOnlyCollection<NhcxClaimPlanBenefit> benefits)
        {
            if (line.Custom) return true;
            if (line.Kind == "Stratification") return false;
            var b = benefits.FirstOrDefault(x => x.Code == line.Code && x.CategoryCode == line.CategoryCode && x.Kind == line.Kind)
                    ?? benefits.FirstOrDefault(x => x.Code == line.Code && x.Kind == line.Kind);
            return b != null && NhcxPlans.IsOpenRate(b);
        }

        private static decimal Round(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);

        private static JsonNode? Parse(string? json)
        {
            try { return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json!); }
            catch (JsonException) { return null; }
        }
    }
}
