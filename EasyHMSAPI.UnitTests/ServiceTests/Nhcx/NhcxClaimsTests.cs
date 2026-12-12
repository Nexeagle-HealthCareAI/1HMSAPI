using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Nhcx.Claims;
using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests.Nhcx
{
    [TestFixture]
    public class NhcxClaimNumberTests
    {
        private static AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("nhcx-claims-" + Guid.NewGuid()).Options);

        [Test]
        public void Format_MatchesTheSpecExample()
        {
            var date = new DateTimeOffset(2026, 9, 10, 11, 0, 0, TimeSpan.FromHours(5.5));
            Assert.That(NhcxClaimNumbers.Format("NM", date, 1), Is.EqualTo("NM-26-0SE000001"));
        }

        [Test]
        public void Encode_PadsAndUsesTheBase32Alphabet()
        {
            Assert.That(NhcxClaimNumbers.Encode(0, 3), Is.EqualTo("000"));
            Assert.That(NhcxClaimNumbers.Encode(31, 2), Is.EqualTo("0V"));
            Assert.That(NhcxClaimNumbers.Encode(32, 2), Is.EqualTo("10"));
        }

        [Test]
        public async Task Counter_CountsUpPerSeries()
        {
            using var db = NewDb();
            Assert.That(await NhcxClaimNumbers.NextAsync(db, "claim"), Is.EqualTo(1));
            Assert.That(await NhcxClaimNumbers.NextAsync(db, "claim"), Is.EqualTo(2));
            Assert.That(await NhcxClaimNumbers.NextAsync(db, "other"), Is.EqualTo(1));
        }

        [Test]
        public async Task NextClaimNo_UsesTheFacilityPrefixAndIndianDate()
        {
            using var db = NewDb();
            var hospital = Guid.NewGuid();
            db.NhcxFacilities.Add(new NhcxFacility { HospitalId = hospital, ClaimPrefix = "GL" });
            await db.SaveChangesAsync();
            // 20:00 UTC on 9 Sep is already 10 Sep in India.
            var no = await NhcxClaimNumbers.NextClaimNoAsync(db, hospital, new DateTimeOffset(2026, 9, 9, 20, 0, 0, TimeSpan.Zero));
            Assert.That(no, Does.StartWith("GL-26-0SE"));
        }
    }

    [TestFixture]
    public class NhcxCaseStageTests
    {
        private static readonly NhcxClaim Claim = new() { ClaimNo = "NM-26-0SE000001", Status = "complete" };
        private static readonly List<NhcxClaimPayment> NoPay = new();
        private static readonly List<NhcxClaimQuery> NoQuery = new();

        [Test]
        public void EligibilityOnly_ShowsTheCheckStatus()
        {
            Assert.That(NhcxCaseStage.Compute(Claim, null, null, NoPay, NoQuery), Is.EqualTo(("eligibility", "complete")));
            var failed = new NhcxClaim { ClaimNo = "x", Status = "error" };
            Assert.That(NhcxCaseStage.Compute(failed, null, null, NoPay, NoQuery), Is.EqualTo(("eligibility", "draft")));
        }

        [Test]
        public void PreauthInFlight_IsRequested_AndAnOpenQueryMakesItQueried()
        {
            var p = new NhcxClaimPreauth { Status = "submitting", SubmissionKind = "preauth" };
            Assert.That(NhcxCaseStage.Compute(Claim, p, null, NoPay, NoQuery), Is.EqualTo(("preauth", "requested")));
            var q = new List<NhcxClaimQuery> { new() { Stage = "preauth", Kind = "query", Status = "open" } };
            Assert.That(NhcxCaseStage.Compute(Claim, p, null, NoPay, q), Is.EqualTo(("preauth", "queried")));
        }

        [Test]
        public void Enhancement_AndRefusedSends()
        {
            var p = new NhcxClaimPreauth { Status = "error", SubmissionKind = "enhancement" };
            Assert.That(NhcxCaseStage.Compute(Claim, p, null, NoPay, NoQuery), Is.EqualTo(("enhancement", "refused")));
        }

        [Test]
        public void ClaimBeatsPreauth_AndPaymentBeatsEverything()
        {
            var p = new NhcxClaimPreauth { Status = "approved" };
            var s = new NhcxClaimSubmission { Status = "approved" };
            Assert.That(NhcxCaseStage.Compute(Claim, p, s, NoPay, NoQuery), Is.EqualTo(("claim", "approved")));

            var noticed = new List<NhcxClaimPayment> { new() { PaymentStatus = "paid" } };
            Assert.That(NhcxCaseStage.Compute(Claim, p, s, noticed, NoQuery), Is.EqualTo(("payment", "noticed")));
            var paid = new List<NhcxClaimPayment> { new() { PaymentStatus = "paid", Utr = "UTR123" } };
            Assert.That(NhcxCaseStage.Compute(Claim, p, s, paid, NoQuery), Is.EqualTo(("payment", "paid")));
        }

        [Test]
        public void SavedPreauthDraft_ReadsAsPreauthDraft()
        {
            var c = new NhcxClaim { ClaimNo = "x", Status = "complete", PreauthSavedAt = DateTimeOffset.UtcNow };
            Assert.That(NhcxCaseStage.Compute(c, null, null, NoPay, NoQuery), Is.EqualTo(("preauth", "draft")));
        }
    }

    [TestFixture]
    public class NhcxCallbackDoorTests
    {
        private sealed class Leg : INhcxLegCallback
        {
            public Leg(string name, string outcome = NhcxOutcome.Settled, Exception? fail = null) { Name = name; _outcome = outcome; _fail = fail; }
            private readonly string _outcome;
            private readonly Exception? _fail;
            public string Name { get; }
            public List<string?> Seen { get; } = new();
            public Task<string> HandleAsync(JsonObject envelope, string? correlationId, CancellationToken ct)
            {
                Seen.Add(correlationId);
                if (_fail != null) throw _fail;
                return Task.FromResult(_outcome);
            }
        }

        private AppDbContext _db = null!;
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("nhcx-door-" + Guid.NewGuid()).Options);
            _dir = Path.Combine(Path.GetTempPath(), "nhcx-archive-" + Guid.NewGuid());
        }

        [TearDown]
        public void TearDown()
        {
            _db.Dispose();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        private NhcxCallbackDoor Door(bool archive, params INhcxLegCallback[] legs)
            => new(_db, new NhcxArchive(archive ? _dir : null, NullLogger.Instance), legs, NullLogger<NhcxCallbackDoor>.Instance);

        private static JsonObject Envelope(string? corr, JsonObject? fhir = null) => new()
        {
            ["jwe_headers"] = new JsonObject { ["x-hcx-correlation_id"] = corr, ["x-hcx-workflow_id"] = "21" },
            ["fhir"] = fhir ?? new JsonObject { ["resourceType"] = "Bundle" },
        };

        private static NhcxDelivery Delivery(string type, string? corr = null, string kind = "jwe")
            => new("/" + type + "/on_submit", type, type, kind, corr, Guid.NewGuid().ToString(), false, "1000098765");

        private async Task<NhcxClaim> SeedClaim(string claimNo, string? corr = null)
        {
            var c = new NhcxClaim { ClaimNo = claimNo, HospitalId = Guid.NewGuid(), CorrelationId = corr };
            _db.NhcxClaims.Add(c);
            await _db.SaveChangesAsync();
            return c;
        }

        [Test]
        public async Task CoverageReply_OnTheCasesOwnCorrelation_GoesToC2()
        {
            await SeedClaim("NM-26-0SE000001", "corr-1");
            var c2 = new Leg("C2");
            var c3 = new Leg("C3");
            var outcome = await Door(false, c2, c3).ReceiveAsync(Envelope("corr-1"), Delivery("coverage", "corr-1"), default);
            Assert.That(outcome, Is.EqualTo(NhcxOutcome.Settled));
            Assert.That(c2.Seen, Is.EqualTo(new[] { "corr-1" }));
            Assert.That(c3.Seen, Is.Empty);
        }

        [Test]
        public async Task CoverageReply_ElsewhereGoesToC3_AndTypesRouteToTheirLegs()
        {
            var legs = new[] { "C3", "C4", "C5", "C6", "C7", "C9", "C10" }.Select(n => new Leg(n)).ToDictionary(l => l.Name);
            var door = Door(false, legs.Values.ToArray());
            await door.ReceiveAsync(Envelope("a"), Delivery("coverage", "a"), default);
            await door.ReceiveAsync(Envelope("b"), Delivery("insurance", "b"), default);
            await door.ReceiveAsync(Envelope("c"), Delivery("preauth", "c"), default);
            await door.ReceiveAsync(Envelope("d"), Delivery("claim", "d"), default);
            await door.ReceiveAsync(Envelope("e"), Delivery("task", "e"), default);
            await door.ReceiveAsync(Envelope("f"), Delivery("communication", "f"), default);
            await door.ReceiveAsync(Envelope(null), Delivery("payment"), default);
            Assert.That(legs["C3"].Seen, Is.EqualTo(new[] { "a" }));
            Assert.That(legs["C4"].Seen, Is.EqualTo(new[] { "b" }));
            Assert.That(legs["C5"].Seen, Is.EqualTo(new[] { "c" }));
            Assert.That(legs["C6"].Seen, Is.EqualTo(new[] { "d" }));
            Assert.That(legs["C7"].Seen, Is.EqualTo(new[] { "e" }));
            Assert.That(legs["C9"].Seen, Is.EqualTo(new[] { "f" }));
            Assert.That(legs["C10"].Seen, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task StatusReply_GoesToC8_OnlyWhenAnEnquirySentIt()
        {
            var c = await SeedClaim("NM-26-0SE000002");
            _db.NhcxClaimEnquiries.Add(new NhcxClaimEnquiry { ClaimId = c.Id, CorrelationId = "enq-1" });
            await _db.SaveChangesAsync();
            var c8 = new Leg("C8");
            var door = Door(false, c8, new Leg("C7"));
            Assert.That(await door.ReceiveAsync(Envelope("enq-1"), Delivery("status", "enq-1"), default), Is.EqualTo(NhcxOutcome.Settled));
            Assert.That(await door.ReceiveAsync(Envelope("other"), Delivery("status", "other"), default), Is.EqualTo(NhcxOutcome.Unmatched));
            Assert.That(c8.Seen, Is.EqualTo(new[] { "enq-1" }));
        }

        [Test]
        public async Task Outcomes_NoCorrelation_MissingLeg_Ignored_Rejected_Error()
        {
            var rejecting = new Leg("C5", fail: new NhcxRejectedException("bad bundle"));
            var crashing = new Leg("C6", fail: new InvalidOperationException("boom"));
            var door = Door(false, rejecting, crashing);
            Assert.That(await door.ReceiveAsync(Envelope(null), Delivery("preauth"), default), Is.EqualTo(NhcxOutcome.Unmatched));
            Assert.That(await door.ReceiveAsync(Envelope("x"), Delivery("insurance", "x"), default), Is.EqualTo(NhcxOutcome.Unmatched));
            Assert.That(await door.ReceiveAsync(Envelope("x"), Delivery("hcxpath", "x"), default), Is.EqualTo(NhcxOutcome.Ignored));
            Assert.That(await door.ReceiveAsync(Envelope("x"), Delivery("claim", "x", kind: "json"), default), Is.EqualTo(NhcxOutcome.Ignored));
            Assert.That(await door.ReceiveAsync(Envelope("x"), Delivery("preauth", "x"), default), Is.EqualTo(NhcxOutcome.Rejected));
            Assert.That(await door.ReceiveAsync(Envelope("x"), Delivery("claim", "x"), default), Is.EqualTo(NhcxOutcome.Error));
        }

        [Test]
        public async Task ClaimForCorrelation_FindsTheCaseThroughItsLegs()
        {
            var c = await SeedClaim("NM-26-0SE000003", "elig-1");
            _db.NhcxClaimPreauths.Add(new NhcxClaimPreauth { ClaimId = c.Id, CorrelationId = "pa-1", CancelCorrelationId = "pa-cancel" });
            _db.NhcxClaimQueries.Add(new NhcxClaimQuery { ClaimId = c.Id, CorrelationId = "q-1", ReplyCorrelationId = "q-reply" });
            _db.NhcxClaimPayments.Add(new NhcxClaimPayment { ClaimId = c.Id, CorrelationId = "pay-1", AckCorrelationId = "pay-ack" });
            await _db.SaveChangesAsync();
            var door = Door(false);
            foreach (var corr in new[] { "elig-1", "pa-1", "pa-cancel", "q-1", "q-reply", "pay-1", "pay-ack" })
                Assert.That((await door.ClaimForCorrelationAsync(corr, default))?.ClaimNo, Is.EqualTo("NM-26-0SE000003"), corr);
            Assert.That(await door.ClaimForCorrelationAsync("nobody", default), Is.Null);
            Assert.That(await door.ClaimForCorrelationAsync(null, default), Is.Null);
        }

        [Test]
        public async Task ClaimNamedIn_ReadsClnIdentifiersAndReferenceTails_OnlyForClaimsWeHold()
        {
            await SeedClaim("NM-26-0SE000004");
            var cln = new JsonObject
            {
                ["entry"] = new JsonArray(new JsonObject
                {
                    ["resource"] = new JsonObject
                    {
                        ["identifier"] = new JsonArray(
                            new JsonObject { ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "MR" }) }, ["value"] = "PATIENT-9" },
                            new JsonObject { ["type"] = new JsonObject { ["coding"] = new JsonArray(new JsonObject { ["code"] = "CLN" }) }, ["value"] = "NM-26-0SE000004" }),
                    },
                }),
            };
            var door = Door(false);
            Assert.That(await door.ClaimNamedInAsync(Envelope("x", cln), default), Is.EqualTo("NM-26-0SE000004"));

            var reference = new JsonObject { ["request"] = new JsonObject { ["reference"] = "Claim/NM-26-0SE000004" } };
            Assert.That(await door.ClaimNamedInAsync(Envelope("x", reference), default), Is.EqualTo("NM-26-0SE000004"));

            var stranger = new JsonObject { ["request"] = new JsonObject { ["reference"] = "Claim/NM-26-0SE999999" } };
            Assert.That(await door.ClaimNamedInAsync(Envelope("x", stranger), default), Is.Null);
        }

        [Test]
        public async Task Archive_FilesUnderTheClaimNumber_WithTheOutcomeNoted()
        {
            await SeedClaim("NM-26-0SE000005", "elig-5");
            var door = Door(true, new Leg("C2"));
            await door.ReceiveAsync(Envelope("elig-5"), Delivery("coverage", "elig-5"), default);
            await door.ReceiveAsync(Envelope("stray"), Delivery("preauth", "stray"), default);

            var folder = Path.Combine(_dir, "NM-26-0SE000005");
            Assert.That(File.Exists(Path.Combine(folder, "001-coverage-in.json")), Is.True);
            var log = File.ReadAllText(Path.Combine(folder, "transactions.txt"));
            Assert.That(log, Does.Contain("correlation=elig-5").And.Contain("outcome=settled"));
            Assert.That(File.Exists(Path.Combine(_dir, "unmatched", "001-preauth-in.json")), Is.True);
        }

        [Test]
        public void ArchiveOff_WritesNothing()
        {
            var archive = new NhcxArchive("  ", NullLogger.Instance);
            Assert.That(archive.Enabled, Is.False);
            Assert.That(archive.Inbound(new JsonObject(), "claim", null, "c", null, false, null), Is.Null);
            Assert.That(Directory.Exists(_dir), Is.False);
        }
    }
}
