using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>The patient as a claim bundle names it (F15 claim-bundle Patient).</summary>
    public sealed record NhcxClaimPatient(string MemberId, string? AbhaNumber, string? Name, string? Phone, string? Gender, string? BirthDate);

    /// <summary>One doctor on the care team (D26 joined to the doctor record, F16).</summary>
    public sealed record NhcxCareMember(string Id, string Name, string? Qualification, string? SpecialtyCode, string? SpecialtyDisplay);

    public sealed record NhcxDx(string Icd10Code, string? Icd10Display, string? SnomedCode, string? SnomedDisplay, string DxType);

    /// <summary>One quoted line (D16) as the bundle needs it, with the package's ProcedureType condition.</summary>
    public sealed record NhcxClaimLineIn(string Kind, string Code, string? Display, string? CategoryCode, string? CategoryDisplay,
        decimal Quantity, decimal Amount, string? ParentCode, int Seq, string? ProcedureType);

    public sealed record NhcxDocIn(string? Code, string? Category, string Label, string ContentType, byte[] Data);

    /// <summary>One question of a form with the answer that goes out, already typed by the question's type (F7).</summary>
    public sealed record NhcxAnswerIn(string LinkId, string? Text, string? Type, string Answer, NhcxDocIn? File);

    public sealed record NhcxFormIn(string Url, string? Title, string? Kind, IReadOnlyList<NhcxAnswerIn> Answers);

    /// <summary>Everything F8 needs for one send (A4 gather, A5 later).</summary>
    public sealed class NhcxClaimInput
    {
        public string Kind { get; set; } = "preauth";
        public string ClaimNo { get; set; } = string.Empty;
        public DateTime AdmissionDate { get; set; }
        public DateTime? EndDate { get; set; }
        public DateTimeOffset Created { get; set; }
        public NhcxClaimPatient Patient { get; set; } = new("", null, null, null, null, null);
        public NhcxFacilityRef Facility { get; set; } = new("", "");
        public NhcxPayerRef Payer { get; set; } = new("", null);
        public string? PolicyCode { get; set; }
        public IReadOnlyList<NhcxDx> Diagnoses { get; set; } = Array.Empty<NhcxDx>();
        public IReadOnlyList<NhcxCareMember> CareTeam { get; set; } = Array.Empty<NhcxCareMember>();
        public IReadOnlyList<NhcxClaimLineIn> Lines { get; set; } = Array.Empty<NhcxClaimLineIn>();
        /// <summary>PMJAY's programme code on every item (gov adapter), empty for others.</summary>
        public string? ProgrammeCode { get; set; }
        public string? ProgrammeDisplay { get; set; }
        /// <summary>The multiple-procedure factors by rank ("1,0.5,0.25"), empty for none.</summary>
        public IReadOnlyList<decimal> Factors { get; set; } = Array.Empty<decimal>();
        public IReadOnlyList<NhcxDocIn> Documents { get; set; } = Array.Empty<NhcxDocIn>();
        /// <summary>The codes a document may go under as itself: the payer's own and the common ones. Others go as ATT.</summary>
        public ISet<string> KnownDocumentCodes { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<NhcxFormIn> Forms { get; set; } = Array.Empty<NhcxFormIn>();
        public string? Reply { get; set; }
        public string? PreAuthRef { get; set; }
        /// <summary>The claim leg's discharge (D20): mode, stage, dates and the summary that rides as HDS.</summary>
        public NhcxDischargeIn? Discharge { get; set; }
    }

    /// <summary>The payer's ClaimResponse as C5 reads it (F9).</summary>
    /// <summary>F8F discharge scalars, from D20 claim_submission.</summary>
    public sealed record NhcxDischargeIn(string Mode, string? Stage, DateTime Date, DateTime? Surgery, DateTimeOffset? Death, NhcxDocIn? Summary);

    public sealed class NhcxClaimVerdict
    {
        public string? Outcome { get; set; }
        public string? Adjudication { get; set; }
        public string? Disposition { get; set; }
        public string? PreauthRef { get; set; }
        public decimal? ApprovedAmount { get; set; }
        public decimal? EligibleAmount { get; set; }
        public decimal? SubmittedAmount { get; set; }
        public JsonArray Items { get; } = new();
        public List<string> Errors { get; } = new();
        public List<string> Notes { get; } = new();
        public string? QueryNote { get; set; }
        /// <summary>Letters the payer attached (title and url or data), e.g. the approval letter.</summary>
        public JsonArray Letters { get; } = new();
    }

    /// <summary>The pre-authorisation and claim bundle (F8 with F7, F15 to F19) and the reader of the payer's ClaimResponse (F9).</summary>
    public static partial class NhcxFhir
    {
        public const string DocumentCodeSystem = "https://nhcx.abdm.gov.in/document-code";
        public const string SupportCategory = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-supportinginfo-category";
        public const string SupportCode = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-supportinginfo-code";

        /// <summary>The common document codes offered on every upload (D28), with their labels.</summary>
        public static readonly IReadOnlyDictionary<string, string> CommonDocumentCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CD"] = "Clinical document (case sheet, notes)", ["HDS"] = "Hospital discharge summary", ["DIA"] = "Diagnostic & laboratory reports",
            ["RAD"] = "Radiology / scan reports", ["PRE"] = "Doctor's prescription notes", ["CER"] = "Medical certificate / referral",
            ["EST"] = "Cost estimate", ["MB"] = "Medical & pharmacy bills", ["INV"] = "Final hospital invoice", ["OTR"] = "Operation theatre notes",
            ["ICU"] = "ICU chart", ["IMP"] = "Implant invoice & sticker", ["POI"] = "Proof of identity", ["KYC"] = "KYC / bank proof",
            ["FCF"] = "Filled claim form", ["PAU"] = "Pre-authorisation approval letter", ["ODN"] = "Other document",
        };

        /// <summary>F8: the discharge summary's code for a discharge other than normal, as recorded.</summary>
        private static string DischargeType(string mode) => mode switch { "lama" => "LAMA", "dama" => "DAMA", "death" => "Death", _ => "(Normal)" };

        /// <summary>The anchor and bundle id of each send kind (F1, F8 variants).</summary>
        public static (string Anchor, string BundleId, string Use, string ProcedureStatus) ClaimVariant(string kind) => kind switch
        {
            "preauth" => ("/preauth/request", "preauth-request-generic", "preauthorization", "preparation"),
            "enhancement" => ("/preauth/enhancement", "preauth-enhancement-request-generic", "preauthorization", "preparation"),
            "preauth_query_response" or "enhancement_resubmit" or "preauth_resubmit"
                => ("/preauth/queryupdate", "preauth-queryupdate-request-generic", "preauthorization", "preparation"),
            "claim" or "discharge" => ("/claim/request", "claim-request-generic", "claim", "completed"),
            "claim_query_response" or "discharge_query_response" => ("/claim/queryupdate", "claim-queryupdate-request-generic", "claim", "completed"),
            _ => throw new NhcxBundleException($"'{kind}' is not a claim send."),
        };

        public static JsonObject ClaimBundle(NhcxClaimInput d)
        {
            var (anchor, bundleId, use, procStatus) = ClaimVariant(d.Kind);
            var created = Instant(d.Created);
            var start = AtIst(d.AdmissionDate);
            var end = AtIst(d.Discharge?.Date ?? d.EndDate ?? d.AdmissionDate);
            // the claim leg dates the procedure by the surgery, else the admission
            var procedureDate = d.Discharge?.Surgery is { } surgery ? AtIst(surgery) : start;

            // ---- items: one per procedure or implant line; ward tiers ride on their procedure
            var main = d.Lines.Where(l => l.Kind != "Stratification").OrderBy(l => l.Kind, StringComparer.Ordinal).ThenBy(l => l.Seq).ToList();
            var tiers = d.Lines.Where(l => l.Kind == "Stratification").OrderBy(l => l.Seq).ToList();
            var riders = main.ToDictionary(l => l, _ => new List<NhcxClaimLineIn>());
            var loose = new List<NhcxClaimLineIn>();
            foreach (var t in tiers)
            {
                var host = main.FirstOrDefault(l => l.Kind == "Procedure" && l.Code == t.ParentCode) ?? main.FirstOrDefault(l => l.Kind == "Procedure");
                if (host != null) riders[host].Add(t); else loose.Add(t);
            }
            var itemLines = main.Concat(loose).ToList();
            var procedureLines = itemLines.Where(l => l.Kind == "Procedure").ToList();
            var procSeq = procedureLines.Select((l, i) => (l, i + 1)).ToDictionary(x => x.l, x => x.Item2);
            var factorOf = new Dictionary<NhcxClaimLineIn, decimal>();
            if (d.Factors.Count > 0)
            {
                var ranked = procedureLines.OrderByDescending(l => l.Amount).ToList();
                for (var i = 0; i < ranked.Count; i++) factorOf[ranked[i]] = d.Factors[Math.Min(i, d.Factors.Count - 1)];
            }

            var claim = new JsonObject
            {
                ["resourceType"] = "Claim",
                ["id"] = d.ClaimNo,
                ["meta"] = Profile("Claim"),
                ["identifier"] = new JsonArray(new JsonObject
                {
                    ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding(NdhmIdType, "CLN", "Claim number")) },
                    ["system"] = Base,
                    ["value"] = d.ClaimNo,
                }),
                ["status"] = "active",
                ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://snomed.info/sct", "737481003", "Inpatient care management (procedure)")) },
                ["subType"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/ex-claimsubtype", "emergency", "Emergency Claim")) },
                ["use"] = use,
                ["patient"] = Ref("/patient"),
                ["billablePeriod"] = new JsonObject { ["start"] = start, ["end"] = end },
                ["created"] = created,
                ["insurer"] = Ref("/payer"),
                ["provider"] = Ref("/provider"),
                ["priority"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/processpriority", "normal", "Normal")) },
            };

            var careTeam = new JsonArray();
            for (var i = 0; i < d.CareTeam.Count; i++)
            {
                var m = d.CareTeam[i];
                var ct = new JsonObject
                {
                    ["sequence"] = i + 1,
                    ["provider"] = Ref(i == 0 ? "/practitioner" : $"/practitioner/{i + 1}"),
                    ["role"] = new JsonObject
                    {
                        ["coding"] = new JsonArray(i == 0
                            ? Coding("http://terminology.hl7.org/CodeSystem/claimcareteamrole", "primary", "Primary provider")
                            : Coding("http://terminology.hl7.org/CodeSystem/claimcareteamrole", "assist", "Assisting Provider")),
                    },
                };
                if (!string.IsNullOrWhiteSpace(m.SpecialtyCode))
                    ct["qualification"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://snomed.info/sct", m.SpecialtyCode!, m.SpecialtyDisplay)) };
                else if (!string.IsNullOrWhiteSpace(m.SpecialtyDisplay))
                    ct["qualification"] = new JsonObject { ["text"] = m.SpecialtyDisplay };
                careTeam.Add(ct);
            }
            claim["careTeam"] = careTeam;

            var diagnosis = new JsonArray();
            for (var i = 0; i < d.Diagnoses.Count; i++)
            {
                var x = d.Diagnoses[i];
                var codings = new JsonArray(Coding("http://hl7.org/fhir/sid/icd-10", x.Icd10Code, x.Icd10Display));
                if (!string.IsNullOrWhiteSpace(x.SnomedCode)) codings.Add(Coding("http://snomed.info/sct", x.SnomedCode!, x.SnomedDisplay));
                var final = x.DxType == "final";
                diagnosis.Add(new JsonObject
                {
                    ["sequence"] = i + 1,
                    ["diagnosisCodeableConcept"] = new JsonObject { ["coding"] = codings, ["text"] = x.SnomedDisplay ?? x.Icd10Display ?? x.Icd10Code },
                    ["type"] = new JsonArray(new JsonObject
                    {
                        ["coding"] = new JsonArray(final
                            ? Coding("http://snomed.info/sct", "89100005", "Final diagnosis (discharge) (contextual qualifier) (qualifier value)")
                            : Coding("http://snomed.info/sct", "148006", "Preliminary diagnosis")),
                    }),
                    ["onAdmission"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/ex-diagnosis-on-admission", "yes", "Yes")) },
                });
            }
            claim["diagnosis"] = diagnosis;

            var procedures = new JsonArray();
            foreach (var l in procedureLines)
            {
                var n = procSeq[l];
                var type = string.IsNullOrWhiteSpace(l.ProcedureType) ? "conservative" : l.ProcedureType!.Trim().ToLowerInvariant();
                procedures.Add(new JsonObject
                {
                    ["id"] = $"Procedure/{n}",
                    ["sequence"] = n,
                    ["type"] = new JsonArray(new JsonObject
                    {
                        ["coding"] = new JsonArray(Coding($"{Base}/procedure-type", type, char.ToUpperInvariant(type[0]) + type[1..])),
                    }),
                    ["date"] = procedureDate,
                    ["procedureReference"] = new JsonObject { ["reference"] = $"{Base}/procedure/{n}", ["display"] = l.Display ?? l.Code },
                });
            }
            if (procedures.Count > 0) claim["procedure"] = procedures;

            claim["insurance"] = new JsonArray(new JsonObject
            {
                ["sequence"] = 1,
                ["focal"] = true,
                ["coverage"] = Ref("/coverage"),
            });
            if (!string.IsNullOrWhiteSpace(d.PreAuthRef) && use == "claim")
                claim["insurance"]![0]!["preAuthRef"] = new JsonArray(d.PreAuthRef);

            // ---- supporting information: documents, ADDD, EDT, CQD, then one pointer per answered form
            var support = new JsonArray();
            void Support(JsonObject o)
            {
                var n = support.Count + 1;
                o["id"] = $"SupportingInformation/{n}";
                o["sequence"] = n;
                support.Add(o);
            }
            foreach (var doc in d.Documents)
            {
                var category = string.IsNullOrWhiteSpace(doc.Category) ? "INV" : doc.Category!.Trim();
                var code = !string.IsNullOrWhiteSpace(doc.Code) && d.KnownDocumentCodes.Contains(doc.Code!) ? doc.Code! : "ATT";
                var codeDisplay = code == "ATT" ? "Additional Document" : doc.Label;
                Support(new JsonObject
                {
                    ["category"] = new JsonObject { ["coding"] = new JsonArray(Coding(SupportCategory, category, CategoryDisplay(category))) },
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(Coding(DocumentCodeSystem, code, codeDisplay)) },
                    ["valueAttachment"] = Attachment(doc),
                });
            }
            var dis = use == "claim" ? d.Discharge : null;
            if (dis?.Summary is { } summary)
                Support(new JsonObject
                {
                    ["category"] = new JsonObject { ["coding"] = new JsonArray(Coding(SupportCategory, "HDS", "Hospital discharge summary")) },
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(Coding(DocumentCodeSystem, dis.Mode == "normal" ? "(Normal)" : DischargeType(dis.Mode), "Hospital Discharge Summary")) },
                    ["valueAttachment"] = Attachment(summary),
                });
            const string Ons = "Period, start or end dates of aspects of the Condition. (e.g. admission, discharge etc)";
            Support(new JsonObject
            {
                ["category"] = Codeable(SupportCategory, "ONS", Ons),
                ["code"] = Codeable(SupportCode, "ADDD", "Admission date -Discharge date"),
                ["valueString"] = start,
            });
            Support(new JsonObject
            {
                ["category"] = Codeable(SupportCategory, "OTH", "Other"),
                ["code"] = Codeable(SupportCode, "EDT", "EncounterDateTime"),
                ["valueString"] = start,
            });
            if (dis != null)
            {
                if (dis.Surgery is { } psp)
                    Support(new JsonObject { ["category"] = Codeable(SupportCategory, "ONS", Ons), ["code"] = Codeable(SupportCode, "PSP", "PatientSurgeryPerformed(startdatetime-enddatetime)"), ["valueString"] = AtIst(psp) });
                Support(new JsonObject
                {
                    ["category"] = Codeable(SupportCategory, "ONS", Ons),
                    ["code"] = Codeable(SupportCode, "DSDE", "Discharge start-discharge end time"),
                    ["valueString"] = dis.Death is { } dd ? Instant(dd) : AtIst(dis.Date),
                });
                if (dis.Mode == "death" && dis.Death is { } death)
                    Support(new JsonObject { ["category"] = Codeable(SupportCategory, "ONS", Ons), ["code"] = Codeable(SupportCode, "DTM", "DischargetoMortuary"), ["valueString"] = Instant(death) });
                var (disCode, disDisplay, disWords) = dis.Mode switch
                {
                    "lama" => ("LAMA", "Left against medical advice", "Left against medical advice"),
                    "dama" => ("DAMA", "Discharged against medical advice", "Discharged against medical advice"),
                    "death" => ("DTM", "Death", "Died in hospital"),
                    _ => ("DTH", "DischargeToHome (Discharge disposition status)", "Discharged to home"),
                };
                Support(new JsonObject
                {
                    ["category"] = Codeable(SupportCategory, "DIS", "Discharge status and discharge to location detail"),
                    ["code"] = Codeable(SupportCode, disCode, disDisplay),
                    ["valueString"] = string.IsNullOrWhiteSpace(dis.Stage) ? disWords : dis.Stage,
                });
            }
            if (anchor.EndsWith("/queryupdate", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(d.Reply)) throw new NhcxBundleException("Write the reply to the payer's query before answering it.");
                Support(new JsonObject
                {
                    ["category"] = Codeable(SupportCategory, "NMI", "Claim query detail"),
                    ["code"] = Codeable(SupportCode, "CQD", "Claim query detail"),
                    ["valueString"] = d.Reply!.Trim(),
                });
            }
            var answered = d.Forms.Where(f => f.Answers.Count > 0).ToList();
            for (var i = 0; i < answered.Count; i++)
            {
                var stg = string.Equals(answered[i].Kind, "stgquestionnaire", StringComparison.OrdinalIgnoreCase);
                Support(new JsonObject
                {
                    ["category"] = Codeable(SupportCategory, stg ? "STG" : "INF", stg ? "Standard Treatment Guidelines" : "Information"),
                    ["code"] = Codeable(SupportCode, stg ? "STG" : "ODN", stg ? "Standard Treatment Guidelines" : "Other document"),
                    ["valueReference"] = new JsonObject
                    {
                        ["reference"] = $"{Base}/questionnaireresponse/{i + 1}",
                        ["display"] = string.IsNullOrWhiteSpace(answered[i].Title) ? "Questionnaire" : answered[i].Title,
                    },
                });
            }
            claim["supportingInfo"] = support;

            var items = new JsonArray();
            var allCare = new JsonArray(Enumerable.Range(1, d.CareTeam.Count).Select(i => (JsonNode?)i).ToArray());
            var allDx = new JsonArray(Enumerable.Range(1, d.Diagnoses.Count).Select(i => (JsonNode?)i).ToArray());
            for (var i = 0; i < itemLines.Count; i++)
            {
                var l = itemLines[i];
                var rides = riders.TryGetValue(l, out var r) ? r : new List<NhcxClaimLineIn>();
                var qty = l.Quantity <= 0 ? 1 : l.Quantity;
                var net = Math.Round(l.Amount + rides.Sum(t => t.Amount), 2);
                var item = new JsonObject
                {
                    ["id"] = $"Item/{i + 1}",
                    ["sequence"] = i + 1,
                    ["careTeamSequence"] = allCare.DeepClone(),
                    ["diagnosisSequence"] = allDx.DeepClone(),
                };
                if (l.Kind == "Procedure") item["procedureSequence"] = new JsonArray(procSeq[l]);
                else if (procedureLines.Count > 0) item["procedureSequence"] = new JsonArray(procedureLines.Select(p => (JsonNode?)procSeq[p]).ToArray());
                if (!string.IsNullOrWhiteSpace(l.CategoryCode))
                    item["category"] = Codeable("https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-benefit-category", l.CategoryCode!, l.CategoryDisplay);
                item["productOrService"] = Codeable("https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-procedure-code", l.Code, l.Display);
                if (rides.Count > 0)
                    item["modifier"] = new JsonArray(rides.Select(t => (JsonNode?)new JsonObject
                    {
                        ["coding"] = new JsonArray(new JsonObject { ["code"] = t.Code, ["display"] = t.Display ?? t.Code }),
                    }).ToArray());
                if (!string.IsNullOrWhiteSpace(d.ProgrammeCode))
                    item["programCode"] = new JsonArray(Codeable("https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-program-code", d.ProgrammeCode!, d.ProgrammeDisplay));
                item["servicedPeriod"] = new JsonObject { ["start"] = d.AdmissionDate.ToString("yyyy-MM-dd"), ["end"] = (d.EndDate ?? d.AdmissionDate).ToString("yyyy-MM-dd") };
                item["quantity"] = new JsonObject { ["value"] = Number(qty) };
                item["unitPrice"] = Money(Math.Round(net / qty, 2));
                if (factorOf.TryGetValue(l, out var f)) item["factor"] = Number(f);
                item["net"] = Money(net);
                items.Add(item);
            }
            claim["item"] = items;
            claim["total"] = Money(Math.Round(d.Lines.Sum(l => l.Amount), 2));

            // ---- the bundle, entries in F8's order
            var entries = new JsonArray(
                Entry(anchor, claim),
                Entry("/patient", ClaimPatient(d.Patient)),
                Entry("/provider", Provider(d.Facility, "1")),
                Entry("/payer", Payer(d.Payer, "2")),
                Entry("/coverage", ClaimCoverage(d.PolicyCode, d.Patient.MemberId)));
            for (var i = 0; i < d.CareTeam.Count; i++)
                entries.Add(Entry(i == 0 ? "/practitioner" : $"/practitioner/{i + 1}", Practitioner(d.CareTeam[i], (i + 1).ToString(CultureInfo.InvariantCulture))));
            foreach (var l in procedureLines)
            {
                var n = procSeq[l];
                entries.Add(Entry($"/procedure/{n}", new JsonObject
                {
                    ["resourceType"] = "Procedure",
                    ["id"] = n.ToString(CultureInfo.InvariantCulture),
                    ["meta"] = Profile("Procedure"),
                    ["status"] = procStatus,
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://snomed.info/sct", "71388002", "Procedure (procedure)")), ["text"] = l.Display ?? l.Code },
                    ["subject"] = Ref("/patient"),
                    ["performedDateTime"] = procedureDate,
                }));
            }
            for (var i = 0; i < answered.Count; i++)
                entries.Add(Entry($"/questionnaireresponse/{i + 1}", QuestionnaireResponse(answered[i], (i + 1).ToString(CultureInfo.InvariantCulture), created)));

            return new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["id"] = bundleId,
                ["meta"] = Profile("ClaimBundle"),
                ["type"] = "collection",
                ["entry"] = entries,
            };
        }

        private static string? CategoryDisplay(string category) => category switch
        {
            "INV" => "Document Type - Investigation",
            "HDS" => "Hospital discharge summary",
            "OTH" => "Other",
            "ODN" => "Other document",
            _ => null,
        };

        private static JsonObject Coding(string system, string code, string? display)
        {
            var c = new JsonObject { ["system"] = system, ["code"] = code };
            if (!string.IsNullOrWhiteSpace(display)) c["display"] = display;
            return c;
        }

        private static JsonObject Money(decimal v) => new() { ["value"] = Number(v), ["currency"] = "INR" };

        private static JsonObject Attachment(NhcxDocIn doc) => new()
        {
            ["contentType"] = string.IsNullOrWhiteSpace(doc.ContentType) ? "application/pdf" : doc.ContentType,
            ["data"] = Convert.ToBase64String(doc.Data),
            ["title"] = doc.Label,
        };

        /// <summary>A date at the start of the day in India, as an instant.</summary>
        public static string AtIst(DateTime date) => date.Date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "+05:30";

        /// <summary>F15 claim-bundle Patient: PMJAY id, ABHA when known, member number; name, phone, gender and birth date.</summary>
        public static JsonObject ClaimPatient(NhcxClaimPatient p)
        {
            var ids = new JsonArray(Identifier(NdhmIdType, "PMJAY", "Pradhan Mantri Jan Aarogya Yojana (PMJAY) ID", p.MemberId));
            var abha = Digits(p.AbhaNumber);
            if (abha.Length > 0) ids.Add(Identifier(NdhmIdType, "ABHA", "Ayushman Bharat Health Account (ABHA) ID", abha));
            ids.Add(Identifier(V2_0203, "MB", "Member Number", p.MemberId));
            var o = new JsonObject
            {
                ["resourceType"] = "Patient",
                ["id"] = "1",
                ["meta"] = Profile("Patient"),
                ["identifier"] = ids,
                ["name"] = new JsonArray(new JsonObject { ["text"] = p.Name ?? string.Empty }),
            };
            var phone = Mobile(p.Phone);
            if (phone.Length > 0) o["telecom"] = new JsonArray(new JsonObject { ["system"] = "phone", ["value"] = phone });
            if (!string.IsNullOrWhiteSpace(p.Gender)) o["gender"] = p.Gender!.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(p.BirthDate)) o["birthDate"] = p.BirthDate!.Trim()[..Math.Min(10, p.BirthDate.Trim().Length)];
            return o;
        }

        private static JsonObject ClaimCoverage(string? policyCode, string memberId) => new()
        {
            ["resourceType"] = "Coverage",
            ["id"] = "1",
            ["meta"] = Profile("Coverage"),
            ["identifier"] = new JsonArray(new JsonObject
            {
                ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding(V2_0203, "NH", "National Health Plan Identifier")) },
                ["value"] = string.IsNullOrWhiteSpace(policyCode) ? "NONE" : policyCode!.Trim(),
            }),
            ["status"] = "active",
            ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/v3-ActCode", "HIP", "health insurance plan policy")) },
            ["subscriber"] = Ref("/patient"),
            ["subscriberId"] = memberId,
            ["beneficiary"] = Ref("/patient"),
            ["relationship"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/subscriber-relationship", ["code"] = "self" }) },
            ["payor"] = new JsonArray(Ref("/payer")),
        };

        /// <summary>F16: the degree read off the written qualification (the highest it names), HL7 v2-0360.</summary>
        public static (string Code, string Display) Degree(string? qualification)
        {
            var text = (qualification ?? string.Empty).ToUpperInvariant();
            var parts = text.Split(new[] { ' ', ',', '(', ')', '/', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('.')).ToHashSet();
            if (parts.Contains("BSC") && text.Contains("NURS", StringComparison.Ordinal)) return ("RN", "Registered Nurse");
            if (parts.Contains("PHD")) return ("PHD", "Doctor of Philosophy");
            if (parts.Contains("MS") || parts.Contains("MCH")) return ("MS", "Master of Science");
            if (parts.Contains("DO")) return ("DO", "Doctor of Osteopathy");
            if (parts.Contains("BDS") || parts.Contains("MDS")) return ("DDS", "Doctor of Dental Surgery");
            if (parts.Contains("RN") || parts.Contains("GNM")) return ("RN", "Registered Nurse");
            return ("MD", "Doctor of Medicine");
        }

        private static JsonObject Practitioner(NhcxCareMember m, string id)
        {
            var (code, display) = Degree(m.Qualification);
            return new JsonObject
            {
                ["resourceType"] = "Practitioner",
                ["id"] = id,
                ["meta"] = Profile("Practitioner"),
                ["identifier"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding(NdhmIdType, "HPID", "Healthcare Professional ID (HPID)")) },
                        ["system"] = Base, ["value"] = m.Id,
                    },
                    new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(Coding(NdhmIdType, "HPIN", "Health Practitioner ID issued by NDHM")) },
                        ["system"] = "https://hpr.abdm.gov.in", ["value"] = m.Id,
                    }),
                ["name"] = new JsonArray(new JsonObject { ["text"] = m.Name }),
                ["qualification"] = new JsonArray(new JsonObject
                {
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(Coding("http://terminology.hl7.org/CodeSystem/v2-0360", code, display)) },
                }),
            };
        }

        private static JsonObject QuestionnaireResponse(NhcxFormIn f, string id, string authored)
        {
            var items = new JsonArray();
            foreach (var a in f.Answers)
            {
                var item = new JsonObject { ["linkId"] = a.LinkId };
                if (!string.IsNullOrWhiteSpace(a.Text)) item["text"] = a.Text;
                item["answer"] = new JsonArray(TypedAnswer(a));
                items.Add(item);
            }
            return new JsonObject
            {
                ["resourceType"] = "QuestionnaireResponse",
                ["id"] = id,
                ["meta"] = Profile("QuestionnaireResponse"),
                ["questionnaire"] = f.Url,
                ["status"] = "completed",
                ["subject"] = Ref("/patient"),
                ["authored"] = authored,
                ["item"] = items,
            };
        }

        /// <summary>F7: the answer typed by the question's type.</summary>
        public static JsonObject TypedAnswer(NhcxAnswerIn a)
        {
            var v = a.Answer.Trim();
            switch ((a.Type ?? string.Empty).ToLowerInvariant())
            {
                case "attachment":
                    return a.File != null ? new JsonObject { ["valueAttachment"] = Attachment(a.File) } : new JsonObject { ["valueString"] = v };
                case "datetime":
                case "date":
                case "instant":
                    return new JsonObject { ["valueDateTime"] = DateTimeValue(v) };
                case "time":
                    return new JsonObject { ["valueTime"] = v };
                case "boolean":
                    return new JsonObject { ["valueBoolean"] = v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" };
                case "integer":
                    return long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                        ? new JsonObject { ["valueInteger"] = n } : new JsonObject { ["valueString"] = v };
                case "decimal":
                case "quantity":
                    return decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var dec)
                        ? new JsonObject { ["valueDecimal"] = dec } : new JsonObject { ["valueString"] = v };
                default:
                    return new JsonObject { ["valueString"] = v };
            }
        }

        private static string DateTimeValue(string v)
        {
            if (DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return AtIst(d);
            if (DateTime.TryParseExact(v, new[] { "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                return t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "+05:30";
            return v;
        }

        // ================= F9 =================

        /// <summary>C5 read_claim_response: the first ClaimResponse, read before any write.</summary>
        public static NhcxClaimVerdict ReadClaimResponse(JsonObject bundle)
        {
            var cr = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(e => e["resource"] as JsonObject)
                         .FirstOrDefault(r => r != null && Str(r["resourceType"]) == "ClaimResponse")
                     ?? (Str(bundle["resourceType"]) == "ClaimResponse" ? bundle : null)
                     ?? throw new NhcxRejectedException("The payer reply carries no ClaimResponse.");
            var v = new NhcxClaimVerdict { Outcome = Str(cr["outcome"]), Disposition = Str(cr["disposition"]), PreauthRef = Str(cr["preAuthRef"]) };

            var adj = (cr["adjudication"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var statusAdj = adj.FirstOrDefault(a => string.Equals(Str(a["category"]?["coding"]?[0]?["code"]), "status", StringComparison.OrdinalIgnoreCase) && a["reason"] != null)
                            ?? adj.FirstOrDefault(a => a["reason"] != null);
            v.Adjudication = Str(statusAdj?["reason"]?["coding"]?[0]?["code"])?.ToLowerInvariant();

            foreach (var t in (cr["total"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var cat = Str(t["category"]?["coding"]?[0]?["code"])?.ToLowerInvariant();
                var amount = Num(t["amount"]?["value"]);
                if (cat == "benefit") v.ApprovedAmount = amount;
                else if (cat == "eligible") v.EligibleAmount = amount;
                else if (cat == "submitted") v.SubmittedAmount = amount;
            }

            var reasons = new List<string>();
            foreach (var item in (cr["item"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var row = new JsonObject { ["sequence"] = item["itemSequence"]?.DeepClone() };
                foreach (var a in (item["adjudication"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var cat = Str(a["category"]?["coding"]?[0]?["code"])?.ToLowerInvariant();
                    var reason = a["reason"]?["coding"]?[0];
                    switch (cat)
                    {
                        case "status": row["status"] = Str(reason?["code"]) ?? Str(reason?["display"]); break;
                        case "reason":
                            var words = Str(reason?["display"]) ?? Str(a["reason"]?["text"]);
                            row["reason"] = words;
                            if (words != null) reasons.Add(words);
                            break;
                        case "eligpercent":
                        case "eligquant":
                            row[cat] = a["value"]?.DeepClone(); break;
                        case "deductible":
                            row["deductible"] = Num(a["amount"]?["value"]);
                            row["deductibleReason"] = Str(reason?["display"]) ?? Str(reason?["code"]); break;
                        case null: break;
                        default:
                            row[cat] = Num(a["amount"]?["value"]); break;
                    }
                }
                v.Items.Add(row);
            }

            foreach (var e in (cr["error"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var c = e["code"]?["coding"]?[0];
                var code = Str(c?["code"]);
                var words = Str(c?["display"]) ?? Str(e["code"]?["text"]);
                if (code != null || words != null) v.Errors.Add(code == null ? words! : $"{code}: {words ?? code}");
            }
            foreach (var n in (cr["processNote"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                if (Str(n["text"]) is { } text) v.Notes.Add(text);

            var lines = new List<string>();
            foreach (var r in reasons)
            {
                var pieces = r.Split('|').Select(p => p.Trim().TrimStart(':').Trim())
                    .Where(p => p.Length > 0 && p.Trim('.').Length > 0 && !new[] { "null", "none", "nil", "-" }.Contains(p.ToLowerInvariant()));
                var joined = string.Join(" · ", pieces);
                if (joined.Length > 0) lines.Add(joined);
            }
            lines.AddRange(v.Notes);
            var distinct = lines.Distinct().ToList();
            v.QueryNote = distinct.Count == 0 ? null : string.Join("\n", distinct);

            foreach (var f in (cr["form"] is JsonObject form ? new[] { form } : Array.Empty<JsonObject>()))
                v.Letters.Add(new JsonObject { ["title"] = Str(f["title"]) ?? "Letter", ["contentType"] = Str(f["contentType"]), ["url"] = Str(f["url"]), ["data"] = Str(f["data"]) });
            return v;
        }

        /// <summary>C5 verdict_status: the bundle's own word for where the pre-authorisation stands.</summary>
        public static string VerdictStatus(NhcxClaimVerdict v)
        {
            var o = (v.Outcome ?? string.Empty).ToLowerInvariant();
            var r = (v.Adjudication ?? string.Empty).ToLowerInvariant();
            if (o is "queued" or "acknowledged" || r is "submitted" or "acknowledged") return "submitting";
            if (r is "cancelled" or "rejected" or "denied") return "rejected";
            if (r == "queried") return "queried";
            if (o == "error" || v.Errors.Count > 0) return "error";
            if (o == "partial") return r == "approved" ? "partial" : "queried";
            if (o == "complete") return r is "approved" or "" ? "approved" : "queried";
            return "queried";
        }

        /// <summary>C5 status_on: the envelope's workflow id first, then the bundle.</summary>
        public static string StatusOn(string? workflowId, string? hcxStatus, NhcxClaimVerdict v)
        {
            var verdict = VerdictStatus(v);
            if (v.Errors.Count > 0 || hcxStatus == "response.error" || verdict == "error") return "error";
            var byWorkflow = (workflowId ?? string.Empty).Trim() switch
            {
                "20" or "25" or "18" or "251" or "28" or "29" or "37" => "submitting",
                "21" or "22" or "26" or "252" or "261" => "approved",
                "23" or "231" or "291" or "253" or "262" => "rejected",
                "24" or "241" or "27" or "254" or "263" => "queried",
                _ => null,
            };
            if (byWorkflow != null) return byWorkflow == "approved" && verdict == "partial" ? "partial" : byWorkflow;
            return verdict;
        }

        /// <summary>C5 error_text.</summary>
        public static string ErrorText(NhcxClaimVerdict v)
        {
            var lines = new List<string>(v.Errors);
            if (!string.IsNullOrWhiteSpace(v.Disposition) && !v.Disposition!.Equals("ok", StringComparison.OrdinalIgnoreCase)) lines.Add(v.Disposition!);
            lines.AddRange(v.Notes);
            return lines.Count == 0 ? "The payer answered with an error and gave no reason" : string.Join("\n", lines);
        }
    }
}
