using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    public sealed class NhcxDxInput
    {
        public string? Code { get; set; }
        public string? Type { get; set; }
    }

    public sealed class NhcxTeamInput
    {
        public Guid? DoctorId { get; set; }
        public string? Role { get; set; }
    }

    public sealed class NhcxDetailsInput
    {
        public string? AdmissionDate { get; set; }
        public string? DischargeDate { get; set; }
        public List<NhcxDxInput> Diagnoses { get; set; } = new();
        public List<NhcxTeamInput> Team { get; set; } = new();
    }

    public sealed record NhcxDoctorOption(Guid Id, string Name, string? Specialty, string? HprId);

    public sealed record NhcxIcdOption(string Code, string Name);

    public sealed record NhcxDetailsView(DateTime? AdmissionDate, DateTime? DischargeDate, DateTimeOffset? SavedAt, decimal? Estimate,
        IReadOnlyList<NhcxClaimDiagnosis> Diagnoses, IReadOnlyList<NhcxTeamRow> Team, DateTime Today);

    public sealed record NhcxTeamRow(Guid DoctorId, string Role, string? Name, string? Specialty);

    /// <summary>A form the leg asks for, with its saved answers (S9 "Forms the payer requires").</summary>
    public sealed record NhcxLegForm(int? Id, string Url, string Title, string? Kind, string Stage, bool Missing, bool Consent,
        IReadOnlyList<NhcxFormItem> Items, IReadOnlyDictionary<string, string> Answers);

    /// <summary>A document the payer named for a leg (S9 "Documents the payer named").</summary>
    public sealed record NhcxNamedDocument(string Code, string? Display, string? ForCode, string Stage, NhcxDocumentRow? Attached);

    public sealed record NhcxDocumentRow(int Id, string Filename, string ContentType, string? Label, string? Code, string Stage, int Size,
        DateTimeOffset UploadedAt, string Source, DateTimeOffset? SentAt, string? SentKind);

    public sealed record NhcxUpload(string Filename, string ContentType, byte[] Data);

    /// <summary>
    /// The pre-authorisation's own draft (S4: dates, ICD-10 diagnoses, care team), the payer's forms and documents for a leg
    /// (D12, D17, D28), and the shared guards: the pre-authorisation is read only once the claim is with the payer. Every
    /// refusal is an <see cref="NhcxSettingsException"/> with the desk's words.
    /// </summary>
    public sealed class NhcxPreauthDraft
    {
        public const int MaxFileBytes = 10 * 1024 * 1024;
        public static readonly string[] Roles = { "admitting", "treating", "surgeon", "anaesthetist", "nurse" };
        public const string ReadOnlyMessage = "The claim has gone to the payer, so the pre-authorisation is read only: no enhancement or change can be made. It can only be cancelled while the payer is deciding the claim.";
        private static readonly string[] ClaimWithPayer = { "submitting", "queried", "approved", "partial", "rejected" };
        private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
        {
            ["application/pdf"] = "PDF", ["image/jpeg"] = "JPEG image", ["image/png"] = "PNG image", ["image/webp"] = "WebP image",
        };
        private static readonly Regex Conditional = new(@"\b(lama|dama|leaving against medical advice|discharge against medical advice|death)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly AppDbContext _db;
        private readonly NhcxPayerConfigs _payers;
        private readonly Func<DateTimeOffset> _now;

        public NhcxPreauthDraft(AppDbContext db, NhcxPayerConfigs payers)
        {
            _db = db;
            _payers = payers;
            _now = () => DateTimeOffset.UtcNow;
        }

        public static DateTime TodayInIndia(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(5.5)).Date;

        // ================= guards =================

        /// <summary>A4 ensure_preauth_open: every write to the pre-authorisation leg and every send calls this first.</summary>
        /// <summary>The guard for a write to a leg: the pre-authorisation's lock (A4), nothing for the claim leg (D20).</summary>
        public Task EnsureLegOpenAsync(NhcxClaim claim, string leg, CancellationToken ct)
            => leg == "claim" ? Task.CompletedTask : EnsureOpenAsync(claim, ct);

        public static string Leg(string? leg) => leg == "claim" ? "claim" : "preauth";

        public async Task EnsureOpenAsync(NhcxClaim claim, CancellationToken ct)
        {
            var status = await _db.NhcxClaimSubmissions.AsNoTracking().Where(s => s.ClaimId == claim.Id).Select(s => s.Status).FirstOrDefaultAsync(ct);
            if (status != null && ClaimWithPayer.Contains(status)) throw new NhcxSettingsException(ReadOnlyMessage);
        }

        /// <summary>A4 requires_proof: the adapter requires it, or the plan's policy documents carry ADN.</summary>
        public Task<bool> RequiresProofAsync(NhcxClaim claim, CancellationToken ct) => RequiresProofAsync(_db, _payers, claim, ct);

        /// <summary>Proof of presence is required: the payer's adapter requires it, or the plan asks for the Aadhaar proof of identity (ADN).</summary>
        public static async Task<bool> RequiresProofAsync(AppDbContext db, NhcxPayerConfigs payers, NhcxClaim claim, CancellationToken ct)
        {
            var b = await payers.ResolveAsync(claim.HospitalId, claim.PayerId, ct);
            if (string.Equals(b.ProofOfPresence, "required", StringComparison.OrdinalIgnoreCase)) return true;
            var docs = await db.NhcxClaimPlans.AsNoTracking().Where(p => p.ClaimId == claim.Id).Select(p => p.PolicyDocumentsJson).FirstOrDefaultAsync(ct);
            return (NhcxPlans.Read<List<NhcxRequirement>>(docs) ?? new()).Any(d => string.Equals(d.Code, "ADN", StringComparison.OrdinalIgnoreCase));
        }

        // ================= S4 details =================

        public async Task<NhcxDetailsView> DetailsAsync(NhcxClaim claim, CancellationToken ct)
        {
            var dx = await _db.NhcxClaimDiagnoses.AsNoTracking().Where(d => d.ClaimId == claim.Id).OrderBy(d => d.Seq).ToListAsync(ct);
            var team = await _db.NhcxClaimCareTeams.AsNoTracking().Where(t => t.ClaimId == claim.Id).OrderBy(t => t.Seq).ToListAsync(ct);
            var doctors = await DoctorsAsync(claim.HospitalId, null, team.Select(t => t.DoctorId).ToList(), ct);
            return new NhcxDetailsView(claim.AdmissionDate, claim.ExpectedDischargeDate, claim.PreauthSavedAt, claim.PreauthTotal, dx,
                team.Select(t =>
                {
                    var d = doctors.FirstOrDefault(x => x.Id == t.DoctorId);
                    return new NhcxTeamRow(t.DoctorId, t.Role, d?.Name, d?.Specialty);
                }).ToList(), TodayInIndia(_now()));
        }

        /// <summary>S4 Save details: the checks in the screen's order, then diagnoses and team replaced together.</summary>
        public async Task<string> SaveDetailsAsync(NhcxClaim claim, NhcxDetailsInput input, CancellationToken ct)
        {
            await EnsureOpenAsync(claim, ct);
            if (!TryDate(input.AdmissionDate, out var admission)) throw new NhcxSettingsException("Enter the admission date.");
            var sentDate = await SentAdmissionDateAsync(claim, ct);
            if (admission < TodayInIndia(_now()) && sentDate != admission)
                throw new NhcxSettingsException("The admission date cannot be before today; a pre-authorisation is not raised back-dated.");
            DateTime? discharge = null;
            if (!string.IsNullOrWhiteSpace(input.DischargeDate))
            {
                if (!TryDate(input.DischargeDate, out var dd)) throw new NhcxSettingsException("Enter the provisional discharge date as a date.");
                if (dd < admission) throw new NhcxSettingsException("The provisional discharge date cannot be before the admission date.");
                discharge = dd;
            }
            foreach (var d in input.Diagnoses.Where(d => !string.IsNullOrWhiteSpace(d.Code)))
                if (!string.IsNullOrWhiteSpace(d.Type) && d.Type is not ("provisional" or "final"))
                    throw new NhcxSettingsException("Mark each diagnosis provisional or final.");
            var codes = input.Diagnoses.Where(d => !string.IsNullOrWhiteSpace(d.Code)).Select(d => (Code: d.Code!.Trim(), Type: string.IsNullOrWhiteSpace(d.Type) ? "provisional" : d.Type!))
                .GroupBy(d => d.Code, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var terms = await Icd10Async(codes.Select(c => c.Code).ToList(), ct);
            var diagnoses = codes.Where(c => terms.ContainsKey(c.Code)).ToList();
            if (diagnoses.Count == 0) throw new NhcxSettingsException("Pick at least one ICD-10 diagnosis - the payer needs it.");
            foreach (var t in input.Team.Where(t => t.DoctorId != null))
                if (!string.IsNullOrWhiteSpace(t.Role) && !Roles.Contains(t.Role)) throw new NhcxSettingsException("Choose a valid care team role.");
            var known = (await DoctorsAsync(claim.HospitalId, null, input.Team.Where(t => t.DoctorId != null).Select(t => t.DoctorId!.Value).ToList(), ct))
                .Select(d => d.Id).ToHashSet();
            var team = input.Team.Where(t => t.DoctorId != null && known.Contains(t.DoctorId.Value))
                .Select(t => (Id: t.DoctorId!.Value, Role: string.IsNullOrWhiteSpace(t.Role) ? "treating" : t.Role!)).ToList();
            if (team.Count == 0) throw new NhcxSettingsException("Add the treating doctor - the payer needs one.");

            await using var tx = _db.Database.IsRelational() && _db.Database.CurrentTransaction == null ? await _db.Database.BeginTransactionAsync(ct) : null;
            _db.NhcxClaimDiagnoses.RemoveRange(_db.NhcxClaimDiagnoses.Where(d => d.ClaimId == claim.Id));
            _db.NhcxClaimCareTeams.RemoveRange(_db.NhcxClaimCareTeams.Where(t => t.ClaimId == claim.Id));
            var seq = 0;
            _db.NhcxClaimDiagnoses.AddRange(diagnoses.Select(d => new NhcxClaimDiagnosis
            {
                ClaimId = claim.Id, Seq = ++seq, Icd10Code = terms[d.Code].Code, Icd10Display = terms[d.Code].Name, DxType = d.Type,
            }));
            seq = 0;
            _db.NhcxClaimCareTeams.AddRange(team.Select(t => new NhcxClaimCareTeam { ClaimId = claim.Id, Seq = ++seq, DoctorId = t.Id, Role = t.Role }));
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.Seq).ToListAsync(ct);
            var first = lines.FirstOrDefault(l => l.Kind == "Procedure");
            claim.AdmissionDate = admission;
            claim.ExpectedDischargeDate = discharge;
            claim.CaseType = "package";
            claim.PackageCode = first?.Code;
            claim.PackageName = first?.Display;
            claim.PreauthTotal = Math.Round(lines.Sum(l => l.Amount), 2);
            claim.PreauthSavedAt = _now();
            claim.UpdatedAt = _now();
            await _db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            await NhcxCaseStage.RestampAsync(_db, claim.Id, ct);
            return "Pre-authorisation draft saved.";
        }

        private async Task<DateTime?> SentAdmissionDateAsync(NhcxClaim claim, CancellationToken ct)
        {
            var status = await _db.NhcxClaimPreauths.AsNoTracking().Where(p => p.ClaimId == claim.Id).Select(p => p.Status).FirstOrDefaultAsync(ct);
            return status is "submitting" or "queried" or "approved" or "partial" or "cancelling" ? claim.AdmissionDate?.Date : null;
        }

        private static bool TryDate(string? s, out DateTime d)
            => DateTime.TryParseExact((s ?? string.Empty).Trim(), new[] { "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && (d = d.Date) != default;

        // ================= lookups =================

        private Task<int> Icd10TypeAsync(CancellationToken ct)
            => _db.LookupTypes.AsNoTracking().Where(t => t.LookupTypeCode == "ICD10").Select(t => t.LookupTypeId).FirstOrDefaultAsync(ct);

        public async Task<IReadOnlyList<NhcxIcdOption>> SearchIcd10Async(string? search, CancellationToken ct)
        {
            var text = (search ?? string.Empty).Trim().ToLower();
            if (text.Length < 2) return Array.Empty<NhcxIcdOption>();
            var type = await Icd10TypeAsync(ct);
            return await _db.LookupMasters.AsNoTracking()
                .Where(l => l.LookupTypeId == type && l.IsActive && l.Code != null && (l.Code.ToLower().StartsWith(text) || (l.Name != null && l.Name.ToLower().Contains(text))))
                .OrderBy(l => l.Code).Take(20).Select(l => new NhcxIcdOption(l.Code!, l.Name ?? l.Code!)).ToListAsync(ct);
        }

        private async Task<Dictionary<string, NhcxIcdOption>> Icd10Async(IReadOnlyCollection<string> codes, CancellationToken ct)
        {
            if (codes.Count == 0) return new();
            var type = await Icd10TypeAsync(ct);
            var rows = await _db.LookupMasters.AsNoTracking().Where(l => l.LookupTypeId == type && l.Code != null && codes.Contains(l.Code))
                .Select(l => new NhcxIcdOption(l.Code!, l.Name ?? l.Code!)).ToListAsync(ct);
            return rows.GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The hospital's doctors, by name, with their speciality and HPR ID.</summary>
        public async Task<IReadOnlyList<NhcxDoctorOption>> DoctorsAsync(Guid hospitalId, string? search, IReadOnlyCollection<Guid>? only, CancellationToken ct)
        {
            var q = from d in _db.Doctors.AsNoTracking()
                    where d.HospitalId == hospitalId
                    select new
                    {
                        d.DoctorID, d.HprId, d.UserID,
                        Specialty = d.PrimaryMedicalSpeciality != null ? d.PrimaryMedicalSpeciality.Name : null,
                        Name = _db.UserProfiles.Where(p => p.UserID == d.UserID).Select(p => p.FullName).FirstOrDefault(),
                    };
            if (only != null) q = q.Where(d => only.Contains(d.DoctorID));
            var rows = await q.ToListAsync(ct);
            var s = (search ?? string.Empty).Trim();
            return rows.Where(r => s.Length == 0 || (r.Name ?? string.Empty).Contains(s, StringComparison.OrdinalIgnoreCase))
                .Select(r => new NhcxDoctorOption(r.DoctorID, r.Name ?? "Doctor", r.Specialty, r.HprId))
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // ================= D12 the leg's forms =================

        /// <summary>
        /// The forms a leg asks for (D12's one rule). Pre-authorisation: with a ready ruling, exactly the forms it names; without,
        /// the quoted packages' pre-stage forms and the policy's own pre-stage forms. Either way the scheme's Authentication
        /// Consent form when the plan carries one; never the Discharge Consent, nor a LAMA, DAMA or Death form. By title.
        /// </summary>
        public async Task<IReadOnlyList<NhcxLegForm>> LegFormsAsync(NhcxClaim claim, CancellationToken ct, string leg = "preauth")
        {
            leg = Leg(leg);
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);
            if (plan == null) return Array.Empty<NhcxLegForm>();
            var forms = await _db.NhcxClaimPlanForms.AsNoTracking().Where(f => f.PlanId == plan.Id).ToListAsync(ct);
            var byUrl = forms.GroupBy(f => f.Url).ToDictionary(g => g.Key, g => g.First());
            var urls = new List<string>();
            var word = leg == "claim" ? "post" : "pre";
            var ruling = await RulingAsync(claim, ct);
            if (ruling != null)
            {
                var ruled = await _db.NhcxClaimAuthRequirements.AsNoTracking().Where(r => r.AuthId == ruling.Id && r.Kind == "form" && r.FormUrl != null).ToListAsync(ct);
                urls.AddRange(ruled.Where(r => leg == "preauth" || Stage(r.Stage) == "post").Select(r => r.FormUrl!));
            }
            else
            {
                foreach (var b in await QuotedBenefitsAsync(claim, plan.Id, ct))
                    urls.AddRange((NhcxPlans.Read<List<NhcxRequirement>>(b.SupportingInfoJson) ?? new())
                        .Where(r => r.Form != null && Stage(r.Stage) == word).Select(r => r.Form!));
                urls.AddRange((NhcxPlans.Read<List<NhcxRequirement>>(plan.PolicyDocumentsJson) ?? new())
                    .Where(r => r.Form != null && Stage(r.Stage) == word).Select(r => r.Form!));
            }
            // the consent stands in for the beneficiary's token: added when one is needed, left out once a token is held
            // the pre-authorisation's Authentication Consent and the claim's Discharge Consent, each for its own stage's token
            var holdsToken = await NhcxBiometrics.HoldsTokenAsync(_db, claim, leg == "claim" ? NhcxBiometrics.Discharge : NhcxBiometrics.Preauth, ct);
            bool IsLegConsent(string? title) => leg == "claim" ? IsDischargeConsent(title) : IsAuthConsent(title);
            var consent = forms.FirstOrDefault(f => IsLegConsent(f.Title));
            if (consent != null && !holdsToken) urls.Add(consent.Url);

            var answers = await _db.NhcxClaimFormAnswers.AsNoTracking().Where(a => a.ClaimId == claim.Id).ToListAsync(ct);
            var list = new List<NhcxLegForm>();
            foreach (var url in urls.Distinct())
            {
                byUrl.TryGetValue(url, out var f);
                var title = f?.Title ?? url;
                if (Conditional.IsMatch(title)) continue;
                if (leg == "preauth" ? IsDischargeConsent(title) : IsAuthConsent(title)) continue;
                if (holdsToken && IsLegConsent(title)) continue;
                var mine = answers.Where(a => a.FormUrl == url && (a.Stage ?? "preauth") == leg && a.Answer != null)
                    .GroupBy(a => a.LinkId).ToDictionary(g => g.Key, g => g.First().Answer!);
                list.Add(new NhcxLegForm(f?.Id, url, title, f?.Kind, f?.Stage ?? word, f == null, IsLegConsent(title),
                    NhcxPlans.Read<List<NhcxFormItem>>(f?.ItemsJson) ?? new(), mine));
            }
            return list.OrderBy(f => f.Title, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static bool IsAuthConsent(string? title) => (title ?? string.Empty).Contains("authentication consent", StringComparison.OrdinalIgnoreCase);
        public static bool IsDischargeConsent(string? title) => (title ?? string.Empty).Contains("discharge consent", StringComparison.OrdinalIgnoreCase);
        private static string Stage(string? s) => NhcxFhir.StageOfWord(s) ?? "pre";

        /// <summary>D17: a form's answers saved together; blank clears; a file becomes a document at the leg's stage.</summary>
        public async Task<string> SaveAnswersAsync(NhcxClaim claim, string? formUrl, IReadOnlyDictionary<string, string?> answers,
            IReadOnlyDictionary<string, NhcxUpload> files, CancellationToken ct, string leg = "preauth")
        {
            leg = Leg(leg);
            await EnsureLegOpenAsync(claim, leg, ct);
            var form = (await LegFormsAsync(claim, ct, leg)).FirstOrDefault(f => f.Url == formUrl && !f.Missing)
                       ?? throw new NhcxSettingsException(leg == "claim" ? "That form is not one this claim asks for." : "That form is not one this pre-authorisation asks for.");
            foreach (var (_, file) in files) CheckFile(file);
            var rows = await _db.NhcxClaimFormAnswers.Where(a => a.ClaimId == claim.Id && a.FormUrl == form.Url).ToListAsync(ct);
            var attached = 0;
            foreach (var q in form.Items.Where(i => i.LinkId != null))
            {
                string? value;
                if (files.TryGetValue(q.LinkId!, out var file))
                {
                    var doc = NewDocument(claim, file, q.Text.Length > 0 ? q.Text : form.Title, null, null, leg);
                    _db.NhcxClaimDocuments.Add(doc);
                    await _db.SaveChangesAsync(ct);
                    value = doc.Id.ToString(CultureInfo.InvariantCulture);
                    attached++;
                }
                else if (string.Equals(q.Type, "attachment", StringComparison.OrdinalIgnoreCase)) continue; // keeps the file already given
                else if (!answers.TryGetValue(q.LinkId!, out value)) continue;
                value = value?.Trim();
                var row = rows.FirstOrDefault(r => r.LinkId == q.LinkId);
                if (string.IsNullOrEmpty(value)) { if (row != null) _db.NhcxClaimFormAnswers.Remove(row); continue; }
                if (row == null) _db.NhcxClaimFormAnswers.Add(new NhcxClaimFormAnswer { ClaimId = claim.Id, FormUrl = form.Url, LinkId = q.LinkId!, Answer = value, Stage = leg });
                else { row.Answer = value; row.Stage = leg; }
            }
            await _db.SaveChangesAsync(ct);
            return attached > 0 ? $"Answers saved. {attached} file(s) attached." : "Answers saved.";
        }

        // ================= D28 documents =================

        /// <summary>The documents the payer named for the pre-authorisation: the ruling's, else the quoted packages' pre-stage ones.</summary>
        public async Task<IReadOnlyList<NhcxNamedDocument>> NamedDocumentsAsync(NhcxClaim claim, CancellationToken ct, string leg = "preauth")
        {
            leg = Leg(leg);
            var word = leg == "claim" ? "post" : "pre";
            var plan = await _db.NhcxClaimPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ClaimId == claim.Id && p.Status == "ready", ct);
            if (plan == null) return Array.Empty<NhcxNamedDocument>();
            var named = new List<(string Code, string? Display, string? For, string Stage)>();
            var ruling = await RulingAsync(claim, ct);
            if (ruling != null)
                named.AddRange((await _db.NhcxClaimAuthRequirements.AsNoTracking()
                        .Where(r => r.AuthId == ruling.Id && r.Kind == "document" && r.Code != null).OrderBy(r => r.Seq).ToListAsync(ct))
                    .Where(r => leg == "preauth" ? r.AtPreauth : Stage(r.Stage) == "post" || !r.AtPreauth)
                    .Select(r => (r.Code!, r.Display, r.ForCode, word)));
            else
                foreach (var b in await QuotedBenefitsAsync(claim, plan.Id, ct))
                    named.AddRange((NhcxPlans.Read<List<NhcxRequirement>>(b.SupportingInfoJson) ?? new())
                        .Where(r => r.Form == null && r.Code != null && !r.Code.Equals("STG", StringComparison.OrdinalIgnoreCase) && Stage(r.Stage) == word)
                        .Select(r => (r.Code!, r.Display, (string?)b.Code, word)));
            if (leg == "claim")
                named.AddRange((NhcxPlans.Read<List<NhcxRequirement>>(plan.PolicyDocumentsJson) ?? new())
                    .Where(r => r.Form == null && r.Code != null && Stage(r.Stage) == "post").Select(r => (r.Code!, r.Display, (string?)null, word)));
            if (leg == "claim")
            {
                named.RemoveAll(n => n.Code.Equals("HDS", StringComparison.OrdinalIgnoreCase));
                named.Insert(0, ("HDS", "Hospital discharge summary", null, "post"));
            }
            var dismissed = Dismissed(claim);
            dismissed.Remove("claim:HDS");
            var docs = await DocumentRowsAsync(claim, leg, ct);
            return named.GroupBy(n => n.Code, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .Where(n => !dismissed.Contains(leg + ":" + n.Code))
                .Select(n => new NhcxNamedDocument(n.Code, n.Display, n.For, n.Stage, docs.Where(d => d.Code == n.Code).OrderByDescending(d => d.Id).FirstOrDefault()))
                .ToList();
        }

        public async Task<IReadOnlyList<NhcxDocumentRow>> DocumentRowsAsync(NhcxClaim claim, string stage, CancellationToken ct)
            => await _db.NhcxClaimDocuments.AsNoTracking().Where(d => d.ClaimId == claim.Id && d.Stage == stage).OrderBy(d => d.Id)
                .Select(d => new NhcxDocumentRow(d.Id, d.Filename, d.ContentType, d.Label, d.Code, d.Stage, d.Size, d.UploadedAt, d.Source, d.SentAt, d.SentKind))
                .ToListAsync(ct);

        /// <summary>Free uploads under a common code (S9 upload row). All or nothing.</summary>
        public async Task<string> AttachAsync(NhcxClaim claim, IReadOnlyList<NhcxUpload> files, string? code, string? label, CancellationToken ct,
            string leg = "preauth")
        {
            leg = Leg(leg);
            await EnsureLegOpenAsync(claim, leg, ct);
            if (files.Count == 0) throw new NhcxSettingsException("Choose a PDF or image to attach.");
            var c = string.IsNullOrWhiteSpace(code) ? "CD" : code.Trim().ToUpperInvariant();
            if (!NhcxFhir.CommonDocumentCodes.ContainsKey(c)) throw new NhcxSettingsException("Choose what the file is filed as.");
            for (var i = 0; i < files.Count; i++)
            {
                try { CheckFile(files[i]); }
                catch (NhcxSettingsException ex) when (files.Count > 1)
                {
                    throw new NhcxSettingsException($"{ex.Message} ({i} of {files.Count} attached before the failure.)");
                }
            }
            foreach (var f in files)
                _db.NhcxClaimDocuments.Add(NewDocument(claim, f, string.IsNullOrWhiteSpace(label) ? NhcxFhir.CommonDocumentCodes[c] : label.Trim(), c, null, leg));
            await _db.SaveChangesAsync(ct);
            return $"{files.Count} document(s) attached.";
        }

        /// <summary>Files against the payer's named documents: one kept per code, a new one replaces the old.</summary>
        public async Task<string> AttachNamedAsync(NhcxClaim claim, IReadOnlyDictionary<string, NhcxUpload> byCode, CancellationToken ct,
            string leg = "preauth")
        {
            leg = Leg(leg);
            await EnsureLegOpenAsync(claim, leg, ct);
            if (byCode.Count == 0) throw new NhcxSettingsException("Choose a PDF for at least one of them.");
            var named = (await NamedDocumentsAsync(claim, ct, leg)).ToDictionary(n => n.Code, StringComparer.OrdinalIgnoreCase);
            var done = 0;
            foreach (var (code, file) in byCode)
            {
                try
                {
                    if (!named.TryGetValue(code, out var req))
                        throw new NhcxSettingsException(leg == "claim" ? "That is not a document this claim was asked for." : "That is not a document this pre-authorisation was asked for.");
                    CheckFile(file);
                }
                catch (NhcxSettingsException ex) when (done > 0) { throw new NhcxSettingsException($"{ex.Message} ({done} attached before the failure.)"); }
                done++;
            }
            foreach (var (code, file) in byCode)
            {
                var req = named[code];
                _db.NhcxClaimDocuments.RemoveRange(_db.NhcxClaimDocuments.Where(d => d.ClaimId == claim.Id && d.Code == req.Code && d.Stage == leg));
                _db.NhcxClaimDocuments.Add(NewDocument(claim, file, req.Display ?? req.Code, req.Code, req.Code.Equals("HDS", StringComparison.OrdinalIgnoreCase) ? "HDS" : "INV", leg));
            }
            await _db.SaveChangesAsync(ct);
            return $"{byCode.Count} document(s) attached.";
        }

        public async Task<string> RemoveDocumentAsync(NhcxClaim claim, int id, CancellationToken ct)
        {
            var doc = await _db.NhcxClaimDocuments.FirstOrDefaultAsync(d => d.ClaimId == claim.Id && d.Id == id, ct)
                      ?? throw new NhcxSettingsException("That document is not on this claim.", 404);
            if (doc.Stage == "preauth") await EnsureOpenAsync(claim, ct);
            _db.NhcxClaimDocuments.Remove(doc);
            await _db.SaveChangesAsync(ct);
            return "Document removed.";
        }

        public async Task<NhcxClaimDocument> DocumentAsync(NhcxClaim claim, int id, CancellationToken ct)
            => await _db.NhcxClaimDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.ClaimId == claim.Id && d.Id == id, ct)
               ?? throw new NhcxSettingsException("That document is not on this claim.", 404);

        /// <summary>"Not needed": takes a plan-named document off the leg's list, or puts it back.</summary>
        public async Task<string> DismissAsync(NhcxClaim claim, string? code, bool restore, CancellationToken ct, string leg = "preauth")
        {
            leg = Leg(leg);
            await EnsureLegOpenAsync(claim, leg, ct);
            var key = leg + ":" + (code ?? string.Empty).Trim();
            var set = Dismissed(claim);
            if (restore) set.Remove(key);
            else
            {
                var named = await NamedDocumentsAsync(claim, ct, leg);
                if (leg == "claim" && string.Equals(code?.Trim(), "HDS", StringComparison.OrdinalIgnoreCase))
                    throw new NhcxSettingsException("The discharge summary is always wanted with the claim; it cannot be taken off the list.");
                if (!named.Any(n => n.Code.Equals(code?.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new NhcxSettingsException("That document is not one the plan names for this leg.");
                set.Add(key);
            }
            claim.DismissedDocumentsJson = JsonSerializer.Serialize(set.OrderBy(s => s, StringComparer.Ordinal));
            await _db.SaveChangesAsync(ct);
            return restore ? "Document put back on the list." : "Document taken off the list.";
        }

        private static HashSet<string> Dismissed(NhcxClaim claim)
        {
            try { return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(string.IsNullOrWhiteSpace(claim.DismissedDocumentsJson) ? "[]" : claim.DismissedDocumentsJson) ?? new(), StringComparer.OrdinalIgnoreCase); }
            catch (JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
        }

        /// <summary>The upload rules for every file on the tab.</summary>
        public static void CheckFile(NhcxUpload f)
        {
            var type = (f.ContentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
            if (!Types.ContainsKey(type)) throw new NhcxSettingsException("Only JPEG image, PDF, PNG image, WebP image files can be attached.");
            if (f.Data.Length == 0) throw new NhcxSettingsException("That file is empty.");
            if (f.Data.Length > MaxFileBytes) throw new NhcxSettingsException("A document may be at most 10 MB.");
        }

        public NhcxClaimDocument NewDocument(NhcxClaim claim, NhcxUpload f, string? label, string? code, string? category, string stage) => new()
        {
            ClaimId = claim.Id,
            Filename = string.IsNullOrWhiteSpace(f.Filename) ? "document" : f.Filename.Length > 255 ? f.Filename[..255] : f.Filename,
            ContentType = f.ContentType.Split(';')[0].Trim().ToLowerInvariant(),
            Label = string.IsNullOrWhiteSpace(label) ? null : label.Length > 500 ? label[..500] : label,
            Code = string.IsNullOrWhiteSpace(code) ? null : code,
            Category = string.IsNullOrWhiteSpace(category) ? null : category,
            Stage = stage,
            Size = f.Data.Length,
            Data = f.Data,
            UploadedAt = _now(),
            Source = "upload",
        };

        // ================= helpers =================

        public async Task<NhcxClaimAuth?> RulingAsync(NhcxClaim claim, CancellationToken ct)
            => await _db.NhcxClaimAuths.AsNoTracking().FirstOrDefaultAsync(a => a.ClaimId == claim.Id && a.Status == "ready", ct);

        /// <summary>The plan rows of the quoted procedure and implant lines (the row of the line's category, else the first).</summary>
        public async Task<List<NhcxClaimPlanBenefit>> QuotedBenefitsAsync(NhcxClaim claim, int planId, CancellationToken ct)
        {
            var lines = await _db.NhcxClaimLines.AsNoTracking().Where(l => l.ClaimId == claim.Id && l.Kind != "Stratification" && !l.Custom).ToListAsync(ct);
            var codes = lines.Select(l => l.Code).Distinct().ToList();
            var rows = await _db.NhcxClaimPlanBenefits.AsNoTracking().Where(b => b.PlanId == planId && codes.Contains(b.Code)).ToListAsync(ct);
            return lines.Select(l => rows.FirstOrDefault(r => r.Code == l.Code && r.CategoryCode == l.CategoryCode) ?? rows.FirstOrDefault(r => r.Code == l.Code))
                .Where(r => r != null).Cast<NhcxClaimPlanBenefit>().Distinct().ToList();
        }

        public static string TypeLabel(string contentType) => Types.TryGetValue(contentType, out var l) ? l : contentType;
    }
}
