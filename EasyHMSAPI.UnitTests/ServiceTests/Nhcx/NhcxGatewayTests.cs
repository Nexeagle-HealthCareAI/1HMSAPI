using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    [TestFixture]
    public class NhcxProtocolTests
    {
        [Test]
        public void BuildProtectedHeaders_FillsIdsStatusAndCodes()
        {
            var input = new Dictionary<string, JsonNode?>
            {
                [NhcxProtocol.RecipientCode] = " 1000098765 ",
                [NhcxProtocol.CorrelationId] = "not-a-uuid",
                [NhcxProtocol.WorkflowId] = "  ",
                ["x-hcx-use_case"] = "Enhancement",
            };
            var h = NhcxProtocol.BuildProtectedHeaders(input, "v1/preauth/submit",
                () => new DateTimeOffset(2026, 9, 21, 12, 0, 5, TimeSpan.FromHours(5.5)));

            Assert.That(NhcxProtocol.GetString(h, NhcxProtocol.RecipientCode), Is.EqualTo("1000098765@hcx"));
            Assert.That(NhcxProtocol.IsId(NhcxProtocol.GetString(h, NhcxProtocol.CorrelationId)), Is.True);
            Assert.That(NhcxProtocol.GetString(h, NhcxProtocol.CorrelationId), Is.Not.EqualTo("not-a-uuid"));
            Assert.That(NhcxProtocol.IsId(NhcxProtocol.GetString(h, NhcxProtocol.ApiCallId)), Is.True);
            Assert.That(NhcxProtocol.GetString(h, NhcxProtocol.Status), Is.EqualTo("request.initiated"));
            Assert.That(NhcxProtocol.GetString(h, NhcxProtocol.Timestamp), Is.EqualTo("2026-09-21T12:00:05+0530"));
            Assert.That(h.ContainsKey(NhcxProtocol.WorkflowId), Is.False);
            Assert.That(h.ContainsKey(NhcxProtocol.SenderCode), Is.False);
            Assert.That(NhcxProtocol.GetString(h, "x-hcx-use_case"), Is.EqualTo("Enhancement"));
        }

        [Test]
        public void ResponsePath_DefaultsToResponseComplete()
        {
            var h = NhcxProtocol.BuildProtectedHeaders(new Dictionary<string, JsonNode?>(), "v1/paymentnotice/on_request");
            Assert.That(NhcxProtocol.GetString(h, NhcxProtocol.Status), Is.EqualTo("response.complete"));
        }

        [TestCase("v1/coverageeligibility/on_check", "coverageeligibility")]
        [TestCase("v1/insuranceplan/request", "insuranceplan")]
        [TestCase("/v1/preauth/submit/", "preauth")]
        [TestCase("v1/paymentnotice/on_request", "payment")]
        [TestCase("v1/on_status", "status")]
        [TestCase("v1/status", "status")]
        [TestCase("v1/error", "error")]
        public void EntityType_FollowsTheSpecTable(string path, string expected)
            => Assert.That(NhcxProtocol.EntityType(path), Is.EqualTo(expected));

        [Test]
        public void TargetUrl_DoesNotDoubleV1()
        {
            Assert.That(NhcxProtocol.TargetUrl("https://apisbx.abdm.gov.in/hcx/v1/", "v1/preauth/submit"),
                Is.EqualTo("https://apisbx.abdm.gov.in/hcx/v1/preauth/submit"));
            Assert.That(NhcxProtocol.TargetUrl("https://apisbx.abdm.gov.in/hcx", "/v1/claim/submit"),
                Is.EqualTo("https://apisbx.abdm.gov.in/hcx/v1/claim/submit"));
        }

        [Test]
        public void Codes_CompareWithOrWithoutSuffix()
        {
            Assert.That(NhcxProtocol.NormalizeCode("123"), Is.EqualTo("123@hcx"));
            Assert.That(NhcxProtocol.SameCode("123", "123@HCX"), Is.True);
            Assert.That(NhcxProtocol.NormalizeCode(""), Is.EqualTo(""));
        }

        [Test]
        public void AckTimestamp_HasMilliseconds()
            => Assert.That(NhcxProtocol.AckTimestamp(new DateTimeOffset(2023, 11, 6, 13, 22, 6, 42, TimeSpan.FromHours(5.5))),
                Is.EqualTo("06/11/2023 13:22:06:042"));
    }

    [TestFixture]
    public class NhcxJweTests
    {
        [Test]
        public void EncryptThenDecrypt_RoundTripsAndKeepsHeadersInClear()
        {
            using var key = RSA.Create(2048);
            var headers = new Dictionary<string, JsonNode?>
            {
                [NhcxProtocol.RecipientCode] = "1@hcx", ["typ"] = "JWE", ["alg"] = "none",
            };
            var jwe = NhcxJwe.Encrypt(Encoding.UTF8.GetBytes("{\"a\":1}"), key, headers);

            Assert.That(NhcxJwe.IsCompactJwe(jwe), Is.True);
            var hdr = NhcxJwe.ParseHeader(jwe);
            Assert.That(hdr["alg"]!.GetValue<string>(), Is.EqualTo("RSA-OAEP-256"));
            Assert.That(hdr["enc"]!.GetValue<string>(), Is.EqualTo("A256GCM"));
            Assert.That(hdr.ContainsKey("typ"), Is.False);
            Assert.That(hdr[NhcxProtocol.RecipientCode]!.GetValue<string>(), Is.EqualTo("1@hcx"));
            Assert.That(Encoding.UTF8.GetString(NhcxJwe.Decrypt(jwe, key)), Is.EqualTo("{\"a\":1}"));
        }

        [Test]
        public void Decrypt_WrongKeyFails()
        {
            using var key = RSA.Create(2048);
            using var other = RSA.Create(2048);
            var jwe = NhcxJwe.Encrypt(new byte[] { 1, 2, 3 }, key, new Dictionary<string, JsonNode?>());
            Assert.Throws<InvalidOperationException>(() => NhcxJwe.Decrypt(jwe, other));
        }

        [Test]
        public void Decrypt_AcceptsRsaOaepWithA256CbcHs512()
        {
            using var key = RSA.Create(2048);
            var plain = Encoding.UTF8.GetBytes("{\"resourceType\":\"Bundle\"}");
            var header = NhcxJwe.B64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RSA-OAEP\",\"enc\":\"A256CBC-HS512\"}"));
            var cek = RandomNumberGenerator.GetBytes(64);
            var iv = RandomNumberGenerator.GetBytes(16);
            using var aes = Aes.Create();
            aes.Key = cek[32..];
            var cipher = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
            var aad = Encoding.ASCII.GetBytes(header);
            var al = BitConverter.GetBytes((ulong)aad.Length * 8);
            if (BitConverter.IsLittleEndian) Array.Reverse(al);
            using var hmac = new HMACSHA512(cek[..32]);
            var mac = hmac.ComputeHash(aad.Concat(iv).Concat(cipher).Concat(al).ToArray());
            var compact = string.Join(".", header, NhcxJwe.B64Url(key.Encrypt(cek, RSAEncryptionPadding.OaepSHA1)),
                NhcxJwe.B64Url(iv), NhcxJwe.B64Url(cipher), NhcxJwe.B64Url(mac[..32]));

            Assert.That(NhcxJwe.Decrypt(compact, key), Is.EqualTo(plain));
        }

        [Test]
        public void Decrypt_OpensAFiftyMegabytePayload()
        {
            using var key = RSA.Create(2048);
            var big = new byte[50 * 1024 * 1024];
            RandomNumberGenerator.Fill(big.AsSpan(0, 4096));
            var jwe = NhcxJwe.Encrypt(big, key, new Dictionary<string, JsonNode?>());
            Assert.That(NhcxJwe.Decrypt(jwe, key).Length, Is.EqualTo(big.Length));
        }

        [Test]
        public void KeyParsing_AcceptsPkcs1Base64OfPemAndCertificates()
        {
            using var key = RSA.Create(2048);
            var pkcs1 = key.ExportRSAPrivateKeyPem();
            using (var k1 = NhcxJwe.ParsePrivateKey(pkcs1))
                Assert.That(NhcxJwe.Fingerprint(k1), Is.EqualTo(NhcxJwe.Fingerprint(key)));

            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()));
            using (var k2 = NhcxJwe.ParsePrivateKey(b64))
                Assert.That(NhcxJwe.Fingerprint(k2), Is.EqualTo(NhcxJwe.Fingerprint(key)));

            var certB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(NhcxTestKit.CertificatePem(key, "x")));
            using (var pub = NhcxJwe.ParsePublicKey(certB64))
                Assert.That(NhcxJwe.Fingerprint(pub), Is.EqualTo(NhcxJwe.Fingerprint(key)));

            Assert.Throws<InvalidOperationException>(() => NhcxJwe.ParsePublicKey("Invalid Certificate Found"));
        }
    }

    [TestFixture]
    public class NhcxLedgerTests
    {
        [Test]
        public void DayPrefix_MatchesTheSpecExample()
        {
            Assert.That(NhcxLedger.DayPrefix(new DateTime(2026, 8, 31)), Is.EqualTo("7UMV"));
            Assert.That(NhcxLedger.DayPrefix(new DateTime(2026, 8, 31)) + NhcxLedger.Encode(1, 4), Is.EqualTo("7UMV0001"));
            Assert.That(NhcxLedger.Decode("0001"), Is.EqualTo(1));
        }

        [Test]
        public async Task Record_AllocatesIdsInOrderWithinADay()
        {
            using var kit = new NhcxTestKit();
            var at = new DateTimeOffset(2026, 8, 31, 6, 0, 0, TimeSpan.Zero);
            var a = await kit.Gateway.Ledger.RecordAsync(new NhcxLedgerRecord { CreatedAt = at, Path = "v1/claim/submit", Status = "accepted" });
            var b = await kit.Gateway.Ledger.RecordAsync(new NhcxLedgerRecord { CreatedAt = at, Path = "v1/claim/submit", Status = "accepted" });
            Assert.That(a, Is.EqualTo("7UMV0001"));
            Assert.That(b, Is.EqualTo("7UMV0002"));
        }
    }

    [TestFixture]
    public class NhcxSendTests
    {
        [Test]
        public async Task Send_EncryptsToTheRecipientAndRecordsAccepted()
        {
            using var kit = new NhcxTestKit();
            var result = await kit.Gateway.SendFhirAsync("v1/preauth/submit", NhcxTestKit.Bundle(), "1000098765", workflowId: "12");

            Assert.That(result.Ok, Is.True);
            Assert.That(result.GatewayStatus, Is.EqualTo(202));
            Assert.That(result.Url, Is.EqualTo("https://nhcx.test/hcx/v1/preauth/submit"));
            Assert.That(result.LedgerId, Is.Not.Empty);

            var post = kit.Fake.Posts.Last(p => p.Url.EndsWith("/preauth/submit", StringComparison.Ordinal));
            Assert.That(post.Bearer, Is.EqualTo("Bearer tok-1"));
            var jwe = JsonNode.Parse(post.Body)!["payload"]!.GetValue<string>();
            Assert.That(JsonNode.Parse(post.Body)!["type"], Is.Null);
            var hdr = NhcxJwe.ParseHeader(jwe);
            Assert.That(hdr[NhcxProtocol.SenderCode]!.GetValue<string>(), Is.EqualTo(NhcxTestKit.Hospital));
            Assert.That(hdr[NhcxProtocol.RecipientCode]!.GetValue<string>(), Is.EqualTo(NhcxTestKit.Payer));
            Assert.That(hdr[NhcxProtocol.WorkflowId]!.GetValue<string>(), Is.EqualTo("12"));
            Assert.That(hdr[NhcxProtocol.CorrelationId]!.GetValue<string>(), Is.EqualTo(result.CorrelationId));
            var plain = JsonNode.Parse(NhcxJwe.Decrypt(jwe, kit.PayerKey))!;
            Assert.That(plain["resourceType"]!.GetValue<string>(), Is.EqualTo("Bundle"));

            using var scope = kit.Services.CreateScope();
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().NhcxLedger.SingleAsync();
            Assert.That(row.Status, Is.EqualTo("accepted"));
            Assert.That(row.Direction, Is.EqualTo("out"));
            Assert.That(row.Entity, Is.EqualTo("preauth"));
            Assert.That(row.CorrelationId, Is.EqualTo(result.CorrelationId));
        }

        [Test]
        public async Task Send_RefusedByNhcx_ReturnsNotOkAndRecordsRejected()
        {
            using var kit = new NhcxTestKit();
            kit.Fake.ExchangeStatus = 400;
            kit.Fake.ExchangeBody = "{\"error\":{\"code\":\"NHCX-1003\",\"message\":\"Recipient not found\"}}";
            var result = await kit.Gateway.SendFhirAsync("v1/claim/submit", NhcxTestKit.Bundle(), NhcxTestKit.Payer);

            Assert.That(result.Ok, Is.False);
            Assert.That(result.FailureMessage, Is.EqualTo("NHCX-1003: Recipient not found"));
            var state = await kit.Gateway.Ledger.DispatchAsync(result.TxnId);
            Assert.That(state.Status, Is.EqualTo("dispatch_failed"));
            Assert.That(state.ErrorCode, Is.EqualTo("GATEWAY_HTTP_400"));
        }

        [Test]
        public void Send_WithoutRecipient_FailsButNamesItsIds()
        {
            using var kit = new NhcxTestKit();
            var ex = Assert.ThrowsAsync<NhcxSendException>(() =>
                kit.Gateway.SendAsync("v1/claim/submit", new JsonObject { ["fhir"] = NhcxTestKit.Bundle() }));
            Assert.That(ex!.Code, Is.EqualTo("NO_RECIPIENT"));
            Assert.That(NhcxProtocol.IsId(ex.CorrelationId), Is.True);
            Assert.That(ex.LedgerId, Is.Not.Null);
        }

        [Test]
        public void Send_RecipientWithoutCertificate_FailsCertNotFound()
        {
            using var kit = new NhcxTestKit();
            var ex = Assert.ThrowsAsync<NhcxSendException>(() =>
                kit.Gateway.SendFhirAsync("v1/claim/submit", NhcxTestKit.Bundle(), "999@hcx"));
            Assert.That(ex!.Code, Is.EqualTo("CERT_NOT_FOUND"));
            Assert.That(ex.Message, Does.Contain("Invalid Certificate Found"));
        }

        [Test]
        public async Task Send_After401_RefreshesTheTokenOnce()
        {
            using var kit = new NhcxTestKit();
            kit.Fake.FailNextExchangeWith401 = 1;
            var result = await kit.Gateway.SendFhirAsync("v1/claim/submit", NhcxTestKit.Bundle(), NhcxTestKit.Payer);
            Assert.That(result.Ok, Is.True);
            Assert.That(kit.Fake.SessionCalls, Is.EqualTo(2));
        }

        [Test]
        public async Task Send_OnAResponsePath_ThreadsTheLastInboundRequest()
        {
            using var kit = new NhcxTestKit();
            var corr = Guid.NewGuid().ToString();
            await kit.Gateway.ReceiveAsync("v1/paymentnotice/request", kit.InboundBody(NhcxTestKit.Bundle("PaymentNotice"), correlationId: corr), null, null);

            var result = await kit.Gateway.SendFhirAsync("v1/paymentnotice/on_request", NhcxTestKit.Bundle("PaymentReconciliation"), NhcxTestKit.Payer);
            Assert.That(result.CorrelationId, Is.EqualTo(corr));
            var post = kit.Fake.Posts.Last(p => p.Url.EndsWith("/on_request", StringComparison.Ordinal));
            Assert.That(JsonNode.Parse(post.Body)!["type"]!.GetValue<string>(), Is.EqualTo("JWEPayload"));
        }

        [Test]
        public void Send_WhenClosed_IsRefusedClearly()
        {
            using var kit = new NhcxTestKit(enabled: false);
            var ex = Assert.ThrowsAsync<NhcxSendException>(() =>
                kit.Gateway.SendFhirAsync("v1/claim/submit", NhcxTestKit.Bundle(), NhcxTestKit.Payer));
            Assert.That(ex!.Message, Does.StartWith("The NHCX gateway is not available"));
        }
    }

    [TestFixture]
    public class NhcxReceiveTests
    {
        [Test]
        public async Task Receive_DecryptsAndHandsTheMessageToTheDoor()
        {
            using var kit = new NhcxTestKit();
            var corr = Guid.NewGuid().ToString();
            var answer = await kit.Gateway.ReceiveAsync("v1/preauth/on_submit", kit.InboundBody(NhcxTestKit.Bundle("ClaimResponse"), correlationId: corr), "3.109.99.210", null);

            Assert.That(answer.Status, Is.EqualTo(202));
            Assert.That(answer.Body["result"]!["entity_type"]!.GetValue<string>(), Is.EqualTo("preauth"));
            Assert.That(answer.Body["result"]!["protocol_status"]!.GetValue<string>(), Is.EqualTo("request.queued"));
            Assert.That(answer.LedgerId, Is.Not.Null);

            Assert.That(RecordingDoor.Calls, Has.Count.EqualTo(1));
            var (env, delivery) = RecordingDoor.Calls[0];
            Assert.That(delivery.CorrelationId, Is.EqualTo(corr));
            Assert.That(delivery.Participant, Is.EqualTo(NhcxTestKit.Hospital));
            Assert.That(delivery.Redelivery, Is.False);
            Assert.That(delivery.Type, Is.EqualTo("preauth"));
            Assert.That(env["fhir"]!["entry"]![0]!["resource"]!["resourceType"]!.GetValue<string>(), Is.EqualTo("ClaimResponse"));
        }

        [Test]
        public async Task Receive_SameApiCallIdTwice_IsFlaggedAsRedelivery()
        {
            using var kit = new NhcxTestKit();
            var api = Guid.NewGuid().ToString();
            await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle(), apiCallId: api), null, null);
            await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle(), apiCallId: api), null, null);
            Assert.That(RecordingDoor.Calls[1].Delivery.Redelivery, Is.True);
        }

        [Test]
        public async Task Receive_ForAnotherParticipant_IsRefusedWrongRecipient()
        {
            using var kit = new NhcxTestKit();
            var answer = await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle(), recipient: "555@hcx"), null, "rid-1");
            Assert.That(answer.Status, Is.EqualTo(400));
            Assert.That(answer.Body["error"]!["code"]!.GetValue<string>(), Is.EqualTo("WRONG_RECIPIENT"));
            Assert.That(answer.Body["request_id"]!.GetValue<string>(), Is.EqualTo("rid-1"));
            Assert.That(RecordingDoor.Calls, Is.Empty);
        }

        [Test]
        public async Task Receive_NoKeyOpensIt_IsRefusedDecryptFailed()
        {
            using var kit = new NhcxTestKit();
            using var stranger = RSA.Create(2048);
            var answer = await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle(), toKey: stranger), null, null);
            Assert.That(answer.Status, Is.EqualTo(422));
            Assert.That(answer.Body["error"]!["code"]!.GetValue<string>(), Is.EqualTo("DECRYPT_FAILED"));
        }

        [Test]
        public async Task Receive_DoorFails_Answers502SoNhcxRedelivers()
        {
            using var kit = new NhcxTestKit();
            RecordingDoor.Throw = true;
            var answer = await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle()), null, null);
            Assert.That(answer.Status, Is.EqualTo(502));
            Assert.That(answer.Body["error"]!["code"]!.GetValue<string>(), Is.EqualTo("RECEIVE_FAILED"));
            var state = await kit.Gateway.Ledger.DispatchAsync(answer.LedgerId);
            Assert.That(state.Status, Is.EqualTo("delivery_failed"));
        }

        [Test]
        public async Task Receive_ProtocolResponse_IsHandedOnUnencrypted()
        {
            using var kit = new NhcxTestKit();
            var body = new JsonObject
            {
                [NhcxProtocol.CorrelationId] = Guid.NewGuid().ToString(),
                [NhcxProtocol.Status] = "response.error",
                ["x-hcx-error_details"] = new JsonObject { ["code"] = "ERR_INVALID_PAYLOAD" },
            };
            var answer = await kit.Gateway.ReceiveAsync("v1/preauth/on_submit", Encoding.UTF8.GetBytes(body.ToJsonString()), null, null);
            Assert.That(answer.Status, Is.EqualTo(202));
            Assert.That(RecordingDoor.Calls.Single().Delivery.PayloadKind, Is.EqualTo("protocol"));
        }

        [Test]
        public async Task Receive_NotJson_IsRefusedInvalidBody()
        {
            using var kit = new NhcxTestKit();
            var answer = await kit.Gateway.ReceiveAsync("v1/claim/on_submit", Encoding.UTF8.GetBytes("hello"), null, null);
            Assert.That(answer.Status, Is.EqualTo(400));
            Assert.That(answer.Body["error"]!["code"]!.GetValue<string>(), Is.EqualTo("INVALID_BODY"));
        }

        [Test]
        public async Task Receive_WhenClosed_Answers202Unmatched()
        {
            using var kit = new NhcxTestKit(enabled: false);
            var answer = await kit.Gateway.ReceiveAsync("v1/claim/on_submit", kit.InboundBody(NhcxTestKit.Bundle()), null, null);
            Assert.That(answer.Status, Is.EqualTo(202));
            Assert.That(answer.Body["outcome"]!.GetValue<string>(), Is.EqualTo("unmatched"));
        }

        [Test]
        public void Open_WithoutAPrivateKey_StaysClosedWithTheCause()
        {
            using var kit = new NhcxTestKit(o => o.Participant.PrivateKey = "");
            Assert.That(kit.Gateway.IsOpen, Is.False);
            Assert.That(kit.Gateway.OpenError, Does.Contain("participant.privateKey is required"));
            Assert.That(kit.Gateway.Health()["gateway"]!.GetValue<string>(), Is.EqualTo("unavailable"));
        }
    }
}
