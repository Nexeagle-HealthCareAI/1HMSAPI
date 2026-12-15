using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>What the payer's Task reply says (C7 read_task_reply).</summary>
    public sealed class NhcxTaskReply
    {
        public string? TaskStatus { get; set; }
        public string? Description { get; set; }
        public string? ClaimStatus { get; set; }
        public NhcxClaimVerdict? Response { get; set; }
        public string? Reason { get; set; }
    }

    /// <summary>F10: the Task bundles of the follow-up requests (cancel, status), and the reader of the payer's Task reply.</summary>
    public static partial class NhcxFhir
    {
        public static readonly IReadOnlyDictionary<string, string> CancelReasons = new Dictionary<string, string>
        {
            ["treatmentplanchanged"] = "Treatment plan changed during hospitalization",
            ["patientrequest"] = "Patient requested cancellation",
            ["financialconstraints"] = "Financial constraints",
            ["alternativetreatment"] = "Alternative treatment chosen",
            ["duplicateclaim"] = "Duplicate claim / preauth",
            ["administrativeerror"] = "Administrative error",
            ["other"] = "Other reason",
        };

        /// <summary>F1 + F10 + F17: a cancel or status Task, then the provider and payer Organizations.</summary>
        public static JsonObject TaskBundle(string kind, string claimNo, string? intimationInput, string? reasonCode, string? note,
            NhcxFacilityRef facility, NhcxPayerRef payer, DateTimeOffset now)
        {
            var (anchor, bundleId, description) = kind switch
            {
                "cancel" => ("/preauth/cancel", "preauth-cancel-request-generic", string.IsNullOrWhiteSpace(note) ? $"Cancel the preauthorization {claimNo}" : note!.Trim()),
                "status" => ("/preauth/status", "preauth-status-request-generic", $"Status of {claimNo}"),
                "claim_status" => ("/claim/status", "claim-status-request-generic", $"Status of {claimNo}"),
                _ => throw new NhcxBundleException($"'{kind}' is not a Task this desk sends."),
            };
            var inputs = new JsonArray(TaskInputOf("claimNumber", "ClaimNumber", claimNo));
            if (kind == "cancel" && !string.IsNullOrWhiteSpace(intimationInput)) inputs.Add(TaskInputOf(intimationInput!, "Intimation Number", claimNo));
            var task = new JsonObject
            {
                ["resourceType"] = "Task",
                ["meta"] = Profile("Task"),
                ["status"] = "requested",
                ["intent"] = "order",
                ["code"] = new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject
                    {
                        ["system"] = "http://terminology.hl7.org/CodeSystem/financialtaskcode",
                        ["code"] = kind == "cancel" ? "cancel" : "status",
                    }),
                },
                ["description"] = description,
                ["authoredOn"] = Instant(now),
                ["requester"] = Ref("/provider"),
                ["owner"] = Ref("/payer"),
            };
            if (kind == "cancel" && reasonCode != null && CancelReasons.TryGetValue(reasonCode, out var reason))
                task["reasonCode"] = new JsonObject
                {
                    ["coding"] = new JsonArray(new JsonObject { ["system"] = $"{Base}/cancel-reason", ["code"] = reasonCode, ["display"] = reason }),
                };
            task["input"] = inputs;
            return new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["id"] = bundleId,
                ["meta"] = Profile("TaskBundle"),
                ["type"] = "collection",
                ["entry"] = new JsonArray(Entry(anchor, task), Entry("/provider", Provider(facility)), Entry("/payer", Payer(payer))),
            };
        }

        private static JsonObject TaskInputOf(string code, string display, string value) => new()
        {
            ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["system"] = TaskInputSystem, ["code"] = code, ["display"] = display }) },
            ["valueString"] = value,
        };

        /// <summary>C7 read_task_reply: the first Task, and the ClaimResponse its outputs point at. Rejects without a Task.</summary>
        public static NhcxTaskReply ReadTaskReply(JsonObject bundle, bool requireTask = true)
        {
            var entries = (bundle["entry"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var task = entries.Select(e => e["resource"] as JsonObject).FirstOrDefault(r => Str(r?["resourceType"]) == "Task")
                       ?? (Str(bundle["resourceType"]) == "Task" ? bundle : null);
            if (task == null)
            {
                if (requireTask) throw new NhcxRejectedException("The payer reply carries no Task.");
                return new NhcxTaskReply();
            }
            var reply = new NhcxTaskReply
            {
                TaskStatus = Str(task["status"]),
                Description = Str(task["description"]),
                Reason = Str(task["statusReason"]?["text"]) ?? Str(task["statusReason"]?["coding"]?[0]?["display"]),
            };
            foreach (var o in (task["output"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (string.Equals(Str(o["type"]?["coding"]?[0]?["code"]), "claimStatus", StringComparison.OrdinalIgnoreCase) && Str(o["valueString"]) is { } s)
                    reply.ClaimStatus ??= s;
                var reference = Str(o["valueReference"]?["reference"]);
                if (reference == null) continue;
                var id = reference.StartsWith("urn:uuid:", StringComparison.Ordinal) ? reference[9..] : null;
                var target = entries.FirstOrDefault(e => Str(e["fullUrl"]) == reference || (id != null && Str(e["resource"]?["id"]) == id))?["resource"] as JsonObject;
                if (target != null && Str(target["resourceType"]) == "ClaimResponse")
                    reply.Response = ReadClaimResponse(new JsonObject { ["entry"] = new JsonArray(new JsonObject { ["resource"] = target.DeepClone() }) });
            }
            return reply;
        }

        /// <summary>C7 accepted: no Task status, completed or accepted, and an outcome that is not error.</summary>
        public static bool CancelAccepted(NhcxTaskReply r)
            => r.TaskStatus is null or "completed" or "accepted"
               && !string.Equals(r.Response?.Outcome, "error", StringComparison.OrdinalIgnoreCase);

        /// <summary>C8 status_answer: the x-hcx-status_response header first, then the Task.</summary>
        public static (string Answer, string Detail) StatusAnswer(JsonObject? headers, JsonObject body)
        {
            JsonObject? header = null;
            var raw = headers?["x-hcx-status_response"];
            if (raw is JsonObject o) header = o;
            else if (Str(raw) is { } text) try { header = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            var answer = Str(header?["entity_status"]) ?? string.Empty;
            var detail = string.Empty;
            var task = ReadTaskReply(body, requireTask: false);
            if (task.TaskStatus != null)
            {
                if (answer.Length == 0) answer = task.ClaimStatus ?? string.Empty;
                if (answer.Length == 0 && task.TaskStatus == "rejected") answer = "not-found";
                detail = task.Description ?? string.Empty;
            }
            if (header != null)
            {
                var parts = new[] { "stage", "outcome", "total_approved", "total_paid" }
                    .Where(k => header[k] != null).Select(k => $"{k}: {Str(header[k]) ?? header[k]!.ToJsonString()}");
                detail = string.Join("; ", new[] { detail, string.Join("; ", parts) }.Where(s => s.Length > 0));
            }
            return (answer.Length == 0 ? "unknown" : answer, detail);
        }
    }
}
