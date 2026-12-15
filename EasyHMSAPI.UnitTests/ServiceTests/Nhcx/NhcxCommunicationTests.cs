using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    [TestFixture]
    public class NhcxPayerMessageTests
    {
        [Test]
        public void ReadsTheRequest_TheReferences_TheQuestions_AndTheReason()
        {
            var m = NhcxFhir.ReadPayerMessage(NhcxFixtures.Load("query-preauth.json"));
            Assert.That(m.Request, Is.Not.Null);
            Assert.That(m.Questions, Is.EqualTo(new[] { "Share the pre-operative X-ray and the clinical notes." }));
            Assert.That((m.Reason, m.Intent, m.ClaimRef), Is.EqualTo(("additionalinfo", "order", "NM-26-0SE00002I")));
            Assert.That(m.References, Does.Contain("urn:uuid:c1a17d6e-c718-58de-8d3d-fd4c0607d729").And.Contain("Claim-preauth"));
        }

        [TestCase("resubmit", "information", "proposal", "notification")]
        [TestCase("resubmit", "grievance", null, "query")]
        [TestCase("communication", "policychange", "order", "query")]
        [TestCase("communication", "policychange", null, "notification")]
        [TestCase("communication", "additionalinfo", null, "query")]
        [TestCase("communication", null, null, "query")]
        [TestCase("communication", "tatquery", "proposal", "notification")]
        public void Classifies_ByTheSendersQueryMode_ThenIntent_ThenReason(string mode, string? reason, string? intent, string kind)
            => Assert.That(NhcxFhir.Classify(mode, reason, intent), Is.EqualTo(kind));

        [Test]
        public void AMisspeltArbitration_IsStoredCorrectly_AndANoteListsItsAttachments()
        {
            var b = new JsonObject
            {
                ["entry"] = new JsonArray(
                    new JsonObject { ["resource"] = new JsonObject { ["resourceType"] = "Task", ["reasonCode"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "claimArbitartion" }) } } },
                    new JsonObject { ["resource"] = new JsonObject
                    {
                        ["resourceType"] = "Communication", ["id"] = "n1",
                        ["about"] = new JsonArray(new JsonObject { ["identifier"] = new JsonObject { ["value"] = "NM-26-000001" } }),
                        ["payload"] = new JsonArray(new JsonObject { ["contentString"] = "Settled in arbitration" },
                            new JsonObject { ["contentAttachment"] = new JsonObject { ["title"] = "Order.pdf" } }, new JsonObject { ["contentAttachment"] = new JsonObject() }),
                    } }),
            };
            var m = NhcxFhir.ReadPayerMessage(b);
            Assert.That((m.Reason, m.ClaimRef), Is.EqualTo(("claimarbitration", "NM-26-000001")));
            Assert.That(m.Questions, Is.EqualTo(new[] { "Settled in arbitration", "Attachment: Order.pdf", "Attachment" }));
        }
    }

    public partial class NhcxPreauthFlowTests
    {
        // NHCX threads are UUIDs; the gateway mints a fresh one for anything else
        private static readonly Dictionary<string, string> Corr = new[] { "q-1", "n-1", "g-1", "x-1", "x-2", "x-3" }.ToDictionary(k => k, _ => Guid.NewGuid().ToString());

        private static NhcxCommunications Comms(Rig r)
        {
            var payers = new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(r.Db, r.Kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(r.Db, r.Kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            return new NhcxCommunications(r.Db, r.Kit.Gateway, eligibility, settings, payers, r.Draft, NullLogger<NhcxCommunications>.Instance);
        }

        private static NhcxCommunicationCallback C9(Rig r)
            => new(r.Db, new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance), Comms(r), NullLogger<NhcxCommunicationCallback>.Instance);

        /// <summary>An NHA example message pointed at this case: its claim numbers swapped for the case's.</summary>
        private static JsonObject Message(string fixture, NhcxClaim c)
            => JsonNode.Parse(NhcxFixtures.Load(fixture).ToJsonString().Replace("NM-26-0SE00002I", c.ClaimNo).Replace("\"7612345\"", $"\"{c.ClaimNo}\""))!.AsObject();

        private static JsonObject PayerEnvelope(JsonObject fhir, string corr, string? workflow, string sender = NhcxTestKit.Payer) => new()
        {
            ["jwe_headers"] = new JsonObject { ["x-hcx-correlation_id"] = corr, ["x-hcx-workflow_id"] = workflow, ["x-hcx-sender_code"] = sender, ["x-hcx-api_call_id"] = Guid.NewGuid().ToString() },
            ["fhir"] = fhir,
        };

        [Test]
        public async Task PmjayQuery_OnWorkflow24_IsAQueryOnThePreauth_AnsweredInPmjaysShape()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var row = await SentAsync(r, c, approve: false);
                var c9 = C9(r);
                Assert.That(await c9.HandleAsync(PayerEnvelope(Message("query-preauth.json", c), Corr["q-1"], "24"), Corr["q-1"], default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That(await c9.HandleAsync(PayerEnvelope(Message("query-preauth.json", c), Corr["q-1"], "24"), Corr["q-1"], default), Is.EqualTo(NhcxOutcome.Ignored), "a redelivery");
                var q = await r.Db.NhcxClaimQueries.SingleAsync();
                Assert.That((q.Kind, q.Stage, q.Status, q.ReasonCode, q.ClaimRef), Is.EqualTo(("query", "preauth", "open", "additionalinfo", c.ClaimNo)));
                Assert.That(c.SubStage, Is.EqualTo("queried"), "an open query on a leg with the payer");

                var comms = Comms(r);
                var view = await comms.ViewAsync(c, default);
                Assert.That((view.OpenQueries, view.Preauth.Single().Questions.Single(), view.Claim.Count, view.ResubmitMode),
                    Is.EqualTo((1, "Share the pre-operative X-ray and the clinical notes.", 0, true)));
                Assert.That(view.PreauthItems.Select(i => i.Sequence), Is.Not.Empty, "the items as last sent");

                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await comms.ReplyAsync(c, q.Id, new NhcxReplyInput { Text = "  " }, default));
                Assert.That(ex!.Message, Is.EqualTo("Write a reply or attach a document, an empty answer tells the payer nothing."));
                var notes = new NhcxReplyInput();
                notes.Notes[99] = "report attached";
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await comms.ReplyAsync(c, q.Id, notes, default));
                Assert.That(ex!.Message, Is.EqualTo("A line note names an item the payer was not sent."));

                var input = new NhcxReplyInput { Text = "X-ray and notes attached." };
                input.Files.Add(new NhcxUpload("xray.pdf", "application/pdf", new byte[] { 1, 2 }));
                input.FilesCode = "RAD";
                input.Notes[1] = "see the X-ray";
                var said = await comms.ReplyAsync(c, q.Id, input, default);
                Assert.That(said, Is.EqualTo("Reply sent to the payer. Sent with 0 document(s) from the claim and 1 new document(s)."));
                var (headers, fhir) = LastSend(r.Kit, "communication/on_request");
                Assert.That((headers["x-hcx-status"]!.ToString(), headers["x-hcx-correlation_id"]!.ToString(), headers["x-hcx-workflow_id"]!.ToString()),
                    Is.EqualTo(("response.complete", Corr["q-1"], "19")), "on the payer's thread, under the configured reply workflow");
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo($"CommunicationOnRequestDocument-{c.ClaimNo}"));
                var types = fhir["entry"]!.AsArray().Select(e => e!["resource"]!["resourceType"]!.ToString()).ToList();
                Assert.That(types, Is.EqualTo(new[] { "Organization", "Organization", "Task", "Communication", "Procedure" }));
                var payload = fhir["entry"]![3]!["resource"]!["payload"]!.AsArray();
                Assert.That(payload.Last()!["contentString"]!.ToString(), Is.EqualTo("X-ray and notes attached."), "PMJAY puts the text last");
                Assert.That(fhir["entry"]![4]!["resource"]!["note"]![0]!["text"]!.ToString(), Is.EqualTo("see the X-ray"));

                Assert.That((q.Status, q.ReplyWorkflowId, c.SubStage), Is.EqualTo(("answered", "19", "requested")));
                var doc = await r.Db.NhcxClaimDocuments.OrderBy(d => d.Id).LastAsync();
                Assert.That((doc.Code, doc.Stage, doc.SentKind), Is.EqualTo(("RAD", "preauth", "communication")));
                Assert.That((await comms.ViewAsync(c, default)).Preauth.Single().ReplyItems.Single().Note, Is.EqualTo("see the X-ray"));
            }
        }

        [Test]
        public async Task Notification_IsAcknowledgedOnArrival_WithThePayersOwnBundle_AndNeverQueriesTheCase()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                await SentAsync(r, c, approve: true);
                var body = NhcxFixtures.Load("notification-pmjay.json");
                body["entry"]![1]!["resource"]!["about"] = new JsonArray(new JsonObject { ["display"] = c.ClaimNo });
                Assert.That(await C9(r).HandleAsync(PayerEnvelope(body, Corr["n-1"], "N02"), Corr["n-1"], default), Is.EqualTo(NhcxOutcome.Settled));
                var q = await r.Db.NhcxClaimQueries.SingleAsync();
                Assert.That((q.Kind, q.Status), Is.EqualTo(("notification", "acknowledged")));
                Assert.That(c.SubStage, Is.Not.EqualTo("queried"));
                var (headers, fhir) = LastSend(r.Kit, "communication/on_request");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-correlation_id"]!.ToString()), Is.EqualTo(("N02", Corr["n-1"])),
                    "an acknowledgement goes on the request's own workflow, never the configured reply one");
                var entries = fhir["entry"]!.AsArray();
                Assert.That((entries[0]!["resource"]!["resourceType"]!.ToString(), entries[0]!["resource"]!["status"]!.ToString()), Is.EqualTo(("Task", "completed")));
                Assert.That(entries[2]!["fullUrl"]!.ToString(), Does.Contain("/provider/"), "the facility's Organization first");

                var comms = Comms(r);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await comms.ReplyAsync(c, q.Id, new NhcxReplyInput { Text = "ok" }, default));
                Assert.That(ex!.Message, Is.EqualTo("That message is not a question: a notification is acknowledged and a note is read, neither takes an answer."));
            }
        }

        [Test]
        public async Task GenericQuery_TheReplyEchoesTheCase_WithNoDanglingReference()
        {
            var (r, c) = await Setup();
            using (r)
            {
                await SentAsync(r, c, approve: false);
                var docId = (await r.Db.NhcxClaimDocuments.SingleAsync()).Id;
                Assert.That(await C9(r).HandleAsync(PayerEnvelope(Message("query-generic.json", c), Corr["g-1"], null), Corr["g-1"], default), Is.EqualTo(NhcxOutcome.Settled));
                var q = await r.Db.NhcxClaimQueries.SingleAsync();
                Assert.That((q.Kind, q.Stage, q.ClaimRef), Is.EqualTo(("query", "preauth", "4524657454")), "matched by the case number in the claim identifier");

                var input = new NhcxReplyInput { Text = "Angiography report attached." };
                input.DocumentIds.Add(docId);
                Assert.That(await Comms(r).ReplyAsync(c, q.Id, input, default), Is.EqualTo("Reply sent to the payer. Sent with 1 document(s) from the claim and 0 new document(s)."));
                var (headers, fhir) = LastSend(r.Kit, "communication/on_request");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("19"));
                var entries = fhir["entry"]!.AsArray().Select(e => e!.AsObject()).ToList();
                Assert.That(entries.Take(3).Select(e => e["resource"]!["resourceType"]!.ToString()), Is.EqualTo(new[] { "Task", "Communication", "CommunicationRequest" }));
                Assert.That(entries.Select(e => e["resource"]!["resourceType"]!.ToString()), Does.Contain("Claim").And.Contain("Patient").And.Contain("Coverage"));
                var urls = entries.Select(e => e["fullUrl"]!.ToString()).ToHashSet();
                var dangling = AllReferences(fhir).Where(x => (x.StartsWith("urn:uuid:") || x.StartsWith("https://nhcx.abdm.gov.in/")) && !urls.Contains(x)).ToList();
                Assert.That(dangling, Is.Empty);
                var comm = entries[1]["resource"]!;
                Assert.That(comm["payload"]![0]!["contentString"]!.ToString(), Is.EqualTo("Angiography report attached."));
                Assert.That(comm["payload"]![1]!["contentAttachment"]!["data"]!.ToString(), Is.EqualTo(Convert.ToBase64String(new byte[] { 1 })));
            }
        }

        [Test]
        public async Task ANote_IsFiledOnce_AndAMessageNamingNoCase_IsUnmatched()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var note = new JsonObject { ["entry"] = new JsonArray(new JsonObject { ["resource"] = new JsonObject
                {
                    ["resourceType"] = "Communication", ["id"] = "n-9", ["about"] = new JsonArray(new JsonObject { ["display"] = c.ClaimNo }),
                    ["payload"] = new JsonArray(new JsonObject { ["contentString"] = "Case under review" }),
                } }) };
                var c9 = C9(r);
                Assert.That(await c9.HandleAsync(PayerEnvelope(note, Corr["x-1"], null), Corr["x-1"], default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That(await c9.HandleAsync(PayerEnvelope((JsonObject)note.DeepClone(), Corr["x-2"], null), Corr["x-2"], default), Is.EqualTo(NhcxOutcome.Ignored));
                var row = await r.Db.NhcxClaimQueries.SingleAsync();
                note = (JsonObject)note.DeepClone();
                Assert.That((row.Kind, row.Status, row.Remarks), Is.EqualTo(("note", "noted", "Case under review")));
                note["entry"]![0]!["resource"]!["about"] = new JsonArray(new JsonObject { ["display"] = "SOMEONE-ELSE" });
                note["entry"]![0]!["resource"]!["id"] = "n-10";
                Assert.That(await c9.HandleAsync(PayerEnvelope((JsonObject)note.DeepClone(), Corr["x-3"], null), Corr["x-3"], default), Is.EqualTo(NhcxOutcome.Unmatched));
            }
        }

        private static IEnumerable<string> AllReferences(JsonNode? n)
        {
            if (n is JsonObject o)
                foreach (var (k, v) in o)
                {
                    if (k == "reference" && v is JsonValue) yield return v.ToString();
                    else foreach (var x in AllReferences(v)) yield return x;
                }
            else if (n is JsonArray a) foreach (var i in a) foreach (var x in AllReferences(i)) yield return x;
        }
    }
}
