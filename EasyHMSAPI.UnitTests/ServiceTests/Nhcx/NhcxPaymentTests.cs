using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    [TestFixture]
    public class NhcxNoticeTests
    {
        [Test]
        public void ReadsPmjaysNotice_TheClaimNumber_TheMoney_AndTheBreakdown()
        {
            var n = NhcxFhir.ReadNotice(NhcxFixtures.Load("payment-notice.json"));
            Assert.That((n.ClaimRef, n.Amount, n.Currency, n.PaymentStatus, n.Disposition), Is.EqualTo(("CLM-00236", 1656m, "INR", "paid", "Payment initiated")));
            Assert.That((n.PaymentDate, n.Utr), Is.EqualTo((new DateTime(2026, 9, 8), "PMJAY/HP/S/2024/R2/2026090810000157/Normal")));
            Assert.That(n.Lines.Select(l => (l.Seq, l.TypeCode, l.Amount)), Is.EqualTo(new[] { (1, "RF", (decimal?)414m), (2, "Payment", (decimal?)1656m) }));
            Assert.That(n.NoticeId, Is.Null, "no PaymentNotice.id and no <paymentId>/Payment placer on this one");
        }

        [Test]
        public void ThePaymentIdentity_ComesFromThePlacer_WhenTheNoticeHasNoId()
        {
            var b = NhcxFixtures.Load("payment-notice.json");
            var recon = b["entry"]!.AsArray().First(e => e!["resource"]!["resourceType"]!.ToString() == "PaymentReconciliation")!["resource"]!;
            recon["detail"]![1]!["identifier"]!["value"] = "P-77/Payment";
            Assert.That(NhcxFhir.ReadNotice(b).NoticeId, Is.EqualTo("P-77"));
            Assert.Throws<NhcxRejectedException>(() => NhcxFhir.ReadNotice(new JsonObject { ["entry"] = new JsonArray() }), "That is not a payment notice.");
        }

        [TestCase("cleared", null, true)]
        [TestCase("paid", null, false)]
        [TestCase("paid", "Not available", false)]
        [TestCase("paid", "UTR1", true)]
        [TestCase("pending", "UTR1", false)]
        [TestCase("adjusted", "UTR1", true)]
        public void MoneyMoved_FollowsD21(string status, string? utr, bool moved)
            => Assert.That(NhcxPayments.MoneyMoved(new NhcxClaimPayment { PaymentStatus = status, Utr = utr, Amount = 10 }), Is.EqualTo(moved));
    }

    public partial class NhcxPreauthFlowTests
    {
        private static (NhcxPayments Payments, Mock<IMediator> Billing) PaymentsOf(Rig r)
        {
            var payers = new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(r.Db, r.Kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(r.Db, r.Kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            var billing = new Mock<IMediator>();
            billing.Setup(m => m.Send(It.IsAny<AddPaymentEventRequestModel>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((AddPaymentEventRequestModel q, CancellationToken _) =>
                {
                    var p = new BillingPayment
                    {
                        PaymentId = Guid.NewGuid(), HospitalId = q.HospitalId, EncounterId = q.EncounterId, PatientId = q.PatientId, ReceiptNo = "RC-1",
                        PaymentType = q.Payment!.PaymentType, PaymentMode = q.Payment.PaymentMode, TransactionId = q.Payment.TransactionId, Amount = q.Payment.Amount,
                        PaidAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                    };
                    r.Db.BillingPayment.Add(p);
                    r.Db.SaveChanges();
                    return new AddPaymentEventResponseModel { Success = true, Data = new AddPaymentData { PaymentId = p.PaymentId, ReceiptNo = "RC-1" } };
                });
            return (new NhcxPayments(r.Db, r.Kit.Gateway, eligibility, settings, payers, billing.Object, NullLogger<NhcxPayments>.Instance), billing);
        }

        /// <summary>PMJAY's notice pointed at this case; initiation (no UTR) or completion (cleared, with the UTR).</summary>
        private static JsonObject Notice(NhcxClaim c, bool cleared)
        {
            var b = JsonNode.Parse(NhcxFixtures.Load("payment-notice.json").ToJsonString().Replace("CLM-00236", c.ClaimNo))!.AsObject();
            foreach (var e in b["entry"]!.AsArray())
            {
                var res = e!["resource"]!;
                if (res["resourceType"]!.ToString() == "PaymentNotice" && cleared) res["paymentStatus"]!["coding"]![0]!["code"] = "cleared";
                if (res["resourceType"]!.ToString() == "PaymentReconciliation" && !cleared) res.AsObject().Remove("paymentIdentifier");
            }
            return b;
        }

        private static JsonObject PaymentEnvelope(JsonObject fhir, string workflow) => new()
        {
            ["jwe_headers"] = new JsonObject
            {
                ["x-hcx-correlation_id"] = Guid.NewGuid().ToString(), ["x-hcx-workflow_id"] = workflow,
                ["x-hcx-sender_code"] = NhcxTestKit.Payer, ["x-hcx-api_call_id"] = Guid.NewGuid().ToString(),
            },
            ["fhir"] = fhir,
        };

        private static async Task<string> DeliverAsync(Rig r, NhcxPayments payments, JsonObject envelope)
            => await new NhcxPaymentCallback(r.Db, payments, NullLogger<NhcxPaymentCallback>.Instance)
                .HandleAsync(envelope, envelope["jwe_headers"]!["x-hcx-correlation_id"]!.ToString(), default);

        [Test]
        public async Task Notice_Initiated_ThenCleared_IsOnePayment_PostedOnce_AndAcknowledgedEachTime()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var (payments, billing) = PaymentsOf(r);
                var admission = Admit(r, c);
                var encounter = Guid.NewGuid();
                (await r.Db.Admission.SingleAsync(a => a.AdmissionId == admission)).EncounterId = encounter;
                c.AdmissionId = admission;
                r.Db.SaveChanges();

                var first = PaymentEnvelope(Notice(c, cleared: false), "30");
                Assert.That(await DeliverAsync(r, payments, first), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That(await DeliverAsync(r, payments, first), Is.EqualTo(NhcxOutcome.Ignored), "a redelivery");
                var row = await r.Db.NhcxClaimPayments.SingleAsync();
                Assert.That((row.PaymentStatus, row.Utr, row.AckStatus, row.BillingStatus), Is.EqualTo(("paid", (string?)null, "sent", (string?)null)),
                    "money on its way is acknowledged but not posted");
                Assert.That((c.Stage, c.SubStage), Is.EqualTo(("payment", "noticed")));
                var (headers, ack) = LastSend(r.Kit, "paymentnotice/on_request");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-status"]!.ToString(), headers["x-hcx-correlation_id"]!.ToString()),
                    Is.EqualTo(("17", "response.complete", first["jwe_headers"]!["x-hcx-correlation_id"]!.ToString())));
                Assert.That(ack["entry"]![0]!["resource"]!["output"]![1]!["valueString"]!.ToString(), Is.EqualTo(c.ClaimNo));
                billing.Verify(m => m.Send(It.IsAny<AddPaymentEventRequestModel>(), It.IsAny<CancellationToken>()), Times.Never);

                Assert.That(await DeliverAsync(r, payments, PaymentEnvelope(Notice(c, cleared: true), "31")), Is.EqualTo(NhcxOutcome.Settled));
                row = await r.Db.NhcxClaimPayments.SingleAsync();
                Assert.That((row.PaymentStatus, row.Utr, row.AckStatus, row.BillingStatus), Is.EqualTo(("cleared", "PMJAY/HP/S/2024/R2/2026090810000157/Normal", "sent", "posted")),
                    "the clearing notice completes the initiation it follows");
                Assert.That(await r.Db.NhcxClaimPaymentDetails.CountAsync(), Is.EqualTo(2), "its lines replaced, not added");
                billing.Verify(m => m.Send(It.Is<AddPaymentEventRequestModel>(q => q.EncounterId == encounter && q.Payment!.Amount == 1656m
                    && q.Payment.PaymentMode == "INSURANCE" && q.Payment.TransactionId == row.Utr), It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(c.SubStage, Is.EqualTo("paid"));

                Assert.That(await payments.PostToBillAsync(c, row.Id, "desk", default), Is.EqualTo("Already on the hospital bill (receipt RC-1)."));
                billing.Verify(m => m.Send(It.IsAny<AddPaymentEventRequestModel>(), It.IsAny<CancellationToken>()), Times.Once, "never money twice");

                var view = await payments.ViewAsync(c, default);
                Assert.That((view.Notices, view.PaidTotal, view.Approved, view.Shortfall), Is.EqualTo((1, 1656m, (decimal?)null, (decimal?)null)));
                r.Db.NhcxClaimSubmissions.Add(new NhcxClaimSubmission { ClaimId = c.Id, Status = "approved", SubmissionKind = "claim", ApprovedAmount = 2500m });
                r.Db.SaveChanges();
                view = await payments.ViewAsync(c, default);
                Assert.That((view.Approved, view.Shortfall), Is.EqualTo(((decimal?)2500m, (decimal?)430m)), "approved less the payment and the TDS line");
            }
        }

        [Test]
        public async Task Notice_ForAnotherClaim_IsUnmatched_AndPostingWithoutAnAccount_IsRefused()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var (payments, billing) = PaymentsOf(r);
                var stranger = Notice(c, cleared: true).ToJsonString().Replace(c.ClaimNo, "SOMEONE-ELSE");
                Assert.That(await DeliverAsync(r, payments, PaymentEnvelope(JsonNode.Parse(stranger)!.AsObject(), "31")), Is.EqualTo(NhcxOutcome.Unmatched));
                Assert.That(await r.Db.NhcxClaimPayments.AnyAsync(), Is.False);

                Assert.That(await DeliverAsync(r, payments, PaymentEnvelope(Notice(c, cleared: true), "31")), Is.EqualTo(NhcxOutcome.Settled), "a failed posting does not fail the notice");
                var row = await r.Db.NhcxClaimPayments.SingleAsync();
                Assert.That((row.BillingStatus, row.BillingError, row.AckStatus),
                    Is.EqualTo(("failed", "The case is not on an encounter with a billing account; open the account first.", "sent")));
                Assert.That(LastSend(r.Kit, "paymentnotice/on_request").Headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("31"), "the generic adapter echoes the notice's workflow");
                billing.Verify(m => m.Send(It.IsAny<AddPaymentEventRequestModel>(), It.IsAny<CancellationToken>()), Times.Never);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await payments.AcknowledgeAsync(c, row.Id + 99, default));
                Assert.That(ex!.Message, Is.EqualTo("Payment notice not found."));
            }
        }
    }
}
