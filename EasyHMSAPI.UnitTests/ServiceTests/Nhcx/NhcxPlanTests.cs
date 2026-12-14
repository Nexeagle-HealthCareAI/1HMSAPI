using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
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
    /// <summary>NHA's example replies (Fixtures/README.md).</summary>
    public static class NhcxFixtures
    {
        public static JsonObject Load(string name)
        {
            using var s = typeof(NhcxFixtures).Assembly.GetManifestResourceStream("nhcx." + name)
                          ?? throw new FileNotFoundException("Fixture not embedded: " + name);
            using var r = new StreamReader(s, Encoding.UTF8);
            return JsonNode.Parse(r.ReadToEnd())!.AsObject();
        }
    }

    [TestFixture]
    public class NhcxPlanReaderTests
    {
        [Test]
        public void PlanRequest_IsOneTaskWithItsTwoInputs_AndNothingElse()
        {
            var b = NhcxFhir.PlanRequestBundle("POL7UMU001", "IN1910000151");
            Assert.That(b["id"]!.ToString(), Is.EqualTo("insurance-request-generic"));
            Assert.That(b["meta"]!["profile"]![0]!.ToString(), Does.EndWith("/TaskBundle"));
            var entries = b["entry"]!.AsArray();
            Assert.That(entries, Has.Count.EqualTo(1));
            Assert.That(entries[0]!["fullUrl"]!.ToString(), Is.EqualTo("https://nhcx.abdm.gov.in/insurance/request"));
            var task = entries[0]!["resource"]!;
            Assert.That((task["status"]!.ToString(), task["intent"]!.ToString()), Is.EqualTo(("requested", "order")));
            Assert.That(task["code"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("poll"));
            Assert.That(task["id"], Is.Null);
            Assert.That(task["requester"], Is.Null);
            var inputs = task["input"]!.AsArray().Select(i => (i!["type"]!["coding"]![0]!["code"]!.ToString(), i["valueString"]!.ToString()));
            Assert.That(inputs, Is.EqualTo(new[] { ("policyNumber", "POL7UMU001"), ("providerId", "IN1910000151") }));

            Assert.That(NhcxFhir.PlanRequestBundle(null, "IN1")["entry"]![0]!["resource"]!["input"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That(Assert.Throws<NhcxBundleException>(() => NhcxFhir.PlanRequestBundle(" ", null))!.Message,
                Is.EqualTo("A plan request needs a policy code or the facility's HFR ID."));
        }

        [TestCase(".../Claim-SupportingInfoRequirement/PROC-1/preauth/POI", null, null, "pre")]
        [TestCase(".../Claim-SupportingInfoRequirement/PROC-1/claim/HDS", null, null, "post")]
        [TestCase(null, "Discharge", null, "post")]
        [TestCase(null, "admission", "Final bill", "pre")]
        [TestCase(null, null, "Post procedure clinical photograph", "post")]
        [TestCase(null, null, "Hospital Bill Details", "post")]
        [TestCase(null, null, "Pre and post operative photos", "pre")]
        [TestCase(null, null, "Detailed ICPs", "pre")]
        [TestCase(null, "both", null, "pre")]
        public void StageRule_IsPreOrPostOnly(string? url, string? word, string? wording, string expected)
            => Assert.That(NhcxFhir.Stage(url, word, wording), Is.EqualTo(expected));

        [Test]
        public void GenericMaster_MergesTheTwoShapes_AndKeepsCoverBenefitsOffTheQuotableList()
        {
            var plan = NhcxFhir.ReadPlan(NhcxFixtures.Load("plan-generic.json"));
            Assert.That(plan.PlanIdentifier, Is.EqualTo("SANDBOX-DEFAULT-01"));
            Assert.That(plan.PlanTitle, Is.EqualTo("Sandbox Default Policy"));
            Assert.That(plan.PlanType, Is.EqualTo("Hospitalisation Indemnity Policy"));
            Assert.That(plan.SumInsured, Is.EqualTo(500000m));
            Assert.That(plan.Details["exclusions"]!.AsArray(), Has.Count.EqualTo(4), "every field is kept, the exclusions too");
            Assert.That(plan.Details["period"]!["end"]!.ToString(), Is.EqualTo("2026-12-31"));

            Assert.That(plan.Benefits, Has.Count.EqualTo(16), "9 from specificCost, 7 covers the coverage shape adds; shared pairs merged");
            Assert.That(plan.Benefits.Count(b => b.Kind == "Procedure"), Is.EqualTo(5));
            Assert.That(plan.Benefits.Count(b => b.Kind == "Benefit"), Is.EqualTo(7));
            var blood = plan.Benefits.Single(b => b.Code == "87612001");
            Assert.That(blood.Kind, Is.EqualTo("Benefit"), "a cover benefit is never a line");
            var knee = plan.Benefits.Single(b => b.Code == "PROC-KNEE-01");
            Assert.That((knee.CategoryCode, knee.Rate, knee.Currency, knee.CostType), Is.EqualTo(("Surgical", 150000m, "INR", "Procedure")));
            Assert.That(knee.Conditions, Is.Not.Empty);
            Assert.That(knee.SupportingInfo.Select(r => r.Code), Does.Contain("POI"));
            Assert.That(knee.SupportingInfo.Where(r => r.Code == "POI").All(r => r.Stage == "pre"), Is.True, "the /preauth/ url says pre");
            var cataract = plan.Benefits.Single(b => b.Code == "PROC-CAT-03");
            Assert.That(cataract.SupportingInfo.Any(r => r.Stage == "post"), Is.True, "the discharge summary is wanted with the claim");
            var postHosp = plan.Benefits.Single(b => b.Code == "710967003");
            Assert.That((postHosp.Rate, postHosp.Currency), Is.EqualTo((90m, "day")));
            Assert.That(postHosp.Conditions.Values.Single(), Does.Contain("90 days after discharge"));

            Assert.That(plan.Forms, Has.Count.EqualTo(5));
            Assert.That(plan.Forms.All(f => f.Items.Count > 0), Is.True);
            Assert.That(plan.Forms[0].Kind, Is.EqualTo("Questionnaire"));
        }

        [Test]
        public void PmjayMaster_KeepsAPackageOncePerCategory_ReadsTiersAndPolicyForms()
        {
            var plan = NhcxFhir.ReadPlan(NhcxFixtures.Load("plan-pmjay.json"));
            Assert.That(plan.PlanType, Is.EqualTo("Universal Health Policy"));
            Assert.That(plan.Details["plans"]![0]!["type"]!.ToString(), Is.EqualTo("Group"));
            Assert.That(plan.Benefits, Has.Count.EqualTo(35), "25 package-master rows, 10 coverage-only packages");
            Assert.That(plan.Benefits.Where(b => b.Code == "MG072C").Select(b => b.CategoryCode),
                Is.EquivalentTo(new[] { "MG", "SG", "MO", "SE", "SB", "SC", "SU" }), "one row per category");
            Assert.That(plan.Benefits.All(b => b.Kind == "Procedure"), Is.True);

            var dengue = plan.Benefits.Single(b => b.Code == "MG004A");
            Assert.That(dengue.Rate, Is.EqualTo(0m), "a 0 rate is real: priced by its tiers");
            Assert.That(dengue.Extras.Where(x => x.Type == "Stratification").Select(x => x.Code),
                Is.EqualTo(new[] { "STRAT006a", "STRAT006b", "STRAT006c", "STRAT006d" }));
            Assert.That(dengue.Extras.Single(x => x.Code == "STRAT006a").Rate, Is.EqualTo(1800m));
            Assert.That(dengue.Conditions["CyclicProcedure"], Is.EqualTo("N"));
            Assert.That(dengue.SupportingInfo, Has.Count.EqualTo(8), "6 nested documents and 2 flat ones; the coverage copies are not doubled");
            Assert.That(dengue.SupportingInfo.Select(q => q.Code), Is.SupersetOf(new[] { "MAND0409", "MAND0064", "MAND0006", "MAND0062", "MAND0063", "MAND0408" }));
            Assert.That(plan.Benefits.First(b => b.Code == "MG072C").Conditions["CyclicProcedure"], Is.EqualTo("Y"));

            var adn = plan.PolicyDocuments.Single(d => d.Code == "ADN");
            Assert.That(adn.Category, Is.EqualTo("POI"));
            var discharge = plan.PolicyDocuments.Single(d => d.Form == "https://payer.gov.in/policy/questionnaire/100005");
            Assert.That(discharge.Stage, Is.EqualTo("post"), "read from the form's title, Discharge Information");
            Assert.That(plan.PolicyDocuments.Count(d => d.Form != null), Is.EqualTo(5));

            Assert.That(plan.Forms.Select(f => f.Kind).Distinct(), Is.EqualTo(new[] { "questionnaire" }));
            var admission = plan.Forms.Single(f => f.Title == "Admission Details");
            Assert.That(admission.Stage, Is.EqualTo("pre"));
            var type = admission.Items.Single(i => i.LinkId == "100073");
            Assert.That(type.Options, Is.EqualTo(new[] { "PLANNED", "EMERGENCY" }));
            Assert.That(plan.Forms.Single(f => f.Title == "Personal History").Items[0].Options, Does.Contain("Low"), "options trimmed");
        }

        [Test]
        public void NoInsurancePlan_IsTheEmptyAnswer()
        {
            var ex = Assert.Throws<NhcxNoPlanException>(() => NhcxFhir.ReadPlan(new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["entry"] = new JsonArray(new JsonObject { ["resource"] = new JsonObject { ["resourceType"] = "Organization" } }),
            }));
            Assert.That(ex!.Message, Is.EqualTo("The payer reply carries no InsurancePlan. The payer has no package master filed under this policy."));
        }

        [Test]
        public void Rulings_ReadTheLastResponse_TheirLinesAndRequirements()
        {
            var generic = NhcxFhir.ReadRuling(NhcxFixtures.Load("ruling-generic.json"));
            Assert.That((generic.Outcome, generic.Inforce), Is.EqualTo(("complete", (bool?)true)));
            Assert.That(generic.Items.Select(i => i.Code), Is.EqualTo(new[] { "PROC-KNEE-01" }));
            Assert.That(generic.Requirements.Where(r => r.Kind == "document").Select(r => r.Code), Does.Contain("POI"));
            Assert.That(generic.Requirements.All(r => r.ForCode == "PROC-KNEE-01"), Is.True);

            var pmjay = NhcxFhir.ReadRuling(NhcxFixtures.Load("ruling-pmjay.json"));
            var dialysis = pmjay.Items.Single(i => i.Code == "MG072C");
            Assert.That((dialysis.CategoryCode, dialysis.AuthRequired, dialysis.Excluded, dialysis.BenefitType, dialysis.AllowedAmount),
                Is.EqualTo(("MG", (bool?)true, (bool?)false, "Procedure", (decimal?)1725m)));
            var checklist = pmjay.Requirements.Single(r => r.FormUrl == "https://payer.gov.in/policy/questionnaire/100003");
            Assert.That((checklist.Kind, checklist.Code, checklist.Stage, checklist.AtPreauth, checklist.ForCode),
                Is.EqualTo(("form", "100003", "pre", true, "MG0111A")), "first named under the first line; kept once");
            Assert.That(pmjay.Requirements.Select(r => (r.Kind, r.Code, r.FormUrl)).Distinct().Count(), Is.EqualTo(pmjay.Requirements.Count),
                "de-duplicated across the reply");

            var none = Assert.Throws<NhcxRejectedException>(() => NhcxFhir.ReadRuling(new JsonObject { ["entry"] = new JsonArray() }));
            Assert.That(none!.Message, Is.EqualTo("The payer reply carries no CoverageEligibilityResponse."));
        }
    }

    /// <summary>Runs follow-ups at once, in a scope of the kit, so a test sees what a callback started.</summary>
    public sealed class RecordingFollowUps : INhcxFollowUps
    {
        public readonly List<string> Runs = new();
        public void Run(string what, Func<IServiceProvider, CancellationToken, Task> work) => Runs.Add(what);
    }

    [TestFixture]
    public class NhcxPlanFlowTests
    {
        private readonly Guid _hospital = Guid.NewGuid();

        private sealed record Rig(NhcxTestKit Kit, AppDbContext Db, NhcxEligibility Eligibility, NhcxPlans Plans, NhcxLines Lines,
            NhcxPayerConfigs Payers) : IDisposable
        {
            public void Dispose() { Db.Dispose(); Kit.Dispose(); }
        }

        private Rig Setup(bool withHfr = true, string payerKind = "pvt")
        {
            var kit = new NhcxTestKit(o => o.DefaultPayerCode = null);
            var db = kit.Db();
            if (withHfr) db.NhcxFacilities.Add(new NhcxFacility { HospitalId = _hospital, HfrId = "IN1010000001" });
            db.Hospitals.Add(new Hospital { HospitalID = _hospital, Name = "Test Hospital", City = "c", Contact = "c", Country = "c", Location = "l", Pincode = "1", RegistrationNumber = "r", State = "s", Type = "t" });
            db.NhcxParticipants.Add(new NhcxParticipant { Code = NhcxTestKit.Payer, Name = "Test Payer", Role = "PAYER", EntityType = payerKind, FetchedAt = DateTimeOffset.UtcNow, FirstSeenAt = DateTimeOffset.UtcNow });
            db.SaveChanges();
            var payers = new NhcxPayerConfigs(db, kit.Options, NullLogger<NhcxPayerConfigs>.Instance);
            var settings = new NhcxSettingsService(db, kit.Gateway, payers, NullLogger<NhcxSettingsService>.Instance);
            var eligibility = new NhcxEligibility(db, kit.Gateway, settings, new NhcxArchive(null, NullLogger.Instance), NullLogger<NhcxEligibility>.Instance);
            var plans = new NhcxPlans(db, kit.Gateway, eligibility, settings, payers, NullLogger<NhcxPlans>.Instance);
            var lines = new NhcxLines(db, kit.Gateway, eligibility, settings, payers, plans, NullLogger<NhcxLines>.Instance);
            return new Rig(kit, db, eligibility, plans, lines, payers);
        }

        private NhcxClaim Case(AppDbContext db, string policy = "PMJAY/BR", string no = "NM-26-000001")
        {
            var c = new NhcxClaim
            {
                ExternalId = Guid.NewGuid(), HospitalId = _hospital, ClaimNo = no, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                Status = "eligible", Provisional = false, Purpose = "validation", MemberId = "MD5SLS4X5", PolicyCode = policy,
                PayerId = NhcxTestKit.Payer, ProcessingId = NhcxTestKit.Payer, PayerName = "Test Payer", Stage = "eligibility", SubStage = "eligible",
                AbhaNumber = "91703412374240",
            };
            db.NhcxClaims.Add(c);
            db.SaveChanges();
            return c;
        }

        private static (JsonObject Headers, JsonObject Fhir) LastSend(NhcxTestKit kit, string path)
        {
            var post = kit.Fake.Posts.Last(p => p.Url.Contains(path));
            var jwe = JsonNode.Parse(post.Body)!["payload"]!.ToString();
            var head = jwe.Split('.')[0].Replace('-', '+').Replace('_', '/');
            head = head.PadRight(head.Length + (4 - head.Length % 4) % 4, '=');
            var headers = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(head)))!.AsObject();
            return (headers, JsonNode.Parse(NhcxJwe.Decrypt(jwe, kit.PayerKey))!.AsObject());
        }

        private static JsonObject Envelope(JsonObject fhir, string corr) => new()
        {
            ["jwe_headers"] = new JsonObject { ["x-hcx-correlation_id"] = corr },
            ["fhir"] = fhir,
        };

        private static async Task<NhcxClaimPlan> Answer(Rig r, NhcxClaim c, string fixture)
        {
            var plan = await r.Db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == c.Id);
            var c4 = new NhcxPlanCallback(r.Db, r.Plans, NullLogger<NhcxPlanCallback>.Instance);
            Assert.That(await c4.HandleAsync(Envelope(NhcxFixtures.Load(fixture), plan.CorrelationId!), plan.CorrelationId, default),
                Is.EqualTo(NhcxOutcome.Settled));
            return plan;
        }

        [Test]
        public async Task Fetch_SendsTheTaskUnderWorkflow1_ThenTheReplyFillsThePlan()
        {
            using var r = Setup();
            var c = Case(r.Db);
            Assert.That(await r.Plans.RequestPlanAsync(c, false, default), Is.EqualTo("Insurance plan requested from the payer."));
            var (headers, fhir) = LastSend(r.Kit, "insuranceplan/request");
            Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("1"), "the plan is the hospital's, never the case number");
            Assert.That(headers["x-hcx-recipient_code"]!.ToString(), Is.EqualTo(NhcxTestKit.Payer));
            Assert.That(headers["x-hcx-sender_code"]!.ToString(), Is.EqualTo(NhcxTestKit.Hospital));
            Assert.That(fhir["id"]!.ToString(), Is.EqualTo("insurance-request-generic"));
            var plan = await r.Db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == c.Id);
            Assert.That((plan.Status, plan.PolicyCode, plan.ProviderId), Is.EqualTo(("fetching", "PMJAY/BR", "IN1010000001")));
            Assert.That(c.CorrelationIdsJson, Does.Contain(plan.CorrelationId));

            await Answer(r, c, "plan-pmjay.json");
            Assert.That((plan.Status, plan.PlanType, plan.ErrorMessage), Is.EqualTo(("ready", "Universal Health Policy", (string?)null)));
            Assert.That(await r.Db.NhcxClaimPlanBenefits.CountAsync(b => b.PlanId == plan.Id), Is.EqualTo(35));
            Assert.That(await r.Db.NhcxClaimPlanForms.CountAsync(f => f.PlanId == plan.Id), Is.EqualTo(5));
            Assert.That(plan.ResponseJson, Is.Not.Null);
            Assert.That((await r.Db.NhcxParticipants.SingleAsync()).PlanFetchedAt, Is.Not.Null, "the payer is in network from now on");

            var c4 = new NhcxPlanCallback(r.Db, r.Plans, NullLogger<NhcxPlanCallback>.Instance);
            Assert.That(await c4.HandleAsync(Envelope(NhcxFixtures.Load("plan-pmjay.json"), plan.CorrelationId!), plan.CorrelationId, default),
                Is.EqualTo(NhcxOutcome.Ignored), "a redelivered master is harmless");
            Assert.That(await c4.HandleAsync(Envelope(NhcxFixtures.Load("plan-pmjay.json"), "nobody"), "nobody", default), Is.EqualTo(NhcxOutcome.Unmatched));

            var summary = (await r.Plans.SummaryAsync(c, default))!;
            Assert.That((summary.Packages, summary.Quotable, summary.HasPackageMaster, summary.Forms, summary.ProofOfPresence),
                Is.EqualTo((35, 35, true, 5, true)));
            var found = await r.Plans.SearchAsync(c, "dengue", null, null, 20, default);
            Assert.That(found.Select(m => m.Code).Distinct(), Is.EqualTo(new[] { "MG004A" }));
            Assert.That(found[0].Open, Is.False, "a zero rate with tiers is priced by its tiers");
            Assert.That(found[0].Tiers, Is.EqualTo(4));
            Assert.That(await r.Plans.SearchAsync(c, "d", null, null, 20, default), Is.Empty, "two letters at least");
            var detail = await r.Plans.BenefitAsync(c, found[0].Id, default);
            Assert.That(detail.Conditions["StratificationAllowed"], Is.EqualTo("Y"));
        }

        [Test]
        public async Task EmptyAndRefusedReplies_SettleThePlan()
        {
            using var r = Setup();
            var c = Case(r.Db);
            await r.Plans.RequestPlanAsync(c, false, default);
            var plan = await r.Db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == c.Id);
            var c4 = new NhcxPlanCallback(r.Db, r.Plans, NullLogger<NhcxPlanCallback>.Instance);
            var orgOnly = new JsonObject { ["resourceType"] = "Bundle", ["entry"] = new JsonArray(new JsonObject { ["resource"] = new JsonObject { ["resourceType"] = "Organization" } }) };
            Assert.That(await c4.HandleAsync(Envelope(orgOnly, plan.CorrelationId!), plan.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
            Assert.That((plan.Status, plan.ErrorMessage), Is.EqualTo(("empty", NhcxNoPlanException.Note)));

            await r.Plans.RequestPlanAsync(c, true, default);
            var refusal = new JsonObject { ["x-hcx-status"] = "response.error", ["x-hcx-error_details"] = new JsonObject { ["code"] = "PAYR-1401", ["message"] = "No plan" } };
            Assert.That(await c4.HandleAsync(Envelope(refusal, plan.CorrelationId!), plan.CorrelationId, default), Is.EqualTo(NhcxOutcome.Settled));
            Assert.That((plan.Status, plan.ErrorMessage), Is.EqualTo(("error", "PAYR-1401: No plan")));
        }

        [Test]
        public async Task SecondCase_OfTheSamePolicyAndPayer_CopiesTheHeldMaster_UnlessFetchingAgain()
        {
            using var r = Setup();
            var first = Case(r.Db);
            await r.Plans.RequestPlanAsync(first, false, default);
            await Answer(r, first, "plan-generic.json");
            var sends = r.Kit.Fake.Posts.Count;

            var second = Case(r.Db, no: "NM-26-000002");
            Assert.That(await r.Plans.PlanOnCaseCreatedAsync(second.Id, default),
                Is.EqualTo("Using the package master already held for this policy - Fetch again asks the payer for a new one."));
            Assert.That(r.Kit.Fake.Posts.Count, Is.EqualTo(sends), "nothing is sent");
            var copy = await r.Db.NhcxClaimPlans.SingleAsync(p => p.ClaimId == second.Id);
            Assert.That((copy.Status, copy.PlanTitle, copy.ResponseJson), Is.EqualTo(("ready", "Sandbox Default Policy", (string?)null)));
            Assert.That(await r.Db.NhcxClaimPlanBenefits.CountAsync(b => b.PlanId == copy.Id), Is.EqualTo(16));
            Assert.That(await r.Db.NhcxClaimPlanForms.CountAsync(f => f.PlanId == copy.Id), Is.EqualTo(5));
            Assert.That(await r.Plans.PlanOnCaseCreatedAsync(second.Id, default), Is.Null, "a case holding a plan is left alone");

            Assert.That(await r.Plans.FetchAsync(second, true, default), Is.EqualTo("Insurance plan requested from the payer."));
            Assert.That(copy.Status, Is.EqualTo("fetching"));
            Assert.That(await r.Db.NhcxClaimPlanBenefits.CountAsync(b => b.PlanId == copy.Id), Is.EqualTo(0), "a refetch drops the old packages at once");
        }

        [Test]
        public async Task GovernmentPayer_IsNotAskedTwiceWithinTheHour()
        {
            using var r = Setup(payerKind: "gov");
            var first = Case(r.Db);
            await r.Plans.RequestPlanAsync(first, false, default);
            var second = Case(r.Db, no: "NM-26-000002");
            var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Plans.RequestPlanAsync(second, false, default));
            Assert.That(ex!.Message, Does.StartWith("The package master of PMJAY/BR was already requested at ")
                .And.EndWith("the payer refuses a second request meanwhile (PAYR-1406), so none is sent."));
            Assert.That(await r.Plans.PlanOnCaseCreatedAsync(second.Id, default), Is.Null, "the automatic fetch never raises");
        }

        [Test]
        public async Task Refusals_BeforeAnyCall()
        {
            using var r = Setup(withHfr: false);
            var c = Case(r.Db);
            var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Plans.RequestPlanAsync(c, false, default));
            Assert.That(ex!.Message, Is.EqualTo("Set the facility's HFR ID under Settings before fetching a package master."));
            c.BeneficiariesJson = "[{\"memberId\":\"M1\"},{\"memberId\":\"M2\"}]";
            ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Plans.FetchAsync(c, false, default));
            Assert.That(ex!.Message, Is.EqualTo("Choose which member of the policy is the patient on the Overview tab first."));
            Assert.That(await r.Db.NhcxClaimPlans.AnyAsync(), Is.False);
        }

        [Test]
        public async Task ValidationInForce_StartsThePlanFetch_BesideTheAnswer()
        {
            using var r = Setup();
            var c = Case(r.Db);
            c.Status = "checking";
            c.CorrelationId = "corr-validation";
            r.Db.SaveChanges();
            var follow = new RecordingFollowUps();
            var c2 = new NhcxCoverageCallback(r.Db, NullLogger<NhcxCoverageCallback>.Instance, follow);
            Assert.That(await c2.HandleAsync(Envelope(NhcxReplies.Verdict(true), "corr-validation"), "corr-validation", default), Is.EqualTo(NhcxOutcome.Settled));
            Assert.That(follow.Runs, Is.EqualTo(new[] { "plan fetch" }));
        }

        // ================= line items =================

        private async Task<(Rig R, NhcxClaim C)> WithPmjayPlan(string payerKind = "pvt")
        {
            var r = Setup(payerKind: payerKind);
            var c = Case(r.Db);
            await r.Plans.RequestPlanAsync(c, false, default);
            await Answer(r, c, "plan-pmjay.json");
            return (r, c);
        }

        [Test]
        public async Task Lines_AreQuotedFromThePlan_PerCategory_WithCyclesAndTiers()
        {
            var (r, c) = await WithPmjayPlan();
            using (r)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG072C" }, default));
                Assert.That(ex!.Message, Does.StartWith("Pick the category this package is quoted under: MG072C is listed under "));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "SB043F", CategoryCode = "MG" }, default));
                Assert.That(ex!.Message, Is.EqualTo("SB043F is not listed under MG in this plan."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Implant", Code = "SB043F" }, default));
                Assert.That(ex!.Message, Is.EqualTo("SB043F is not a implant in this plan."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Ward", Code = "X" }, default));
                Assert.That(ex!.Message, Is.EqualTo("That is not something a preauth can quote."));

                Assert.That(await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG072C", CategoryCode = "MG" }, default), Is.EqualTo("MG072C added."));
                Assert.That(await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG072C", CategoryCode = "MG" }, default),
                    Is.EqualTo("MG072C added as cycle 2."), "haemodialysis is cyclic: a second cycle is a second line");

                Assert.That(await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG004A", CategoryCode = "MG" }, default), Is.EqualTo("MG004A added."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG004A", CategoryCode = "MG" }, default));
                Assert.That(ex!.Message, Is.EqualTo("MG004A is already on this preauth."));

                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Stratification", Code = "STRAT006a" }, default));
                Assert.That(ex!.Message, Is.EqualTo("Pick the procedure this ward tier belongs to."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Stratification", Code = "STRAT999", ParentCode = "MG004A" }, default));
                Assert.That(ex!.Message, Is.EqualTo("That ward tier is not offered for this package."));
                Assert.That(await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Stratification", Code = "STRAT006c", ParentCode = "MG004A" }, default), Is.EqualTo("STRAT006c added."));

                var desk = await r.Lines.DeskAsync(c, default);
                Assert.That(desk.Lines.Select(l => (l.Code, l.Cycle)), Is.EqualTo(new[] { ("MG072C", 1), ("MG072C", 2), ("MG004A", 1) }), "a tier is not a row of its own");
                var dengue = desk.Lines.Single(l => l.Code == "MG004A");
                Assert.That((dengue.UnitPrice, dengue.Open), Is.EqualTo((0m, false)));
                Assert.That(dengue.Tiers.Single().Code, Is.EqualTo("STRAT006c"));
                Assert.That(desk.Total, Is.EqualTo(1500m + 1500m + 3600m));
                Assert.That(c.PreauthTotal, Is.EqualTo(6600m));
                Assert.That(desk.Tiers.Select(t => t.Code), Is.EquivalentTo(new[] { "STRAT006a", "STRAT006b", "STRAT006d" }), "tiers already quoted are left out");

                var items = await r.Lines.CheckItemsAsync(c, await r.Db.NhcxClaimLines.Where(l => l.ClaimId == c.Id).OrderBy(l => l.Seq).ToListAsync(), default);
                Assert.That(items.Select(i => i.Code), Is.EqualTo(new[] { "MG072C", "MG072C", "MG004A" }));
                Assert.That(items[2].Modifiers!.Single().Code, Is.EqualTo("STRAT006c"), "the tier rides on its procedure");
                Assert.That(NhcxLines.Fingerprint(await r.Db.NhcxClaimLines.Where(l => l.ClaimId == c.Id).ToListAsync()),
                    Is.EqualTo("MG004Ax1[STRAT006c]|MG072Cx1[]|MG072Cx1[]"));

                var first = desk.Lines[0];
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.UpdateAsync(c, new[] { new NhcxLineUpdate { Id = first.Id, Quantity = "1.5" } }, default));
                Assert.That(ex!.Message, Is.EqualTo("The quantity of MG072C must be a whole number."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.UpdateAsync(c, new[] { new NhcxLineUpdate { Id = first.Id, Quantity = "0" } }, default));
                Assert.That(ex!.Message, Is.EqualTo("Enter a quantity for MG072C."));
                Assert.That(await r.Lines.UpdateAsync(c, new[] { new NhcxLineUpdate { Id = dengue.Id, Quantity = "2", UnitPrice = "9999" } }, default), Is.EqualTo("Lines updated."));
                var stored = await r.Db.NhcxClaimLines.SingleAsync(l => l.Id == dengue.Id);
                Assert.That((stored.UnitPrice, stored.Quantity, stored.Amount), Is.EqualTo((0m, 2m, 0m)), "the plan's rate stands where it is not open");

                Assert.That(await r.Lines.RemoveAsync(c, first.Id, default), Is.EqualTo("Line removed."));
                Assert.That(await r.Db.NhcxClaimLines.CountAsync(l => l.ClaimId == c.Id), Is.EqualTo(3));
            }
        }

        [Test]
        public async Task CustomLines_FollowThePayersConfiguration_AndAreAlwaysOpen()
        {
            var (r, c) = await WithPmjayPlan();
            using (r)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Custom = true, Code = "H1" }, default));
                Assert.That(ex!.Message, Is.EqualTo("Enter a name for the custom line."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Custom = true, Code = "H1", Display = "Dressing", UnitPrice = "-1" }, default));
                Assert.That(ex!.Message, Is.EqualTo("Enter the custom line's price as a number, zero or more."));
                Assert.That(await r.Lines.AddAsync(c, new NhcxLineInput { Custom = true, Code = "H1", Display = "Dressing", CategoryCode = "SG" }, default),
                    Is.EqualTo("H1 added as a custom line."));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Custom = true, Code = "H1", Display = "Dressing", CategoryCode = "SG" }, default));
                Assert.That(ex!.Message, Is.EqualTo("Dressing (H1) is already on this preauth."));
                var line = await r.Db.NhcxClaimLines.SingleAsync(l => l.ClaimId == c.Id);
                Assert.That((line.Custom, line.CategoryDisplay), Is.EqualTo((true, "General Surgery")));
                ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.UpdateAsync(c, new[] { new NhcxLineUpdate { Id = line.Id, UnitPrice = "-5" } }, default));
                Assert.That(ex!.Message, Is.EqualTo("The price of H1 cannot be negative."));
                await r.Lines.UpdateAsync(c, new[] { new NhcxLineUpdate { Id = line.Id, UnitPrice = "250.5", Quantity = "2" } }, default);
                Assert.That(line.Amount, Is.EqualTo(501m));
            }

            var (gov, gc) = await WithPmjayPlan("gov");
            using (gov)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await gov.Lines.AddAsync(gc, new NhcxLineInput { Custom = true, Code = "H1", Display = "Dressing" }, default));
                Assert.That(ex!.Message, Is.EqualTo("This payer takes only lines from its insurance plan."));
            }
        }

        [Test]
        public async Task CoverLines_OnlyOnAPlanWithNoPackageMaster()
        {
            var (r, c) = await WithPmjayPlan();
            using (r)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Benefit", BenefitId = 1 }, default));
                Assert.That(ex!.Message, Is.EqualTo("This plan lists packages: quote a package."));
            }
        }

        [Test]
        public async Task LinesNeedAReadyPlan()
        {
            using var r = Setup();
            var c = Case(r.Db);
            var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "X1" }, default));
            Assert.That(ex!.Message, Is.EqualTo("Fetch the payer's insurance plan first, the preauth quotes its packages and its rates."));
        }

        // ================= the ruling =================

        [Test]
        public async Task AuthRequirements_SendsTheQuotedSet_AndTheRulingReplacesItsLinesAndRequirements()
        {
            var (r, c) = await WithPmjayPlan();
            using (r)
            {
                var ex = Assert.ThrowsAsync<NhcxSettingsException>(async () => await r.Lines.RequestAuthAsync(c, default));
                Assert.That(ex!.Message, Is.EqualTo("Choose the line items first, this checks the procedure set, so there has to be one."));

                await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG072C", CategoryCode = "MG" }, default);
                Assert.That(await r.Lines.RequestAuthAsync(c, default), Is.EqualTo("Procedure set sent to the payer for validation."));
                var (headers, fhir) = LastSend(r.Kit, "coverageeligibility/check");
                Assert.That(headers["x-hcx-workflow_id"]!.ToString(), Is.EqualTo("11"));
                Assert.That(fhir["id"]!.ToString(), Is.EqualTo("coverage-authrequirements-request-generic"));
                var request = fhir["entry"]![0]!["resource"]!;
                Assert.That(request["purpose"]![0]!.ToString(), Is.EqualTo("auth-requirements"));
                Assert.That(request["item"]![0]!["productOrService"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("MG072C"));
                Assert.That(request["item"]![0]!["category"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("MG"));

                var auth = await r.Db.NhcxClaimAuths.SingleAsync(a => a.ClaimId == c.Id);
                Assert.That((auth.Status, auth.AskedCodes), Is.EqualTo(("checking", "MG072Cx1[]")));
                Assert.That(c.Status, Is.EqualTo("eligible"), "the ruling is its own leg, never the case's check");

                var follow = new RecordingFollowUps();
                var c3 = new NhcxAuthCallback(r.Db, NullLogger<NhcxAuthCallback>.Instance, follow);
                Assert.That(await c3.HandleAsync(Envelope(NhcxFixtures.Load("ruling-pmjay.json"), auth.CorrelationId!), auth.CorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Settled));
                Assert.That((auth.Status, auth.Inforce), Is.EqualTo(("ready", (bool?)true)));
                Assert.That(follow.Runs, Is.EqualTo(new[] { "auth-requirements again" }));
                Assert.That(await c3.HandleAsync(Envelope(NhcxFixtures.Load("ruling-pmjay.json"), auth.CorrelationId!), auth.CorrelationId, default),
                    Is.EqualTo(NhcxOutcome.Ignored));

                var desk = await r.Lines.DeskAsync(c, default);
                Assert.That(desk.Ruling!.Items.Select(i => i.Code), Does.Contain("MG072C"));
                Assert.That(desk.Ruling.Now.Any(q => q.Kind == "form" && q.FormUrl == "https://payer.gov.in/policy/questionnaire/100003"), Is.True);
                Assert.That(desk.Ruling.Stale, Is.True, "the payer ruled on lines the case does not quote");

                await r.Lines.RequestAuthAsync(c, default);
                Assert.That(await r.Db.NhcxClaimAuthItems.CountAsync(i => i.AuthId == auth.Id), Is.EqualTo(0), "asking again clears the last ruling");
            }
        }

        [Test]
        public async Task AutomaticRuling_UnderAGovernmentPayer_GoesOnceForEachNewSet()
        {
            var (r, c) = await WithPmjayPlan("gov");
            using (r)
            {
                await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG072C", CategoryCode = "MG" }, default);
                var auth = await r.Db.NhcxClaimAuths.SingleAsync(a => a.ClaimId == c.Id);
                Assert.That(auth.Status, Is.EqualTo("checking"), "auth_requirements is auto for the government default");
                var sends = r.Kit.Fake.Posts.Count;
                Assert.That(await r.Lines.EnsureAuthRequirementsAsync(c.Id, default), Is.False, "nothing goes while one is out");
                auth.Status = "ready";
                r.Db.SaveChanges();
                Assert.That(await r.Lines.EnsureAuthRequirementsAsync(c.Id, default), Is.False, "the same set is not asked twice");
                Assert.That(r.Kit.Fake.Posts.Count, Is.EqualTo(sends));
                await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "MG004A", CategoryCode = "MG" }, default);
                Assert.That(auth.AskedCodes, Is.EqualTo("MG004Ax1[]|MG072Cx1[]"));
            }
        }

        [Test]
        public async Task BenefitsCheck_SendsTheQuotedLines()
        {
            var (r, c) = await WithPmjayPlan();
            using (r)
            {
                await r.Lines.AddAsync(c, new NhcxLineInput { Kind = "Procedure", Code = "SB043F", CategoryCode = "SG" }, default);
                Assert.That(await r.Lines.BenefitsCheckAsync(c, default), Is.EqualTo("Eligibility request queued to the payer."));
                var (_, fhir) = LastSend(r.Kit, "coverageeligibility/check");
                Assert.That(fhir["entry"]![0]!["resource"]!["purpose"]![0]!.ToString(), Is.EqualTo("benefits"));
                Assert.That(fhir["entry"]![0]!["resource"]!["item"]![0]!["productOrService"]!["coding"]![0]!["code"]!.ToString(), Is.EqualTo("SB043F"));
                Assert.That((c.Status, c.Purpose, c.BenefitsCodes), Is.EqualTo(("checking", "benefits", "SB043Fx1[]")));
                Assert.That(NhcxEligibility.InForce(c), Is.True, "a benefits check out does not withdraw the validation");
            }
        }
    }
}
