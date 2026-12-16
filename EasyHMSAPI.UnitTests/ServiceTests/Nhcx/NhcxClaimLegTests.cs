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
    public partial class NhcxPreauthFlowTests
    {
        private static NhcxClaimLeg ClaimLeg(Rig r)
        {
            var payers = new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(r.Db, r.Kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(r.Db, r.Kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            return new NhcxClaimLeg(r.Db, r.Kit.Gateway, eligibility, payers, r.Preauths, NullLogger<NhcxClaimLeg>.Instance);
        }

        private static string Day(int offset) => NhcxPreauthDraft.TodayInIndia(DateTimeOffset.UtcNow).AddDays(offset).ToString("yyyy-MM-dd");

        /// <summary>A patient registered with the case's ABHA (stored without dashes) and admitted two days ago.</summary>
        private static Guid Admit(Rig r, NhcxClaim c, string abha = "91-7034-1237-4240", string status = "ADMITTED")
        {
            var reg = new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = c.HospitalId, PatientId = "UHID-" + Guid.NewGuid().ToString("N")[..6], FullName = "Test Member", AbhaId = abha };
            var adm = new Admission
            {
                AdmissionId = Guid.NewGuid(), HospitalId = c.HospitalId, PatientId = reg.PatientId!, AdmissionNo = "IP-0001",
                AdmittedAt = DateTime.Today.AddDays(-2), StatusCode = status, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            r.Db.PatientRegistrations.Add(reg);
            r.Db.Admission.Add(adm);
            r.Db.SaveChanges();
            return adm.AdmissionId;
        }

        private async Task<NhcxClaimLeg> ReadyForClaimAsync(Rig r, NhcxClaim c)
        {
            await SentAsync(r, c, approve: true);
            c.AdmissionDate = DateTime.Today.AddDays(-2);
            r.Db.SaveChanges();
            var leg = ClaimLeg(r);
            await leg.LinkAsync(c, Admit(r, c), default);
            return leg;
        }

        [Test]
        public async Task Claim_LinksTheStay_RecordsTheDischarge_AndSendsTheDischargeFirst_ThenTheClaim()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var leg = ClaimLeg(r);
                Assert.That((await leg.ViewAsync(c, default)).Open, Is.False, "no approved pre-authorisation yet");
                await SentAsync(r, c, approve: true);
                c.AdmissionDate = DateTime.Today.AddDays(-2);
                r.Db.SaveChanges();

                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Link the patient's IPD admission on the Claim tab before sending the claim."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.LinkAsync(c, Guid.NewGuid(), default));
                Assert.That(ex!.Message, Is.EqualTo("That admission is not a current IPD stay of a patient with this claim's ABHA number."));
                Admit(r, c, abha: "91-0000-0000-0000");
                var stay = Admit(r, c, abha: "91703412374240");
                var card = await leg.AdmissionAsync(c, default);
                Assert.That(card.Candidates.Select(s => s.AdmissionId), Is.EqualTo(new[] { stay }), "matched on the ABHA's digits alone");
                Assert.That(await leg.LinkAsync(c, stay, default), Is.EqualTo("Admission linked to the claim."));
                Assert.That((await leg.AdmissionAsync(c, default)).Linked!.AdmissionNo, Is.EqualTo("IP-0001"));

                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Record how the patient was discharged before claiming."));
                async Task<string> Refused(NhcxDischargeInput i) => Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.SaveDischargeAsync(c, i, default))!.Message;
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "home" }), Is.EqualTo("Choose how the patient was discharged."));
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "normal" }), Is.EqualTo("Choose whether that was before, during or after surgery."));
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "normal", Stage = "After Surgery", Date = Day(1) }), Is.EqualTo("The discharge date cannot be after today."));
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "normal", Stage = "After Surgery", Date = Day(-5) }), Is.EqualTo("The discharge date cannot be before the admission date."));
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "normal", Stage = "After Surgery", Date = Day(-1) }), Is.EqualTo("The discharge date cannot be before the pre-authorisation date."));
                Assert.That(await Refused(new NhcxDischargeInput { Mode = "death", Stage = "After Surgery", Date = Day(0), Death = Day(0) }), Is.EqualTo("Enter the time of death as well as the date."));
                Assert.That(await leg.SaveDischargeAsync(c, new NhcxDischargeInput { Mode = "normal", Stage = "After Surgery", Date = Day(0), SurgeryDate = Day(-1) }, default),
                    Is.EqualTo("Discharge recorded."));

                Assert.That(await r.Draft.AttachNamedAsync(c, new System.Collections.Generic.Dictionary<string, NhcxUpload> { ["HDS"] = new("ds.pdf", "application/pdf", new byte[] { 7 }) }, default, "claim"),
                    Is.EqualTo("1 document(s) attached."));
                Assert.That((await leg.ViewAsync(c, default)).NextLabel, Is.EqualTo("Submit discharge"));
                Assert.That(await leg.SubmitAsync(c, null, default), Is.EqualTo("Discharge submitted to the payer."));
                var (headers, fhir) = LastSend(r.Kit, "claim/submit");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-use_case"]!.ToString()), Is.EqualTo(("14", "New")));
                var claimRes = fhir["entry"]![0]!["resource"]!;
                Assert.That((claimRes["use"]!.ToString(), fhir["entry"]![0]!["fullUrl"]!.ToString()), Is.EqualTo(("claim", "https://nhcx.abdm.gov.in/claim/request")));
                Assert.That(claimRes["insurance"]![0]!["preAuthRef"]![0]!.ToString(), Is.EqualTo("PA-1"));
                var codes = claimRes["supportingInfo"]!.AsArray().Select(s => s!["code"]!["coding"]![0]!["code"]!.ToString()).ToList();
                Assert.That(codes, Is.EqualTo(new[] { "(Normal)", "ADDD", "EDT", "PSP", "DSDE", "DTH" }), "the summary, then the stay's dates and how it ended");
                Assert.That(claimRes["supportingInfo"]![0]!["category"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("HDS"));

                var preauthEx = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.EnsureOpenAsync(c, default));
                Assert.That(preauthEx!.Message, Does.StartWith("The claim has gone to the payer"), "the claim locks the pre-authorisation");

                var row = await r.Db.NhcxClaimSubmissions.SingleAsync();
                var c6 = new NhcxClaimCallback(r.Db, NullLogger<NhcxClaimCallback>.Instance);
                await c6.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "approved", null), row.CorrelationId!, "261", "d1"), row.CorrelationId, default);
                Assert.That((row.DischargeStatus, row.Status), Is.EqualTo(("approved", "approved")));
                var view = await leg.ViewAsync(c, default);
                Assert.That((view.NextKind, view.NextLabel), Is.EqualTo(("claim", "Submit claim")), "an approved discharge opens the final claim");
                var dischargeCorr = row.CorrelationId;

                Assert.That(await leg.SubmitAsync(c, null, default), Is.EqualTo("Claim submitted to the payer."));
                (headers, _) = LastSend(r.Kit, "claim/submit");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("15"));
                Assert.That(await c6.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "approved", null), dischargeCorr!, "261", "d2"), dischargeCorr, default),
                    Is.EqualTo(NhcxOutcome.Ignored), "a late reply on the discharge's thread");
                await c6.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "approved", 18000), row.CorrelationId!, "26", "c1"), row.CorrelationId, default);
                Assert.That((row.Status, row.ApprovedAmount, row.DischargeStatus), Is.EqualTo(("approved", 18000m, "approved")));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo(NhcxClaimLeg.DecidedMessage));
                Assert.That((await leg.ViewAsync(c, default)).StatusLabel, Is.EqualTo("Final approval"));
            }
        }

        [Test]
        public async Task ClaimQuery_IsAnsweredUnder161_AsRequestInitiated_AndARefusedAnswerLeavesTheQuestionOpen()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                r.Kit.Options.ClaimDischargeStep = "never";
                var leg = await ReadyForClaimAsync(r, c);
                await leg.SaveDischargeAsync(c, new NhcxDischargeInput { Mode = "normal", Stage = "After Surgery", Date = Day(0) }, default);
                Assert.That(await leg.SubmitAsync(c, null, default), Is.EqualTo("Claim submitted to the payer."));
                var row = await r.Db.NhcxClaimSubmissions.SingleAsync();
                Assert.That(LastSend(r.Kit, "claim/submit").Headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("15"), "no discharge step when the decision says never");

                var c6 = new NhcxClaimCallback(r.Db, NullLogger<NhcxClaimCallback>.Instance);
                await c6.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "queried", null, reason: "Ward stay looks long"), row.CorrelationId!, "27", "q1"), row.CorrelationId, default);
                Assert.That(row.Status, Is.EqualTo("queried"));
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await leg.SubmitAsync(c, "  ", default));
                Assert.That(ex!.Message, Is.EqualTo("Write the reply to the payer's query before answering it."));
                Assert.That(await leg.SubmitAsync(c, "Two days, as billed.", default), Is.EqualTo("Claim submitted to the payer."));
                var (headers, fhir) = LastSend(r.Kit, "claim/submit");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-status"]!.ToString(), headers["x-hcx-use_case"]!.ToString()),
                    Is.EqualTo(("161", "request.initiated", "Resubmit")));
                Assert.That(fhir["entry"]![0]!["fullUrl"]!.ToString(), Is.EqualTo("https://nhcx.abdm.gov.in/claim/queryupdate"));
                Assert.That(fhir["entry"]![0]!["resource"]!["supportingInfo"]!.AsArray().Last()!["valueString"]!.ToString(), Is.EqualTo("Two days, as billed."));
                var question = row.QueryNote;
                Assert.That(question, Is.Not.Null.And.Not.Empty);

                await c6.HandleAsync(new JsonObject { ["fhir"] = NhcxCancelTestBodies.Protocol("PAYR-1322", "Invalid claim") }, row.CorrelationId, default);
                Assert.That((row.Status, row.Disposition, row.ErrorMessage), Is.EqualTo(("queried", question, "PAYR-1322: Invalid claim")));
                Assert.That((await leg.ViewAsync(c, default)).NextKind, Is.EqualTo("claim_query_response"));
            }
        }

        [Test]
        public async Task LamaBeforeSurgery_ClaimsTheSingleProcedure_ForTheDaysAdmitted()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                r.Kit.Options.ClaimDischargeStep = "never";
                var leg = await ReadyForClaimAsync(r, c);
                await leg.SaveDischargeAsync(c, new NhcxDischargeInput { Mode = "lama", Stage = "Before Surgery", Date = Day(0) }, default);
                var view = await leg.ViewAsync(c, default);
                Assert.That((view.Collapsed, view.LamaProcedure, view.Quote.Single().Code, view.Quote.Single().Quantity), Is.EqualTo((true, "LM100", "LM100", 2m)));
                await leg.SubmitAsync(c, null, default);
                var claimRes = LastSend(r.Kit, "claim/submit").Fhir["entry"]![0]!["resource"]!;
                Assert.That(claimRes["item"]!.AsArray().Select(i => i!["productOrService"]!["coding"]![0]!["code"]!.ToString()), Is.EqualTo(new[] { "LM100" }));
                Assert.That(claimRes["supportingInfo"]!.AsArray().Last()!["code"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("LAMA"));
            }
        }

        [Test]
        public async Task ClaimLeg_FormsAndDocuments_AreTheirOwn_AndTheSummaryCannotBeTakenOff()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var named = await r.Draft.NamedDocumentsAsync(c, default, "claim");
                Assert.That(named.First().Code, Is.EqualTo("HDS"));
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.DismissAsync(c, "HDS", false, default, "claim"));
                Assert.That(ex!.Message, Is.EqualTo("The discharge summary is always wanted with the claim; it cannot be taken off the list."));
                await r.Draft.AttachAsync(c, new[] { new NhcxUpload("bill.pdf", "application/pdf", new byte[] { 1 }) }, "MB", null, default, "claim");
                Assert.That((await r.Draft.DocumentRowsAsync(c, "claim", default)).Single().Code, Is.EqualTo("MB"));
                Assert.That((await r.Draft.DocumentRowsAsync(c, "preauth", default)).Any(d => d.Code == "MB"), Is.False);
                Assert.That((await r.Draft.LegFormsAsync(c, default, "claim")).Any(f => NhcxPreauthDraft.IsAuthConsent(f.Title)), Is.False,
                    "the claim never asks the Authentication Consent");
            }
        }
    }
}
