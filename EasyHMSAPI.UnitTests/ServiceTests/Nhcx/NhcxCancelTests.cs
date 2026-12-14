using System;
using System.Linq;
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
    public class NhcxTaskBundleTests
    {
        private static readonly NhcxFacilityRef Facility = new("IN1010000001", "Test Hospital");
        private static readonly NhcxPayerRef Payer = new("payer@sbx", "Test Payer");

        [Test]
        public void Cancel_CarriesTheReason_TheClaimNumber_AndTheIntimationInputTheAdapterNames()
        {
            var b = NhcxFhir.TaskBundle("cancel", "NM-26-0SH000006", "initimationNumber", "administrativeerror", null, Facility, Payer, DateTimeOffset.UtcNow);
            var task = b["entry"]![0]!["resource"]!;
            Assert.That((b["id"]!.ToString(), b["entry"]![0]!["fullUrl"]!.ToString()), Is.EqualTo(("preauth-cancel-request-generic", "https://nhcx.abdm.gov.in/preauth/cancel")));
            Assert.That(task["code"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("cancel"));
            Assert.That(task["description"]!.ToString(), Is.EqualTo("Cancel the preauthorization NM-26-0SH000006"));
            Assert.That(task["reasonCode"]!["coding"]![0]!["display"]!.ToString(), Is.EqualTo("Administrative error"));
            var inputs = task["input"]!.AsArray().Select(i => (i!["type"]!["coding"]![0]!["code"]!.ToString(), i["valueString"]!.ToString())).ToList();
            Assert.That(inputs, Is.EqualTo(new[] { ("claimNumber", "NM-26-0SH000006"), ("initimationNumber", "NM-26-0SH000006") }));
            Assert.That(b["entry"]!.AsArray().Count, Is.EqualTo(3), "the Task, then the provider and payer Organizations");
        }

        [Test]
        public void Status_CarriesTheClaimNumberAlone()
        {
            var task = NhcxFhir.TaskBundle("status", "NM-26-0SH00002B", "intimationNumber", null, null, Facility, Payer, DateTimeOffset.UtcNow)["entry"]![0]!["resource"]!;
            Assert.That(task["input"]!.AsArray().Count, Is.EqualTo(1));
            Assert.That(task["reasonCode"], Is.Null);
            Assert.That(task["description"]!.ToString(), Is.EqualTo("Status of NM-26-0SH00002B"));
        }

        [Test]
        public void StatusAnswer_PrefersTheHeader_ThenTheTask()
        {
            var body = NhcxCancelTestBodies.TaskReply("completed", "In review", claimStatus: "preauth-pending");
            var (a, d) = NhcxFhir.StatusAnswer(new JsonObject { ["x-hcx-status_response"] = "{\"entity_status\":\"claim-approved\",\"stage\":\"preauth\",\"total_approved\":15000}" }, body);
            Assert.That((a, d), Is.EqualTo(("claim-approved", "In review; stage: preauth; total_approved: 15000")));
            Assert.That(NhcxFhir.StatusAnswer(null, body), Is.EqualTo(("preauth-pending", "In review")));
            Assert.That(NhcxFhir.StatusAnswer(null, NhcxCancelTestBodies.TaskReply("rejected", null)).Answer, Is.EqualTo("not-found"));
            Assert.That(NhcxFhir.StatusAnswer(null, new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray() }).Answer, Is.EqualTo("unknown"));
        }
    }

    public static class NhcxCancelTestBodies
    {
        public static JsonObject TaskReply(string status, string? description, string? claimStatus = null, string? outcome = null)
        {
            var task = new JsonObject { ["resourceType"] = "Task", ["status"] = status };
            if (description != null) task["description"] = description;
            var outputs = new JsonArray();
            if (claimStatus != null)
                outputs.Add(new JsonObject { ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "claimStatus" }) }, ["valueString"] = claimStatus });
            var entries = new JsonArray(new JsonObject { ["fullUrl"] = "urn:uuid:t1", ["resource"] = task });
            if (outcome != null)
            {
                outputs.Add(new JsonObject { ["valueReference"] = new JsonObject { ["reference"] = "urn:uuid:cr1" } });
                entries.Add(new JsonObject { ["fullUrl"] = "urn:uuid:cr1", ["resource"] = new JsonObject { ["resourceType"] = "ClaimResponse", ["id"] = "cr1", ["outcome"] = outcome, ["disposition"] = "Withdrawn as asked" } });
            }
            task["output"] = outputs;
            return new JsonObject { ["resourceType"] = "Bundle", ["entry"] = entries };
        }

        public static JsonObject Protocol(string code, string message)
            => new() { ["x-hcx-status"] = "response.error", ["x-hcx-error_details"] = new JsonObject { ["code"] = code, ["message"] = message } };
    }

    public partial class NhcxPreauthFlowTests
    {
        private static NhcxCancels Cancels(Rig r)
        {
            var payers = new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(r.Db, r.Kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(r.Db, r.Kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            return new NhcxCancels(r.Db, r.Kit.Gateway, eligibility, settings, payers, NullLogger<NhcxCancels>.Instance);
        }

        private async Task<NhcxClaimPreauth> SentAsync(Rig r, NhcxClaim c, bool approve)
        {
            await r.Draft.AttachAsync(c, new[] { new NhcxUpload("x.pdf", "application/pdf", new byte[] { 1 }) }, "CD", null, default);
            await r.Preauths.SubmitAsync(c, null, default);
            var row = await r.Db.NhcxClaimPreauths.SingleAsync(p => p.ClaimId == c.Id);
            if (approve)
                await new NhcxPreauthCallback(r.Db, NullLogger<NhcxPreauthCallback>.Instance)
                    .HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "approved", 15000), row.CorrelationId!, "21", "a2"), row.CorrelationId, default);
            return row;
        }

        [Test]
        public async Task Cancel_Checks_ThenAnAcceptance_WithdrawsIt_UnderAFreshClaimNumber()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var cancels = Cancels(r);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await cancels.CancelAsync(c, "patientrequest", null, default));
                Assert.That(ex!.Message, Is.EqualTo("There is no pre-authorisation to cancel."));
                var row = await SentAsync(r, c, approve: true);
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await cancels.CancelAsync(c, null, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Choose why the pre-authorisation is being cancelled."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await cancels.CancelAsync(c, "other", "  ", default));
                Assert.That(ex!.Message, Is.EqualTo("Describe the reason, with “Other reason” the note is the only thing the payer can read."));

                Assert.That(await cancels.CancelAsync(c, "patientrequest", "Family moved the patient", default), Is.EqualTo("Cancellation sent to the payer."));
                var (headers, fhir) = LastSend(r.Kit, "task/submit");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("PC01"));
                var task = fhir["entry"]![0]!["resource"]!;
                Assert.That(task["input"]![1]!["type"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("intimationNumber"), "the generic spelling");
                Assert.That(task["description"]!.ToString(), Is.EqualTo("Family moved the patient"));
                Assert.That((row.Status, row.PreCancelStatus, row.CancelReason, c.SubStage), Is.EqualTo(("cancelling", "approved", "patientrequest", "cancelling")));

                var c7 = new NhcxCancelCallback(r.Db);
                Assert.That(await c7.HandleAsync(Envelope(NhcxCancelTestBodies.TaskReply("completed", null, outcome: "complete"), row.CancelCorrelationId!), row.CancelCorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((row.Status, row.ClaimRef, row.PreauthRef, row.CancelledPreauthRef, row.Disposition), Is.EqualTo(("cancelled", "NM-26-000001", (string?)null, "PA-1", "Withdrawn as asked")));
                Assert.That(c.ClaimNo, Is.Not.EqualTo("NM-26-000001"), "the episode carries on under a fresh number");
                Assert.That(await c7.HandleAsync(Envelope(NhcxCancelTestBodies.TaskReply("completed", null), row.CancelCorrelationId!), row.CancelCorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Ignored), "a second answer");

                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await cancels.CancelAsync(c, "patientrequest", null, default));
                Assert.That(ex!.Message, Is.EqualTo("A pre-authorisation that is cancelled cannot be cancelled."));
                Assert.That((await r.Preauths.ViewAsync(c, default)).NextLabel, Is.Not.Null, "a fresh pre-authorisation can be sent");
            }
        }

        [Test]
        public async Task Cancel_RefusedByThePayer_OrAtTheDoor_PutsTheLegBack()
        {
            var (r, c) = await Setup("gov");
            using (r)
            {
                var cancels = Cancels(r);
                var row = await SentAsync(r, c, approve: true);
                await cancels.CancelAsync(c, "administrativeerror", null, default);
                var (_, fhir) = LastSend(r.Kit, "task/submit");
                Assert.That(fhir["entry"]![0]!["resource"]!["input"]![1]!["type"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("initimationNumber"), "the PMJAY spelling");
                var c7 = new NhcxCancelCallback(r.Db);
                await c7.HandleAsync(Envelope(NhcxCancelTestBodies.TaskReply("rejected", "Patient already admitted"), row.CancelCorrelationId!), row.CancelCorrelationId, default);
                Assert.That((row.Status, row.ErrorMessage, c.ClaimNo), Is.EqualTo(("approved", NhcxCancelCallback.Refused, "NM-26-000001")));
                Assert.That(await c7.HandleAsync(new JsonObject { ["fhir"] = NhcxCancelTestBodies.Protocol("ERR-1", "x") }, row.CancelCorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Ignored), "a refusal after a refusal");

                await cancels.CancelAsync(c, "administrativeerror", null, default);
                Assert.That(row.Status, Is.EqualTo("cancelling"));
                await c7.HandleAsync(new JsonObject { ["fhir"] = NhcxCancelTestBodies.Protocol("ERR-PYR-CLM-007", "Invalid intimation") }, row.CancelCorrelationId, default);
                Assert.That((row.Status, row.ErrorMessage), Is.EqualTo(("approved", "ERR-PYR-CLM-007: Invalid intimation")));
                Assert.That((await cancels.ViewAsync(c, default)).CanCancel, Is.True, "a corrected cancel can be sent again");
            }
        }

        [Test]
        public async Task Cancel_NotOnceTheClaimIsDecided()
        {
            var (r, c) = await Setup();
            using (r)
            {
                await SentAsync(r, c, approve: true);
                r.Db.NhcxClaimSubmissions.Add(new NhcxClaimSubmission { ClaimId = c.Id, Status = "approved" });
                await r.Db.SaveChangesAsync();
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await Cancels(r).CancelAsync(c, "patientrequest", null, default));
                Assert.That(ex!.Message, Is.EqualTo("The payer has decided the claim; the pre-authorisation can no longer be cancelled."));
            }
        }

        [Test]
        public async Task Status_RefusedForAGovernmentPayer_AskedAndAnsweredForAPrivateOne()
        {
            var (g, gc) = await Setup("gov");
            using (g)
            {
                await SentAsync(g, gc, approve: false);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await Cancels(g).AskStatusAsync(gc, default));
                Assert.That(ex!.Message, Is.EqualTo("Test Payer answers no status enquiry over NHCX; read where the case stands on its own desk, and the verdict arrives on this thread."));
            }
            var (r, c) = await Setup();
            using (r)
            {
                var cancels = Cancels(r);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await cancels.AskStatusAsync(c, default));
                Assert.That(ex!.Message, Is.EqualTo("No pre-authorisation has been sent yet."));
                await SentAsync(r, c, approve: false);
                Assert.That((await cancels.ViewAsync(c, default)).CanAskStatus, Is.True);
                Assert.That(await cancels.AskStatusAsync(c, default), Is.EqualTo("Status enquiry sent to the payer."));
                var (headers, _) = LastSend(r.Kit, "task/submit");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("1"));
                var e = await r.Db.NhcxClaimEnquiries.SingleAsync();
                Assert.That((e.Kind, e.Stage, e.Status), Is.EqualTo(("status", "preauth", "asking")));

                var env = Envelope(NhcxCancelTestBodies.TaskReply("completed", "Under review"), e.CorrelationId!);
                env["jwe_headers"]!["x-hcx-status_response"] = new JsonObject { ["entity_status"] = "preauth-pending", ["stage"] = "preauth" };
                Assert.That(await new NhcxEnquiryCallback(r.Db).HandleAsync(env, e.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((e.Status, e.Answer, e.Detail), Is.EqualTo(("answered", "preauth-pending", "Under review; stage: preauth")));
                Assert.That((await cancels.ViewAsync(c, default)).Enquiries.Single().Answer, Is.EqualTo("preauth-pending"));
            }
        }

        [Test]
        public async Task AutoWithdraw_AnApprovalTheAdmissionNeverFollowed()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var cancels = Cancels(r);
                var row = await SentAsync(r, c, approve: true);
                Assert.That(await cancels.WithdrawUnadmittedAsync(default), Is.EqualTo(0), "inside the 72 hours");
                Assert.That((await cancels.ViewAsync(c, default)).AutoCancelAt, Is.Not.Null);
                row.SettledAt = DateTimeOffset.UtcNow.AddHours(-73);
                c.AdmissionId = Guid.NewGuid();
                await r.Db.SaveChangesAsync();
                Assert.That(await cancels.WithdrawUnadmittedAsync(default), Is.EqualTo(0), "the patient was admitted");
                c.AdmissionId = null;
                await r.Db.SaveChangesAsync();
                Assert.That(await cancels.WithdrawUnadmittedAsync(default), Is.EqualTo(1));
                Assert.That((row.Status, row.CancelReason, row.CancelNote), Is.EqualTo(("cancelling", "other", "Patient not admitted within 72 hours of the approval.")));
                Assert.That((await cancels.ViewAsync(c, default)).Automatic, Is.True);
                Assert.That(await cancels.WithdrawUnadmittedAsync(default), Is.EqualTo(0), "tried once");
            }
        }
    }
}
