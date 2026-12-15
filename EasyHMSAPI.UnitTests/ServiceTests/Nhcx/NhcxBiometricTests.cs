using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    /// <summary>ABDM's biometric service, answered from a script; every call is kept.</summary>
    public sealed class FakeBioService : INhcxBioService
    {
        public List<(HttpMethod Method, string Url, JsonNode? Body, IDictionary<string, string> Headers)> Calls { get; } = new();
        public Queue<(int, string)> Answers { get; } = new();

        public Task<(int Status, string Body)> SendAsync(HttpMethod method, string url, JsonNode? body, IDictionary<string, string> headers, CancellationToken ct)
        {
            Calls.Add((method, url, body?.DeepClone(), new Dictionary<string, string>(headers)));
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : (500, "{\"message\":\"no answer scripted\"}"));
        }

        public FakeBioService Then(string json, int status = 200) { Answers.Enqueue((status, json)); return this; }
    }

    public partial class NhcxPreauthFlowTests
    {
        private const string Tokens = "{\"authResult\":\"success\",\"message\":\"Authenticated\",\"token\":\"user-tok\",\"expiresIn\":1800,\"refreshToken\":\"ref-tok\",\"refreshExpiresIn\":1296000,\"accounts\":[{\"ABHANumber\":\"91-7034-1237-4240\"}]}";

        private static NhcxBiometrics Bio(Rig r, FakeBioService fake)
            => new(r.Db, r.Kit.Gateway, r.Draft, fake, NullLogger<NhcxBiometrics>.Instance);

        private static void ConsentForm(Rig r, NhcxClaim c)
        {
            var plan = r.Db.NhcxClaimPlans.Single(p => p.ClaimId == c.Id);
            r.Db.NhcxClaimPlanForms.Add(new NhcxClaimPlanForm
            {
                PlanId = plan.Id, Url = "https://payer.gov.in/policy/questionnaire/100024", Title = "Authentication Consent", Kind = "questionnaire",
                ItemsJson = "[{\"linkId\":\"100095\",\"type\":\"choice\",\"text\":\"Remarks\",\"options\":[\"Agreed\"]}]",
            });
            r.Db.SaveChanges();
        }

        [Test]
        public async Task Fingerprint_InitThenVerify_AndTheTokenRidesOnThePreauth_InPlaceOfTheConsent()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                ConsentForm(r, c);
                var fake = new FakeBioService().Then("{\"txnId\":\"t-1\",\"message\":\"Place the finger\"}").Then(Tokens);
                var bio = Bio(r, fake);
                var view = await bio.ViewAsync(c, "Preauth", default);
                Assert.That((view.Required, view.Stage, view.Preauth), Is.EqualTo((true, "Preauth", (NhcxBioAttempt?)null)));

                var step = await bio.InitAsync(c, "Preauth", "fingerprint", "Desk User", default);
                var init = fake.Calls.Single();
                Assert.That(init.Url, Does.EndWith("/hcx/abha/biometric/auth/init"));
                Assert.That((init.Headers["process"], init.Headers["payerid"]), Is.EqualTo(("Preauth", NhcxTestKit.Payer)));
                Assert.That(init.Body!["loginId"]!.ToString(), Is.EqualTo("91-7034-1237-4240"), "the ABHA with hyphens");
                Assert.That(init.Body!["scope"]!.AsArray().Select(x => x!.ToString()), Is.EqualTo(new[] { "abha-login", "aadhaar-bio-verify" }));
                Assert.That((step.Attempt.Status, step.QrUrl), Is.EqualTo(("initiated", (string?)null)));

                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.VerifyAsync(c, step.Attempt.Id, " ", null, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Capture the fingerprint on the device and send its PID block."));
                Assert.That((await r.Db.NhcxBiometricAuths.SingleAsync()).Status, Is.EqualTo("initiated"), "a desk refusal leaves the attempt as it was");

                var done = await bio.VerifyAsync(c, step.Attempt.Id, "<PidData/>", null, null, default);
                Assert.That(done.Message, Is.EqualTo("Beneficiary verified by fingerprint."));
                var verify = fake.Calls.Last();
                Assert.That(verify.Body!["authData"]!["bio"]!["fingerPrintAuthPid"]!.ToString(), Is.EqualTo("<PidData/>"));
                Assert.That(verify.Body!["authData"]!["bio"]!["txnId"]!.ToString(), Is.EqualTo("t-1"));
                view = await bio.ViewAsync(c, "Preauth", default);
                Assert.That((view.Preauth!.TokenValid, view.Preauth.Refreshable, view.Discharge), Is.EqualTo((true, true, (NhcxBioAttempt?)null)));
                Assert.That(System.Text.Json.JsonSerializer.Serialize(view), Does.Not.Contain("user-tok").And.Not.Contain("ref-tok"), "no token leaves the server");

                Assert.That((await r.Draft.LegFormsAsync(c, default)).Any(f => f.Consent), Is.False, "a token and a consent are not both sent");
                await r.Preauths.SubmitAsync(c, null, default);
                var (headers, fhir) = LastSend(r.Kit, "preauth/submit");
                Assert.That(headers["x-hcx-user-token"]!.ToString(), Is.EqualTo("user-tok"));
                Assert.That(fhir["entry"]!.AsArray().Any(e => e!["resource"]!["resourceType"]!.ToString() == "QuestionnaireResponse"), Is.False);
            }
        }

        [Test]
        public async Task Face_QrCode_ThenCapture_ThenTheSealedAadhaar_ReadsTheV2Shape()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var fake = new FakeBioService().Then("{\"txnId\":\"f-1\"}").Then("{\"status\":\"PENDING\"}").Then("{\"status\":\"COMPLETE\"}")
                    .Then("{\"tokens\":{\"token\":\"face-tok\",\"expiresIn\":\"1800\",\"refreshToken\":\"face-ref\",\"refreshExpiresIn\":\"1296000\"},\"ABHAProfile\":{\"ABHANumber\":\"91703412374240\"}}");
                var bio = Bio(r, fake);
                var step = await bio.InitAsync(c, null, "FACE_AUTH", null, default);
                Assert.That(step.QrUrl, Is.EqualTo("https://phrsbx.abdm.gov.in/face-auth?txnId=f-1"));
                var init = fake.Calls.Single();
                Assert.That(init.Url, Does.EndWith("/abdmproxy/abha/biometric/faceauth/init"));
                Assert.That(init.Headers.ContainsKey("REQUEST-ID") && init.Headers.ContainsKey("TIMESTAMP"), Is.True);
                Assert.That(init.Headers.ContainsKey("process"), Is.False);

                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.VerifyAsync(c, step.Attempt.Id, null, "c2VhbGVk", "9999999999", default));
                Assert.That(ex!.Message, Is.EqualTo("The face capture is not complete yet; wait for the patient to finish the scan on their phone."));
                Assert.That((await bio.CaptureAsync(c, step.Attempt.Id, default)).CaptureStatus, Is.EqualTo("PENDING"));
                Assert.That((await bio.CaptureAsync(c, step.Attempt.Id, default)).Attempt.Status, Is.EqualTo("captured"));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.VerifyAsync(c, step.Attempt.Id, null, "123412341234", "9999999999", default));
                Assert.That(ex!.Message, Is.EqualTo("Seal the Aadhaar number in the page before sending it; a number in clear is not accepted."));

                var done = await bio.VerifyAsync(c, step.Attempt.Id, null, "c2VhbGVk", "99999-99999", default);
                Assert.That(done.Message, Is.EqualTo("Beneficiary verified by face."));
                var verify = fake.Calls.Last();
                Assert.That(verify.Url, Does.EndWith("/v2/auth/verify"));
                Assert.That((verify.Body!["authData"]!["face"]!["aadhaar"]!.ToString(), verify.Body!["authData"]!["face"]!["mobile"]!.ToString()), Is.EqualTo(("c2VhbGVk", "9999999999")));
                var row = await r.Db.NhcxBiometricAuths.SingleAsync();
                Assert.That((row.Status, row.UserToken, row.RefreshToken), Is.EqualTo(("verified", "face-tok", "face-ref")));
                Assert.That(row.TokenExpiresAt, Is.GreaterThan(DateTimeOffset.UtcNow.AddMinutes(29)), "expiries sent as strings are read");
            }
        }

        [Test]
        public async Task ServiceRefusal_FailsTheAttempt_AndNoAbha_RefusesFingerprintBeforeAnyCall()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var fake = new FakeBioService().Then("{\"txnId\":\"t-9\"}").Then("{\"error\":{\"code\":\"K-547\",\"message\":\"Invalid PID\"}}", 400);
                var bio = Bio(r, fake);
                var step = await bio.InitAsync(c, "Preauth", "IRIS", null, default);
                Assert.That(fake.Calls[0].Body!["scope"]![1]!.ToString(), Is.EqualTo("aadhaar-iris-verify"));
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.VerifyAsync(c, step.Attempt.Id, "<PidData/>", null, null, default));
                Assert.That(ex!.Message, Is.EqualTo("K-547: Invalid PID"));
                Assert.That(fake.Calls.Last().Body!["authData"]!["iris"]!["irisAuthPid"], Is.Not.Null);
                var view = await bio.ViewAsync(c, null, default);
                Assert.That((view.Attempts.Single().Status, view.Attempts.Single().Message, view.Required), Is.EqualTo(("failed", "K-547: Invalid PID", true)), "the PMJAY plan asks for the Aadhaar proof (ADN)");
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.VerifyAsync(c, step.Attempt.Id, "<PidData/>", null, null, default));
                Assert.That(ex!.Message, Is.EqualTo("That authentication attempt cannot be verified any more; start a new one."));

                c.AbhaNumber = null;
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.InitAsync(c, "Preauth", "FINGERPRINT", null, default));
                Assert.That(ex!.Message, Is.EqualTo("A fingerprint or iris authentication names the ABHA number, 14 digits."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await bio.InitAsync(c, "Admission", "FINGERPRINT", null, default));
                Assert.That(ex!.Message, Is.EqualTo("Choose the stage of the stay: Preauth or Discharge."));
                Assert.That(fake.Calls.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task LapsedUserToken_IsRefreshedBeforeTheSend_AndALapsedRefreshTokenMeansAuthenticatingAgain()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var now = DateTimeOffset.UtcNow;
                var row = new NhcxBiometricAuth
                {
                    ClaimId = c.Id, PayerCode = NhcxTestKit.Payer + "@hcx", Stage = "Preauth", Method = "FINGERPRINT", Status = "verified",
                    AbhaNumber = "91703412374240", UserToken = "old", TokenExpiresAt = now.AddMinutes(-5), RefreshToken = "r1",
                    RefreshExpiresAt = now.AddDays(3), VerifiedAt = now.AddHours(-1), CreatedAt = now.AddHours(-1), UpdatedAt = now,
                };
                r.Db.NhcxBiometricAuths.Add(row);
                r.Db.SaveChanges();
                var fake = new FakeBioService().Then("{\"token\":\"new\",\"expiresIn\":1800,\"refreshToken\":\"r2\",\"refreshExpiresIn\":1296000}");
                var headers = await NhcxBiometrics.SendHeadersAsync(r.Db, r.Kit.Options, fake, c, "Preauth", null, default);
                Assert.That(headers["x-hcx-user-token"], Is.EqualTo("new"));
                Assert.That(fake.Calls.Single().Headers["R-token"], Is.EqualTo("Bearer r1"));
                Assert.That((row.RefreshToken, row.RefreshExpiresAt > now.AddDays(14)), Is.EqualTo(("r2", true)), "a new refresh token runs fifteen days from now");
                Assert.That(await NhcxBiometrics.SendHeadersAsync(r.Db, r.Kit.Options, fake, c, "Discharge", null, default), Is.Empty, "a pre-authorisation token never serves the claim");

                row.TokenExpiresAt = now.AddMinutes(-1);
                row.RefreshExpiresAt = now.AddMinutes(-1);
                r.Db.SaveChanges();
                Assert.That(await NhcxBiometrics.SendHeadersAsync(r.Db, r.Kit.Options, fake, c, "Preauth", null, default), Is.Empty);
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await Bio(r, fake).RefreshAsync(c, row.Id, default));
                Assert.That(ex!.Message, Is.EqualTo("The refresh token has lapsed; authenticate the beneficiary again."));
            }
        }

        [Test]
        public async Task BeforeAdmission_TheAttemptIsTheCases_AndLinkingTheAdmissionHandsItToThePatient()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var bio = Bio(r, new FakeBioService().Then("{\"txnId\":\"t-1\"}").Then(Tokens));
                var step = await bio.InitAsync(c, "Preauth", "FINGERPRINT", null, default);
                await bio.VerifyAsync(c, step.Attempt.Id, "<PidData/>", null, null, default);
                var patient = Guid.NewGuid();
                await NhcxBiometrics.OnAdmissionLinkedAsync(r.Db, c, patient, default);
                c.PatientId = patient;
                Assert.That((await r.Db.NhcxBiometricAuths.SingleAsync()).PatientId, Is.EqualTo(patient));
                Assert.That((await bio.ViewAsync(c, "Preauth", default)).Preauth, Is.Not.Null, "now the patient's");
                Assert.That(NhcxBiometrics.SamePayer("1000003538@hcx", "1000003538"), Is.True);
                Assert.That(NhcxBiometrics.SamePayer("1000003538@hcx", "1000003539@hcx"), Is.False);
            }
        }

        [Test]
        public async Task NextAction_AsksForTheAuthentication_WhereProofIsRequired()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                c.Status = "eligible";
                c.PreauthTotal = 18600;
                r.Db.SaveChanges();
                var payers = new NhcxPayerConfigs(r.Db, r.Kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
                var q = new NhcxClaimQueries(r.Db, r.Kit.Options, payers);
                Assert.That((await q.ViewAsync(c, default)).Next.First().Label, Is.EqualTo("Authenticate the beneficiary"));
                var bio = Bio(r, new FakeBioService().Then("{\"txnId\":\"t-1\"}").Then(Tokens));
                var step = await bio.InitAsync(c, "Preauth", "FINGERPRINT", null, default);
                await bio.VerifyAsync(c, step.Attempt.Id, "<PidData/>", null, null, default);
                Assert.That((await q.ViewAsync(c, default)).Next.Any(n => n.Label == "Authenticate the beneficiary"), Is.False);
            }
        }
    }
}
