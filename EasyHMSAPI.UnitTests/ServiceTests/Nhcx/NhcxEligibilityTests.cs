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
    public class NhcxEligibilityBundleTests
    {
        private static readonly NhcxFacilityRef Facility = new("IN1010000001", "Test Hospital");
        private static readonly NhcxPayerRef Payer = new("1000098765@hcx", "Test Payer");

        [Test]
        public void ValidationBundle_HasTheSevenEntriesInOrder_WithNoResourceIds()
        {
            var b = NhcxFhir.EligibilityBundle("validation", "MD5SLS4X5", "PMJAY/HP/S/G", Facility, Payer,
                now: new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero));
            Assert.That(b["id"]!.ToString(), Is.EqualTo("coverage-validation-request-generic"));
            var urls = b["entry"]!.AsArray().Select(e => e!["fullUrl"]!.ToString().Replace(NhcxFhir.Base, string.Empty)).ToArray();
            Assert.That(urls, Is.EqualTo(new[] { "/coverage-eligibility/request", "/patient", "/provider", "/payer", "/location", "/coverage", "/practitioner-role" }));
            Assert.That(b["entry"]!.AsArray().All(e => e!["resource"]!["id"] == null), Is.True);
            var req = b["entry"]![0]!["resource"]!;
            Assert.That(req["purpose"]![0]!.ToString(), Is.EqualTo("validation"));
            Assert.That(req["created"]!.ToString(), Is.EqualTo("2026-12-14T13:30:00+05:30"));
            Assert.That(req["item"], Is.Null);

            var patientIds = b["entry"]![1]!["resource"]!["identifier"]!.AsArray().Select(i => i!["type"]!["coding"]![0]!["code"]!.ToString());
            Assert.That(patientIds, Is.EqualTo(new[] { "PMJAY", "MB" }));
            Assert.That(b["entry"]![3]!["resource"]!["identifier"]![0]!["value"]!.ToString(), Is.EqualTo("1000098765"), "NIIP without @hcx");
            var coverage = b["entry"]![5]!["resource"]!;
            Assert.That(coverage["identifier"]![0]!["value"]!.ToString(), Is.EqualTo("PMJAY/HP/S/G"));
            Assert.That(coverage["subscriberId"]!.ToString(), Is.EqualTo("MD5SLS4X5"));
        }

        [Test]
        public void DiscoveryByPolicyNumber_NamesNoMember_AndCarriesTheExtraHandles()
        {
            var b = NhcxFhir.EligibilityBundle("discovery", null, "POL-1", Facility, Payer, extras: new NhcxDiscoveryExtras("1234 5678 9012", "+91 98765 43210", "91-7034-1237-4240"));
            Assert.That(b["id"]!.ToString(), Is.EqualTo("coverage-discovery-request-generic"));
            var patient = b["entry"]![1]!["resource"]!;
            var types = patient["identifier"]!.AsArray().Select(i => i!["type"]!["coding"]![0]!["code"]!.ToString());
            Assert.That(types, Is.EqualTo(new[] { "ABHA", "ADN" }));
            Assert.That(patient["telecom"]![0]!["value"]!.ToString(), Is.EqualTo("9876543210"));
            Assert.That(b["entry"]![5]!["resource"]!["subscriberId"], Is.Null);

            var none = NhcxFhir.EligibilityBundle("discovery", "M1", null, Facility, Payer);
            Assert.That(none["entry"]![5]!["resource"]!["identifier"]![0]!["value"]!.ToString(), Is.EqualTo("NONE"));
        }

        [Test]
        public void BenefitsItems_CarryTheTiersAsModifiers_AndWholeQuantities()
        {
            var b = NhcxFhir.EligibilityBundle("benefits", "M1", "P1", Facility, Payer, new[]
            {
                new NhcxCheckItem("SG039A", "Cholecystectomy", 1m, null, null, new[] { ("STRAT01", "General ward") }),
            });
            var item = b["entry"]![0]!["resource"]!["item"]![0]!;
            Assert.That(item["productOrService"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("SG039A"));
            Assert.That(item["quantity"]!["value"]!.ToJsonString(), Is.EqualTo("1"));
            Assert.That(item["modifier"]![0]!["coding"]![0]!["system"], Is.Null);
        }

        [Test]
        public void Builder_Refuses()
        {
            Assert.That(Assert.Throws<NhcxBundleException>(() => NhcxFhir.EligibilityBundle("validation", " ", "P", Facility, Payer))!.Message,
                Is.EqualTo("A coverage check needs the member id to ask about."));
            Assert.That(Assert.Throws<NhcxBundleException>(() => NhcxFhir.EligibilityBundle("validation", "M", "P", new NhcxFacilityRef("", "x"), Payer))!.Message,
                Is.EqualTo("A coverage check needs the facility's registry id."));
            Assert.That(Assert.Throws<NhcxBundleException>(() => NhcxFhir.EligibilityBundle("validation", "M", "P", Facility, new NhcxPayerRef(" ", null)))!.Message,
                Is.EqualTo("A coverage check needs the payer's participant code."));
            Assert.That(Assert.Throws<NhcxBundleException>(() => NhcxFhir.EligibilityBundle("other", "M", "P", Facility, Payer))!.Message,
                Is.EqualTo("'other' is not a coverage eligibility purpose."));
        }
    }

    /// <summary>Payer replies built to the shapes F3 describes (invented values only).</summary>
    public static class NhcxReplies
    {
        public static JsonObject Patient(string member, string name, string gender = "female", string? photo = null) => new()
        {
            ["resourceType"] = "Patient",
            ["identifier"] = new JsonArray(
                new JsonObject { ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "PMJAY" }) }, ["value"] = member },
                new JsonObject { ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "ABHA" }) }, ["value"] = "91703412374240" }),
            ["name"] = new JsonArray(new JsonObject { ["text"] = name }),
            ["gender"] = gender,
            ["birthDate"] = "1980-01-01",
            ["address"] = new JsonArray(new JsonObject { ["line"] = new JsonArray("Ward 4"), ["district"] = "Purnia", ["state"] = "Bihar", ["postalCode"] = "854301" }),
            ["photo"] = photo == null ? null : new JsonArray(new JsonObject { ["data"] = photo }),
        };

        public static JsonObject Coverage(string beneficiaryUrl, string relationship) => new()
        {
            ["resourceType"] = "Coverage",
            ["status"] = "active",
            ["beneficiary"] = new JsonObject { ["reference"] = beneficiaryUrl },
            ["relationship"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = relationship, ["display"] = relationship }) },
            ["class"] = new JsonArray(new JsonObject { ["value"] = "PMJAY/BR", ["name"] = "PMJAY Bihar" }),
            ["period"] = new JsonObject { ["start"] = "2026-04-01", ["end"] = "2027-03-31" },
        };

        /// <summary>The request's own seven entries repeated, then the payer's response, people and coverages.</summary>
        public static JsonObject Verdict(bool? inforce, string outcome = "complete", int people = 1, bool wallet = true)
        {
            var b = NhcxFhir.EligibilityBundle("validation", "M1", "PMJAY/BR", new NhcxFacilityRef("IN1", "H"), new NhcxPayerRef("1000098765@hcx", "P"));
            var entries = b["entry"]!.AsArray();
            var insurance = new JsonObject();
            if (inforce.HasValue) insurance["inforce"] = inforce.Value;
            if (wallet)
                insurance["item"] = new JsonArray(new JsonObject
                {
                    ["productOrService"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "305056002" }) },
                    ["benefit"] = new JsonArray(new JsonObject
                    {
                        ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "benefit" }) },
                        ["allowedMoney"] = new JsonObject { ["value"] = 400000 },
                        ["usedMoney"] = new JsonObject { ["value"] = 100000 },
                    }),
                });
            entries.Add(new JsonObject
            {
                ["fullUrl"] = "urn:uuid:resp",
                ["resource"] = new JsonObject
                {
                    ["resourceType"] = "CoverageEligibilityResponse",
                    ["status"] = "active",
                    ["outcome"] = outcome,
                    ["disposition"] = "Policy is currently in-force",
                    ["patient"] = new JsonObject { ["reference"] = "urn:uuid:p1" },
                    ["insurance"] = new JsonArray(insurance),
                },
            });
            for (var i = 1; i <= people; i++)
            {
                entries.Add(new JsonObject { ["fullUrl"] = $"urn:uuid:p{i}", ["resource"] = Patient("M" + i, "Person " + i) });
                entries.Add(new JsonObject { ["fullUrl"] = $"urn:uuid:c{i}", ["resource"] = Coverage($"urn:uuid:p{i}", i == 1 ? "self" : "child") });
            }
            return b;
        }
    }

    [TestFixture]
    public class NhcxEligibilityReaderTests
    {
        [Test]
        public void OnePerson_InForce_WithTheWallet()
        {
            var v = NhcxFhir.ReadEligibility(NhcxReplies.Verdict(true));
            Assert.That(v.Inforce, Is.True);
            Assert.That(v.AllowedAmount, Is.EqualTo(500000m), "sum insured = left + used");
            Assert.That(v.UsedAmount, Is.EqualTo(100000m));
            Assert.That(v.Beneficiaries, Has.Count.EqualTo(1));
            var p = v.Beneficiaries[0];
            Assert.That((p.MemberId, p.Name, p.Relationship, p.Checked), Is.EqualTo(("M1", "Person 1", "self", true)));
            Assert.That(p.Address, Is.EqualTo("Ward 4, Purnia, Bihar, 854301"));
            Assert.That(v.PlanName, Is.EqualTo("PMJAY Bihar"));
            Assert.That(v.PlanPeriodEnd, Is.EqualTo(new DateTime(2027, 3, 31)));
            Assert.That(v.HasNonWalletItem, Is.False);
        }

        [Test]
        public void Family_ReturnsEveryMember_LeavingOutTheRequestsOwnPatient()
        {
            var v = NhcxFhir.ReadEligibility(NhcxReplies.Verdict(true, people: 3));
            Assert.That(v.Beneficiaries.Select(b => b.MemberId), Is.EqualTo(new[] { "M1", "M2", "M3" }));
        }

        [Test]
        public void InForce_WithoutTheFlag_ReadsAnActivePayerCoverage_AndNeverOnError()
        {
            Assert.That(NhcxFhir.ReadEligibility(NhcxReplies.Verdict(null)).Inforce, Is.True);
            Assert.That(NhcxFhir.ReadEligibility(NhcxReplies.Verdict(false)).Inforce, Is.False);
            Assert.That(NhcxFhir.ReadEligibility(NhcxReplies.Verdict(true, "error")).Inforce, Is.False);
        }

        [Test]
        public void NoWallet_LeavesTheAmountsUnset_AndNoResponseIsRefused()
        {
            Assert.That(NhcxFhir.ReadEligibility(NhcxReplies.Verdict(true, wallet: false)).AllowedAmount, Is.Null);
            var ex = Assert.Throws<NhcxRejectedException>(() => NhcxFhir.ReadEligibility(new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray() }));
            Assert.That(ex!.Message, Is.EqualTo("The payer reply carries no CoverageEligibilityResponse."));
        }

        [Test]
        public void Photo_KeepsAnImage_PeelsATwiceEncodedOne_DropsTheRest()
        {
            const string jpeg = "/9j/4AAQSkZJRg==";
            Assert.That(NhcxFhir.Photo(new JsonObject { ["data"] = jpeg }), Is.EqualTo(jpeg));
            Assert.That(NhcxFhir.Photo(new JsonObject { ["data"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(jpeg)) }), Is.EqualTo(jpeg));
            Assert.That(NhcxFhir.Photo(new JsonObject { ["data"] = "bm90IGFuIGltYWdl" }), Is.Null);
            Assert.That(NhcxFhir.Photo(new JsonObject { ["url"] = "https://x/p.jpg" }), Is.EqualTo("https://x/p.jpg"));
        }
    }

    [TestFixture]
    public class NhcxEligibilityFlowTests
    {
        private readonly Guid _hospital = Guid.NewGuid();

        private (NhcxTestKit Kit, AppDbContext Db, NhcxEligibility Svc) Setup(bool withHfr = true)
        {
            var kit = new NhcxTestKit(o => o.DefaultPayerCode = null);
            var db = kit.Db();
            if (withHfr) db.NhcxFacilities.Add(new NhcxFacility { HospitalId = _hospital, HfrId = "IN1010000001" });
            db.Hospitals.Add(new Hospital { HospitalID = _hospital, Name = "Test Hospital", City = "c", Contact = "c", Country = "c", Location = "l", Pincode = "1", RegistrationNumber = "r", State = "s", Type = "t" });
            db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "UHID-1", FullName = "Asha Devi" });
            db.SaveChanges();
            var payers = new NhcxPayerConfigs(db, kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(db, kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var svc = new NhcxEligibility(db, kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            return (kit, db, svc);
        }

        private static (JsonObject Headers, JsonObject Fhir) LastSend(NhcxTestKit kit)
        {
            var post = kit.Fake.Posts.Last(p => p.Url.Contains("coverageeligibility"));
            var jwe = JsonNode.Parse(post.Body)!["payload"]!.ToString();
            var head = jwe.Split('.')[0].Replace('-', '+').Replace('_', '/');
            head = head.PadRight(head.Length + (4 - head.Length % 4) % 4, '=');
            var headers = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(head)))!.AsObject();
            var fhir = JsonNode.Parse(NhcxJwe.Decrypt(jwe, kit.PayerKey))!.AsObject();
            return (headers, fhir);
        }

        private static NhcxPolicy Policy(string? member = "MD5SLS4X5") => new()
        {
            MemberId = member, PolicyCode = "PMJAY/BR", PayerId = "1000098765@hcx", ProcessingId = "1000098765@hcx",
            ProductName = "PMJAY Bihar", AbhaNumber = "91703412374240",
        };

        [TestCase("Other", "x", "Choose what kind of identifier you are searching with.")]
        [TestCase("MemberId", "  ", "Enter an identifier value to search for.")]
        [TestCase("AbhaNumber", "1234", "An ABHA number has 14 digits.")]
        [TestCase("MobileNo", "+91 98765", "A mobile number has 10 digits.")]
        public void Search_Refusals(string type, string value, string message)
            => Assert.That(Assert.Throws<NhcxSettingsException>(() => NhcxEligibility.CleanIdentifier(type, value))!.Message, Is.EqualTo(message));

        [Test]
        public void Search_CleansDigits()
        {
            Assert.That(NhcxEligibility.CleanIdentifier("AbhaNumber", "91-7034-1237 4240"), Is.EqualTo("91703412374240"));
            Assert.That(NhcxEligibility.CleanIdentifier("MobileNo", "+91 98765-43210"), Is.EqualTo("9876543210"));
            Assert.That(NhcxEligibility.CleanIdentifier("MemberId", " ab-1 "), Is.EqualTo("ab-1"));
        }

        [Test]
        public async Task Search_ReadsTheRegistryRows_AndNoPoliciesIsAnEmptyList()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                kit.Fake.Route = (url, body) => url.EndsWith("/participant/get/policies")
                    ? body.Contains("NOTHING")
                        ? (400, "{\"error\":{\"code\":\"NHCX-1016\",\"message\":\"No policies found\"}}")
                        : (200, "[{\"abhanumber\":\"91703412374240\",\"memberid\":\"MD5SLS4X5\",\"payerid\":\"1000098765@hcx\",\"processingid\":\"1000098765@hcx\",\"productid\":\"PMJAY/HP/S/G\",\"productname\":\"PMJAY for Himachal\"}]")
                    : url.EndsWith("/participant/search") ? (200, "{\"participant_code\":\"1000098765@hcx\",\"participant_name\":\"Test Payer\",\"roles\":[\"payor\"]}") : null;
                var found = await svc.SearchPoliciesAsync("MemberId", "MD5SLS4X5", default);
                Assert.That(found, Has.Count.EqualTo(1));
                Assert.That((found[0].MemberId, found[0].PolicyCode, found[0].PayerName), Is.EqualTo(("MD5SLS4X5", "PMJAY/HP/S/G", "Test Payer")));
                Assert.That(await svc.SearchPoliciesAsync("MemberId", "NOTHING", default), Is.Empty);
            }
        }

        [Test]
        public async Task OpenCase_IsProvisional_AndSendsTheValidationToTheProcessingId()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                var (claim, check) = await svc.OpenCaseAsync(_hospital, Policy(), "MemberId", "MD5SLS4X5", "UHID-1", default);
                Assert.That(check, Is.EqualTo(new NhcxCheckResult(true, "Validating the policy with the payer.")));
                Assert.That((claim.Provisional, claim.Status, claim.Purpose), Is.EqualTo((true, "checking", "validation")));
                Assert.That(claim.CorrelationId, Is.Not.Null.And.Not.Empty);
                Assert.That(claim.ClaimNo, Does.StartWith("NM-26-"));
                Assert.That(claim.PatientId, Is.Not.Null);
                Assert.That(claim.CorrelationIdsJson, Does.Contain(claim.CorrelationId));

                var (headers, fhir) = LastSend(kit);
                Assert.That(headers["x-hcx-recipient_code"]!.ToString(), Is.EqualTo("1000098765@hcx"));
                Assert.That(headers["x-hcx-sender_code"]!.ToString(), Is.EqualTo(NhcxTestKit.Hospital));
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("11"));
                Assert.That(headers["x-hcx-status"]!.ToString(), Is.EqualTo("request.initiated"));
                Assert.That(headers["x-hcx-ben-abha-id"]!.ToString(), Is.EqualTo("91-7034-1237-4240"));
                Assert.That(headers["x-hcx-correlation_id"]!.ToString(), Is.EqualTo(claim.CorrelationId));
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo("coverage-validation-request-generic"));
                Assert.That(fhir["entry"]![2]!["resource"]!["identifier"]![0]!["value"]!.ToString(), Is.EqualTo("IN1010000001"));
            }
        }

        [Test]
        public async Task OpenCase_Refusals()
        {
            var (kit, db, svc) = Setup(withHfr: false);
            using (kit) using (db)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await svc.OpenCaseAsync(_hospital, Policy(null), "MemberId", "x", null, default));
                Assert.That(ex!.Message, Is.EqualTo("That policy has no member ID; a claim cannot be raised without one."));
                Assert.That(await db.NhcxClaims.CountAsync(), Is.EqualTo(0));

                var (claim, check) = await svc.OpenCaseAsync(_hospital, Policy(), "MemberId", "x", null, default);
                Assert.That(check.Sent, Is.False);
                Assert.That(check.Message, Is.EqualTo("The validation was not sent: Set the facility's HFR ID under Settings before raising claims."));
                Assert.That((claim.Provisional, claim.Status), Is.EqualTo((true, "draft")));
            }
        }

        [Test]
        public async Task FailedSend_UnderIds_IsAnErrorOnTheCase()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                kit.Fake.ExchangeStatus = 400;
                kit.Fake.ExchangeBody = "{\"error\":{\"code\":\"NHCX-1003\",\"message\":\"receiver not registered\"}}";
                var (claim, check) = await svc.OpenCaseAsync(_hospital, Policy(), "MemberId", "x", null, default);
                Assert.That(check.Message, Is.EqualTo("The validation was not sent: NHCX-1003: receiver not registered"));
                Assert.That((claim.Status, claim.ErrorMessage), Is.EqualTo(("error", "NHCX-1003: receiver not registered")));
                Assert.That(claim.CorrelationId, Is.Not.Null);
            }
        }

        private static JsonObject Envelope(JsonObject fhir, string corr) => new()
        {
            ["jwe_headers"] = new JsonObject { ["x-hcx-correlation_id"] = corr },
            ["fhir"] = fhir,
        };

        [Test]
        public async Task Verdict_OnePerson_InForce_OpensTheCase()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                var (claim, _) = await svc.OpenCaseAsync(_hospital, Policy("M1"), "MemberId", "M1", null, default);
                var c2 = new NhcxCoverageCallback(db, NullLogger<NhcxCoverageCallback>.Instance);
                Assert.That(await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true), claim.CorrelationId!), claim.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((claim.Status, claim.Provisional, claim.Stage, claim.SubStage), Is.EqualTo(("eligible", false, "eligibility", "eligible")));
                Assert.That((claim.BeneficiaryName, claim.PatientGender, claim.Relationship), Is.EqualTo(("Person 1", "female", "self")));
                Assert.That(claim.AllowedAmount, Is.EqualTo(500000m));
                Assert.That(await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true), claim.CorrelationId!), claim.CorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Ignored), "a redelivery is harmless");
            }
        }

        [Test]
        public async Task Verdict_Family_WaitsForTheDesk_ThenTheChoiceOpensTheCase()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                var (claim, _) = await svc.OpenCaseAsync(_hospital, Policy("M1"), "MemberId", "M1", null, default);
                var c2 = new NhcxCoverageCallback(db, NullLogger<NhcxCoverageCallback>.Instance);
                await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true, people: 3), claim.CorrelationId!), claim.CorrelationId, default);
                Assert.That((claim.Status, claim.Provisional, claim.BeneficiaryMemberId), Is.EqualTo(("eligible", true, (string?)null)),
                    "even with a matching member id, the desk chooses on a provisional family cover");
                Assert.That(NhcxEligibility.Beneficiaries(claim), Has.Count.EqualTo(3));

                Assert.ThrowsAsync<NhcxSettingsException>(async () => await svc.ChooseMemberAsync(claim, "M9", default));
                var message = await svc.ChooseMemberAsync(claim, "M2", default);
                Assert.That(message, Is.EqualTo("Person 2 is the patient on this case."));
                Assert.That((claim.Provisional, claim.MemberId, claim.Relationship), Is.EqualTo((false, "M2", "child")));
            }
        }

        [Test]
        public async Task Verdict_Refusal_AndNotInForce_AndARejectedReplyChangesNothing()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                var (claim, _) = await svc.OpenCaseAsync(_hospital, Policy("M1"), "MemberId", "M1", null, default);
                var c2 = new NhcxCoverageCallback(db, NullLogger<NhcxCoverageCallback>.Instance);
                Assert.ThrowsAsync<NhcxRejectedException>(async () =>
                    await c2.HandleAsync(Envelope(new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray() }, claim.CorrelationId!), claim.CorrelationId, default));
                Assert.That(claim.Status, Is.EqualTo("checking"));

                var refusal = new JsonObject { ["x-hcx-status"] = "response.error", ["x-hcx-error_details"] = new JsonObject { ["code"] = "PAYR-1008", ["message"] = "HFR mismatch" } };
                await c2.HandleAsync(Envelope(refusal, claim.CorrelationId!), claim.CorrelationId, default);
                Assert.That((claim.Status, claim.ErrorMessage), Is.EqualTo(("error", "PAYR-1008: HFR mismatch")));

                await c2.HandleAsync(Envelope(NhcxReplies.Verdict(false), claim.CorrelationId!), claim.CorrelationId, default);
                Assert.That((claim.Status, claim.Provisional), Is.EqualTo(("not-eligible", true)), "a verdict after a refusal still lands");
            }
        }

        [Test]
        public async Task Discover_Refusals_ThenAProvisionalDraftCase_ThenTheChosenCoverIsValidated()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                async Task<string> Fail(string? payer, string? pol, string? mem, string? aad = null, string? mob = null, string? abha = null)
                    => Assert.ThrowsAsync<NhcxSettingsException>(async () => await svc.DiscoverAsync(_hospital, null, payer, pol, mem, aad, mob, abha, null, default))!.Message;
                Assert.That(await Fail(" ", "P", null), Is.EqualTo("Choose the payer to ask"));
                Assert.That(await Fail("1000098765", null, " "), Is.EqualTo("Enter the policy number or the member id; at least one is required."));
                Assert.That(await Fail("1000098765", "P", null, aad: "123"), Is.EqualTo("An Aadhaar number has 12 digits"));
                Assert.That(await Fail("1000098765", "P", null, mob: "12"), Is.EqualTo("A mobile number has 10 digits"));
                Assert.That(await Fail("1000098765", "P", null, abha: "12"), Is.EqualTo("An ABHA number has 14 digits"));
                Assert.That(await db.NhcxClaims.CountAsync(), Is.EqualTo(0));

                var claim = await svc.DiscoverAsync(_hospital, "UHID-1", "1000098765", "PMJAY/BR", null, "1234 5678 9012", null, null, null, default);
                Assert.That((claim.Provisional, claim.Purpose, claim.Status, claim.PayerId), Is.EqualTo((true, "discovery", "checking", "1000098765@hcx")));
                var (_, fhir) = LastSend(kit);
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo("coverage-discovery-request-generic"));

                var c2 = new NhcxCoverageCallback(db, NullLogger<NhcxCoverageCallback>.Instance);
                await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true), claim.CorrelationId!), claim.CorrelationId, default);
                Assert.That(claim.Provisional, Is.True, "a discovery's answer never makes a case");

                var check = await svc.UseCoverAsync(claim, "M1", default);
                Assert.That(check.Message, Is.EqualTo("Validating the policy with the payer."));
                Assert.That((claim.Purpose, claim.MemberId, claim.PolicyCode), Is.EqualTo(("validation", "M1", "PMJAY/BR")));
            }
        }

        [Test]
        public async Task List_HidesProvisionalCases_AndCountsTheTabs()
        {
            var (kit, db, svc) = Setup();
            using (kit) using (db)
            {
                var (open, _) = await svc.OpenCaseAsync(_hospital, Policy("M1"), "MemberId", "M1", null, default);
                await svc.OpenCaseAsync(_hospital, Policy("M2"), "MemberId", "M2", null, default);
                var c2 = new NhcxCoverageCallback(db, NullLogger<NhcxCoverageCallback>.Instance);
                await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true), open.CorrelationId!), open.CorrelationId, default);

                var q = new NhcxClaimQueries(db);
                var list = await q.ListAsync(_hospital, null, null, null, null, 1, null, default);
                Assert.That(list.Rows.Select(r => r.ClaimNo), Is.EqualTo(new[] { open.ClaimNo }));
                Assert.That((list.Tabs["all"], list.Tabs["draft"]), Is.EqualTo((1, 1)));
                Assert.That(list.Payers.Single().Code, Is.EqualTo("1000098765"));
                Assert.That((await q.ListAsync(_hospital, null, null, null, "person 1", 1, null, default)).Total, Is.EqualTo(1));
                Assert.That((await q.ListAsync(_hospital, null, "error", null, null, 1, null, default)).Total, Is.EqualTo(0));

                var view = await q.ViewAsync(open, default);
                Assert.That(view.FoundBy, Is.EqualTo("Member ID · M1"));
                Assert.That(view.Balance, Is.EqualTo(400000m));
                Assert.That(view.Next.Select(n => n.Label), Is.EqualTo(new[] { "Fetch the package master" }));
            }
        }
    }
}
