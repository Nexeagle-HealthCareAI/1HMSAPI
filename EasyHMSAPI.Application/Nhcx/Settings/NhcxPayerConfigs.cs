using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Settings
{
    /// <summary>A refusal the screen shows as a red flash, worded for the desk.</summary>
    public sealed class NhcxSettingsException : Exception
    {
        public int Status { get; }
        public NhcxSettingsException(string message, int status = 400) : base(message) => Status = status;
    }

    /// <summary>The behaviour columns of D33 as the screen sends and shows them. Null means "as the default" on a payer row.</summary>
    public sealed class NhcxPayerBehaviour
    {
        public string? PayerSystem { get; set; }
        public string? ProgrammeCode { get; set; }
        public string? ProgrammeDisplay { get; set; }
        public string? AuthRequirements { get; set; }
        public string? CoverageBenefits { get; set; }
        public int? CheckPollSeconds { get; set; }
        public string? ProofOfPresence { get; set; }
        public string? PreauthDocumentStages { get; set; }
        public bool? RecordsAsFhir { get; set; }
        public bool? PackageMaster { get; set; }
        public string? ProcedureFactors { get; set; }
        public string? QueryMode { get; set; }
        public string? TaskCaseInput { get; set; }
        public bool? StatusEnquiry { get; set; }
        public bool? ClaimSearch { get; set; }
        public bool? DischargeStep { get; set; }
        public string? LamaDamaProcedure { get; set; }
        public string? CommunicationReply { get; set; }
        public bool? CustomLines { get; set; }
        public string? ReprocessReasons { get; set; }
        public string? ReprocessMemberType { get; set; }
        public string? AdjudicationDesk { get; set; }
        public Dictionary<string, string>? WorkflowIds { get; set; }
    }

    public sealed class NhcxPayerConfigInput
    {
        public string? Base { get; set; }
        public bool? Active { get; set; }
        public string? Note { get; set; }
        public NhcxPayerBehaviour Values { get; set; } = new();
    }

    public sealed record NhcxPayerRow(int Id, string Kind, string? PayerCode, string PayerName, string Base, bool Active, int Changes,
        string AuthRequirements, string CoverageBenefits, DateTime? UpdatedAt, string? UpdatedBy);

    public sealed record NhcxPayerDetail(int Id, string Kind, string? PayerCode, string PayerName, string Base, bool Active, string? Note,
        NhcxPayerBehaviour Values, NhcxPayerBehaviour Defaults, NhcxPayerBehaviour Resolved, IReadOnlyDictionary<string, string> Overrides);

    /// <summary>
    /// D33 payer_config, per hospital. Every payer follows its hospital's GOV or PVT default unless it has a row of its own,
    /// and a row of its own changes only what it sets. Read afresh for each send and screen load; never cached.
    /// </summary>
    public sealed class NhcxPayerConfigs
    {
        public static readonly string[] WorkflowKinds =
        {
            "preauth", "preauth_resubmit", "preauth_query_response", "enhancement", "enhancement_resubmit", "cancel",
            "claim", "claim_query_response", "discharge", "discharge_query_response", "payment_ack", "reprocess", "release",
            "communication_preauth", "communication_claim",
        };

        private static readonly PropertyInfo[] Columns = typeof(NhcxPayerBehaviour).GetProperties()
            .Where(p => p.Name != nameof(NhcxPayerBehaviour.WorkflowIds)).ToArray();

        private readonly AppDbContext _db;
        private readonly NhcxOptions _options;
        private readonly ILogger _logger;

        public NhcxPayerConfigs(AppDbContext db, NhcxOptions options, ILogger<NhcxPayerConfigs> logger)
        {
            _db = db;
            _options = options;
            _logger = logger;
        }

        // ---------- the two defaults ----------

        public static NhcxPayerBehaviour DefaultFor(string kind) => kind == "gov"
            ? new NhcxPayerBehaviour
            {
                PayerSystem = "https://payer.pmjay.nha.gov.in", ProgrammeCode = "AB-PMJAY",
                ProgrammeDisplay = "Ayushman Bharat Pradhan Mantri Jan Arogya Yojana (AB-PMJAY)",
                AuthRequirements = "auto", CoverageBenefits = "manual", CheckPollSeconds = 15, ProofOfPresence = "required",
                PreauthDocumentStages = "pre", RecordsAsFhir = true, PackageMaster = true, ProcedureFactors = "1,0.5,0.25",
                QueryMode = "resubmit", TaskCaseInput = "initimationNumber", StatusEnquiry = false, ClaimSearch = true,
                DischargeStep = true, LamaDamaProcedure = "LM100", CustomLines = false, CommunicationReply = "pmjay",
                ReprocessReasons = "claimrejected,rejectiondisputed", ReprocessMemberType = "PMJAY", AdjudicationDesk = "nhcx-payer-service",
                WorkflowIds = Workflows(("preauth", "12"), ("preauth_resubmit", "121"), ("preauth_query_response", "19"), ("enhancement", "13"),
                    ("enhancement_resubmit", "131"), ("cancel", "PC01"), ("claim", "15"), ("claim_query_response", "161"), ("discharge", "14"),
                    ("discharge_query_response", "141"), ("payment_ack", "17"), ("reprocess", "36"), ("release", "36"),
                    ("communication_preauth", "19"), ("communication_claim", "161")),
            }
            : new NhcxPayerBehaviour
            {
                PayerSystem = "https://nhcx.abdm.gov.in", ProgrammeCode = string.Empty, ProgrammeDisplay = string.Empty,
                AuthRequirements = "manual", CoverageBenefits = "manual", CheckPollSeconds = 15, ProofOfPresence = "optional",
                PreauthDocumentStages = "pre", RecordsAsFhir = true, PackageMaster = true, ProcedureFactors = string.Empty,
                QueryMode = "communication", TaskCaseInput = "intimationNumber", StatusEnquiry = true, ClaimSearch = false,
                DischargeStep = true, LamaDamaProcedure = "LM100", CustomLines = true, CommunicationReply = "generic",
                ReprocessReasons = "claimrejected,rejectiondisputed", ReprocessMemberType = "MB", AdjudicationDesk = string.Empty,
                WorkflowIds = Workflows(("preauth", "12"), ("preauth_resubmit", "121"), ("preauth_query_response", "19"), ("enhancement", "13"),
                    ("enhancement_resubmit", "131"), ("cancel", "PC01"), ("claim", "15"), ("claim_query_response", "151"), ("discharge", "14"),
                    ("discharge_query_response", "141"), ("reprocess", "36"), ("release", "36"),
                    ("communication_preauth", "19"), ("communication_claim", "161")),
            };

        private static Dictionary<string, string> Workflows(params (string K, string V)[] pairs)
            => pairs.ToDictionary(p => p.K, p => p.V, StringComparer.Ordinal);

        /// <summary>The hospital's GOV and PVT rows, created from the defaults above on first use.</summary>
        public async Task<(NhcxPayerConfig Gov, NhcxPayerConfig Pvt)> EnsureDefaultsAsync(Guid hospitalId, CancellationToken ct)
        {
            var rows = await _db.NhcxPayerConfigs.Where(r => r.HospitalId == hospitalId && r.Kind == "default").ToListAsync(ct);
            foreach (var kind in new[] { "gov", "pvt" })
            {
                if (rows.Any(r => r.Base == kind)) continue;
                var row = new NhcxPayerConfig { HospitalId = hospitalId, Kind = "default", Base = kind, Active = true };
                Write(row, DefaultFor(kind));
                _db.NhcxPayerConfigs.Add(row);
                rows.Add(row);
            }
            if (_db.ChangeTracker.HasChanges())
            {
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    // Another request created them at the same moment: read theirs.
                    foreach (var e in _db.ChangeTracker.Entries<NhcxPayerConfig>().ToList()) e.State = EntityState.Detached;
                    rows = await _db.NhcxPayerConfigs.Where(r => r.HospitalId == hospitalId && r.Kind == "default").ToListAsync(ct);
                }
            }
            return (rows.First(r => r.Base == "gov"), rows.First(r => r.Base == "pvt"));
        }

        // ---------- payer_config_for ----------

        /// <summary>
        /// payer_config_for: the payer's active row (matched on the code's numeric part), else none; its base default, else gov
        /// when the participant master flags it gov or its name starts SHA, else pvt; every column the row's value when set,
        /// else the default's; workflow ids merged key by key, then the environment's overrides on top.
        /// </summary>
        public async Task<NhcxPayerBehaviour> ResolveAsync(Guid hospitalId, string? payerId, CancellationToken ct)
        {
            var (gov, pvt) = await EnsureDefaultsAsync(hospitalId, ct);
            var row = await RowForPayerAsync(hospitalId, payerId, ct);
            var baseKind = row?.Base ?? await KindOfPayerAsync(payerId, ct);
            var merged = Merge(Read(baseKind == "gov" ? gov : pvt), row is { Active: true } ? Read(row) : null);
            foreach (var (k, v) in _options.WorkflowOverrides) merged.WorkflowIds![k] = v;
            return merged;
        }

        /// <summary>The payer's adapter: gov or pvt (its own row's base, else what the participant master says).</summary>
        public async Task<string> KindAsync(Guid hospitalId, string? payerId, CancellationToken ct)
        {
            var row = await RowForPayerAsync(hospitalId, payerId, ct);
            return row?.Base ?? await KindOfPayerAsync(payerId, ct);
        }

        /// <summary>The workflow id of one send kind, or the refusal "No workflow id is defined for '&lt;kind&gt;'."</summary>
        public static string WorkflowId(NhcxPayerBehaviour resolved, string kind)
            => resolved.WorkflowIds != null && resolved.WorkflowIds.TryGetValue(kind, out var id) && !string.IsNullOrWhiteSpace(id)
                ? id
                : throw new NhcxSettingsException($"No workflow id is defined for '{kind}'.");

        /// <summary>The kind's workflow id, or null where the adapter defines none (generic payment_ack: echo the notice's own).</summary>
        public static string? WorkflowIdOrNull(NhcxPayerBehaviour resolved, string kind)
            => resolved.WorkflowIds != null && resolved.WorkflowIds.TryGetValue(kind, out var id) && !string.IsNullOrWhiteSpace(id) ? id : null;

        private async Task<NhcxPayerConfig?> RowForPayerAsync(Guid hospitalId, string? payerId, CancellationToken ct)
        {
            var digits = NumericPart(payerId);
            if (digits.Length == 0) return null;
            var rows = await _db.NhcxPayerConfigs.AsNoTracking()
                .Where(r => r.HospitalId == hospitalId && r.Kind == "payer" && r.PayerCode != null).ToListAsync(ct);
            return rows.FirstOrDefault(r => r.Active && NumericPart(r.PayerCode) == digits);
        }

        private async Task<string> KindOfPayerAsync(string? payerId, CancellationToken ct)
        {
            var digits = NumericPart(payerId);
            if (digits.Length == 0) return "pvt";
            var listed = await _db.NhcxParticipants.AsNoTracking().Where(p => p.Code.StartsWith(digits + "@")).FirstOrDefaultAsync(ct);
            if (listed != null)
                return listed.EntityType == "gov" || listed.Name.TrimStart().StartsWith("SHA", StringComparison.OrdinalIgnoreCase) ? "gov" : "pvt";
            return "pvt";
        }

        public static string NumericPart(string? code)
        {
            var c = (code ?? string.Empty).Trim();
            var at = c.IndexOf('@');
            return (at >= 0 ? c[..at] : c).Trim().ToLowerInvariant();
        }

        // ---------- the screen ----------

        public async Task<IReadOnlyList<NhcxPayerRow>> ListAsync(Guid hospitalId, CancellationToken ct)
        {
            var (gov, pvt) = await EnsureDefaultsAsync(hospitalId, ct);
            var rows = await _db.NhcxPayerConfigs.AsNoTracking().Where(r => r.HospitalId == hospitalId && r.Kind == "payer").ToListAsync(ct);
            var names = await NamesAsync(rows.Select(r => r.PayerCode), ct);
            var govB = Read(gov);
            var pvtB = Read(pvt);
            var list = new List<NhcxPayerRow>
            {
                new(gov.Id, "default", null, "GOV default", "gov", true, 0, govB.AuthRequirements!, govB.CoverageBenefits!, Utc(gov.UpdatedAt), gov.UpdatedBy),
                new(pvt.Id, "default", null, "PVT default", "pvt", true, 0, pvtB.AuthRequirements!, pvtB.CoverageBenefits!, Utc(pvt.UpdatedAt), pvt.UpdatedBy),
            };
            foreach (var r in rows.OrderBy(r => names.GetValueOrDefault(NumericPart(r.PayerCode)) ?? r.PayerCode, StringComparer.OrdinalIgnoreCase))
            {
                var own = Read(r);
                var resolved = Merge(r.Base == "gov" ? govB : pvtB, own);
                list.Add(new(r.Id, "payer", r.PayerCode, names.GetValueOrDefault(NumericPart(r.PayerCode)) ?? r.PayerCode!, r.Base, r.Active,
                    Changes(own), resolved.AuthRequirements!, resolved.CoverageBenefits!, Utc(r.UpdatedAt), r.UpdatedBy));
            }
            return list;
        }

        public async Task<NhcxPayerDetail> GetAsync(Guid hospitalId, int id, CancellationToken ct)
        {
            var (gov, pvt) = await EnsureDefaultsAsync(hospitalId, ct);
            var row = await _db.NhcxPayerConfigs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.HospitalId == hospitalId, ct)
                      ?? throw new NhcxSettingsException("This configuration does not exist.", 404);
            var defaults = Read(row.Base == "gov" ? gov : pvt);
            var own = Read(row);
            var name = row.Kind == "default" ? (row.Base == "gov" ? "GOV default" : "PVT default")
                : (await NamesAsync(new[] { row.PayerCode }, ct)).GetValueOrDefault(NumericPart(row.PayerCode)) ?? row.PayerCode!;
            var resolved = row.Kind == "default" ? own : Merge(defaults, own);
            return new NhcxPayerDetail(row.Id, row.Kind, row.PayerCode, name, row.Base, row.Active, row.Note, own, defaults, resolved,
                new Dictionary<string, string>(_options.WorkflowOverrides, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Add payer: a row with every behaviour empty, so the payer behaves exactly as its default until something changes.</summary>
        public async Task<int> AddAsync(Guid hospitalId, string? payerCode, string? baseKind, string? user, CancellationToken ct)
        {
            await EnsureDefaultsAsync(hospitalId, ct);
            var code = NhcxProtocol.NormalizeCode(payerCode);
            if (code.Length == 0) throw new NhcxSettingsException("Choose the payer.");
            var digits = NumericPart(code);
            var existing = await _db.NhcxPayerConfigs.Where(r => r.HospitalId == hospitalId && r.Kind == "payer" && r.PayerCode != null).ToListAsync(ct);
            if (existing.Any(r => NumericPart(r.PayerCode) == digits)) throw new NhcxSettingsException("This payer already has a configuration.");
            var kind = baseKind?.Trim().ToLowerInvariant();
            if (kind is not ("gov" or "pvt")) kind = await KindOfPayerAsync(code, ct);
            var row = new NhcxPayerConfig
            {
                HospitalId = hospitalId, Kind = "payer", PayerCode = code, Base = kind, Active = true,
                UpdatedAt = DateTime.UtcNow, UpdatedBy = user,
            };
            _db.NhcxPayerConfigs.Add(row);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("NHCX payer configuration added: hospital {Hospital}, payer {Payer}, based on {Base}, by {User}", hospitalId, code, kind, user);
            return row.Id;
        }

        public async Task SaveAsync(Guid hospitalId, int id, NhcxPayerConfigInput input, string? user, CancellationToken ct)
        {
            var row = await _db.NhcxPayerConfigs.FirstOrDefaultAsync(r => r.Id == id && r.HospitalId == hospitalId, ct)
                      ?? throw new NhcxSettingsException("This configuration does not exist.", 404);
            var v = Clean(input.Values ?? new NhcxPayerBehaviour());
            Validate(v, row.Kind == "default");
            var before = Read(row);
            Write(row, v);
            if (row.Kind == "payer")
            {
                var b = input.Base?.Trim().ToLowerInvariant();
                if (b is "gov" or "pvt") row.Base = b;
                if (input.Active.HasValue) row.Active = input.Active.Value;
            }
            row.Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
            row.UpdatedAt = DateTime.UtcNow;
            row.UpdatedBy = user;
            await _db.SaveChangesAsync(ct);
            var changed = Columns.Where(c => !Equals(c.GetValue(before), c.GetValue(v))).Select(c => c.Name).ToList();
            if (!WorkflowsEqual(before.WorkflowIds, v.WorkflowIds)) changed.Add("WorkflowIds");
            _logger.LogInformation("NHCX payer configuration {Id} saved for hospital {Hospital} by {User}; changed: {Columns}",
                id, hospitalId, user, changed.Count == 0 ? "-" : string.Join(", ", changed));
        }

        public async Task<(string Name, string Base)> DeleteAsync(Guid hospitalId, int id, string? user, CancellationToken ct)
        {
            var row = await _db.NhcxPayerConfigs.FirstOrDefaultAsync(r => r.Id == id && r.HospitalId == hospitalId, ct)
                      ?? throw new NhcxSettingsException("This configuration does not exist.", 404);
            if (row.Kind == "default") throw new NhcxSettingsException("The GOV and PVT defaults cannot be removed.");
            var name = (await NamesAsync(new[] { row.PayerCode }, ct)).GetValueOrDefault(NumericPart(row.PayerCode)) ?? row.PayerCode!;
            _db.NhcxPayerConfigs.Remove(row);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("NHCX payer configuration for {Payer} removed from hospital {Hospital} by {User}", row.PayerCode, hospitalId, user);
            return (name, row.Base);
        }

        public async Task<int> CountPayerRowsAsync(Guid hospitalId, CancellationToken ct)
            => await _db.NhcxPayerConfigs.CountAsync(r => r.HospitalId == hospitalId && r.Kind == "payer", ct);

        // ---------- checks ----------

        private static readonly Regex WorkflowPattern = new("^[A-Za-z0-9]{1,8}$", RegexOptions.Compiled);
        private static readonly Dictionary<string, string[]> Allowed = new()
        {
            [nameof(NhcxPayerBehaviour.AuthRequirements)] = new[] { "auto", "manual", "off" },
            [nameof(NhcxPayerBehaviour.CoverageBenefits)] = new[] { "auto", "manual", "off" },
            [nameof(NhcxPayerBehaviour.ProofOfPresence)] = new[] { "required", "optional" },
            [nameof(NhcxPayerBehaviour.QueryMode)] = new[] { "resubmit", "communication" },
            [nameof(NhcxPayerBehaviour.CommunicationReply)] = new[] { "pmjay", "generic" },
            [nameof(NhcxPayerBehaviour.AdjudicationDesk)] = new[] { "nhcx-payer-service", "" },
        };

        /// <summary>Fields that may be empty on a default row because empty is a value ("none").</summary>
        private static readonly HashSet<string> EmptyAllowed = new()
        {
            nameof(NhcxPayerBehaviour.ProgrammeCode), nameof(NhcxPayerBehaviour.ProgrammeDisplay), nameof(NhcxPayerBehaviour.ProcedureFactors),
            nameof(NhcxPayerBehaviour.LamaDamaProcedure), nameof(NhcxPayerBehaviour.AdjudicationDesk),
        };

        public static void Validate(NhcxPayerBehaviour v, bool isDefault)
        {
            if (isDefault)
            {
                foreach (var c in Columns)
                {
                    var val = c.GetValue(v);
                    if (val == null && !EmptyAllowed.Contains(c.Name)) throw new NhcxSettingsException("The default needs a value for every field.");
                }
            }
            if (v.CheckPollSeconds is < 0 or > 300) throw new NhcxSettingsException("Poll every 0 to 300 seconds.");
            if (!string.IsNullOrEmpty(v.ProcedureFactors))
            {
                foreach (var part in v.ProcedureFactors.Split(','))
                {
                    if (!decimal.TryParse(part.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var f) || f < 0 || f > 1)
                        throw new NhcxSettingsException("Write the factors as decimals between 0 and 1, separated by commas.");
                }
            }
            foreach (var (k, id) in v.WorkflowIds ?? new Dictionary<string, string>())
                if (!WorkflowPattern.IsMatch(id)) throw new NhcxSettingsException("A workflow id is letters and digits.");
            if (!string.IsNullOrEmpty(v.PayerSystem) && !(Uri.TryCreate(v.PayerSystem, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
                throw new NhcxSettingsException("Enter the payer code system as a URL.");
            foreach (var (field, values) in Allowed)
            {
                var val = (string?)typeof(NhcxPayerBehaviour).GetProperty(field)!.GetValue(v);
                if (val != null && !values.Contains(val)) throw new NhcxSettingsException($"Choose a value for {Label(field)}.");
            }
            if (v.PreauthDocumentStages == string.Empty || (isDefault && string.IsNullOrEmpty(v.PreauthDocumentStages)))
                throw new NhcxSettingsException("Choose at least one document stage.");
            if (!string.IsNullOrEmpty(v.PreauthDocumentStages) && v.PreauthDocumentStages.Split(',').Any(x => x.Trim() is not ("pre" or "post")))
                throw new NhcxSettingsException("Choose at least one document stage.");
            if (v.ReprocessReasons == string.Empty || (isDefault && string.IsNullOrEmpty(v.ReprocessReasons)))
                throw new NhcxSettingsException("Give at least one reprocess reason code.");
        }

        private static string Label(string field) => field switch
        {
            nameof(NhcxPayerBehaviour.AuthRequirements) => "Authorisation requirements",
            nameof(NhcxPayerBehaviour.CoverageBenefits) => "Coverage benefits",
            nameof(NhcxPayerBehaviour.ProofOfPresence) => "Proof of presence",
            nameof(NhcxPayerBehaviour.QueryMode) => "How the payer asks for more",
            nameof(NhcxPayerBehaviour.CommunicationReply) => "Communication reply shape",
            _ => "Adjudication desk",
        };

        /// <summary>Trims text. Null means "as the default"; an empty string is a value of its own ("none") where the field allows it.</summary>
        private static NhcxPayerBehaviour Clean(NhcxPayerBehaviour v)
        {
            foreach (var c in Columns.Where(c => c.PropertyType == typeof(string)))
            {
                var s = (string?)c.GetValue(v);
                c.SetValue(v, s?.Trim());
            }
            if (v.WorkflowIds != null)
            {
                v.WorkflowIds = v.WorkflowIds.Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && WorkflowKinds.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value.Trim(), StringComparer.Ordinal);
                if (v.WorkflowIds.Count == 0) v.WorkflowIds = null;
            }
            return v;
        }

        // ---------- mapping ----------

        public static NhcxPayerBehaviour Read(NhcxPayerConfig r)
        {
            var b = new NhcxPayerBehaviour();
            foreach (var c in Columns) c.SetValue(b, typeof(NhcxPayerConfig).GetProperty(c.Name)!.GetValue(r));
            b.WorkflowIds = string.IsNullOrWhiteSpace(r.WorkflowIdsJson) ? null
                : JsonSerializer.Deserialize<Dictionary<string, string>>(r.WorkflowIdsJson!);
            return b;
        }

        private static void Write(NhcxPayerConfig r, NhcxPayerBehaviour b)
        {
            foreach (var c in Columns) typeof(NhcxPayerConfig).GetProperty(c.Name)!.SetValue(r, c.GetValue(b));
            r.WorkflowIdsJson = b.WorkflowIds == null || b.WorkflowIds.Count == 0 ? null
                : JsonSerializer.Serialize(new SortedDictionary<string, string>(b.WorkflowIds, StringComparer.Ordinal));
        }

        public static NhcxPayerBehaviour Merge(NhcxPayerBehaviour defaults, NhcxPayerBehaviour? own)
        {
            var m = new NhcxPayerBehaviour();
            foreach (var c in Columns) c.SetValue(m, own == null ? c.GetValue(defaults) : c.GetValue(own) ?? c.GetValue(defaults));
            m.WorkflowIds = new Dictionary<string, string>(defaults.WorkflowIds ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            if (own?.WorkflowIds != null) foreach (var (k, v) in own.WorkflowIds) m.WorkflowIds[k] = v;
            return m;
        }

        /// <summary>UpdatedAt is stored in UTC; marking it so makes the JSON carry "Z", or browsers read it as local time.</summary>
        private static DateTime? Utc(DateTime? t) => t.HasValue ? DateTime.SpecifyKind(t.Value, DateTimeKind.Utc) : null;

        private static int Changes(NhcxPayerBehaviour own)
            => Columns.Count(c => c.GetValue(own) != null) + (own.WorkflowIds?.Count ?? 0);

        private static bool WorkflowsEqual(Dictionary<string, string>? a, Dictionary<string, string>? b)
            => (a?.Count ?? 0) == (b?.Count ?? 0) && (a ?? new()).All(kv => b != null && b.TryGetValue(kv.Key, out var v) && v == kv.Value);

        private async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string?> codes, CancellationToken ct)
        {
            var digits = codes.Select(NumericPart).Where(d => d.Length > 0).Distinct().ToList();
            if (digits.Count == 0) return new Dictionary<string, string>();
            var listed = await _db.NhcxParticipants.AsNoTracking().Select(p => new { p.Code, p.Name }).ToListAsync(ct);
            return listed.Where(p => digits.Contains(NumericPart(p.Code)) && p.Name.Length > 0)
                .GroupBy(p => NumericPart(p.Code)).ToDictionary(g => g.Key, g => g.First().Name);
        }
    }
}
