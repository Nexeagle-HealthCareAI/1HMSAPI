using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>One document or form a payer asks for (F5 requirement, D10 policy_documents, D11 supporting_info).</summary>
    public sealed class NhcxRequirement
    {
        public string? Category { get; set; }
        public string? CategoryDisplay { get; set; }
        public string? Code { get; set; }
        public string? Display { get; set; }
        public string? Form { get; set; }
        /// <summary>pre (the pre-authorisation) or post (the claim).</summary>
        public string Stage { get; set; } = "pre";
    }

    /// <summary>A tier paid over a package's rate (D11 extras): Stratification, Implant or Limit.</summary>
    public sealed class NhcxExtra
    {
        public string? Type { get; set; }
        public string? Code { get; set; }
        public string? Label { get; set; }
        public decimal? Rate { get; set; }
        public string? Currency { get; set; }
    }

    /// <summary>One package or cover benefit as F5 flattens it (a D11 row before it is stored).</summary>
    public sealed class NhcxPlanBenefit
    {
        public string? CategoryCode { get; set; }
        public string? CategoryDisplay { get; set; }
        public string Code { get; set; } = string.Empty;
        public string? Display { get; set; }
        public string? Kind { get; set; }
        public decimal? Rate { get; set; }
        public string? Currency { get; set; }
        public string? CostType { get; set; }
        public string? Requirement { get; set; }
        public Dictionary<string, string> Conditions { get; set; } = new(StringComparer.Ordinal);
        public List<NhcxExtra> Extras { get; set; } = new();
        public List<NhcxRequirement> SupportingInfo { get; set; } = new();
    }

    /// <summary>One question of a payer form, flattened depth first (D12 items).</summary>
    public sealed class NhcxFormItem
    {
        public string? LinkId { get; set; }
        public string? Type { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool Required { get; set; }
        public int Depth { get; set; }
        public List<string> Options { get; set; } = new();
        public string? Initial { get; set; }
    }

    /// <summary>One payer questionnaire (F6, a D12 row before it is stored).</summary>
    public sealed class NhcxPlanForm
    {
        public string Url { get; set; } = string.Empty;
        public string? FormId { get; set; }
        public string? Title { get; set; }
        public string? Kind { get; set; }
        public string Stage { get; set; } = "pre";
        public List<NhcxFormItem> Items { get; set; } = new();
    }

    /// <summary>The whole package master read from one on_request bundle.</summary>
    public sealed class NhcxPlanRead
    {
        public string? PlanIdentifier { get; set; }
        public string? PlanTitle { get; set; }
        public string? PlanType { get; set; }
        public decimal? SumInsured { get; set; }
        public List<NhcxRequirement> PolicyDocuments { get; set; } = new();
        public JsonObject Details { get; set; } = new();
        public List<NhcxPlanBenefit> Benefits { get; set; } = new();
        public List<NhcxPlanForm> Forms { get; set; } = new();
    }

    /// <summary>The payer's ruling on a procedure set (F3 auth-requirements, D13 to D15 before they are stored).</summary>
    public sealed class NhcxRuling
    {
        public string? Outcome { get; set; }
        public string? Disposition { get; set; }
        public bool? Inforce { get; set; }
        public List<NhcxRulingItem> Items { get; } = new();
        public List<NhcxRulingRequirement> Requirements { get; } = new();
    }

    public sealed record NhcxRulingItem(string Code, string? Display, string? CategoryCode, bool? AuthRequired, bool? Excluded,
        string? BenefitType, decimal? AllowedAmount);

    public sealed record NhcxRulingRequirement(string Kind, string? Code, string? Display, string? FormUrl, string Stage,
        string? ForCode, bool AtPreauth);

    /// <summary>A bundle that carries no InsurancePlan: the payer has nothing filed under the policy (C4 settles it as empty).</summary>
    public sealed class NhcxNoPlanException : Exception
    {
        public const string Note = "The payer reply carries no InsurancePlan. The payer has no package master filed under this policy.";
        public NhcxNoPlanException() : base(Note) { }
    }

    /// <summary>
    /// The insurance plan exchange (NHA nhcx-full F4, F5, F6) and the reader of the authorisation-requirements ruling (F3 with
    /// purpose auth-requirements, D14, D15), with the one stage rule of D11 every requirement goes through.
    /// </summary>
    public static partial class NhcxFhir
    {
        public const string TaskInputSystem = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-task-input-type-code";

        // ================= F4 =================

        /// <summary>F1 + F4: the InsurancePlan discovery Task, naming the policy number and the facility's HFR ID.</summary>
        public static JsonObject PlanRequestBundle(string? policyCode, string? hfrId)
        {
            var policy = (policyCode ?? string.Empty).Trim();
            var provider = (hfrId ?? string.Empty).Trim();
            if (policy.Length == 0 && provider.Length == 0)
                throw new NhcxBundleException("A plan request needs a policy code or the facility's HFR ID.");
            var inputs = new JsonArray();
            if (policy.Length > 0) inputs.Add(TaskInput("policyNumber", policy));
            if (provider.Length > 0) inputs.Add(TaskInput("providerId", provider));
            var task = new JsonObject
            {
                ["resourceType"] = "Task",
                ["meta"] = Profile("Task"),
                ["status"] = "requested",
                ["intent"] = "order",
                ["code"] = new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskcode", ["code"] = "poll" }),
                },
                ["input"] = inputs,
            };
            return new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["id"] = "insurance-request-generic",
                ["meta"] = Profile("TaskBundle"),
                ["type"] = "collection",
                ["entry"] = new JsonArray(Entry("/insurance/request", task)),
            };
        }

        private static JsonObject TaskInput(string code, string value) => new()
        {
            ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = TaskInputSystem, ["code"] = code }) },
            ["valueString"] = value,
        };

        // ================= D11 stage rule =================

        private static readonly Regex PreWords = new(@"\b(pre|pre-?auth|pre auth|pre-?authori[sz]ation|admission|before)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PostWords = new(
            @"\b(post|discharge|intra|during|after|final bill|hospital bill|bill|invoice|settlement|lama|dama|death|mortality)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Step 1: the payer's own word for the leg, or null when it names neither.</summary>
        public static string? StageOfWord(string? word)
        {
            var w = (word ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", "-");
            return w switch
            {
                "pre" or "preauth" or "pre-auth" or "pre-authorisation" or "pre-authorization" or "preauthorisation"
                    or "preauthorization" or "admission" or "both" => "pre",
                "post" or "claim" or "discharge" or "final" or "settlement" => "post",
                _ => null,
            };
        }

        /// <summary>Step 2: the wording of a display or title; post only when it names the claim and not the pre-authorisation.</summary>
        public static string? StageOfWording(params string?[] texts)
        {
            var all = string.Join(" ", texts.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (all.Length == 0) return null;
            var pre = PreWords.IsMatch(all);
            var post = PostWords.IsMatch(all);
            return post && !pre ? "post" : null;
        }

        /// <summary>Step 0: the leg the requirement extension's own url names (/preauth/ or /claim/).</summary>
        public static string? StageOfUrl(string? url)
        {
            var u = (url ?? string.Empty).ToLowerInvariant();
            if (u.Contains("/preauth/")) return "pre";
            if (u.Contains("/claim/")) return "post";
            return null;
        }

        /// <summary>The whole D11 rule: url, then the payer's word, then the wording, else pre. Stored as pre or post only.</summary>
        public static string Stage(string? url, string? word, params string?[] wording)
            => StageOfUrl(url) ?? StageOfWord(word) ?? StageOfWording(wording) ?? "pre";

        // ================= F5, F6 =================

        /// <summary>Reads the first InsurancePlan of an on_request bundle in one pass. Throws NhcxNoPlanException when there is none.</summary>
        public static NhcxPlanRead ReadPlan(JsonObject bundle)
        {
            var resources = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(e => e["resource"] as JsonObject).Where(r => r != null).Cast<JsonObject>().ToList();
            var ip = resources.FirstOrDefault(r => Str(r["resourceType"]) == "InsurancePlan") ?? throw new NhcxNoPlanException();

            var forms = ReadForms(resources);
            var titles = forms.ToDictionary(f => f.Url, f => f.Title, StringComparer.Ordinal);
            var explicitStage = new Dictionary<string, string>(StringComparer.Ordinal);

            var read = new NhcxPlanRead
            {
                PlanIdentifier = Str((ip["identifier"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["value"]) ?? Str(ip["id"]),
                PlanTitle = Str(ip["name"]),
            };
            var plans = (ip["plan"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var firstType = (ip["type"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            read.PlanType = Str(firstType?["coding"]?[0]?["display"]) ?? Str(firstType?["text"])
                            ?? plans.Select(p => Str(p["type"]?["coding"]?[0]?["display"])).FirstOrDefault(d => d != null);
            read.SumInsured = plans.SelectMany(p => (p["generalCost"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                .Select(g => Num(g["cost"]?["value"])).FirstOrDefault(v => v.HasValue);
            read.Details = PlanDetails(ip);

            // policy-wide: the InsurancePlan's own requirements, then every form pointed at from a coverage[] element
            var policyDocs = new List<NhcxRequirement>();
            foreach (var r in Requirements(ip["extension"] as JsonArray, titles, explicitStage)) AddPolicyDoc(policyDocs, r);

            // Approach 1, package master: plan[] > specificCost[] > benefit[]
            var implantCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in plans)
                foreach (var sc in (p["specificCost"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    foreach (var b in (sc["benefit"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                        foreach (var c in (b["cost"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                            if (string.Equals(Str(c["type"]?["coding"]?[0]?["code"]), "Implant", StringComparison.OrdinalIgnoreCase))
                            {
                                var q = Str(c["qualifiers"]?[0]?["coding"]?[0]?["code"]);
                                if (q != null) implantCodes.Add(q);
                            }

            var byPair = new Dictionary<(string?, string), NhcxPlanBenefit>();
            var covers = new HashSet<(string?, string, string?)>();
            foreach (var p in plans)
            {
                var planConds = Conditions(p["extension"] as JsonArray);
                var planReqs = Requirements(p["extension"] as JsonArray, titles, explicitStage);
                foreach (var sc in (p["specificCost"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var cat = sc["category"]?["coding"]?[0];
                    var catCode = Str(cat?["code"]);
                    var catDisplay = Str(cat?["display"]) ?? Str(sc["category"]?["text"]);
                    foreach (var b in (sc["benefit"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        var coding = b["type"]?["coding"]?[0];
                        var code = Str(coding?["code"]);
                        if (code == null || byPair.ContainsKey((catCode, code))) continue;
                        var row = new NhcxPlanBenefit
                        {
                            CategoryCode = catCode, CategoryDisplay = catDisplay, Code = code,
                            Display = Str(coding?["display"]) ?? Str(b["type"]?["text"]),
                        };
                        foreach (var c in (b["cost"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                        {
                            var type = Str(c["type"]?["coding"]?[0]?["code"]);
                            var value = Num(c["value"]?["value"]);
                            var currency = Str(c["value"]?["unit"]) ?? Str(c["value"]?["code"]) ?? Str(c["value"]?["currency"]);
                            if (string.Equals(type, "Procedure", StringComparison.OrdinalIgnoreCase) && row.CostType == null)
                            {
                                row.Rate = value;
                                row.Currency = currency;
                                row.CostType = "Procedure";
                                continue;
                            }
                            var q = c["qualifiers"]?[0]?["coding"]?[0];
                            row.Extras.Add(new NhcxExtra { Type = type, Code = Str(q?["code"]), Label = Str(q?["display"]), Rate = value, Currency = currency });
                        }
                        row.Kind = row.CostType == "Procedure" ? "Procedure"
                            : row.Extras.Any(x => string.Equals(x.Type, "Implant", StringComparison.OrdinalIgnoreCase)) ? "Implant" : null;
                        row.Conditions = Overlay(planConds, Conditions(b["extension"] as JsonArray));
                        row.SupportingInfo = planReqs.Concat(Requirements(b["extension"] as JsonArray, titles, explicitStage)).ToList();
                        byPair[(catCode, code)] = row;
                        read.Benefits.Add(row);
                    }
                }
            }

            // Approach 2, indemnity: coverage[] > benefit[] > limit[], only pairs specificCost did not carry
            foreach (var cov in (ip["coverage"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var cat = cov["type"]?["coding"]?[0];
                var catCode = Str(cat?["code"]);
                var catDisplay = Str(cat?["display"]) ?? Str(cov["type"]?["text"]);
                var covConds = Conditions(cov["extension"] as JsonArray);
                var covReqs = Requirements(cov["extension"] as JsonArray, titles, explicitStage);
                foreach (var r in covReqs.Where(r => r.Form != null)) AddPolicyDoc(policyDocs, r);
                var covDocs = covReqs.Where(r => r.Form == null).ToList();
                foreach (var b in (cov["benefit"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var coding = b["type"]?["coding"]?[0];
                    var code = Str(coding?["code"]);
                    if (code == null) continue;
                    var name = Str(b["type"]?["text"]) ?? Str(coding?["display"]);
                    var conds = Overlay(covConds, Conditions(b["extension"] as JsonArray));
                    var reqs = covDocs.Concat(Requirements(b["extension"] as JsonArray, titles, explicitStage)).ToList();
                    if (byPair.TryGetValue((catCode, code), out var taken))
                    {
                        foreach (var (k, v) in conds) taken.Conditions.TryAdd(k, v);
                        foreach (var r in reqs.Where(r => !taken.SupportingInfo.Any(t => t.Code == r.Code && t.Form == r.Form))) taken.SupportingInfo.Add(r);
                        taken.CategoryDisplay ??= catDisplay;
                        continue;
                    }
                    if (!covers.Add((catCode, code, name))) continue;
                    var row = new NhcxPlanBenefit
                    {
                        CategoryCode = catCode, CategoryDisplay = catDisplay, Code = code, Display = name,
                        Requirement = Str(b["requirement"]), Conditions = conds, SupportingInfo = reqs,
                    };
                    row.CostType = row.Requirement;
                    var limits = (b["limit"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                    var own = limits.FirstOrDefault(l => Str(l["code"]?["coding"]?[0]?["code"]) is null || Str(l["code"]?["coding"]?[0]?["code"]) == code);
                    if (own != null) { row.Rate = Num(own["value"]?["value"]); row.Currency = Str(own["value"]?["unit"]) ?? Str(own["value"]?["code"]); }
                    foreach (var l in limits.Where(l => !ReferenceEquals(l, own)))
                        row.Extras.Add(new NhcxExtra
                        {
                            Type = "Limit", Code = Str(l["code"]?["coding"]?[0]?["code"]), Label = Str(l["code"]?["coding"]?[0]?["display"]) ?? Str(l["code"]?["text"]),
                            Rate = Num(l["value"]?["value"]), Currency = Str(l["value"]?["unit"]) ?? Str(l["value"]?["code"]),
                        });
                    row.Kind = implantCodes.Contains(code) ? "Implant" : Str(b["id"]) != null ? "Procedure" : "Benefit";
                    read.Benefits.Add(row);
                }
            }

            read.PolicyDocuments = policyDocs;
            // a form's stage: the payer's word on a requirement naming it, else its useContext, else its title, else pre
            foreach (var f in forms)
                f.Stage = explicitStage.TryGetValue(f.Url, out var s) ? s : f.Stage;
            read.Forms = forms;
            return read;
        }

        private static void AddPolicyDoc(List<NhcxRequirement> docs, NhcxRequirement r)
        {
            if (r.Form != null ? docs.Any(d => d.Form == r.Form) : docs.Any(d => d.Form == null && d.Code == r.Code && d.Category == r.Category)) return;
            docs.Add(r);
        }

        private static Dictionary<string, string> Overlay(Dictionary<string, string> under, Dictionary<string, string> over)
        {
            var d = new Dictionary<string, string>(under, StringComparer.Ordinal);
            foreach (var (k, v) in over) d[k] = v;
            return d;
        }

        private static JsonObject PlanDetails(JsonObject ip)
        {
            var d = new JsonObject();
            if (Str(ip["status"]) is { } status) d["status"] = status;
            if (ip["period"] is JsonObject period) d["period"] = period.DeepClone();
            if (ip["alias"] is JsonArray alias) d["alias"] = alias.DeepClone();
            if (Str(ip["ownedBy"]?["display"]) is { } owner) d["ownedBy"] = owner;
            if (Str(ip["administeredBy"]?["display"]) is { } admin) d["administeredBy"] = admin;
            var plans = new JsonArray();
            foreach (var p in (ip["plan"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                plans.Add(new JsonObject
                {
                    ["identifier"] = Str((p["identifier"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["value"]),
                    ["type"] = Str(p["type"]?["coding"]?[0]?["display"]) ?? Str(p["type"]?["text"]),
                    ["generalCost"] = (p["generalCost"] as JsonArray)?.DeepClone(),
                });
            if (plans.Count > 0) d["plans"] = plans;
            var exclusions = new JsonArray();
            foreach (var ext in (ip["extension"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(e => Norm(Str(e["url"])).Contains("claimexclusion")))
            {
                var o = new JsonObject();
                var items = new JsonArray();
                foreach (var c in (ext["extension"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var tail = Tail(Str(c["url"])).ToLowerInvariant();
                    if (tail == "category")
                    {
                        o["code"] = Str(c["valueCodeableConcept"]?["coding"]?[0]?["code"]);
                        o["display"] = Str(c["valueCodeableConcept"]?["coding"]?[0]?["display"]);
                    }
                    else if (tail == "statement") o["statement"] = Value(c);
                    else if (tail == "item") items.Add(Value(c));
                }
                if (items.Count > 0) o["items"] = items;
                exclusions.Add(o);
            }
            if (exclusions.Count > 0) d["exclusions"] = exclusions;
            return d;
        }

        private static string Norm(string? url) => (url ?? string.Empty).Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant();

        private static string Tail(string? url)
        {
            var u = (url ?? string.Empty).TrimEnd('/');
            var i = u.LastIndexOf('/');
            return i >= 0 ? u[(i + 1)..] : u;
        }

        /// <summary>The value of an extension, whichever value[x] it uses; a CodeableConcept or Coding gives its display, else code.</summary>
        private static string? Value(JsonObject ext)
        {
            foreach (var (k, v) in ext)
            {
                if (!k.StartsWith("value", StringComparison.Ordinal) || v == null) continue;
                switch (k)
                {
                    case "valueCodeableConcept":
                        return Str(v["coding"]?[0]?["display"]) ?? Str(v["coding"]?[0]?["code"]) ?? Str(v["text"]);
                    case "valueCoding":
                        return Str(v["display"]) ?? Str(v["code"]);
                    case "valueReference":
                        return Str(v["reference"]) ?? Str(v["display"]);
                    case "valueQuantity":
                    case "valueMoney":
                        return Str(v["value"]);
                    default:
                        return Str(v);
                }
            }
            return null;
        }

        /// <summary>Claim-Condition extensions as name to value (a child's url tail names it; code/type/condition + value pairs).</summary>
        private static Dictionary<string, string> Conditions(JsonArray? extensions)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var ext in (extensions ?? new JsonArray()).OfType<JsonObject>().Where(e => Norm(Str(e["url"])).Contains("claimcondition")))
            {
                var children = (ext["extension"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                if (children.Count == 0)
                {
                    var v = Value(ext);
                    if (v != null) d[Tail(Str(ext["url"]))] = v;
                    continue;
                }
                var named = children.FirstOrDefault(c => Tail(Str(c["url"])).ToLowerInvariant() is "code" or "type" or "condition");
                var valued = children.FirstOrDefault(c => Tail(Str(c["url"])).ToLowerInvariant() == "value");
                if (named != null && valued != null)
                {
                    var key = Value(named);
                    if (key != null) d[key] = Value(valued) ?? string.Empty;
                    continue;
                }
                foreach (var c in children)
                {
                    var v = Value(c);
                    if (v != null) d[Tail(Str(c["url"]))] = v;
                }
            }
            return d;
        }

        /// <summary>
        /// Claim-SupportingInfoRequirement extensions as requirements. When any child has children of its own each such child is
        /// one requirement (PMJAY's nesting) and flat children are ignored; otherwise the extension is one. No code and no form:
        /// dropped. A requirement whose stage the url or the payer's word gave is remembered against its form url.
        /// </summary>
        private static List<NhcxRequirement> Requirements(JsonArray? extensions, IReadOnlyDictionary<string, string?> titles,
            IDictionary<string, string> explicitStage)
        {
            var list = new List<NhcxRequirement>();
            foreach (var ext in (extensions ?? new JsonArray()).OfType<JsonObject>().Where(e => Norm(Str(e["url"])).Contains("claimsupportinginforequirement")))
            {
                var children = (ext["extension"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
                var nested = children.Where(c => c["extension"] is JsonArray { Count: > 0 }).ToList();
                var parts = nested.Count > 0
                    ? nested.Select(c => (Url: Str(c["url"]), Children: (c["extension"] as JsonArray)!.OfType<JsonObject>().ToList()))
                    : new[] { (Url: Str(ext["url"]), Children: children) };
                foreach (var (url, kids) in parts)
                {
                    var r = new NhcxRequirement();
                    string? word = null;
                    foreach (var c in kids)
                    {
                        var tail = Tail(Str(c["url"])).ToLowerInvariant();
                        switch (tail)
                        {
                            case "category":
                            case "supportinfocategory":
                                r.Category = Str(c["valueCodeableConcept"]?["coding"]?[0]?["code"]) ?? Str(c["valueCoding"]?["code"]);
                                r.CategoryDisplay = Str(c["valueCodeableConcept"]?["coding"]?[0]?["display"]) ?? Str(c["valueCoding"]?["display"]);
                                break;
                            case "code":
                            case "supportinfocode":
                                r.Code = Str(c["valueCodeableConcept"]?["coding"]?[0]?["code"]) ?? Str(c["valueCoding"]?["code"]) ?? Str(c["valueString"]);
                                r.Display = Str(c["valueCodeableConcept"]?["coding"]?[0]?["display"]) ?? Str(c["valueCoding"]?["display"])
                                            ?? Str(c["valueCodeableConcept"]?["text"]);
                                break;
                            case "documentationurl":
                                r.Form = Str(c["valueUrl"]) ?? Str(c["valueUri"]) ?? Str(c["valueString"]) ?? Str(c["valueCanonical"])
                                         ?? Str(c["valueReference"]?["reference"]);
                                break;
                            case "stage":
                            case "type":
                            case "usecontext":
                                word = Value(c);
                                break;
                        }
                    }
                    if (r.Code == null && r.Form == null) continue;
                    var given = StageOfUrl(url) ?? StageOfWord(word);
                    string? title = null;
                    if (r.Form != null) titles.TryGetValue(r.Form, out title);
                    r.Stage = given ?? StageOfWording(r.Display, title) ?? "pre";
                    if (given != null && r.Form != null && !explicitStage.ContainsKey(r.Form)) explicitStage[r.Form] = given;
                    list.Add(r);
                }
            }
            return list;
        }

        /// <summary>F6: every Questionnaire once per url (the first wins), items flattened depth first.</summary>
        private static List<NhcxPlanForm> ReadForms(IEnumerable<JsonObject> resources)
        {
            var forms = new List<NhcxPlanForm>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var q in resources.Where(r => Str(r["resourceType"]) == "Questionnaire"))
            {
                var url = Str(q["url"]);
                if (url == null || !seen.Add(url)) continue;
                var segments = url.TrimEnd('/').Split('/');
                var title = Str(q["title"]) ?? Str(q["name"]) ?? url;
                string? context = null;
                foreach (var uc in (q["useContext"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    context ??= Str(uc["valueCodeableConcept"]?["coding"]?[0]?["code"]) ?? Str(uc["valueCodeableConcept"]?["text"]) ?? Str(uc["code"]?["code"]);
                var f = new NhcxPlanForm
                {
                    Url = url,
                    FormId = Str(q["id"]),
                    Title = title,
                    Kind = segments.Length >= 2 ? segments[^2] : null,
                    Stage = StageOfWord(context) ?? StageOfWording(title) ?? "pre",
                };
                Flatten(q["item"] as JsonArray, 0, f.Items);
                forms.Add(f);
            }
            return forms;
        }

        private static void Flatten(JsonArray? items, int depth, List<NhcxFormItem> into)
        {
            foreach (var i in (items ?? new JsonArray()).OfType<JsonObject>())
            {
                var item = new NhcxFormItem
                {
                    LinkId = Str(i["linkId"]),
                    Type = Str(i["type"]),
                    Text = Str(i["prefix"]) ?? Str(i["text"]) ?? string.Empty,
                    Required = i["required"] is JsonValue req && req.TryGetValue<bool>(out var r) && r,
                    Depth = depth,
                };
                foreach (var o in (i["answerOption"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var text = Str(o["valueString"]) ?? Str(o["valueCoding"]?["display"]) ?? Str(o["valueCoding"]?["code"]) ?? Str(o["valueInteger"]);
                    if (text == null) continue;
                    text = text.Trim();
                    item.Options.Add(text);
                    if (item.Initial == null && o["initialSelected"] is JsonValue sel && sel.TryGetValue<bool>(out var s) && s) item.Initial = text;
                }
                into.Add(item);
                Flatten(i["item"] as JsonArray, depth + 1, into);
            }
        }

        // ================= C3 ruling (F3 auth-requirements, D14, D15) =================

        private static readonly Regex FullUrlLine = new(@"fullUrl\s*:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TypeLine = new(@"(?:^|\n)\s*Type\s*:\s*([^\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ProcedureLine = new(@"Procedure\s*Code\s*:\s*([^\s\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The payer's ruling: the LAST CoverageEligibilityResponse of the bundle, read before any write.</summary>
        public static NhcxRuling ReadRuling(JsonObject bundle)
        {
            var response = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(e => e["resource"] as JsonObject).LastOrDefault(r => r != null && Str(r["resourceType"]) == "CoverageEligibilityResponse")
                ?? throw new NhcxRejectedException("The payer reply carries no CoverageEligibilityResponse.");
            var ruling = new NhcxRuling { Outcome = Str(response["outcome"]), Disposition = Str(response["disposition"]) };
            var ins = (response["insurance"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            bool? inforce = ins?["inforce"] is JsonValue f && f.TryGetValue<bool>(out var b) ? b : null;
            ruling.Inforce = ruling.Outcome == "error" ? false : inforce ?? (Str(response["status"]) == "active" ? true : null);

            var seen = new HashSet<(string, string?, string?)>();
            foreach (var item in (ins?["item"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var coding = item["productOrService"]?["coding"]?[0];
                var code = Str(coding?["code"]) ?? string.Empty;
                var benefit = (item["benefit"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
                ruling.Items.Add(new NhcxRulingItem(code, Str(coding?["display"]) ?? Str(item["productOrService"]?["text"]),
                    Str(item["category"]?["coding"]?[0]?["code"]), Bool(item["authorizationRequired"]), Bool(item["excluded"]),
                    Str(benefit?["type"]?["coding"]?[0]?["code"]), Num(benefit?["allowedMoney"]?["value"])));

                foreach (var s in (item["authorizationSupporting"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var text = Str(s["text"]) ?? string.Empty;
                    var form = FullUrlLine.Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : null;
                    var kind = form != null ? "form" : "document";
                    var sc = s["coding"]?[0];
                    var sCode = Str(sc?["code"]);
                    var sDisplay = Str(sc?["display"]);
                    var word = TypeLine.Match(text) is { Success: true } t ? t.Groups[1].Value.Trim() : null;
                    var stage = StageOfWord(word) ?? StageOfWording(sDisplay) ?? "pre";
                    var forCode = ProcedureLine.Match(text) is { Success: true } p ? p.Groups[1].Value.Trim() : code;
                    if (!seen.Add((kind, sCode, form))) continue;
                    ruling.Requirements.Add(new NhcxRulingRequirement(kind, sCode, sDisplay, form, stage,
                        string.IsNullOrEmpty(forCode) ? null : forCode, stage == "pre"));
                }
            }
            return ruling;
        }

        private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        public static decimal? Num(JsonNode? n)
        {
            if (n is not JsonValue v) return null;
            if (v.TryGetValue<decimal>(out var d)) return d;
            if (v.TryGetValue<double>(out var x)) return (decimal)x;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var p)) return p;
            return null;
        }
    }
}
