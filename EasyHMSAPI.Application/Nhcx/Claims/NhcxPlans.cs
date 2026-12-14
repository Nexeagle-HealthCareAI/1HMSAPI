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
    public sealed record NhcxPlanCategory(string? Code, string? Display, int Count, int Quotable);

    /// <summary>The plan as the case screen shows it (S7 card and Overview row, S7.2's form count among it).</summary>
    public sealed record NhcxPlanSummary(string Status, DateTimeOffset? RequestedAt, DateTimeOffset? FetchedAt, string? ErrorMessage,
        string? PlanIdentifier, string? PlanTitle, string? PlanType, decimal? SumInsured, IReadOnlyList<NhcxRequirement> PolicyDocuments,
        JsonNode? Details, int Packages, int Quotable, bool HasPackageMaster, IReadOnlyList<NhcxPlanCategory> Categories, int Forms,
        bool ProofOfPresence);

    /// <summary>One match of the line search (S8.1 Code type-ahead).</summary>
    public sealed record NhcxBenefitMatch(int Id, string Code, string? Display, string? CategoryCode, string? CategoryDisplay, string? Kind,
        decimal? Rate, string? Currency, int Tiers, decimal? HighestWithTier, bool Open);

    /// <summary>One package in full (S7.1).</summary>
    public sealed record NhcxBenefitDetail(int Id, int Seq, string Code, string? Display, string? CategoryCode, string? CategoryDisplay,
        string? Kind, decimal? Rate, string? Currency, string? CostType, string? Requirement, IReadOnlyDictionary<string, string> Conditions,
        IReadOnlyList<NhcxExtra> Extras, IReadOnlyList<NhcxRequirement> SupportingInfo);

    public sealed record NhcxFormRow(int Id, string Url, string? FormId, string? Title, string? Kind, string Stage, int Questions);

    public sealed record NhcxFormDetail(int Id, string Url, string? FormId, string? Title, string? Kind, string Stage, IReadOnlyList<NhcxFormItem> Items);

    /// <summary>
    /// The payer's package master on a case (A3 request, its reuse, the reply C4 applies, and the reads of S7): fetched by
    /// itself when a validation opens a case in force, copied from another case of the same policy, facility and payer when one
    /// is held, and asked of the payer otherwise. Every refusal is an <see cref="NhcxSettingsException"/> with the desk's words.
    /// </summary>
    public sealed class NhcxPlans
    {
        public const string SeedNote = "Seeded for test T13";
        internal static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly AppDbContext _db;
        private readonly NhcxGateway _gateway;
        private readonly NhcxEligibility _eligibility;
        private readonly NhcxSettingsService _settings;
        private readonly NhcxPayerConfigs _payers;
        private readonly ILogger<NhcxPlans> _logger;
        private readonly Func<DateTimeOffset> _now;

        public NhcxPlans(AppDbContext db, NhcxGateway gateway, NhcxEligibility eligibility, NhcxSettingsService settings,
            NhcxPayerConfigs payers, ILogger<NhcxPlans> logger)
        {
            _db = db;
            _gateway = gateway;
            _eligibility = eligibility;
            _settings = settings;
            _payers = payers;
            _logger = logger;
            _now = () => DateTimeOffset.UtcNow;
        }

        // ================= A3 =================

        /// <summary>The desk's "Fetch insurance plan" (refresh false) or "Fetch again" (refresh true).</summary>
        public Task<string> FetchAsync(NhcxClaim claim, bool refresh, CancellationToken ct)
        {
            if (NhcxEligibility.Beneficiaries(claim).Count > 1 && string.IsNullOrEmpty(claim.BeneficiaryMemberId))
                throw new NhcxSettingsException("Choose which member of the policy is the patient on the Overview tab first.");
            return RequestPlanAsync(claim, refresh, ct);
        }

        public async Task<string> RequestPlanAsync(NhcxClaim claim, bool refresh, CancellationToken ct)
        {
            var view = await _settings.GetAsync(claim.HospitalId, false, ct);
            var hfr = (view.EffectiveHfrId ?? string.Empty).Trim();
            if (!refresh && await ReusePlanAsync(claim, hfr, ct))
                return "Using the package master already held for this policy - Fetch again asks the payer for a new one.";

            if (hfr.Length == 0) throw new NhcxSettingsException("Set the facility's HFR ID under Settings before fetching a package master.");
            var sender = (view.EffectiveParticipantCode ?? string.Empty).Trim();
            if (sender.Length == 0)
                throw new NhcxSettingsException("Set the facility's NHCX participant code under Settings before fetching a package master.");
            var policy = (claim.PolicyCode ?? string.Empty).Trim();

            if (policy.Length > 0 && await _payers.KindAsync(claim.HospitalId, claim.PayerId, ct) == "gov")
            {
                var since = _now().AddMinutes(-60);
                var digits = NhcxPayerConfigs.NumericPart(claim.PayerId);
                var pending = (await (from p in _db.NhcxClaimPlans.AsNoTracking()
                                      join c in _db.NhcxClaims.AsNoTracking() on p.ClaimId equals c.Id
                                      where p.Status == "fetching" && p.PolicyCode == policy && p.ProviderId == hfr && p.RequestedAt >= since
                                      orderby p.RequestedAt descending
                                      select new { p.RequestedAt, p.CorrelationId, c.PayerId }).ToListAsync(ct))
                    .FirstOrDefault(x => NhcxPayerConfigs.NumericPart(x.PayerId) == digits);
                if (pending != null)
                    throw new NhcxSettingsException(
                        $"The package master of {policy} was already requested at {Local(pending.RequestedAt)} (correlation {pending.CorrelationId}); " +
                        "the payer refuses a second request meanwhile (PAYR-1406), so none is sent.");
            }

            JsonObject bundle;
            try { bundle = NhcxFhir.PlanRequestBundle(policy, hfr); }
            catch (NhcxBundleException ex) { throw new NhcxSettingsException(ex.Message); }
            _eligibility.RequireGateway();
            var recipient = NhcxEligibility.FirstNonEmpty(claim.ProcessingId, claim.PayerId, _gateway.Options.DefaultPayerCode)
                            ?? throw new NhcxSettingsException("The case names no payer to ask.");
            var workflow = string.IsNullOrWhiteSpace(_gateway.Options.PlanWorkflowId)
                           || string.Equals(_gateway.Options.PlanWorkflowId, "case", StringComparison.OrdinalIgnoreCase)
                ? "1" : _gateway.Options.PlanWorkflowId.Trim();

            var (txnId, correlationId, failed) = await _eligibility.SendAsync("v1/insuranceplan/request", bundle, recipient, workflow,
                new Dictionary<string, string> { [NhcxProtocol.SenderCode] = sender }, claim, ct);

            await using (var tx = await BeginAsync(ct))
            {
                var plan = await _db.NhcxClaimPlans.FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
                if (plan == null) _db.NhcxClaimPlans.Add(plan = new NhcxClaimPlan { ClaimId = claim.Id });
                else _db.NhcxClaimPlanBenefits.RemoveRange(_db.NhcxClaimPlanBenefits.Where(b => b.PlanId == plan.Id));
                plan.Status = failed == null ? "fetching" : "error";
                plan.ErrorMessage = failed;
                plan.TxnId = txnId;
                plan.CorrelationId = correlationId;
                plan.RequestedAt = _now();
                plan.FetchedAt = null;
                plan.PolicyCode = policy.Length > 0 ? policy : null;
                plan.ProviderId = hfr;
                plan.PlanIdentifier = plan.PlanTitle = plan.PlanType = null;
                plan.SumInsured = null;
                plan.PolicyDocumentsJson = plan.DetailsJson = plan.ResponseJson = null;
                await _db.SaveChangesAsync(ct);
                if (tx != null) await tx.CommitAsync(ct);
            }
            if (failed != null) throw new NhcxSettingsException(failed, 502);
            return "Insurance plan requested from the payer.";
        }

        /// <summary>Copies the newest ready master of another case with the same policy, facility HFR ID and payer. No call is made.</summary>
        public async Task<bool> ReusePlanAsync(NhcxClaim claim, string? hfrId, CancellationToken ct)
        {
            var policy = (claim.PolicyCode ?? string.Empty).Trim();
            var hfr = (hfrId ?? string.Empty).Trim();
            if (policy.Length == 0 || hfr.Length == 0) return false;
            var source = await (from p in _db.NhcxClaimPlans.AsNoTracking()
                                join c in _db.NhcxClaims.AsNoTracking() on p.ClaimId equals c.Id
                                where p.Status == "ready" && p.ClaimId != claim.Id && p.PolicyCode == policy && p.ProviderId == hfr
                                      && c.PayerId == claim.PayerId
                                orderby p.FetchedAt descending, p.Id descending
                                select p).FirstOrDefaultAsync(ct);
            if (source == null) return false;

            var benefits = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == source.Id).OrderBy(b => b.Seq).ToListAsync(ct);
            var forms = await _db.NhcxClaimPlanForms.AsNoTracking().Where(f => f.PlanId == source.Id).ToListAsync(ct);
            await using var tx = await BeginAsync(ct);
            var plan = await _db.NhcxClaimPlans.FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            if (plan == null)
            {
                _db.NhcxClaimPlans.Add(plan = new NhcxClaimPlan { ClaimId = claim.Id });
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                _db.NhcxClaimPlanBenefits.RemoveRange(_db.NhcxClaimPlanBenefits.Where(b => b.PlanId == plan.Id));
                _db.NhcxClaimPlanForms.RemoveRange(_db.NhcxClaimPlanForms.Where(f => f.PlanId == plan.Id));
            }
            plan.Status = source.Status;
            plan.TxnId = source.TxnId;
            plan.CorrelationId = source.CorrelationId;
            plan.RequestedAt = source.RequestedAt;
            plan.FetchedAt = source.FetchedAt;
            plan.ErrorMessage = source.ErrorMessage;
            plan.PolicyCode = source.PolicyCode;
            plan.ProviderId = source.ProviderId;
            plan.PlanIdentifier = source.PlanIdentifier;
            plan.PlanTitle = source.PlanTitle;
            plan.PlanType = source.PlanType;
            plan.SumInsured = source.SumInsured;
            plan.PolicyDocumentsJson = source.PolicyDocumentsJson;
            plan.DetailsJson = source.DetailsJson;
            plan.ResponseJson = null; // the audit copy is the source row's
            var planId = plan.Id;
            _db.NhcxClaimPlanBenefits.AddRange(benefits.Select(b => new NhcxClaimPlanBenefit
            {
                PlanId = planId, Seq = b.Seq, CategoryCode = b.CategoryCode, CategoryDisplay = b.CategoryDisplay, Code = b.Code,
                Display = b.Display, Kind = b.Kind, Rate = b.Rate, Currency = b.Currency, CostType = b.CostType, Requirement = b.Requirement,
                ConditionsJson = b.ConditionsJson, ExtrasJson = b.ExtrasJson, SupportingInfoJson = b.SupportingInfoJson,
            }));
            _db.NhcxClaimPlanForms.AddRange(forms.Select(f => new NhcxClaimPlanForm
            {
                PlanId = planId, Url = f.Url, FormId = f.FormId, Title = f.Title, Kind = f.Kind, Stage = f.Stage, ItemsJson = f.ItemsJson,
            }));
            await _db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return true;
        }

        /// <summary>
        /// A validation left an open case in force (C2, or the desk choosing the patient): the plan is requested without the
        /// desk asking, reuse first. Never raises; returns the flash, or null when nothing was done.
        /// </summary>
        public async Task<string?> PlanOnCaseCreatedAsync(int claimId, CancellationToken ct)
        {
            try
            {
                if (string.Equals(_gateway.Options.PlanTrigger, "manual", StringComparison.OrdinalIgnoreCase)) return null;
                var claim = await _db.NhcxClaims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
                if (claim == null || claim.Provisional || claim.Status != "eligible") return null;
                if (await _db.NhcxClaimPlans.AnyAsync(p => p.ClaimId == claimId, ct)) return null;
                return await RequestPlanAsync(claim, false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("NHCX automatic plan fetch for case {Claim} not sent: {Why}", claimId, ex.Message);
                return null;
            }
        }

        /// <summary>Opening the case or reading its plan: a held ready master is copied; nothing is sent.</summary>
        public async Task ReuseOnOpenAsync(NhcxClaim claim, CancellationToken ct)
        {
            try
            {
                if (claim.Provisional || string.IsNullOrWhiteSpace(claim.PolicyCode)) return;
                if (await _db.NhcxClaimPlans.AnyAsync(p => p.ClaimId == claim.Id, ct)) return;
                var view = await _settings.GetAsync(claim.HospitalId, false, ct);
                await ReusePlanAsync(claim, view.EffectiveHfrId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("NHCX plan reuse on opening case {Claim} failed: {Why}", claim.ClaimNo, ex.Message);
            }
        }

        // ================= C4 apply =================

        /// <summary>Writes a read master onto the plan row in one transaction: values, packages and forms replaced.</summary>
        public async Task ApplyAsync(NhcxClaimPlan row, NhcxPlanRead? parsed, JsonObject body, CancellationToken ct)
        {
            await using var tx = await BeginAsync(ct);
            _db.NhcxClaimPlanBenefits.RemoveRange(_db.NhcxClaimPlanBenefits.Where(b => b.PlanId == row.Id));
            _db.NhcxClaimPlanForms.RemoveRange(_db.NhcxClaimPlanForms.Where(f => f.PlanId == row.Id));
            var hasBenefits = parsed is { Benefits.Count: > 0 };
            row.Status = hasBenefits ? "ready" : "empty";
            row.FetchedAt = _now();
            row.ErrorMessage = parsed == null ? NhcxNoPlanException.Note : null;
            row.PlanIdentifier = parsed?.PlanIdentifier;
            row.PlanTitle = parsed?.PlanTitle;
            row.PlanType = parsed?.PlanType;
            row.SumInsured = parsed?.SumInsured;
            row.PolicyDocumentsJson = parsed == null ? null : JsonSerializer.Serialize(parsed.PolicyDocuments, Camel);
            row.DetailsJson = parsed == null || parsed.Details.Count == 0 ? null : parsed.Details.ToJsonString();
            row.ResponseJson = body.ToJsonString();
            if (parsed != null)
            {
                var seq = 0;
                _db.NhcxClaimPlanBenefits.AddRange(parsed.Benefits.Select(b => new NhcxClaimPlanBenefit
                {
                    PlanId = row.Id, Seq = ++seq, CategoryCode = Cap(b.CategoryCode, 100), CategoryDisplay = Cap(b.CategoryDisplay, 400),
                    Code = Cap(b.Code, 100)!, Display = Cap(b.Display, 1000), Kind = b.Kind, Rate = b.Rate, Currency = Cap(b.Currency, 20),
                    CostType = Cap(b.CostType, 100), Requirement = Cap(b.Requirement, 200),
                    ConditionsJson = b.Conditions.Count == 0 ? null : JsonSerializer.Serialize(b.Conditions),
                    ExtrasJson = b.Extras.Count == 0 ? null : JsonSerializer.Serialize(b.Extras, Camel),
                    SupportingInfoJson = b.SupportingInfo.Count == 0 ? null : JsonSerializer.Serialize(b.SupportingInfo, Camel),
                }));
                _db.NhcxClaimPlanForms.AddRange(parsed.Forms.Where(f => f.Url.Length <= 450).Select(f => new NhcxClaimPlanForm
                {
                    PlanId = row.Id, Url = f.Url, FormId = Cap(f.FormId, 200), Title = Cap(f.Title, 1000), Kind = Cap(f.Kind, 100), Stage = f.Stage,
                    ItemsJson = JsonSerializer.Serialize(f.Items, Camel),
                }));
            }
            if (row.Status == "ready")
            {
                var payerId = await _db.NhcxClaims.Where(c => c.Id == row.ClaimId).Select(c => c.PayerId).FirstOrDefaultAsync(ct);
                var digits = NhcxPayerConfigs.NumericPart(payerId);
                if (digits.Length > 0)
                    foreach (var p in await _db.NhcxParticipants.Where(p => p.Code.StartsWith(digits + "@") && p.PlanFetchedAt == null).ToListAsync(ct))
                        p.PlanFetchedAt = _now();
            }
            await _db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }

        // ================= S7 reads =================

        public async Task<NhcxPlanSummary?> SummaryAsync(NhcxClaim claim, CancellationToken ct)
        {
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            if (plan == null) return null;
            var rows = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id)
                .Select(b => new { b.CategoryCode, b.CategoryDisplay, b.Kind }).ToListAsync(ct);
            var master = rows.Any(r => r.Kind is "Procedure" or "Implant");
            bool Quotable(string? kind) => master ? kind is "Procedure" or "Implant" : kind == "Benefit";
            var categories = rows.GroupBy(r => r.CategoryCode)
                .Select(g => new NhcxPlanCategory(g.Key, g.Select(r => r.CategoryDisplay).FirstOrDefault(d => d != null) ?? g.Key, g.Count(),
                    g.Count(r => Quotable(r.Kind))))
                .OrderBy(c => c.Display, StringComparer.OrdinalIgnoreCase).ToList();
            var docs = Read<List<NhcxRequirement>>(plan.PolicyDocumentsJson) ?? new();
            JsonNode? details = null;
            if (!string.IsNullOrWhiteSpace(plan.DetailsJson)) try { details = JsonNode.Parse(plan.DetailsJson!); } catch (JsonException) { }
            var forms = await _db.NhcxClaimPlanForms.CountAsync(f => f.PlanId == plan.Id, ct);
            return new NhcxPlanSummary(plan.Status, plan.RequestedAt, plan.FetchedAt, plan.ErrorMessage, plan.PlanIdentifier, plan.PlanTitle,
                plan.PlanType, plan.SumInsured, docs, details, rows.Count, rows.Count(r => Quotable(r.Kind)), master, categories, forms,
                docs.Any(d => string.Equals(d.Code, "ADN", StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// The line search: quotable packages (on an indemnity plan, its cover benefits) whose code or name holds the text,
        /// once two letters are typed or a category is chosen; at most <paramref name="limit"/>, in plan order.
        /// </summary>
        public async Task<IReadOnlyList<NhcxBenefitMatch>> SearchAsync(NhcxClaim claim, string? search, string? category, string? kind,
            int limit, CancellationToken ct)
        {
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);
            if (plan == null) return Array.Empty<NhcxBenefitMatch>();
            var text = (search ?? string.Empty).Trim();
            var cat = string.IsNullOrWhiteSpace(category) || category == "All" ? null : category.Trim();
            if (text.Length < 2 && cat == null) return Array.Empty<NhcxBenefitMatch>();
            var master = await _db.NhcxClaimPlanBenefits.AnyAsync(b => b.PlanId == plan.Id && (b.Kind == "Procedure" || b.Kind == "Implant"), ct);
            var q = _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == plan.Id);
            q = master ? q.Where(b => b.Kind == "Procedure" || b.Kind == "Implant") : q.Where(b => b.Kind == "Benefit");
            if (master && kind is "Procedure" or "Implant") q = q.Where(b => b.Kind == kind);
            if (cat != null) q = q.Where(b => b.CategoryCode == cat);
            if (text.Length >= 2)
            {
                var low = text.ToLower();
                q = q.Where(b => b.Code.ToLower().Contains(low) || (b.Display != null && b.Display.ToLower().Contains(low)));
            }
            var rows = await q.OrderBy(b => b.Seq).Take(Math.Clamp(limit, 1, 50)).ToListAsync(ct);
            return rows.Select(b =>
            {
                var tiers = Extras(b).Where(x => x.Type == "Stratification").ToList();
                var top = tiers.Count == 0 ? (decimal?)null : (b.Rate ?? 0) + tiers.Max(t => t.Rate ?? 0);
                return new NhcxBenefitMatch(b.Id, b.Code, b.Display, b.CategoryCode, b.CategoryDisplay, b.Kind, b.Rate, b.Currency, tiers.Count, top,
                    b.Kind == "Benefit" || IsOpenRate(b));
            }).ToList();
        }

        public async Task<NhcxBenefitDetail> BenefitAsync(NhcxClaim claim, int benefitId, CancellationToken ct)
        {
            var b = await (from x in _db.NhcxClaimPlanBenefits.AsNoTracking()
                           join p in _db.NhcxClaimPlans.AsNoTracking() on x.PlanId equals p.Id
                           where x.Id == benefitId && p.ClaimId == claim.Id
                           select x).FirstOrDefaultAsync(ct)
                    ?? throw new NhcxSettingsException("That package is not in this case's plan.", 404);
            return Detail(b);
        }

        public static NhcxBenefitDetail Detail(NhcxClaimPlanBenefit b)
            => new(b.Id, b.Seq, b.Code, b.Display, b.CategoryCode, b.CategoryDisplay, b.Kind, b.Rate, b.Currency, b.CostType, b.Requirement,
                Read<Dictionary<string, string>>(b.ConditionsJson) ?? new(), Extras(b), Read<List<NhcxRequirement>>(b.SupportingInfoJson) ?? new());

        public async Task<IReadOnlyList<NhcxFormRow>> FormsAsync(NhcxClaim claim, string? search, CancellationToken ct)
        {
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id, ct);
            if (plan == null) return Array.Empty<NhcxFormRow>();
            var forms = await _db.NhcxClaimPlanForms.AsNoTracking().Where(f => f.PlanId == plan.Id).OrderBy(f => f.Id).ToListAsync(ct);
            var s = (search ?? string.Empty).Trim();
            return forms.Where(f => s.Length == 0 || (f.Title ?? string.Empty).Contains(s, StringComparison.OrdinalIgnoreCase)
                                    || (f.FormId ?? string.Empty).Contains(s, StringComparison.OrdinalIgnoreCase))
                .Select(f => new NhcxFormRow(f.Id, f.Url, f.FormId, f.Title, f.Kind, f.Stage, (Read<List<NhcxFormItem>>(f.ItemsJson) ?? new()).Count))
                .ToList();
        }

        public async Task<NhcxFormDetail> FormAsync(NhcxClaim claim, int formId, CancellationToken ct)
        {
            var f = await (from x in _db.NhcxClaimPlanForms.AsNoTracking()
                           join p in _db.NhcxClaimPlans.AsNoTracking() on x.PlanId equals p.Id
                           where x.Id == formId && p.ClaimId == claim.Id
                           select x).FirstOrDefaultAsync(ct)
                    ?? throw new NhcxSettingsException("That form is not in this case's plan.", 404);
            return new NhcxFormDetail(f.Id, f.Url, f.FormId, f.Title, f.Kind, f.Stage, Read<List<NhcxFormItem>>(f.ItemsJson) ?? new());
        }

        // ================= helpers =================

        public static List<NhcxExtra> Extras(NhcxClaimPlanBenefit b) => Read<List<NhcxExtra>>(b.ExtrasJson) ?? new();

        /// <summary>D11: a price is open when the row names no rate, or names 0 and has no ward or ICU tier.</summary>
        public static bool IsOpenRate(NhcxClaimPlanBenefit b)
            => b.Rate == null || (b.Rate == 0 && !Extras(b).Any(x => x.Type == "Stratification"));

        public static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<T>(json!, Camel); }
            catch (JsonException) { return null; }
        }

        private static string? Cap(string? s, int max) => s == null || s.Length <= max ? s : s[..max];

        private static string Local(DateTimeOffset? t)
            => t?.ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? "-";

        private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginAsync(CancellationToken ct)
            => _db.Database.IsRelational() && _db.Database.CurrentTransaction == null ? await _db.Database.BeginTransactionAsync(ct) : null;
    }
}
