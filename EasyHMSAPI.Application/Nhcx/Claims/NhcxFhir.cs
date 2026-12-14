using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>The facility as every sent bundle names it (F17 provider, F19 location).</summary>
    public sealed record NhcxFacilityRef(string HfrId, string Name);

    /// <summary>The payer as a sent bundle names it (F17 payer).</summary>
    public sealed record NhcxPayerRef(string Code, string? Name);

    /// <summary>One item of a benefits or auth-requirements check (F2 item): a package, with the ward tiers riding on it.</summary>
    public sealed record NhcxCheckItem(string Code, string Display, decimal? Quantity, string? CategoryCode, string? CategoryDisplay,
        IReadOnlyList<(string Code, string Display)>? Modifiers = null);

    /// <summary>What a discovery adds about the person (A2 "Additional information").</summary>
    public sealed record NhcxDiscoveryExtras(string? AadhaarNumber, string? MobileNumber, string? AbhaNumber);

    /// <summary>One person the payer returned (F3 beneficiaries).</summary>
    public sealed class NhcxBeneficiary
    {
        public string? MemberId { get; set; }
        public string? Name { get; set; }
        public string? Gender { get; set; }
        public string? Dob { get; set; }
        public string? Address { get; set; }
        public string? AbhaNumber { get; set; }
        public string? Photo { get; set; }
        public string? Relationship { get; set; }
        public string? PolicyCode { get; set; }
        public string? PlanName { get; set; }
        public bool Checked { get; set; }
    }

    /// <summary>The payer's eligibility verdict as C2 writes it (F3, "Eligibility verdict").</summary>
    public sealed class NhcxEligibilityVerdict
    {
        public bool? Inforce { get; set; }
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public bool? AuthRequired { get; set; }
        public decimal? AllowedAmount { get; set; }
        public decimal? UsedAmount { get; set; }
        public string? PlanName { get; set; }
        public DateTime? PlanPeriodStart { get; set; }
        public DateTime? PlanPeriodEnd { get; set; }
        public List<NhcxBeneficiary> Beneficiaries { get; } = new();
        public JsonArray Items { get; } = new();
        public bool HasNonWalletItem { get; set; }
    }

    /// <summary>
    /// The FHIR the eligibility exchange needs (NHA nhcx-full F1, F2, F3, F15 to F19): the CoverageEligibilityRequest bundle
    /// the app builds itself, and the reader of the payer's CoverageEligibilityResponse.
    /// </summary>
    public static partial class NhcxFhir
    {
        public const string Base = "https://nhcx.abdm.gov.in";
        public const string Sd = "https://nrces.in/ndhm/fhir/r4/StructureDefinition/";
        public const string NdhmIdType = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-identifier-type-code";
        public const string V2_0203 = "http://terminology.hl7.org/CodeSystem/v2-0203";
        public static readonly string[] Purposes = { "validation", "benefits", "discovery", "auth-requirements" };
        public const string AdmissionCode = "305056002";

        private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

        // ================= F2 bundle =================

        /// <summary>
        /// F1 + F2: the CoverageEligibilityRequest bundle with its seven entries in order. Refuses without a member id (a
        /// discovery that names a policy number excepted), a facility registry id or a payer code.
        /// </summary>
        public static JsonObject EligibilityBundle(string purpose, string? memberId, string? policyCode, NhcxFacilityRef facility,
            NhcxPayerRef payer, IReadOnlyList<NhcxCheckItem>? items = null, NhcxDiscoveryExtras? extras = null, DateTimeOffset? now = null)
        {
            if (!Purposes.Contains(purpose)) throw new NhcxBundleException($"'{purpose}' is not a coverage eligibility purpose.");
            var member = (memberId ?? string.Empty).Trim();
            var policy = (policyCode ?? string.Empty).Trim();
            if (member.Length == 0 && !(purpose == "discovery" && policy.Length > 0))
                throw new NhcxBundleException("A coverage check needs the member id to ask about.");
            if (string.IsNullOrWhiteSpace(facility.HfrId)) throw new NhcxBundleException("A coverage check needs the facility's registry id.");
            if (string.IsNullOrWhiteSpace(payer.Code)) throw new NhcxBundleException("A coverage check needs the payer's participant code.");

            var request = new JsonObject
            {
                ["resourceType"] = "CoverageEligibilityRequest",
                ["meta"] = Profile("CoverageEligibilityRequest"),
                ["identifier"] = new JsonArray(new JsonObject { ["system"] = Base }),
                ["status"] = "active",
                ["priority"] = new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject
                    {
                        ["system"] = "http://terminology.hl7.org/CodeSystem/processpriority", ["code"] = "normal", ["display"] = "Normal",
                    }),
                },
                ["purpose"] = new JsonArray(purpose),
                ["patient"] = Ref("/patient"),
                ["created"] = Instant(now ?? DateTimeOffset.UtcNow),
                ["enterer"] = Ref("/practitioner-role"),
                ["provider"] = Ref("/provider"),
                ["insurer"] = Ref("/payer"),
                ["facility"] = Ref("/location"),
                ["insurance"] = new JsonArray(new JsonObject { ["focal"] = true, ["coverage"] = Ref("/coverage") }),
            };
            if (purpose is "benefits" or "auth-requirements" && items is { Count: > 0 })
                request["item"] = new JsonArray(items.Select(Item).ToArray<JsonNode?>());

            var bundleId = "coverage-" + purpose.Replace("-", string.Empty) + "-request-generic";
            return new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["id"] = bundleId,
                ["meta"] = Profile("CoverageEligibilityRequestBundle"),
                ["type"] = "collection",
                ["entry"] = new JsonArray(
                    Entry("/coverage-eligibility/request", request),
                    Entry("/patient", EligibilityPatient(member, purpose == "discovery" ? extras : null)),
                    Entry("/provider", Provider(facility)),
                    Entry("/payer", Payer(payer)),
                    Entry("/location", Location(facility)),
                    Entry("/coverage", EligibilityCoverage(policy, member)),
                    Entry("/practitioner-role", PractitionerRole())),
            };
        }

        private static JsonObject Item(NhcxCheckItem i)
        {
            var o = new JsonObject();
            if (!string.IsNullOrWhiteSpace(i.CategoryCode))
                o["category"] = Codeable($"{Base}/category-code", i.CategoryCode!, i.CategoryDisplay);
            o["productOrService"] = Codeable($"{Base}/product-code", i.Code, i.Display);
            if (i.Modifiers is { Count: > 0 })
                o["modifier"] = new JsonArray(i.Modifiers.Select(m => (JsonNode?)new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject { ["code"] = m.Code, ["display"] = m.Display }),
                }).ToArray());
            o["quantity"] = new JsonObject { ["value"] = Number(i.Quantity ?? 1) };
            return o;
        }

        /// <summary>F15 eligibility Patient: identifiers only; a discovery adds the ABHA, Aadhaar and mobile it was given.</summary>
        public static JsonObject EligibilityPatient(string memberId, NhcxDiscoveryExtras? extras)
        {
            var ids = new JsonArray();
            if (memberId.Length > 0) ids.Add(Identifier(NdhmIdType, "PMJAY", "Pradhan Mantri Jan Aarogya Yojana (PMJAY) ID", memberId));
            var abha = Digits(extras?.AbhaNumber);
            if (abha.Length > 0) ids.Add(Identifier(NdhmIdType, "ABHA", "Ayushman Bharat Health Account (ABHA) ID", abha));
            var aadhaar = Digits(extras?.AadhaarNumber);
            if (aadhaar.Length > 0) ids.Add(Identifier(NdhmIdType, "ADN", "Adhaar number", aadhaar));
            if (memberId.Length > 0) ids.Add(Identifier(V2_0203, "MB", "Member Number", memberId));
            var p = new JsonObject { ["resourceType"] = "Patient", ["meta"] = Profile("Patient"), ["identifier"] = ids };
            var mobile = Mobile(extras?.MobileNumber);
            if (mobile.Length > 0) p["telecom"] = new JsonArray(new JsonObject { ["system"] = "phone", ["value"] = mobile });
            return p;
        }

        public static JsonObject Provider(NhcxFacilityRef f, string? id = null)
        {
            var o = new JsonObject { ["resourceType"] = "Organization" };
            if (id != null) o["id"] = id;
            o["meta"] = Profile("Organization");
            o["identifier"] = new JsonArray(new JsonObject
            {
                ["type"] = Codeable(V2_0203, "NPI", "National provider identifier"),
                ["system"] = Base,
                ["value"] = f.HfrId.Trim(),
            });
            o["type"] = new JsonArray(Codeable("http://terminology.hl7.org/CodeSystem/organization-type", "prov", "Healthcare Provider"));
            o["name"] = string.IsNullOrWhiteSpace(f.Name) ? f.HfrId.Trim() : f.Name.Trim();
            return o;
        }

        public static JsonObject Payer(NhcxPayerRef payer, string? id = null)
        {
            var niip = payer.Code.Split('@')[0].Trim();
            var o = new JsonObject { ["resourceType"] = "Organization" };
            if (id != null) o["id"] = id;
            o["meta"] = Profile("Organization");
            o["identifier"] = new JsonArray(new JsonObject
            {
                ["type"] = Codeable(V2_0203, "NIIP", "National Insurance Payor Identifier (Payor)"),
                ["system"] = Base,
                ["value"] = niip,
            });
            o["type"] = new JsonArray(Codeable("http://terminology.hl7.org/CodeSystem/organization-type", "pay", "Payer"));
            o["name"] = string.IsNullOrWhiteSpace(payer.Name) ? niip : payer.Name!.Trim();
            return o;
        }

        private static JsonObject Location(NhcxFacilityRef f) => new()
        {
            ["resourceType"] = "Location",
            ["name"] = string.IsNullOrWhiteSpace(f.Name) ? f.HfrId.Trim() : f.Name.Trim(),
            ["managingOrganization"] = Ref("/provider"),
        };

        /// <summary>F18 for the eligibility bundle: status and type first, the policy (else NONE), the member as subscriberId.</summary>
        private static JsonObject EligibilityCoverage(string policyCode, string memberId)
        {
            var o = new JsonObject
            {
                ["resourceType"] = "Coverage",
                ["meta"] = Profile("Coverage"),
                ["status"] = "active",
                ["type"] = new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject
                    {
                        ["system"] = "http://terminology.hl7.org/CodeSystem/v3-ActCode", ["code"] = "HIP", ["display"] = "health insurance plan policy",
                    }),
                },
                ["identifier"] = new JsonArray(new JsonObject
                {
                    ["type"] = Codeable(V2_0203, "NH", "National Health Plan Identifier"),
                    ["value"] = policyCode.Length > 0 ? policyCode : "NONE",
                }),
                ["subscriber"] = Ref("/patient"),
            };
            if (memberId.Length > 0) o["subscriberId"] = memberId;
            o["beneficiary"] = Ref("/patient");
            o["relationship"] = new JsonObject
            {
                ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/subscriber-relationship", ["code"] = "self" }),
            };
            o["payor"] = new JsonArray(Ref("/payer"));
            return o;
        }

        private static JsonObject PractitionerRole() => new()
        {
            ["resourceType"] = "PractitionerRole",
            ["meta"] = Profile("PractitionerRole"),
            ["code"] = new JsonArray(Codeable("http://snomed.info/sct", "307988006", "Medical technician")),
        };

        // ================= F3 reader =================

        /// <summary>
        /// Reads the payer's verdict (the last CoverageEligibilityResponse) with every beneficiary and the itemised benefits.
        /// Refuses a bundle with none: "The payer reply carries no CoverageEligibilityResponse."
        /// </summary>
        public static NhcxEligibilityVerdict ReadEligibility(JsonObject bundle)
        {
            var entries = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(e => (Url: e["fullUrl"]?.ToString(), Res: e["resource"] as JsonObject)).Where(e => e.Res != null).ToList();
            var response = entries.LastOrDefault(e => Type(e.Res) == "CoverageEligibilityResponse").Res;
            if (response == null) throw new NhcxRejectedException("The payer reply carries no CoverageEligibilityResponse.");
            var request = entries.FirstOrDefault(e => Type(e.Res) == "CoverageEligibilityRequest").Res;

            var v = new NhcxEligibilityVerdict
            {
                Outcome = Str(response["outcome"]),
                Disposition = Str(response["disposition"]),
            };
            var ins0 = (response["insurance"] as JsonArray)?.FirstOrDefault() as JsonObject;
            var coverages = entries.Where(e => Type(e.Res) == "Coverage").ToList();
            var lastCoverage = coverages.LastOrDefault().Res;
            var requestCoverageRefs = (request?["insurance"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(i => Str(i["coverage"]?["reference"])).Where(s => s != null).ToHashSet();
            var payerCoverage = coverages.LastOrDefault(c => c.Url == null || !requestCoverageRefs.Contains(c.Url)).Res;

            // In force: insurance[0].inforce when sent, else an active response or payer Coverage; never on error.
            if (ins0?["inforce"] is JsonValue iv && iv.TryGetValue<bool>(out var inforce)) v.Inforce = inforce;
            else v.Inforce = Str(response["status"]) == "active" || Str(payerCoverage?["status"]) == "active";
            if (v.Outcome == "error") v.Inforce = false;

            // Items, authorisation, the wallet.
            JsonObject? wallet = null;
            int walletRank = int.MaxValue;
            foreach (var ins in (response["insurance"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                foreach (var item in (ins["item"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    if (item["authorizationRequired"] is JsonValue ar && ar.TryGetValue<bool>(out var req)) v.AuthRequired = req;
                    var product = FirstCoding(item["productOrService"]);
                    var productCode = product?["code"]?.ToString();
                    var noProduct = string.IsNullOrEmpty(productCode) && string.IsNullOrEmpty(Str(item["productOrService"]?["text"]));
                    var benefits = (item["benefit"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                    var isWallet = productCode == AdmissionCode
                                   || (noProduct && benefits.Any(b => BenefitType(b) is "benefit" or "30"));
                    foreach (var b in benefits.Where(b => b["allowedMoney"] != null))
                    {
                        var t = BenefitType(b);
                        var rank = t == "benefit" ? 0 : t == "30" ? 1 : (productCode == AdmissionCode || noProduct) ? 2 : int.MaxValue;
                        if (rank < walletRank) { walletRank = rank; wallet = b; }
                    }
                    var copy = (JsonObject)item.DeepClone();
                    copy["wallet"] = isWallet;
                    v.Items.Add(copy);
                    if (!isWallet) v.HasNonWalletItem = true;
                }
            }
            if (wallet != null)
            {
                var allowed = Money(wallet["allowedMoney"]) ?? 0m;
                var used = Money(wallet["usedMoney"]) ?? 0m;
                v.AllowedAmount = allowed + used;
                v.UsedAmount = used;
            }

            // The policy: plan name and period from the last Coverage.
            var cls = (lastCoverage?["class"] as JsonArray)?.FirstOrDefault() as JsonObject;
            v.PlanName = Str(cls?["name"]);
            v.PlanPeriodStart = Date(lastCoverage?["period"]?["start"]);
            v.PlanPeriodEnd = Date(lastCoverage?["period"]?["end"]);

            // Beneficiaries: every payer Coverage whose beneficiary is a payer Patient (not the request's own).
            var requestPatientRef = Str(request?["patient"]?["reference"]);
            var patients = entries.Where(e => Type(e.Res) == "Patient").ToList();
            bool IsRequestPatient((string? Url, JsonObject? Res) p) => requestPatientRef != null && Matches(p, requestPatientRef);
            JsonObject? Resolve(string? reference, List<(string? Url, JsonObject? Res)> pool)
                => reference == null ? null : pool.LastOrDefault(p => Matches(p, reference)).Res;
            var checkedRef = Str(response["patient"]?["reference"]);
            var seen = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
            var payerPatients = patients.Where(p => !IsRequestPatient(p)).ToList();
            foreach (var c in coverages)
            {
                if (c.Url != null && requestCoverageRefs.Contains(c.Url)) continue;
                var benRef = Str(c.Res!["beneficiary"]?["reference"]);
                var patient = Resolve(benRef, payerPatients);
                if (patient == null || !seen.Add(patient)) continue;
                var b = Beneficiary(patient, c.Res);
                b.Checked = checkedRef != null && benRef != null && SameRef(checkedRef, benRef);
                v.Beneficiaries.Add(b);
            }
            if (v.Beneficiaries.Count == 0 && checkedRef != null)
            {
                var only = Resolve(checkedRef, payerPatients);
                if (only != null)
                {
                    var b = Beneficiary(only, lastCoverage);
                    b.Checked = true;
                    v.Beneficiaries.Add(b);
                }
            }
            return v;
        }

        private static NhcxBeneficiary Beneficiary(JsonObject patient, JsonObject? coverage)
        {
            var ids = (patient["identifier"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            string? IdType(JsonObject i) => FirstCoding(i["type"])?["code"]?.ToString();
            var mb = ids.FirstOrDefault(i => IdType(i) == "MB");
            var other = ids.FirstOrDefault(i =>
            {
                var t = IdType(i);
                var sys = Str(i["system"]) ?? string.Empty;
                return t is not ("ABHA" or "JHN" or "MO" or "ADN") && !sys.Contains("healthid", StringComparison.OrdinalIgnoreCase)
                       && !sys.Contains("abha", StringComparison.OrdinalIgnoreCase) && !sys.Contains("mobile", StringComparison.OrdinalIgnoreCase);
            });
            var memberId = Str(mb?["value"]) ?? Str(other?["value"]) ?? Str(coverage?["subscriberId"]);
            var name0 = (patient["name"] as JsonArray)?.FirstOrDefault() as JsonObject;
            var name = Str(name0?["text"])
                       ?? NullIfEmpty(string.Join(" ", (name0?["given"] as JsonArray ?? new JsonArray()).Select(g => g?.ToString()).Where(g => !string.IsNullOrWhiteSpace(g))))
                       ?? Str(name0?["family"]);
            var addr = (patient["address"] as JsonArray)?.FirstOrDefault() as JsonObject;
            string? address = null;
            if (addr != null)
            {
                var parts = (addr["line"] as JsonArray ?? new JsonArray()).Select(l => l?.ToString())
                    .Concat(new[] { Str(addr["district"]), Str(addr["state"]), Str(addr["postalCode"]) })
                    .Where(s => !string.IsNullOrWhiteSpace(s));
                address = NullIfEmpty(string.Join(", ", parts));
            }
            var cls = (coverage?["class"] as JsonArray)?.FirstOrDefault() as JsonObject;
            var rel = FirstCoding(coverage?["relationship"]);
            return new NhcxBeneficiary
            {
                MemberId = memberId,
                Name = name,
                Gender = Str(patient["gender"]),
                Dob = Str(patient["birthDate"]),
                Address = address,
                AbhaNumber = Str(ids.FirstOrDefault(i => IdType(i) == "ABHA")?["value"]),
                Photo = Photo((patient["photo"] as JsonArray)?.FirstOrDefault() as JsonObject),
                Relationship = Str(rel?["display"]) ?? Str(rel?["code"]),
                PolicyCode = Str(cls?["value"]) ?? Str(((coverage?["identifier"] as JsonArray)?.FirstOrDefault() as JsonObject)?["value"])
                             ?? Str(coverage?["subscriberId"]),
                PlanName = Str(cls?["name"]),
            };
        }

        /// <summary>F3 photo rule: base64 of a JPEG or PNG; a twice-encoded value is peeled once; not an image is dropped; else the url.</summary>
        public static string? Photo(JsonObject? photo)
        {
            if (photo == null) return null;
            var data = Str(photo["data"]);
            if (data != null)
            {
                static bool IsImage(string s) => s.StartsWith("/9j/", StringComparison.Ordinal) || s.StartsWith("iVBORw0", StringComparison.Ordinal);
                if (IsImage(data)) return data;
                try
                {
                    var peeled = Encoding.ASCII.GetString(Convert.FromBase64String(data)).Trim();
                    if (IsImage(peeled)) return peeled;
                }
                catch (FormatException) { }
            }
            return Str(photo["url"]);
        }

        // ================= helpers =================

        public static string Instant(DateTimeOffset t) => t.ToOffset(Ist).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "+05:30";

        public static string Digits(string? s) => new((s ?? string.Empty).Where(char.IsDigit).ToArray());

        /// <summary>Mobile digits with a leading +91 dropped.</summary>
        public static string Mobile(string? s)
        {
            var t = (s ?? string.Empty).Trim().Replace(" ", string.Empty).Replace("-", string.Empty);
            if (t.StartsWith("+91", StringComparison.Ordinal)) t = t[3..];
            return t;
        }

        /// <summary>A 14-digit ABHA number as the header wants it: XX-XXXX-XXXX-XXXX.</summary>
        public static string? HyphenatedAbha(string? abha)
        {
            var d = Digits(abha);
            return d.Length == 14 ? $"{d[..2]}-{d[2..6]}-{d[6..10]}-{d[10..]}" : null;
        }

        private static JsonNode Number(decimal d) => d == decimal.Truncate(d) ? JsonValue.Create((long)d)! : JsonValue.Create(d)!;
        private static JsonObject Profile(string name) => new() { ["profile"] = new JsonArray(Sd + name) };
        private static JsonObject Ref(string path) => new() { ["reference"] = Base + path };
        private static JsonObject Entry(string path, JsonObject resource) => new() { ["fullUrl"] = Base + path, ["resource"] = resource };

        private static JsonObject Codeable(string system, string code, string? display)
        {
            var c = new JsonObject { ["system"] = system, ["code"] = code };
            if (!string.IsNullOrWhiteSpace(display)) c["display"] = display;
            return new JsonObject { ["coding"] = new JsonArray(c) };
        }

        private static JsonObject Identifier(string system, string code, string display, string value) => new()
        {
            ["type"] = Codeable(system, code, display),
            ["value"] = value,
        };

        private static string? Type(JsonObject? r) => r?["resourceType"]?.ToString();
        private static JsonObject? FirstCoding(JsonNode? cc) => (cc?["coding"] as JsonArray)?.FirstOrDefault() as JsonObject;
        private static string? BenefitType(JsonObject b) => FirstCoding(b["type"])?["code"]?.ToString();

        public static string? Str(JsonNode? n)
        {
            if (n is not JsonValue v) return null;
            var s = v.TryGetValue<string>(out var str) ? str : v.ToString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

        private static decimal? Money(JsonNode? m)
        {
            var v = m?["value"];
            if (v is not JsonValue jv) return null;
            if (jv.TryGetValue<decimal>(out var d)) return d;
            if (jv.TryGetValue<double>(out var dbl)) return (decimal)dbl;
            return decimal.TryParse(jv.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var p) ? p : null;
        }

        private static DateTime? Date(JsonNode? n)
        {
            var s = Str(n);
            if (s == null) return null;
            return DateTime.TryParse(s.Length >= 10 ? s[..10] : s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Date : null;
        }

        private static bool Matches((string? Url, JsonObject? Res) entry, string reference)
        {
            if (entry.Url != null && SameRef(entry.Url, reference)) return true;
            var id = Str(entry.Res?["id"]);
            var type = Type(entry.Res);
            if (id == null) return false;
            var r = reference.StartsWith("urn:uuid:", StringComparison.Ordinal) ? reference[9..] : reference;
            return r == $"{type}/{id}" || r == id || r.EndsWith("/" + type + "/" + id, StringComparison.Ordinal);
        }

        private static bool SameRef(string a, string b)
        {
            static string N(string s) => s.StartsWith("urn:uuid:", StringComparison.Ordinal) ? s[9..] : s;
            return string.Equals(N(a).TrimEnd('/'), N(b).TrimEnd('/'), StringComparison.Ordinal);
        }
    }

    /// <summary>The bundle builder's refusal (the desk sees its text).</summary>
    public sealed class NhcxBundleException : Exception
    {
        public NhcxBundleException(string message) : base(message) { }
    }
}
