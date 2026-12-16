using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>What a payer's message on communication/request says (F11, or a bare Communication).</summary>
    public sealed class NhcxPayerMessage
    {
        public JsonObject? Request { get; set; }
        public string? RequestFullUrl { get; set; }
        public JsonObject? Task { get; set; }
        public JsonObject? Note { get; set; }
        public List<string> References { get; } = new();
        public List<string> Questions { get; } = new();
        public string? Reason { get; set; }
        public string? Intent { get; set; }
        public string? Id { get; set; }
        /// <summary>The first reference without a "/": the payer's own claim number first.</summary>
        public string? ClaimRef => References.FirstOrDefault(r => !r.Contains('/') && !r.StartsWith("urn:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>One line the reply notes, by the queried leg's item sequence.</summary>
    public sealed record NhcxLineNote(int Sequence, string? Code, string? Display, string Note);

    /// <summary>A file riding on the reply.</summary>
    public sealed record NhcxReplyFile(string ContentType, string Title, DateTimeOffset Created, byte[] Data, string? Code);

    public static partial class NhcxFhir
    {
        public const string ReasonSystem = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-reason-code";

        public static readonly IReadOnlyDictionary<string, string> ReasonWords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tatquery"] = "Turnaround time query", ["grievance"] = "Grievance", ["walletupdate"] = "Wallet or benefit update",
            ["policychange"] = "Policy change", ["additionalinfo"] = "Additional information request",
            ["claimarbitration"] = "Claim arbitration intimation", ["questionnaire"] = "Questionnaire", ["query"] = "Query",
        };

        // ================= reading =================

        /// <summary>C9 / F11: the request (or note), its Task, the references naming the case, the questions and the reason.</summary>
        public static NhcxPayerMessage ReadPayerMessage(JsonObject bundle)
        {
            var m = new NhcxPayerMessage();
            var entries = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            foreach (var e in entries)
            {
                if (e["resource"] is not JsonObject r) continue;
                switch (Str(r["resourceType"]))
                {
                    case "CommunicationRequest" when m.Request == null: m.Request = r; m.RequestFullUrl = Str(e["fullUrl"]); break;
                    case "Task" when m.Task == null: m.Task = r; break;
                    case "Communication" when m.Note == null: m.Note = r; break;
                }
            }
            var source = m.Request ?? m.Note;
            if (source == null) return m;
            m.Id = Str(source["id"]);
            // the payer's own number (identifier) first, then what the message points at
            var fields = m.Request != null ? new[] { "identifier", "about", "basedOn" } : new[] { "identifier", "about", "basedOn", "inResponseTo", "partOf" };
            var byUrl = entries.Where(e => Str(e["fullUrl"]) != null).GroupBy(e => Str(e["fullUrl"])!).ToDictionary(g => g.Key, g => g.First());
            var pointed = new List<JsonObject>();
            foreach (var f in fields)
                foreach (var item in Items(source[f]))
                {
                    foreach (var name in Names(item))
                        if (!m.References.Contains(name)) m.References.Add(name);
                    if (Str(item["reference"]) is { } r && byUrl.TryGetValue(r, out var target) && Str(target["resource"]?["resourceType"]) == "Claim")
                        pointed.Add((JsonObject)target["resource"]!);
                }
            // a Claim the message points at inside the bundle names the case by its identifiers
            foreach (var claim in pointed)
                foreach (var id in Items(claim["identifier"]))
                    if (Str(id["value"]) is { } v && !m.References.Contains(v)) m.References.Add(v);

            if (m.Request != null)
            {
                Add(m.Questions, Items(m.Request["payload"]).Select(p => Str(p["contentString"])));
                if (m.Questions.Count == 0) Add(m.Questions, Items(m.Request["reasonCode"]).Select(c => Str(c["text"])));
                if (m.Questions.Count == 0) Add(m.Questions, new[] { Str(m.Task?["description"]) });
            }
            else
            {
                foreach (var p in Items(m.Note!["payload"]))
                {
                    if (Str(p["contentString"]) is { } text) Add(m.Questions, new[] { text });
                    else if (p["contentAttachment"] is JsonObject a)
                    {
                        var what = Str(a["title"]) ?? Str(a["contentType"]);
                        Add(m.Questions, new[] { what == null ? "Attachment" : "Attachment: " + what });
                    }
                }
                Add(m.Questions, Items(m.Note["note"]).Select(n => Str(n["text"])));
            }
            m.Reason = ReasonOf(m.Task?["reasonCode"]) ?? (m.Note != null ? ReasonOf(m.Note["reasonCode"]) : null);
            m.Intent = Str(m.Task?["intent"])?.Trim().ToLowerInvariant();
            return m;
        }

        /// <summary>C9 classification: a resubmit payer's request is a query unless it is a proposal; otherwise intent, then reason.</summary>
        public static string Classify(string? queryMode, string? reason, string? intent)
        {
            if (string.Equals(queryMode, "resubmit", StringComparison.OrdinalIgnoreCase)) return intent == "proposal" ? "notification" : "query";
            if (intent == "proposal") return "notification";
            if (intent == "order") return "query";
            return reason is null or "" or "additionalinfo" or "questionnaire" or "query" ? "query" : "notification";
        }

        private static string? ReasonOf(JsonNode? node)
        {
            var c = node is JsonArray a ? a.FirstOrDefault() as JsonObject : node as JsonObject;
            var raw = Str(c?["coding"]?[0]?["code"]) ?? Str(c?["text"]);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var lower = raw.Trim().ToLowerInvariant();
            return lower == "claimarbitartion" ? "claimarbitration" : lower;
        }

        private static IEnumerable<JsonObject> Items(JsonNode? n) => n switch
        {
            JsonArray a => a.OfType<JsonObject>(),
            JsonObject o => new[] { o },
            _ => Array.Empty<JsonObject>(),
        };

        private static IEnumerable<string> Names(JsonObject item)
        {
            var reference = Str(item["reference"]);
            if (reference != null)
            {
                yield return reference;
                if (reference.Contains('/')) yield return reference[(reference.LastIndexOf('/') + 1)..];
            }
            if (Str(item["display"]) is { } d) yield return d;
            if (Str(item["identifier"]?["value"]) is { } iv) yield return iv;
            if (reference == null && Str(item["value"]) is { } v) yield return v;
        }

        private static void Add(List<string> into, IEnumerable<string?> values)
        {
            foreach (var v in values)
                if (!string.IsNullOrWhiteSpace(v) && !into.Contains(v.Trim())) into.Add(v.Trim());
        }

        // ================= the reply (generic) =================

        /// <summary>
        /// F12 generic reply: a Task (deliver, completed), the Communication with the text, files and line notes, the payer's
        /// CommunicationRequest echoed, then the case as the payer already holds it, lifted from the queried leg's sent bundle
        /// with every entry those resources reference, so no reference dangles.
        /// </summary>
        public static JsonObject GenericReply(NhcxPayerMessage asked, JsonObject? storedRequest, JsonObject? legBundle, string claimNo, string? claimRef,
            int queryId, string payerSystem, string? reasonCode, string? text, IReadOnlyList<NhcxReplyFile> files, IReadOnlyList<NhcxLineNote> notes,
            NhcxFacilityRef facility, NhcxPayerRef payer, string stage, DateTimeOffset now)
        {
            var entries = new JsonArray();
            var taskUrl = "urn:uuid:" + Guid.NewGuid();
            var commUrl = "urn:uuid:" + Guid.NewGuid();

            // the payer's CommunicationRequest, as it arrived
            var requestEntry = (storedRequest?["entry"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(e => Str(e["resource"]?["resourceType"]) == "CommunicationRequest");
            var reqId = Str(requestEntry?["resource"]?["id"]) ?? asked.Id ?? Guid.NewGuid().ToString();
            var reqUrl = Str(requestEntry?["fullUrl"]) ?? "urn:uuid:" + reqId;
            var request = requestEntry?["resource"]?.DeepClone() as JsonObject
                          ?? new JsonObject { ["resourceType"] = "CommunicationRequest", ["id"] = reqId, ["status"] = "active" };

            // the case: the leg's sent bundle, else built
            var caseEntries = CaseEntries(legBundle, storedRequest, request, claimNo, facility, payer, stage, now, out var claimUrl, out var providerUrl, out var payerUrl);

            var task = new JsonObject
            {
                ["resourceType"] = "Task", ["id"] = taskUrl[9..], ["meta"] = Profile("Task"), ["status"] = "completed", ["intent"] = "order",
                ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-task-codes", ["code"] = "deliver" }) },
                ["authoredOn"] = Instant(now),
                ["requester"] = new JsonObject { ["reference"] = providerUrl, ["display"] = "Organization" },
                ["owner"] = new JsonObject { ["reference"] = payerUrl, ["display"] = "Organization" },
                ["input"] = new JsonArray(new JsonObject
                {
                    ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskinputtype", ["code"] = "include" }) },
                    ["valueReference"] = new JsonObject { ["reference"] = commUrl, ["display"] = "Communication" },
                }),
            };
            if (asked.Task?["reasonCode"] is { } rc) task["reasonCode"] = rc.DeepClone();
            else if (!string.IsNullOrWhiteSpace(reasonCode)) task["reasonCode"] = ReasonConcept(reasonCode!);

            var identifiers = new JsonArray();
            foreach (var i in Items(request["identifier"]).Where(i => Str(i["value"]) != null)) identifiers.Add(i.DeepClone());
            if (identifiers.Count == 0) identifiers.Add(new JsonObject { ["system"] = payerSystem.TrimEnd('/') + "/communication", ["value"] = $"{claimNo}-Q{queryId}" });

            var payload = new JsonArray();
            if (!string.IsNullOrWhiteSpace(text)) payload.Add(new JsonObject { ["contentString"] = text!.Trim() });
            foreach (var f in files) payload.Add(AttachmentPayload(f, payerSystem));
            var procedures = NoteProcedures(notes, claimRef ?? claimNo, out var noteRefs);
            foreach (var r in noteRefs) payload.Add(r);

            var communication = new JsonObject
            {
                ["resourceType"] = "Communication", ["id"] = commUrl[9..], ["meta"] = Profile("Communication"), ["identifier"] = identifiers,
                ["basedOn"] = new JsonArray(new JsonObject { ["reference"] = reqUrl, ["display"] = "CommunicationRequest" }),
                ["about"] = new JsonArray(new JsonObject { ["reference"] = claimUrl, ["display"] = $"Claim {claimRef ?? claimNo}" }),
                ["status"] = "completed",
                ["category"] = new JsonArray(new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/communication-category", ["code"] = "notification" }) }),
                ["priority"] = "routine",
                ["recipient"] = new JsonArray(new JsonObject { ["reference"] = payerUrl, ["display"] = "Organization" }),
                ["sender"] = new JsonObject { ["reference"] = providerUrl, ["display"] = "Organization" },
                ["payload"] = payload,
            };

            entries.Add(new JsonObject { ["fullUrl"] = taskUrl, ["resource"] = task });
            entries.Add(new JsonObject { ["fullUrl"] = commUrl, ["resource"] = communication });
            entries.Add(new JsonObject { ["fullUrl"] = reqUrl, ["resource"] = request });
            var placed = new HashSet<string> { taskUrl, commUrl, reqUrl };
            foreach (var e in caseEntries) if (placed.Add(Str(e["fullUrl"]) ?? Guid.NewGuid().ToString())) entries.Add(e);
            // whatever the echoed request references, lifted (with what that references) from the payer's own bundle
            var theirs = (storedRequest?["entry"] as JsonArray)?.OfType<JsonObject>().Where(e => Str(e["fullUrl"]) != null)
                .GroupBy(e => Str(e["fullUrl"])!).ToDictionary(g => g.Key, g => g.First()) ?? new();
            var walk = new Queue<string>(References(request));
            while (walk.Count > 0)
            {
                var url = walk.Dequeue();
                if (placed.Contains(url) || !theirs.TryGetValue(url, out var e)) continue;
                placed.Add(url);
                entries.Add(e.DeepClone());
                foreach (var next in References(e["resource"])) walk.Enqueue(next);
            }
            foreach (var p in procedures) entries.Add(p);
            return new JsonObject
            {
                ["resourceType"] = "Bundle", ["id"] = Guid.NewGuid().ToString(),
                ["meta"] = new JsonObject { ["lastUpdated"] = Instant(now), ["profile"] = new JsonArray(Sd + "TaskBundle") },
                ["identifier"] = new JsonObject { ["system"] = payerSystem, ["value"] = $"{claimNo}-Q{queryId}" },
                ["type"] = "collection", ["timestamp"] = Instant(now), ["entry"] = entries,
            };
        }

        /// <summary>
        /// The case entries for a reply: Claim, Patient, the two Organizations, every Practitioner, Coverage and everything they
        /// (and the echoed request) reference, deep-copied from the leg's sent bundle; else a stub built from the case.
        /// </summary>
        private static List<JsonObject> CaseEntries(JsonObject? legBundle, JsonObject? storedRequest, JsonObject request, string claimNo,
            NhcxFacilityRef facility, NhcxPayerRef payer, string stage, DateTimeOffset now, out string claimUrl, out string providerUrl, out string payerUrl)
        {
            var leg = (legBundle?["entry"] as JsonArray)?.OfType<JsonObject>().Where(e => e["resource"] is JsonObject).ToList() ?? new();
            var claim = leg.FirstOrDefault(e => Str(e["resource"]!["resourceType"]) == "Claim");
            if (claim == null)
            {
                claimUrl = $"{Base}/{(stage == "claim" ? "claim" : "preauth")}/request";
                providerUrl = Base + "/provider";
                payerUrl = Base + "/payer";
                var stub = new JsonObject
                {
                    ["resourceType"] = "Claim", ["id"] = claimNo, ["meta"] = Profile("Claim"), ["status"] = "active",
                    ["use"] = stage == "claim" ? "claim" : "preauthorization", ["created"] = Instant(now),
                    ["identifier"] = new JsonArray(new JsonObject { ["system"] = Base + "/claim", ["value"] = claimNo }),
                    ["provider"] = new JsonObject { ["reference"] = providerUrl }, ["insurer"] = new JsonObject { ["reference"] = payerUrl },
                };
                return new List<JsonObject>
                {
                    new() { ["fullUrl"] = claimUrl, ["resource"] = stub },
                    new() { ["fullUrl"] = providerUrl, ["resource"] = Provider(facility) },
                    new() { ["fullUrl"] = payerUrl, ["resource"] = Payer(payer) },
                };
            }
            claimUrl = Str(claim["fullUrl"])!;
            var orgs = leg.Where(e => Str(e["resource"]!["resourceType"]) == "Organization").ToList();
            var prov = orgs.FirstOrDefault(o => (o["resource"]!["type"] as JsonArray)?.ToJsonString().Contains("\"prov\"") == true)
                       ?? orgs.FirstOrDefault(o => Str(o["fullUrl"]) == Base + "/provider") ?? orgs.FirstOrDefault();
            var pay = orgs.FirstOrDefault(o => o != prov);
            providerUrl = Str(prov?["fullUrl"]) ?? Base + "/provider";
            payerUrl = Str(pay?["fullUrl"]) ?? Base + "/payer";

            var wanted = new[] { "Claim", "Patient", "Practitioner", "Coverage" };
            var picked = new List<JsonObject>();
            var byUrl = leg.Where(e => Str(e["fullUrl"]) != null).GroupBy(e => Str(e["fullUrl"])!).ToDictionary(g => g.Key, g => g.First());
            var queue = new Queue<JsonObject>(leg.Where(e => wanted.Contains(Str(e["resource"]!["resourceType"]))));
            if (prov != null) queue.Enqueue(prov);
            if (pay != null) queue.Enqueue(pay);
            var seen = new HashSet<string>();
            foreach (var r in References(request)) if (byUrl.TryGetValue(r, out var target)) queue.Enqueue(target);
            while (queue.Count > 0)
            {
                var e = queue.Dequeue();
                var url = Str(e["fullUrl"]) ?? Guid.NewGuid().ToString();
                if (!seen.Add(url)) continue;
                picked.Add((JsonObject)e.DeepClone());
                foreach (var r in References(e["resource"])) if (byUrl.TryGetValue(r, out var next)) queue.Enqueue(next);
            }
            return picked;
        }

        /// <summary>Every "reference" value anywhere inside a node.</summary>
        private static IEnumerable<string> References(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (k, v) in o)
                    {
                        if (k == "reference" && Str(v) is { } r) yield return r;
                        else foreach (var x in References(v)) yield return x;
                    }
                    break;
                case JsonArray a:
                    foreach (var item in a) foreach (var x in References(item)) yield return x;
                    break;
            }
        }

        private static JsonObject AttachmentPayload(NhcxReplyFile f, string payerSystem)
        {
            var p = new JsonObject
            {
                ["contentAttachment"] = new JsonObject
                {
                    ["contentType"] = f.ContentType, ["title"] = f.Title, ["creation"] = Instant(f.Created), ["data"] = Convert.ToBase64String(f.Data),
                },
            };
            if (!string.IsNullOrWhiteSpace(f.Code))
                p["extension"] = new JsonArray(new JsonObject { ["url"] = payerSystem.TrimEnd('/') + "/StructureDefinition/document-type", ["valueString"] = f.Code });
            return p;
        }

        /// <summary>QRY-06: one Procedure per line note, with the item's serial number (SNO) and the note.</summary>
        private static List<JsonObject> NoteProcedures(IReadOnlyList<NhcxLineNote> notes, string claimNo, out List<JsonObject> payloadRefs)
        {
            var list = new List<JsonObject>();
            payloadRefs = new List<JsonObject>();
            foreach (var n in notes)
            {
                var id = Guid.NewGuid().ToString();
                var code = new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-procedure-code" };
                if (!string.IsNullOrWhiteSpace(n.Code)) code["code"] = n.Code;
                if (!string.IsNullOrWhiteSpace(n.Display)) code["display"] = n.Display;
                list.Add(new JsonObject
                {
                    ["fullUrl"] = "urn:uuid:" + id,
                    ["resource"] = new JsonObject
                    {
                        ["resourceType"] = "Procedure", ["id"] = id,
                        ["identifier"] = new JsonArray(new JsonObject
                        {
                            ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/v2-0203", ["code"] = "SNO", ["display"] = "Serial Number" }) },
                            ["value"] = n.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        }),
                        ["status"] = "completed",
                        ["code"] = new JsonObject { ["coding"] = new JsonArray(code) },
                        ["subject"] = new JsonObject { ["display"] = $"Claim {claimNo}" },
                        ["note"] = new JsonArray(new JsonObject { ["text"] = n.Note }),
                    },
                });
                payloadRefs.Add(new JsonObject { ["contentReference"] = new JsonObject { ["reference"] = "urn:uuid:" + id, ["display"] = $"Item {n.Sequence}" } });
            }
            return list;
        }

        private static JsonObject ReasonConcept(string code) => new()
        {
            ["coding"] = new JsonArray(new JsonObject
            {
                ["system"] = ReasonSystem, ["code"] = code,
                ["display"] = ReasonWords.TryGetValue(code, out var w) ? w : code,
            }),
        };

        // ================= the reply (PMJAY) =================

        /// <summary>F12 PMJAY reply: PMJAY's CommunicationOnRequestDocument, Organizations first, no case resources echoed.</summary>
        public static JsonObject PmjayReply(NhcxPayerMessage asked, JsonObject? storedRequest, string claimNo, string? payerClaimNo, string payerSystem,
            string? text, IReadOnlyList<NhcxReplyFile> files, IReadOnlyList<NhcxLineNote> notes, NhcxFacilityRef facility, NhcxPayerRef payer,
            string stage, DateTimeOffset now)
        {
            var stored = (storedRequest?["entry"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new();
            var storedOrgs = stored.Where(e => Str(e["resource"]?["resourceType"]) == "Organization").ToList();
            JsonObject? StoredOrg(string word) => storedOrgs.FirstOrDefault(o => (Str(o["fullUrl"]) ?? string.Empty).Contains("/" + word + "/", StringComparison.OrdinalIgnoreCase));
            JsonObject Trim(JsonObject e)
            {
                var r = (JsonObject)e["resource"]!;
                var t = new JsonObject { ["resourceType"] = "Organization" };
                if (r["id"] != null) t["id"] = r["id"]!.DeepClone();
                foreach (var k in new[] { "identifier", "active", "type" }) if (r[k] != null) t[k] = r[k]!.DeepClone();
                return new JsonObject { ["fullUrl"] = Str(e["fullUrl"]), ["resource"] = t };
            }
            var payerEntry = StoredOrg("payer") is { } sp ? Trim(sp) : new JsonObject { ["fullUrl"] = Base + "/payer", ["resource"] = Payer(payer) };
            var provEntry = StoredOrg("provider") is { } sv ? Trim(sv) : new JsonObject { ["fullUrl"] = Base + "/provider", ["resource"] = Provider(facility) };
            var payerUrl = Str(payerEntry["fullUrl"])!;
            var provUrl = Str(provEntry["fullUrl"])!;
            var number = payerClaimNo ?? claimNo;
            var reqUrl = asked.RequestFullUrl ?? $"https://payer.nha.gov.in/communication/v1/communication/request/{number}";

            var taskUrl = "urn:uuid:" + Guid.NewGuid();
            var commUrl = "urn:uuid:" + Guid.NewGuid();
            var payload = new JsonArray();
            foreach (var f in files) payload.Add(AttachmentPayload(f, payerSystem));
            var procedures = NoteProcedures(notes, number, out var noteRefs);
            foreach (var r in noteRefs) payload.Add(r);
            if (!string.IsNullOrWhiteSpace(text)) payload.Add(new JsonObject { ["contentString"] = text!.Trim() });

            var task = new JsonObject
            {
                ["resourceType"] = "Task", ["id"] = taskUrl[9..], ["status"] = "completed", ["intent"] = "order",
                ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://www.nrces.in/ndhm/fhir/r4/ValueSet-ndhm-task-codes.html", ["code"] = "deliver" }) },
                ["description"] = string.IsNullOrWhiteSpace(text) ? "Documents" : text!.Trim(),
                ["authoredOn"] = Instant(now),
                ["requester"] = new JsonObject { ["reference"] = provUrl }, ["owner"] = new JsonObject { ["reference"] = payerUrl },
                ["input"] = new JsonArray(new JsonObject
                {
                    ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskinputtype", ["code"] = "include" }) },
                    ["valueReference"] = new JsonObject { ["reference"] = commUrl },
                }),
            };
            var communication = new JsonObject
            {
                ["resourceType"] = "Communication", ["id"] = commUrl[9..],
                ["identifier"] = new JsonArray(new JsonObject
                {
                    ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://nrces.in/ndhm/fhir/r4/CodeSystem/ndhm-identifier-type-code", ["code"] = "CLN" }) },
                    ["system"] = stage == "claim" ? "https://hcx.pmjay.gov.in/v1/claim" : "https://hcx.pmjay.gov.in/v1/preauthorization",
                    ["value"] = number,
                }),
                ["basedOn"] = new JsonArray(new JsonObject { ["reference"] = reqUrl }),
                ["status"] = "completed",
                ["category"] = new JsonArray(new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "https://hl7.org/fhir/R4/valueset-communication-category.html", ["code"] = "notification" }) }),
                ["priority"] = "routine",
                ["recipient"] = new JsonArray(new JsonObject { ["reference"] = payerUrl }),
                ["sender"] = new JsonObject { ["reference"] = provUrl },
                ["payload"] = payload,
            };
            var entries = new JsonArray(payerEntry, provEntry, new JsonObject { ["fullUrl"] = taskUrl, ["resource"] = task },
                new JsonObject { ["fullUrl"] = commUrl, ["resource"] = communication });
            foreach (var p in procedures) entries.Add(p);
            return new JsonObject
            {
                ["resourceType"] = "Bundle", ["id"] = $"CommunicationOnRequestDocument-{claimNo}",
                ["meta"] = new JsonObject { ["lastUpdated"] = Instant(now) },
                ["identifier"] = new JsonObject { ["system"] = payerSystem, ["value"] = number },
                ["type"] = "collection", ["timestamp"] = Instant(now), ["entry"] = entries,
            };
        }

        // ================= the acknowledgement =================

        /// <summary>
        /// F12 acknowledgement: the request bundle sent back, the payer's Task first with status completed (built when missing),
        /// the Organizations grouped where the first stood with the facility's first, everything else in place.
        /// </summary>
        public static JsonObject Acknowledgement(JsonObject storedRequest, string claimNo, int queryId, string payerSystem, string? reasonCode,
            NhcxFacilityRef facility, NhcxPayerRef payer, DateTimeOffset now)
        {
            var entries = (storedRequest["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .Select(e => (JsonObject)e.DeepClone()).ToList();
            foreach (var e in entries) if (Str(e["fullUrl"]) == null) e["fullUrl"] = "urn:uuid:" + (Str(e["resource"]?["id"]) ?? Guid.NewGuid().ToString());
            string Type(JsonObject e) => Str(e["resource"]?["resourceType"]) ?? string.Empty;

            var orgs = entries.Where(e => Type(e) == "Organization").ToList();
            var firstOrgAt = entries.FindIndex(e => Type(e) == "Organization");
            var taskEntry = entries.FirstOrDefault(e => Type(e) == "Task");
            var request = entries.FirstOrDefault(e => Type(e) == "CommunicationRequest");
            var ownerRefs = new List<string?> { Str(taskEntry?["resource"]?["owner"]?["reference"]) };
            ownerRefs.AddRange(Items(request?["resource"]?["recipient"]).Select(r => Str(r["reference"])));
            var mine = orgs.FirstOrDefault(o => ownerRefs.Contains(Str(o["fullUrl"])))
                       ?? orgs.FirstOrDefault(o => (o["resource"]?["type"] as JsonArray)?.ToJsonString().Contains("\"prov\"") == true);
            var groupedOrgs = new List<JsonObject>();
            if (mine != null) groupedOrgs.Add(mine);
            else groupedOrgs.Add(new JsonObject { ["fullUrl"] = Base + "/provider", ["resource"] = Provider(facility) });
            groupedOrgs.AddRange(orgs.Where(o => o != mine));
            if (orgs.Count == 0) groupedOrgs.Add(new JsonObject { ["fullUrl"] = Base + "/payer", ["resource"] = Payer(payer) });
            var providerUrl = Str(groupedOrgs[0]["fullUrl"])!;
            var payerUrl = Str(groupedOrgs.Skip(1).FirstOrDefault()?["fullUrl"]) ?? Base + "/payer";

            JsonObject task;
            if (taskEntry != null)
            {
                task = taskEntry;
                task["resource"]!["status"] = "completed";
            }
            else
            {
                var id = Guid.NewGuid().ToString();
                var t = new JsonObject
                {
                    ["resourceType"] = "Task", ["id"] = id, ["meta"] = Profile("Task"), ["status"] = "completed", ["intent"] = "proposal",
                    ["code"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskcode", ["code"] = "poll" }) },
                    ["authoredOn"] = Instant(now),
                    ["requester"] = new JsonObject { ["reference"] = payerUrl }, ["owner"] = new JsonObject { ["reference"] = providerUrl },
                };
                if (!string.IsNullOrWhiteSpace(reasonCode)) t["reasonCode"] = ReasonConcept(reasonCode!);
                if (request != null)
                    t["input"] = new JsonArray(new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskinputtype", ["code"] = "include" }) },
                        ["valueReference"] = new JsonObject { ["reference"] = Str(request["fullUrl"]) },
                    });
                task = new JsonObject { ["fullUrl"] = "urn:uuid:" + id, ["resource"] = t };
            }

            var rest = entries.Where(e => e != taskEntry && Type(e) != "Organization").ToList();
            var ordered = new List<JsonObject> { task };
            var orgSlot = firstOrgAt < 0 ? int.MaxValue : entries.Take(firstOrgAt).Count(e => e != taskEntry && Type(e) != "Organization");
            for (var i = 0; i <= rest.Count; i++)
            {
                if (i == Math.Min(orgSlot, rest.Count)) ordered.AddRange(groupedOrgs);
                if (i < rest.Count) ordered.Add(rest[i]);
            }
            var arr = new JsonArray();
            foreach (var e in ordered) arr.Add(e);
            return new JsonObject
            {
                ["resourceType"] = "Bundle", ["id"] = Guid.NewGuid().ToString(),
                ["meta"] = new JsonObject { ["lastUpdated"] = Instant(now), ["profile"] = new JsonArray(Sd + "TaskBundle") },
                ["identifier"] = storedRequest["identifier"]?.DeepClone() ?? new JsonObject { ["system"] = payerSystem, ["value"] = $"{claimNo}-N{queryId}" },
                ["type"] = "collection", ["timestamp"] = Instant(now), ["entry"] = arr,
            };
        }
    }
}
