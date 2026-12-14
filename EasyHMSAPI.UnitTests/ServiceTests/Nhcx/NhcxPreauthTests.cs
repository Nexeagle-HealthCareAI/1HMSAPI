using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Nhcx.Settings;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    [TestFixture]
    public class NhcxClaimBundleTests
    {
        private static NhcxClaimInput Input(Action<NhcxClaimInput>? change = null)
        {
            var d = new NhcxClaimInput
            {
                Kind = "preauth",
                ClaimNo = "NM-26-000001",
                AdmissionDate = new DateTime(2026, 12, 20),
                EndDate = new DateTime(2026, 12, 23),
                Created = new DateTimeOffset(2026, 12, 15, 4, 30, 0, TimeSpan.Zero),
                Patient = new NhcxClaimPatient("MD5SLS4X5", "91-7034-1237-4240", "Test Member", "+91 98765 43210", "Female", "1980-01-01"),
                Facility = new NhcxFacilityRef("IN1010000001", "Test Hospital"),
                Payer = new NhcxPayerRef("1000098765@hcx", "Test Payer"),
                PolicyCode = "PMJAY/BR",
                Diagnoses = new[] { new NhcxDx("A90", "Dengue fever [classical dengue]", null, null, "provisional"), new NhcxDx("R50.9", "Fever, unspecified", "386661006", "Fever", "final") },
                CareTeam = new[] { new NhcxCareMember("71-1234-5678-9012", "Dr A", "MBBS, MS (Ortho)", null, "Orthopaedics"), new NhcxCareMember("D2", "Dr B", "MBBS", null, null) },
                Lines = new[]
                {
                    new NhcxClaimLineIn("Procedure", "MG004A", "Dengue fever", "MG", "General Medicine", 1, 0, null, 1, "Conservative"),
                    new NhcxClaimLineIn("Stratification", "STRAT006c", "ICU - Without Ventilator", "MG", "General Medicine", 1, 3600, "MG004A", 2, null),
                    new NhcxClaimLineIn("Procedure", "SB043F", "Hand amputation", "SG", "General Surgery", 1, 18600, null, 3, "Surgical"),
                    new NhcxClaimLineIn("Implant", "IMP01", "Plate", "SG", "General Surgery", 2, 4000, null, 4, null),
                },
                ProgrammeCode = "AB-PMJAY",
                ProgrammeDisplay = "Ayushman Bharat Pradhan Mantri Jan Arogya Yojana (AB-PMJAY)",
                Factors = new[] { 1m, 0.5m, 0.25m },
                Documents = new[] { new NhcxDocIn("MAND0409", "INV", "Investigations", "application/pdf", new byte[] { 1, 2, 3 }), new NhcxDocIn("MAND9999", null, "Odd one", "image/png", new byte[] { 4 }) },
                KnownDocumentCodes = new HashSet<string>(new[] { "MAND0409", "CD" }, StringComparer.OrdinalIgnoreCase),
                Forms = new[]
                {
                    new NhcxFormIn("https://payer.gov.in/policy/questionnaire/100020", "Admission Details", "questionnaire", new[]
                    {
                        new NhcxAnswerIn("100075", "Admission Date", "dateTime", "2026-12-20", null),
                        new NhcxAnswerIn("100073", "Admission Type", "choice", "PLANNED", null),
                    }),
                    new NhcxFormIn("https://payer.gov.in/policy/stgquestionnaire/1", "STG", "stgquestionnaire", Array.Empty<NhcxAnswerIn>()),
                },
            };
            change?.Invoke(d);
            return d;
        }

        private static JsonObject Res(JsonObject b, string path) => b["entry"]!.AsArray().First(e => e!["fullUrl"]!.ToString() == "https://nhcx.abdm.gov.in" + path)!["resource"]!.AsObject();

        [Test]
        public void PreauthBundle_HasF8sEntriesInOrder_AndEveryListElementCarriesAnId()
        {
            var b = NhcxFhir.ClaimBundle(Input());
            Assert.That(b["id"]!.ToString(), Is.EqualTo("preauth-request-generic"));
            var urls = b["entry"]!.AsArray().Select(e => e!["fullUrl"]!.ToString().Replace("https://nhcx.abdm.gov.in", "")).ToArray();
            Assert.That(urls, Is.EqualTo(new[] { "/preauth/request", "/patient", "/provider", "/payer", "/coverage", "/practitioner", "/practitioner/2",
                "/procedure/1", "/procedure/2", "/questionnaireresponse/1" }), "a form with no answer is left out entirely");
            var claim = Res(b, "/preauth/request");
            Assert.That((claim["id"]!.ToString(), claim["use"]!.ToString()), Is.EqualTo(("NM-26-000001", "preauthorization")));
            Assert.That(claim["billablePeriod"]!["start"]!.ToString(), Is.EqualTo("2026-12-20T00:00:00+05:30"));
            Assert.That(claim["created"]!.ToString(), Is.EqualTo("2026-12-15T10:00:00+05:30"));
            Assert.That(claim["total"]!["value"]!.ToJsonString(), Is.EqualTo("26200"));
            Assert.That(claim["insurance"]![0]!["preAuthRef"], Is.Null);
        }

        [Test]
        public void Items_ImplantsFirst_TiersRideOnTheirProcedure_FactorsByRank()
        {
            var claim = Res(NhcxFhir.ClaimBundle(Input()), "/preauth/request");
            var items = claim["item"]!.AsArray();
            Assert.That(items.Select(i => i!["productOrService"]!["coding"]![0]!["code"]!.ToString()), Is.EqualTo(new[] { "IMP01", "MG004A", "SB043F" }));
            Assert.That(items.All(i => i!["id"] != null && i["programCode"]![0]!["coding"]![0]!["code"]!.ToString() == "AB-PMJAY"), Is.True);
            var dengue = items[1]!;
            Assert.That(dengue["modifier"]![0]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("STRAT006c"));
            Assert.That(dengue["modifier"]![0]!["coding"]![0]!["system"], Is.Null);
            Assert.That(dengue["net"]!["value"]!.ToJsonString(), Is.EqualTo("3600"), "the tier's rate is inside its procedure's net");
            Assert.That(dengue["factor"]!.ToJsonString(), Is.EqualTo("0.5"), "ranked by its own line amount, tiers not counted");
            Assert.That(items[2]!["factor"]!.ToJsonString(), Is.EqualTo("1"));
            Assert.That(items[0]!["factor"], Is.Null, "implants carry no factor");
            Assert.That(items[0]!["unitPrice"]!["value"]!.ToJsonString(), Is.EqualTo("2000"));
            Assert.That(items[0]!["procedureSequence"]!.AsArray().Count, Is.EqualTo(2), "an implant lists every procedure");
            Assert.That(claim["procedure"]![1]!["type"]![0]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("surgical"));
            Assert.That(items.All(i => i!["informationSequence"] == null), Is.True);

            var generic = Res(NhcxFhir.ClaimBundle(Input(d => { d.ProgrammeCode = null; d.Factors = Array.Empty<decimal>(); })), "/preauth/request");
            Assert.That(generic["item"]!.AsArray().All(i => i!["factor"] == null && i["programCode"] == null), Is.True);
        }

        [Test]
        public void Diagnoses_CareTeam_Patient_Practitioners()
        {
            var b = NhcxFhir.ClaimBundle(Input());
            var claim = Res(b, "/preauth/request");
            var dx = claim["diagnosis"]!.AsArray();
            Assert.That(dx[0]!["diagnosisCodeableConcept"]!["coding"]!.AsArray().Count, Is.EqualTo(1), "ICD-10 alone without a mapping");
            Assert.That(dx[1]!["diagnosisCodeableConcept"]!["coding"]![0]!["system"]!.ToString(), Is.EqualTo("http://hl7.org/fhir/sid/icd-10"), "ICD-10 first");
            Assert.That(dx[1]!["diagnosisCodeableConcept"]!["coding"]![1]!["code"]!.ToString(), Is.EqualTo("386661006"));
            Assert.That(dx[1]!["type"]![0]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("89100005"));
            Assert.That(claim["careTeam"]![1]!["role"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("assist"));
            Assert.That(claim["careTeam"]![0]!["qualification"]!["text"]!.ToString(), Is.EqualTo("Orthopaedics"));

            var patient = Res(b, "/patient");
            Assert.That(patient["identifier"]!.AsArray().Select(i => i!["type"]!["coding"]![0]!["code"]!.ToString()), Is.EqualTo(new[] { "PMJAY", "ABHA", "MB" }));
            Assert.That(patient["identifier"]![1]!["value"]!.ToString(), Is.EqualTo("91703412374240"));
            Assert.That((patient["telecom"]![0]!["value"]!.ToString(), patient["gender"]!.ToString()), Is.EqualTo(("9876543210", "female")));
            var doctor = Res(b, "/practitioner");
            Assert.That(doctor["qualification"]![0]!["code"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("MS"));
            Assert.That(doctor["identifier"]![1]!["system"]!.ToString(), Is.EqualTo("https://hpr.abdm.gov.in"));
            Assert.That(NhcxFhir.Degree("M.S.").Code, Is.EqualTo("MD"), "an inner dot survives");
            Assert.That(NhcxFhir.Degree("BSc Nursing").Code, Is.EqualTo("RN"));
        }

        [Test]
        public void SupportingInfo_DocumentsThenAdmissionThenForms_UnknownCodesGoAsAtt()
        {
            var claim = Res(NhcxFhir.ClaimBundle(Input()), "/preauth/request");
            var info = claim["supportingInfo"]!.AsArray();
            Assert.That(info.Select(i => i!["code"]!["coding"]![0]!["code"]!.ToString()), Is.EqualTo(new[] { "MAND0409", "ATT", "ADDD", "EDT", "ODN" }));
            Assert.That(info[0]!["valueAttachment"]!["data"]!.ToString(), Is.EqualTo("AQID"));
            Assert.That(info[1]!["category"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("INV"), "no category goes as INV");
            Assert.That(info[4]!["valueReference"]!["reference"]!.ToString(), Is.EqualTo("https://nhcx.abdm.gov.in/questionnaireresponse/1"));
            Assert.That(info.Select(i => i!["sequence"]!.GetValue<int>()), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
            var qr = Res(NhcxFhir.ClaimBundle(Input()), "/questionnaireresponse/1");
            Assert.That(qr["item"]![0]!["answer"]![0]!["valueDateTime"]!.ToString(), Is.EqualTo("2026-12-20T00:00:00+05:30"));
            Assert.That(qr["item"]![1]!["answer"]![0]!["valueString"]!.ToString(), Is.EqualTo("PLANNED"));
        }

        [Test]
        public void QueryAnswer_GoesOnTheQueryUpdateAnchor_WithTheReply()
        {
            var b = NhcxFhir.ClaimBundle(Input(d => { d.Kind = "preauth_query_response"; d.Reply = "Reports attached."; }));
            Assert.That(b["id"]!.ToString(), Is.EqualTo("preauth-queryupdate-request-generic"));
            var cqd = Res(b, "/preauth/queryupdate")["supportingInfo"]!.AsArray().Single(i => i!["code"]!["coding"]![0]!["code"]!.ToString() == "CQD");
            Assert.That(cqd!["valueString"]!.ToString(), Is.EqualTo("Reports attached."));
            Assert.Throws<NhcxBundleException>(() => NhcxFhir.ClaimBundle(Input(d => d.Kind = "preauth_query_response")));
        }

        [Test]
        public void ClaimResponse_ReadsAmountsByCategory_TheQueryNote_AndTheStatus()
        {
            var v = NhcxFhir.ReadClaimResponse(NhcxPreauthReplies.Response("complete", "approved", 15000));
            Assert.That((v.Outcome, v.Adjudication, v.ApprovedAmount, v.SubmittedAmount, v.PreauthRef), Is.EqualTo(("complete", "approved", (decimal?)15000m, (decimal?)18600m, "PA-1")));
            Assert.That(NhcxFhir.StatusOn("21", "response.complete", v), Is.EqualTo("approved"));
            Assert.That(NhcxFhir.StatusOn("20", "response.complete", v), Is.EqualTo("submitting"), "workflow 20 is an acknowledgement whatever the bundle says");

            var q = NhcxFhir.ReadClaimResponse(NhcxPreauthReplies.Response("partial", "queried", null, reason: ":Upload X-ray|null|.| Need ICP"));
            Assert.That(q.QueryNote, Is.EqualTo("Upload X-ray · Need ICP"));
            Assert.That(NhcxFhir.StatusOn(null, null, q), Is.EqualTo("queried"));
            Assert.That(NhcxFhir.StatusOn(null, null, NhcxFhir.ReadClaimResponse(NhcxPreauthReplies.Response("complete", "rejected", null))), Is.EqualTo("rejected"));
            Assert.That(NhcxFhir.StatusOn(null, "response.error", v), Is.EqualTo("error"));
            Assert.Throws<NhcxRejectedException>(() => NhcxFhir.ReadClaimResponse(new JsonObject { ["entry"] = new JsonArray() }));
        }
    }

    public static class NhcxPreauthReplies
    {
        public static JsonObject Response(string outcome, string adjudication, decimal? approved, string? reason = null)
        {
            var cr = new JsonObject
            {
                ["resourceType"] = "ClaimResponse",
                ["outcome"] = outcome,
                ["disposition"] = "Decided",
                ["preAuthRef"] = "PA-1",
                ["adjudication"] = new JsonArray(new JsonObject
                {
                    ["category"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "status" }) },
                    ["reason"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = adjudication }) },
                }),
                ["total"] = new JsonArray(new JsonObject
                {
                    ["category"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "submitted" }) },
                    ["amount"] = new JsonObject { ["value"] = 18600 },
                }),
            };
            if (approved.HasValue)
                cr["total"]!.AsArray().Add(new JsonObject
                {
                    ["category"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "benefit" }) },
                    ["amount"] = new JsonObject { ["value"] = approved.Value },
                });
            if (reason != null)
                cr["item"] = new JsonArray(new JsonObject
                {
                    ["itemSequence"] = 1,
                    ["adjudication"] = new JsonArray(new JsonObject
                    {
                        ["category"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "reason" }) },
                        ["reason"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "q", ["display"] = reason }) },
                    }),
                });
            return new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray(new JsonObject { ["resource"] = cr }) };
        }
    }

    [TestFixture]
    public partial class NhcxPreauthFlowTests
    {
        private readonly Guid _hospital = Guid.NewGuid();
        private readonly Guid _doctor = Guid.NewGuid();

        private sealed record Rig(NhcxTestKit Kit, AppDbContext Db, NhcxPlans Plans, NhcxLines Lines, NhcxPreauthDraft Draft, NhcxPreauths Preauths) : IDisposable
        {
            public void Dispose() { Db.Dispose(); Kit.Dispose(); }
        }

        private async Task<(Rig R, NhcxClaim C)> Setup(string payerKind = "pvt", bool withDetails = true)
        {
            var kit = new NhcxTestKit(o => o.DefaultPayerCode = null);
            var db = kit.Db();
            db.NhcxFacilities.Add(new NhcxFacility { HospitalId = _hospital, HfrId = "IN1010000001" });
            db.Hospitals.Add(new Hospital { HospitalID = _hospital, Name = "Test Hospital", City = "c", Contact = "c", Country = "c", Location = "l", Pincode = "1", RegistrationNumber = "r", State = "s", Type = "t" });
            db.NhcxParticipants.Add(new NhcxParticipant { Code = NhcxTestKit.Payer, Name = "Test Payer", Role = "PAYER", EntityType = payerKind, FetchedAt = DateTimeOffset.UtcNow, FirstSeenAt = DateTimeOffset.UtcNow });
            db.LookupTypes.Add(new LookupType { LookupTypeId = 77, LookupTypeCode = "ICD10", IsActive = true });
            db.LookupMasters.Add(new LookupMaster { LookupId = Guid.NewGuid(), LookupTypeId = 77, Code = "A90", Name = "Dengue fever [classical dengue]", IsActive = true });
            db.LookupMasters.Add(new LookupMaster { LookupId = Guid.NewGuid(), LookupTypeId = 77, Code = "A91", Name = "Dengue haemorrhagic fever", IsActive = true });
            var user = Guid.NewGuid();
            db.Doctors.Add(new Doctor { DoctorID = _doctor, UserID = user, LicenseNumber = "L1", HospitalId = _hospital, HprId = "71-1234-5678-9012", Qualification = "MBBS, MD" });
            db.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = user, FullName = "Dr Test Doctor" });
            db.SaveChanges();
            var payers = new NhcxPayerConfigs(db, kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(db, kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(db, kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            var plans = new NhcxPlans(db, kit.Gateway, eligibility, settings, payers, NullLogger<NhcxPlans>.Instance);
            var lines = new NhcxLines(db, kit.Gateway, eligibility, settings, payers, plans, NullLogger<NhcxLines>.Instance);
            var draft = new NhcxPreauthDraft(db, payers);
            var preauths = new NhcxPreauths(db, kit.Gateway, eligibility, settings, payers, draft, lines, NullLogger<NhcxPreauths>.Instance);
            var r = new Rig(kit, db, plans, lines, draft, preauths);

            var c = new NhcxClaim
            {
                ExternalId = Guid.NewGuid(), HospitalId = _hospital, ClaimNo = "NM-26-000001", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                Status = "eligible", Provisional = false, Purpose = "validation", MemberId = "MD5SLS4X5", PolicyCode = "PMJAY/BR", BeneficiaryName = "Test Member",
                PayerId = NhcxTestKit.Payer, ProcessingId = NhcxTestKit.Payer, PayerName = "Test Payer", Stage = "eligibility", SubStage = "eligible",
                AbhaNumber = "91703412374240",
            };
            db.NhcxClaims.Add(c);
            db.SaveChanges();
            await plans.RequestPlanAsync(c, false, default);
            var plan = await db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == c.Id);
            await new NhcxPlanCallback(db, plans, NullLogger<NhcxPlanCallback>.Instance)
                .HandleAsync(new JsonObject { ["fhir"] = NhcxFixtures.Load("plan-pmjay.json") }, plan.CorrelationId, default);
            await lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "SB043F", CategoryCode = "SG" }, default);
            if (withDetails) await draft.SaveDetailsAsync(c, Details(), default);
            return (r, c);
        }

        private string Today(int days = 0) => NhcxPreauthDraft.TodayInIndia(DateTimeOffset.UtcNow).AddDays(days).ToString("yyyy-MM-dd");

        private NhcxDetailsInput Details() => new()
        {
            AdmissionDate = Today(1), DischargeDate = Today(3),
            Diagnoses = { new NhcxDxInput { Code = "A90" }, new NhcxDxInput { Code = "A90" }, new NhcxDxInput { Code = "Z99" } },
            Team = { new NhcxTeamInput { DoctorId = _doctor } },
        };

        private static (JsonObject Headers, JsonObject Fhir) LastSend(NhcxTestKit kit, string path)
        {
            var post = kit.Fake.Posts.Last(p => p.Url.Contains(path));
            var jwe = JsonNode.Parse(post.Body)!["payload"]!.ToString();
            var head = jwe.Split('.')[0].Replace('-', '+').Replace('_', '/');
            head = head.PadRight(head.Length + (4 - head.Length % 4) % 4, '=');
            return (JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(head)))!.AsObject(), JsonNode.Parse(NhcxJwe.Decrypt(jwe, kit.PayerKey))!.AsObject());
        }

        private static JsonObject Envelope(JsonObject fhir, string corr, string? workflow = null, string? apiCallId = null) => new()
        {
            ["jwe_headers"] = new JsonObject { ["x-hcx-correlation_id"] = corr, ["x-hcx-workflow_id"] = workflow, ["x-hcx-api_call_id"] = apiCallId ?? Guid.NewGuid().ToString() },
            ["fhir"] = fhir,
        };

        [Test]
        public async Task Details_SaveRules_AndTheSavedDraft()
        {
            var (r, c) = await Setup(withDetails: false);
            using (r)
            {
                async Task<string> Refusal(NhcxDetailsInput d) => Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.SaveDetailsAsync(c, d, default))!.Message;
                Assert.That(await Refusal(new NhcxDetailsInput()), Is.EqualTo("Enter the admission date."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(-1) }), Is.EqualTo("The admission date cannot be before today; a pre-authorisation is not raised back-dated."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(2), DischargeDate = Today(1) }), Is.EqualTo("The provisional discharge date cannot be before the admission date."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(), Diagnoses = { new NhcxDxInput { Code = "A90", Type = "maybe" } } }), Is.EqualTo("Mark each diagnosis provisional or final."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(), Diagnoses = { new NhcxDxInput { Code = "Z99" } } }), Is.EqualTo("Pick at least one ICD-10 diagnosis - the payer needs it."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(), Diagnoses = { new NhcxDxInput { Code = "A90" } }, Team = { new NhcxTeamInput { DoctorId = _doctor, Role = "cook" } } }), Is.EqualTo("Choose a valid care team role."));
                Assert.That(await Refusal(new NhcxDetailsInput { AdmissionDate = Today(), Diagnoses = { new NhcxDxInput { Code = "A90" } }, Team = { new NhcxTeamInput { DoctorId = Guid.NewGuid() } } }), Is.EqualTo("Add the treating doctor - the payer needs one."));

                Assert.That(await r.Draft.SaveDetailsAsync(c, Details(), default), Is.EqualTo("Pre-authorisation draft saved."));
                var view = await r.Draft.DetailsAsync(c, default);
                Assert.That(view.Diagnoses.Select(d => (d.Icd10Code, d.DxType)), Is.EqualTo(new[] { ("A90", "provisional") }), "picked twice saved once, an unknown code skipped");
                Assert.That(view.Team.Single().Name, Is.EqualTo("Dr Test Doctor"));
                Assert.That((c.PackageCode, c.PreauthTotal, c.CaseType, c.SubStage), Is.EqualTo(("SB043F", (decimal?)18600m, "package", "draft")));
                Assert.That((await r.Draft.SearchIcd10Async("deng", default)).Select(i => i.Code), Is.EqualTo(new[] { "A90", "A91" }));
            }
        }

        [Test]
        public async Task Forms_WithoutARuling_ArePreStageOnly_AndAnswersSaveAndClear()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var forms = await r.Draft.LegFormsAsync(c, default);
                Assert.That(forms.Select(f => f.Title), Is.EqualTo(new[] { "Admission Details", "Family History", "General Findings", "Personal History" }),
                    "Discharge Information is a claim-stage form");
                var url = forms.First().Url;
                Assert.That(await r.Draft.SaveAnswersAsync(c, url, new Dictionary<string, string?> { ["100073"] = "PLANNED", ["100075"] = Today(1) },
                    new Dictionary<string, NhcxUpload>(), default), Is.EqualTo("Answers saved."));
                Assert.That(await r.Db.NhcxClaimFormAnswers.CountAsync(a => a.ClaimId == c.Id), Is.EqualTo(2));
                await r.Draft.SaveAnswersAsync(c, url, new Dictionary<string, string?> { ["100073"] = " " }, new Dictionary<string, NhcxUpload>(), default);
                Assert.That(await r.Db.NhcxClaimFormAnswers.CountAsync(a => a.ClaimId == c.Id), Is.EqualTo(1), "a blank answer clears it");
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.SaveAnswersAsync(c, "https://payer.gov.in/policy/questionnaire/100005",
                    new Dictionary<string, string?>(), new Dictionary<string, NhcxUpload>(), default));
                Assert.That(ex!.Message, Is.EqualTo("That form is not one this pre-authorisation asks for."));
            }
        }

        [Test]
        public async Task Documents_UploadRules_NamedReplace_AndDismiss()
        {
            var (r, c) = await Setup();
            using (r)
            {
                var pdf = new NhcxUpload("x.pdf", "application/pdf", new byte[] { 1 });
                async Task<string> Refusal(NhcxUpload f) => Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.AttachAsync(c, new[] { f }, "CD", null, default))!.Message;
                Assert.That(await Refusal(new NhcxUpload("x.exe", "application/x-msdownload", new byte[] { 1 })), Is.EqualTo("Only JPEG image, PDF, PNG image, WebP image files can be attached."));
                Assert.That(await Refusal(new NhcxUpload("x.pdf", "application/pdf", Array.Empty<byte>())), Is.EqualTo("That file is empty."));
                Assert.That(await Refusal(new NhcxUpload("x.pdf", "application/pdf", new byte[NhcxPreauthDraft.MaxFileBytes + 1])), Is.EqualTo("A document may be at most 10 MB."));
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.AttachAsync(c, new[] { pdf, new NhcxUpload("y.txt", "text/plain", new byte[] { 1 }) }, "CD", null, default));
                Assert.That(ex!.Message, Does.EndWith("(1 of 2 attached before the failure.)"));
                Assert.That(await r.Db.NhcxClaimDocuments.CountAsync(), Is.EqualTo(0), "nothing is kept");
                Assert.That(await r.Draft.AttachAsync(c, new[] { pdf }, "CD", null, default), Is.EqualTo("1 document(s) attached."));

                var named = await r.Draft.NamedDocumentsAsync(c, default);
                Assert.That(named.Select(n => n.Code), Does.Contain("MAND0384"));
                await r.Draft.AttachNamedAsync(c, new Dictionary<string, NhcxUpload> { ["MAND0384"] = pdf }, default);
                await r.Draft.AttachNamedAsync(c, new Dictionary<string, NhcxUpload> { ["MAND0384"] = pdf }, default);
                Assert.That(await r.Db.NhcxClaimDocuments.CountAsync(d => d.Code == "MAND0384"), Is.EqualTo(1), "one kept per code");
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.AttachNamedAsync(c, new Dictionary<string, NhcxUpload> { ["NOPE"] = pdf }, default));
                Assert.That(ex!.Message, Is.EqualTo("That is not a document this pre-authorisation was asked for."));

                Assert.That(await r.Draft.DismissAsync(c, "MAND0592", false, default), Is.EqualTo("Document taken off the list."));
                Assert.That((await r.Draft.NamedDocumentsAsync(c, default)).Any(n => n.Code == "MAND0592"), Is.False);
                Assert.That(await r.Draft.DismissAsync(c, "MAND0592", true, default), Is.EqualTo("Document put back on the list."));
            }
        }

        [Test]
        public async Task Submit_Refusals_InOrder()
        {
            var (r, c) = await Setup(withDetails: false);
            using (r)
            {
                c.Status = "not-eligible";
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Submit a preauth only after the payer has confirmed the policy is eligible."));
                c.Status = "eligible";
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Enter the planned admission date on the pre-authorisation."));
                c.AdmissionDate = DateTime.Parse(Today(1));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("Quote at least one ICD-10 diagnosis."));
                c.AdmissionDate = DateTime.Parse(Today(-2));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("The admission date cannot be before today; a pre-authorisation is not raised back-dated."));
            }
        }

        [Test]
        public async Task Submit_SendsUnderWorkflow12_ThenTheAcknowledgementAndTheApprovalLand()
        {
            var (r, c) = await Setup();
            using (r)
            {
                await r.Draft.AttachAsync(c, new[] { new NhcxUpload("x.pdf", "application/pdf", new byte[] { 1 }) }, "CD", null, default);
                Assert.That((await r.Preauths.ViewAsync(c, default)).NextLabel, Is.EqualTo("Submit to payer"));
                Assert.That(await r.Preauths.SubmitAsync(c, null, default), Is.EqualTo("Pre-authorisation submitted to the payer."));
                var (headers, fhir) = LastSend(r.Kit, "preauth/submit");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("12"));
                Assert.That(headers["x-hcx-use_case"]!.ToString(), Is.EqualTo("New"));
                Assert.That(headers["x-hcx-status"]!.ToString(), Is.EqualTo("request.initiated"));
                Assert.That(headers["x-hcx-ben-abha-id"]!.ToString(), Is.EqualTo("91-7034-1237-4240"));
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo("preauth-request-generic"));
                var row = await r.Db.NhcxClaimPreauths.SingleAsync(p => p.ClaimId == c.Id);
                Assert.That((row.Status, row.SubmissionKind, row.RequestedAmount, c.SubStage), Is.EqualTo(("submitting", "preauth", (decimal?)18600m, "requested")));
                var doc = await r.Db.NhcxClaimDocuments.SingleAsync();
                Assert.That((doc.SentKind, doc.SentCorrelationId), Is.EqualTo(("preauth", row.CorrelationId)), "a document goes once");
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("The pre-authorisation is with the payer; wait for its answer before sending again."));

                var c5 = new NhcxPreauthCallback(r.Db, NullLogger<NhcxPreauthCallback>.Instance);
                Assert.That(await c5.HandleAsync(Envelope(NhcxPreauthReplies.Response("queued", "submitted", null), row.CorrelationId!, "20", "a1"), row.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((row.Status, row.SettledAt), Is.EqualTo(("submitting", (DateTimeOffset?)null)));
                Assert.That(await c5.HandleAsync(Envelope(NhcxPreauthReplies.Response("queued", "submitted", null), row.CorrelationId!, "20", "a1"), row.CorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Ignored), "a redelivery");
                Assert.That(await c5.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "approved", 15000), row.CorrelationId!, "21", "a2"), row.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((row.Status, row.ApprovedAmount, row.PreauthRef, c.Stage, c.SubStage), Is.EqualTo(("approved", (decimal?)15000m, "PA-1", "preauth", "approved")));

                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo("The pre-authorisation is already decided; add a line to ask for an enhancement."));
                await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "ST009B", CategoryCode = "SG" }, default);
                var view = await r.Preauths.ViewAsync(c, default);
                Assert.That((view.NextKind, view.NextLabel, view.Added.Single().Code), Is.EqualTo(("enhancement", "Submit enhancement (₹50,000)", "ST009B")));
                await r.Preauths.SubmitAsync(c, null, default);
                (headers, _) = LastSend(r.Kit, "preauth/submit");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-use_case"]!.ToString()), Is.EqualTo(("13", "Enhancement")));
                Assert.That((row.EnhancementNo, row.PreauthRef, c.Stage), Is.EqualTo(((int?)1, "PA-1", "enhancement")));

                // the payer denies the enhancement only: the approval stands
                Assert.That(await c5.HandleAsync(Envelope(NhcxPreauthReplies.Response("complete", "rejected", null), row.CorrelationId!, "231", "a3"), row.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((row.Status, row.ErrorMessage), Is.EqualTo(("approved", "Decided")));
            }
        }

        [Test]
        public async Task Query_IsAnsweredByResubmission_UnderWorkflow19_AndARefusedAnswerKeepsTheQuestionOpen()
        {
            var (r, c) = await Setup();
            using (r)
            {
                await r.Preauths.SubmitAsync(c, null, default);
                var row = await r.Db.NhcxClaimPreauths.SingleAsync(p => p.ClaimId == c.Id);
                var c5 = new NhcxPreauthCallback(r.Db, NullLogger<NhcxPreauthCallback>.Instance);
                await c5.HandleAsync(Envelope(NhcxPreauthReplies.Response("partial", "queried", null, "Upload X-ray"), row.CorrelationId!, "24"), row.CorrelationId, default);
                Assert.That((row.Status, row.QueryNote), Is.EqualTo(("queried", "Upload X-ray")));
                Assert.That((await r.Preauths.ViewAsync(c, default)).NextLabel, Is.EqualTo("Answer the query"));
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, " ", default));
                Assert.That(ex!.Message, Is.EqualTo("Write the reply to the payer's query before answering it."));

                r.Kit.Fake.ExchangeStatus = 400;
                r.Kit.Fake.ExchangeBody = "{\"error\":{\"code\":\"NHCX-1011\",\"message\":\"Invalid Status\"}}";
                Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, "X-ray attached.", default));
                Assert.That((row.Status, row.QueryNote, row.ErrorMessage), Is.EqualTo(("queried", "Upload X-ray", "NHCX-1011: Invalid Status")), "the question stays open");

                r.Kit.Fake.ExchangeStatus = 202;
                r.Kit.Fake.ExchangeBody = "{\"timestamp\":\"x\",\"result\":{}}";
                await r.Preauths.SubmitAsync(c, "X-ray attached.", default);
                var (headers, fhir) = LastSend(r.Kit, "preauth/submit");
                Assert.That((headers["x-hcx-workflow_id"]!.ToString(), headers["x-hcx-use_case"]!.ToString(), headers["x-hcx-status"]!.ToString()),
                    Is.EqualTo(("19", "Resubmit", "request.initiated")));
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo("preauth-queryupdate-request-generic"));
                Assert.That((row.Status, row.ReplyText, row.PreauthRef), Is.EqualTo(("submitting", "X-ray attached.", "PA-1")));
            }
        }

        [Test]
        public async Task ARefusalAtTheDoor_UnmarksTheDocuments_AndOffersTheSendAgain()
        {
            var (r, c) = await Setup();
            using (r)
            {
                await r.Draft.AttachAsync(c, new[] { new NhcxUpload("x.pdf", "application/pdf", new byte[] { 1 }) }, "CD", null, default);
                await r.Preauths.SubmitAsync(c, null, default);
                var row = await r.Db.NhcxClaimPreauths.SingleAsync(p => p.ClaimId == c.Id);
                var refusal = new JsonObject { ["x-hcx-status"] = "response.error", ["x-hcx-error_details"] = new JsonObject { ["code"] = "PAYR-1255", ["message"] = "Bad bundle" } };
                Assert.That(await new NhcxPreauthCallback(r.Db, NullLogger<NhcxPreauthCallback>.Instance).HandleAsync(Envelope(refusal, row.CorrelationId!), row.CorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((row.Status, row.ErrorMessage), Is.EqualTo(("error", "PAYR-1255: Bad bundle")));
                Assert.That((await r.Db.NhcxClaimDocuments.SingleAsync()).SentAt, Is.Null, "it goes with the next send");
                Assert.That((await r.Preauths.ViewAsync(c, default)).NextKind, Is.EqualTo("preauth"));
            }
        }

        [Test]
        public async Task ConsentForm_IsFilledBySelf_WhenProofIsRequiredAndNoTokenIsHeld()
        {
            var (r, c) = await Setup(payerKind: "gov");
            using (r)
            {
                var plan = await r.Db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == c.Id);
                r.Db.NhcxClaimPlanForms.Add(new NhcxClaimPlanForm
                {
                    PlanId = plan.Id, Url = "https://payer.gov.in/policy/questionnaire/100024", Title = "Authentication Consent", Kind = "questionnaire",
                    ItemsJson = "[{\"linkId\":\"100095\",\"type\":\"choice\",\"text\":\"Remarks\",\"options\":[\"Agreed\",\"Refused\"]},{\"linkId\":\"100093\",\"type\":\"attachment\",\"text\":\"Declaration\"}]",
                });
                r.Db.SaveChanges();
                Assert.That(await r.Draft.RequiresProofAsync(c, default), Is.True);
                Assert.That((await r.Draft.LegFormsAsync(c, default)).Single(f => f.Consent).Title, Is.EqualTo("Authentication Consent"));
                await r.Preauths.SubmitAsync(c, null, default);
                var (_, fhir) = LastSend(r.Kit, "preauth/submit");
                var qr = fhir["entry"]!.AsArray().Select(e => e!["resource"]!).Single(x => x["resourceType"]!.ToString() == "QuestionnaireResponse");
                Assert.That(qr["questionnaire"]!.ToString(), Is.EqualTo("https://payer.gov.in/policy/questionnaire/100024"));
                Assert.That(qr["item"]!.AsArray().Select(i => i!["linkId"]!.ToString()), Is.EqualTo(new[] { "100095" }), "an attachment cannot be filled by itself");
                Assert.That(qr["item"]![0]!["answer"]![0]!["valueString"]!.ToString(), Is.EqualTo("Agreed"));
                var claim = fhir["entry"]![0]!["resource"]!;
                Assert.That(claim["item"]![0]!["programCode"]![0]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("AB-PMJAY"));
            }
        }

        [Test]
        public async Task OnceTheClaimIsWithThePayer_ThePreauthIsReadOnly()
        {
            var (r, c) = await Setup();
            using (r)
            {
                r.Db.NhcxClaimSubmissions.Add(new NhcxClaimSubmission { ClaimId = c.Id, Status = "submitting" });
                r.Db.SaveChanges();
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Draft.SaveDetailsAsync(c, Details(), default));
                Assert.That(ex!.Message, Is.EqualTo(NhcxPreauthDraft.ReadOnlyMessage));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Preauths.SubmitAsync(c, null, default));
                Assert.That(ex!.Message, Is.EqualTo(NhcxPreauthDraft.ReadOnlyMessage));
            }
        }
    }
}
