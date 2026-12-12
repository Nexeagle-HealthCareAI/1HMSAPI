using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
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
    public class NhcxPayerConfigTests
    {
        private AppDbContext _db = null!;
        private NhcxOptions _options = null!;
        private NhcxPayerConfigs _configs = null!;
        private readonly Guid _hospital = Guid.NewGuid();

        [SetUp]
        public void SetUp()
        {
            _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("nhcx-payers-" + Guid.NewGuid()).Options);
            _options = new NhcxOptions();
            _configs = new NhcxPayerConfigs(_db, _options, NullLogger<NhcxPayerConfigs>.Instance);
        }

        [TearDown] public void TearDown() => _db.Dispose();

        [Test]
        public async Task Defaults_AreCreatedOncePerHospital_WithEveryValueSet()
        {
            await _configs.EnsureDefaultsAsync(_hospital, default);
            await _configs.EnsureDefaultsAsync(_hospital, default);
            Assert.That(await _db.NhcxPayerConfigs.CountAsync(), Is.EqualTo(2));
            var gov = await _configs.ResolveAsync(_hospital, null, default);
            Assert.That(gov.AuthRequirements, Is.EqualTo("manual"), "no payer: the PVT default");
            Assert.DoesNotThrow(() => NhcxPayerConfigs.Validate(NhcxPayerConfigs.DefaultFor("gov"), true));
            Assert.DoesNotThrow(() => NhcxPayerConfigs.Validate(NhcxPayerConfigs.DefaultFor("pvt"), true));
        }

        [Test]
        public async Task Resolve_GovernmentPayers_FollowGov_ByMasterOrShaName()
        {
            _db.NhcxParticipants.AddRange(
                new NhcxParticipant { Code = "1001@hcx", Name = "PMJAY", Role = "PAYER", EntityType = "gov" },
                new NhcxParticipant { Code = "1002@hcx", Name = "  SHA HP", Role = "PAYER", EntityType = "pvt" },
                new NhcxParticipant { Code = "1003@hcx", Name = "Star Health", Role = "PAYER", EntityType = "pvt" });
            await _db.SaveChangesAsync();
            Assert.That((await _configs.ResolveAsync(_hospital, "1001", default)).QueryMode, Is.EqualTo("resubmit"));
            Assert.That((await _configs.ResolveAsync(_hospital, "1002@HCX", default)).QueryMode, Is.EqualTo("resubmit"));
            Assert.That((await _configs.ResolveAsync(_hospital, "1003@hcx", default)).QueryMode, Is.EqualTo("communication"));
            Assert.That((await _configs.ResolveAsync(_hospital, "9999@hcx", default)).QueryMode, Is.EqualTo("communication"));
        }

        [Test]
        public async Task PayerRow_ChangesOnlyWhatItSets_WorkflowsMergeKeyByKey_ThenEnvironmentOverrides()
        {
            var id = await _configs.AddAsync(_hospital, "1003", "pvt", "Asha", default);
            await _configs.SaveAsync(_hospital, id, new NhcxPayerConfigInput
            {
                Values = new NhcxPayerBehaviour
                {
                    AuthRequirements = "auto", LamaDamaProcedure = string.Empty,
                    WorkflowIds = new Dictionary<string, string> { ["claim_query_response"] = "161", ["claim"] = "" },
                },
            }, "Asha", default);
            _options.WorkflowOverrides["discharge"] = "99";

            var r = await _configs.ResolveAsync(_hospital, "1003@hcx", default);
            Assert.That(r.AuthRequirements, Is.EqualTo("auto"));
            Assert.That(r.CoverageBenefits, Is.EqualTo("manual"));
            Assert.That(r.LamaDamaProcedure, Is.EqualTo(string.Empty), "an explicit empty is kept: no collapse for this payer");
            Assert.That(NhcxPayerConfigs.WorkflowId(r, "claim_query_response"), Is.EqualTo("161"));
            Assert.That(NhcxPayerConfigs.WorkflowId(r, "claim"), Is.EqualTo("15"), "an empty id reads as the default's");
            Assert.That(NhcxPayerConfigs.WorkflowId(r, "discharge"), Is.EqualTo("99"));
            var ex = Assert.Throws<NhcxSettingsException>(() => NhcxPayerConfigs.WorkflowId(r, "payment_ack"));
            Assert.That(ex!.Message, Is.EqualTo("No workflow id is defined for 'payment_ack'."));

            var list = await _configs.ListAsync(_hospital, default);
            Assert.That(list.Select(l => l.PayerName), Is.EqualTo(new[] { "GOV default", "PVT default", "1003@hcx" }));
            Assert.That(list[2].Changes, Is.EqualTo(3));
            Assert.That(list[2].AuthRequirements, Is.EqualTo("auto"));
            Assert.That(list[2].UpdatedAt!.Value.Kind, Is.EqualTo(DateTimeKind.Utc), "sent with Z, so the browser shows Indian time");
        }

        [Test]
        public async Task InactiveRow_IsIgnored_AndDeleteFallsBackToTheDefault()
        {
            var id = await _configs.AddAsync(_hospital, "1003@hcx", "gov", null, default);
            Assert.That((await _configs.ResolveAsync(_hospital, "1003", default)).QueryMode, Is.EqualTo("resubmit"), "based on GOV");
            await _configs.SaveAsync(_hospital, id, new NhcxPayerConfigInput { Active = false, Values = new() }, null, default);
            Assert.That((await _configs.ResolveAsync(_hospital, "1003", default)).QueryMode, Is.EqualTo("communication"));
            var (name, baseKind) = await _configs.DeleteAsync(_hospital, id, null, default);
            Assert.That((name, baseKind), Is.EqualTo(("1003@hcx", "gov")));
        }

        [Test]
        public async Task Refusals_UseTheScreensWords()
        {
            async Task<string> Fail(Func<Task> act) => Assert.ThrowsAsync<NhcxSettingsException>(async () => await act())!.Message;
            Assert.That(await Fail(() => _configs.AddAsync(_hospital, " ", null, null, default)), Is.EqualTo("Choose the payer."));
            var id = await _configs.AddAsync(_hospital, "1003", null, null, default);
            Assert.That(await Fail(() => _configs.AddAsync(_hospital, "1003@HCX", null, null, default)), Is.EqualTo("This payer already has a configuration."));

            Task Save(NhcxPayerBehaviour v) => _configs.SaveAsync(_hospital, id, new NhcxPayerConfigInput { Values = v }, null, default);
            Assert.That(await Fail(() => Save(new() { CheckPollSeconds = 301 })), Is.EqualTo("Poll every 0 to 300 seconds."));
            Assert.That(await Fail(() => Save(new() { ProcedureFactors = "1,1.5" })), Is.EqualTo("Write the factors as decimals between 0 and 1, separated by commas."));
            Assert.That(await Fail(() => Save(new() { WorkflowIds = new() { ["claim"] = "15-a" } })), Is.EqualTo("A workflow id is letters and digits."));
            Assert.That(await Fail(() => Save(new() { PayerSystem = "not a url" })), Is.EqualTo("Enter the payer code system as a URL."));

            var gov = (await _configs.ListAsync(_hospital, default))[0];
            Assert.That(await Fail(() => _configs.SaveAsync(_hospital, gov.Id, new NhcxPayerConfigInput { Values = new() { AuthRequirements = "auto" } }, null, default)),
                Is.EqualTo("The default needs a value for every field."));
            Assert.That(await Fail(async () => await _configs.DeleteAsync(_hospital, gov.Id, null, default)), Does.Contain("cannot be removed"));
        }

        [Test]
        public async Task OtherHospitals_DoNotSeeTheRow()
        {
            var id = await _configs.AddAsync(_hospital, "1003", null, null, default);
            Assert.ThrowsAsync<NhcxSettingsException>(async () => await _configs.GetAsync(Guid.NewGuid(), id, default));
        }
    }

    [TestFixture]
    public class NhcxParticipantMasterTests
    {
        private static string List(params (string Code, string Name)[] rows)
            => new JsonObject
            {
                ["participantdetails"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject
                {
                    ["participantcode"] = r.Code, ["participantname"] = r.Name, ["address"] = "None", ["state"] = "Bihar",
                }).ToArray()),
            }.ToJsonString();

        [Test]
        public async Task Refresh_PullsBothKindsForPayersAndTpas_RetiresTheMissing_AndDropsOtherRoles()
        {
            using var kit = new NhcxTestKit();
            var asked = new List<JsonObject>();
            kit.Fake.Route = (url, body) =>
            {
                if (!url.EndsWith("/fetch/participants/list")) return null;
                var q = JsonNode.Parse(body)!.AsObject();
                lock (asked) asked.Add(q);
                return (q["role"]!.ToString(), q["entitytype"]!.ToString()) switch
                {
                    ("PAYER", "Gov") => (200, List(("1001", "SHA HP"))),
                    ("PAYER", "Pvt") => (200, List(("1003@hcx", "Star Health"), ("", "no code"))),
                    ("TPA", "Pvt") => (200, List(("2001", "Medi Assist"), ("1003", "Star as TPA"))),
                    _ => (200, "[]"),
                };
            };
            using (var db = kit.Db())
            {
                db.NhcxParticipants.Add(new NhcxParticipant { Code = "1099@hcx", Name = "Gone", Role = "PAYER", EntityType = "pvt", PlanFetchedAt = kit.Now });
                db.NhcxParticipants.Add(new NhcxParticipant { Code = "3001@hcx", Name = "A hospital", Role = "PROVIDER", EntityType = "pvt" });
                await db.SaveChangesAsync();
            }

            using var db2 = kit.Db();
            var master = new NhcxParticipantMaster(db2, kit.Gateway, NullLogger<NhcxParticipantMaster>.Instance);
            var (payers, tpas) = await master.RefreshAsync(kit.Now, default);

            Assert.That((payers, tpas), Is.EqualTo((2, 1)));
            Assert.That(asked, Has.Count.EqualTo(4));
            Assert.That(asked[0]["fromdate"]!.ToString(), Is.EqualTo("11/12/2016"), "ten years back in the sandbox");
            Assert.That(asked[0]["todate"]!.ToString(), Is.EqualTo("11/12/2026"));
            var all = await db2.NhcxParticipants.AsNoTracking().ToListAsync();
            Assert.That(all.Single(p => p.Code == "1001@hcx").EntityType, Is.EqualTo("gov"));
            Assert.That(all.Single(p => p.Code == "1003@hcx").Role, Is.EqualTo("PAYER"), "a code under two roles keeps PAYER");
            var gone = all.Single(p => p.Code == "1099@hcx");
            Assert.That(gone.Active, Is.False);
            Assert.That(gone.PlanFetchedAt, Is.EqualTo(kit.Now), "a refresh never touches the in-network date");
            Assert.That(all.Any(p => p.Role == "PROVIDER"), Is.False);

            var summary = await master.SummaryAsync("payer", null, "star", kit.Now, default);
            Assert.That(summary.Payers, Is.EqualTo(new NhcxParticipantCounts(2, 1, 1)));
            Assert.That(summary.Tpas, Is.EqualTo(new NhcxParticipantCounts(1, 0, 1)));
            Assert.That(summary.Rows.Select(r => r.Name), Is.EqualTo(new[] { "Star Health" }));
            Assert.That(summary.Stale, Is.False);
            Assert.ThrowsAsync<NhcxSettingsException>(async () => await master.SummaryAsync("PROVIDER", null, null, kit.Now, default));
        }

        [Test]
        public async Task Refresh_OneFailure_ChangesNothing()
        {
            using var kit = new NhcxTestKit();
            kit.Fake.Route = (url, body) => url.EndsWith("/fetch/participants/list")
                ? (body.Contains("TPA") ? (500, "{}") : (200, List(("1001", "SHA HP"))))
                : null;
            using var db = kit.Db();
            db.NhcxParticipants.Add(new NhcxParticipant { Code = "1099@hcx", Name = "Kept", Role = "PAYER", EntityType = "pvt" });
            await db.SaveChangesAsync();
            var master = new NhcxParticipantMaster(db, kit.Gateway, NullLogger<NhcxParticipantMaster>.Instance);
            var ex = Assert.ThrowsAsync<NhcxGatewayException>(async () => await master.RefreshAsync(kit.Now, default));
            Assert.That(ex!.Code, Is.EqualTo("PARTICIPANT_HTTP_500"));
            Assert.That((await db.NhcxParticipants.AsNoTracking().SingleAsync()).Active, Is.True);
        }
    }

    [TestFixture]
    public class NhcxRegistryWritesTests
    {
        [Test]
        public async Task UpdateParticipant_SendsTheWholeRecordBack_WithTheCertificateBase64()
        {
            using var kit = new NhcxTestKit();
            string? sent = null;
            kit.Fake.Route = (url, body) =>
            {
                if (url.EndsWith("/participant/search"))
                    return (200, new JsonObject
                    {
                        ["participants"] = new JsonArray(new JsonObject
                        {
                            ["participant_code"] = NhcxTestKit.Hospital, ["participant_name"] = "GLISAN", ["primary_email"] = "a@b.in",
                            ["endpoint_url"] = "https://old/in", ["roles"] = new JsonArray("provider"), ["status"] = "Active",
                        }),
                    }.ToJsonString());
                if (url.EndsWith("/participant/update")) { sent = body; return (200, "{}"); }
                return null;
            };
            const string pem = "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----";
            await kit.Gateway.Client!.UpdateParticipantAsync(kit.Gateway.Profiles!.Default,
                new JsonObject { ["endpoint_url"] = "https://new/in", ["encryption_cert"] = pem }, default);
            var o = JsonNode.Parse(sent!)!.AsObject();
            Assert.That(o["participant_name"]!.ToString(), Is.EqualTo("GLISAN"));
            Assert.That(o["primary_email"]!.ToString(), Is.EqualTo("a@b.in"));
            Assert.That(o["endpoint_url"]!.ToString(), Is.EqualTo("https://new/in"));
            Assert.That(o["signing_cert_path"]!.ToString(), Is.EqualTo(string.Empty));
            Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(o["encryption_cert"]!.ToString())), Is.EqualTo(pem));
        }

        [Test]
        public void UpdateParticipant_Refusal_NamesTheFieldsAndReason()
        {
            using var kit = new NhcxTestKit();
            kit.Fake.Route = (url, _) =>
                url.EndsWith("/participant/search") ? (200, "{\"participant_code\":\"1000012345@hcx\",\"roles\":[\"provider\"]}")
                : url.EndsWith("/participant/update") ? (400, "{\"error\":{\"code\":\"NHCX-1016\",\"message\":\"bad url\"}}")
                : null;
            var ex = Assert.ThrowsAsync<NhcxGatewayException>(async () =>
                await kit.Gateway.Client!.UpdateParticipantAsync(kit.Gateway.Profiles!.Default, new JsonObject { ["endpoint_url"] = "x" }, default));
            Assert.That(ex!.Code, Is.EqualTo("PARTICIPANT_UPDATE_HTTP_400"));
            Assert.That(ex.Message, Is.EqualTo("participant registry refused the update of endpoint_url: bad url"));
        }

        [TestCase("https://h.in/nhcx/in", "https://h.in/nhcx/in/", true)]
        [TestCase("https://H.in/nhcx", "https://h.in/nhcx/in", true)]
        [TestCase("https://h.in/nhcx/in", "https://h.in/nhcx", true)]
        [TestCase("https://other.in/in", "https://h.in/nhcx/in", false)]
        public void SameEndpoint_IgnoresSlashesCaseAndTheInSuffix(string registered, string publicUrl, bool same)
            => Assert.That(NhcxSettingsService.SameEndpoint(registered, publicUrl), Is.EqualTo(same));

        [Test]
        public void ProbeAck_VerifiesOnlyWithTheSameParticipantAndSecret()
        {
            using var kit = new NhcxTestKit();
            var health = kit.Gateway.Health("abc123");
            var ack = health["probe_ack"]!.ToString();
            Assert.That(NhcxChecks.Verify(NhcxChecks.ProbeKey(kit.Gateway.Profiles!.Default), "abc123", ack), Is.True);
            var other = new NhcxProfile { Code = kit.Gateway.Profiles.Default.Code, ClientSecret = "different" };
            Assert.That(NhcxChecks.Verify(NhcxChecks.ProbeKey(other), "abc123", ack), Is.False);
            Assert.That(kit.Gateway.Health(new string('a', 129)).ContainsKey("probe_ack"), Is.False);
        }

        [Test]
        public async Task Checks_ReportTokenRecordAndCertificate()
        {
            using var kit = new NhcxTestKit();
            kit.Fake.Route = (url, _) => url.EndsWith("/participant/search")
                ? (200, "{\"participant_code\":\"1000012345@hcx\",\"participant_name\":\"GLISAN\",\"status\":\"Active\",\"roles\":[\"provider\"]}")
                : null;
            var report = await NhcxChecks.RunAsync(kit.Gateway, default);
            Assert.That(report.Checks.Select(c => (c.Name, c.Ok)), Is.EqualTo(new[]
            {
                ("session token", true), ("participant record", true), ("encryption certificate", true),
            }));
            Assert.That(report.Cert, Is.EqualTo("match"));
            Assert.That(report.Checks[1].Detail, Does.Contain("no endpoint_url registered"));

            kit.Fake.Certs[NhcxTestKit.Hospital] = NhcxTestKit.CertificatePem(kit.PayerKey, "someone else");
            Assert.That((await NhcxChecks.RunAsync(kit.Gateway, default)).Cert, Is.EqualTo("mismatch"));
        }
    }

    [TestFixture]
    public class NhcxKeyRotationTests
    {
        private string _dir = null!;

        [SetUp] public void SetUp() { _dir = Path.Combine(Path.GetTempPath(), "nhcx-keys-" + Guid.NewGuid()); Directory.CreateDirectory(_dir); }
        [TearDown] public void TearDown() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

        private NhcxTestKit KitWithKeyFile(out string keyFile)
        {
            var path = Path.Combine(_dir, "active.key");
            keyFile = path;
            NhcxTestKit? kit = null;
            kit = new NhcxTestKit(o => { File.WriteAllText(path, o.Participant.PrivateKey); o.Participant.PrivateKey = "@" + path; });
            return kit;
        }

        private static (string Key, string Cert) NewKey(out RSA rsa)
        {
            rsa = RSA.Create(2048);
            return (rsa.ExportPkcs8PrivateKeyPem(), NhcxTestKit.CertificatePem(rsa, "new"));
        }

        [Test]
        public void StageActivateRetire_SwitchesKeysWithoutARestart()
        {
            using var kit = KitWithKeyFile(out var keyFile);
            var keys = kit.Gateway.Keys!;
            var profile = kit.Gateway.Profiles!.Default;
            var oldFp = profile.KeyFingerprint;
            var (pem, cert) = NewKey(out var rsa);

            keys.Stage(pem, cert);
            Assert.That(keys.Slots()[1].Empty, Is.False);
            Assert.That(keys.StagedCertificatePem(), Does.StartWith("-----BEGIN CERTIFICATE-----"));
            Assert.That(profile.KeyFingerprint, Is.EqualTo(oldFp), "a staged key opens nothing");

            keys.Activate();
            Assert.That(profile.KeyFingerprint, Is.EqualTo(NhcxJwe.Fingerprint(rsa)));
            Assert.That(NhcxJwe.Fingerprint(profile.PreviousKey!), Is.EqualTo(oldFp));
            Assert.That(NhcxJwe.Fingerprint(NhcxJwe.ParsePrivateKey(File.ReadAllText(keyFile))), Is.EqualTo(NhcxJwe.Fingerprint(rsa)));
            var slots = keys.Slots();
            Assert.That(slots[0].CertificateValidUntil, Is.Not.Null);
            Assert.That(slots[1].Empty && !slots[2].Empty, Is.True);
            Assert.That(kit.Gateway.Profiles.OwnsKey(kit.HospitalKey), Is.True, "the old key still counts as ours until retired");

            keys.Retire();
            Assert.That(profile.PreviousKey, Is.Null);
            Assert.That(keys.Slots()[2].Empty, Is.True);
            Assert.That(kit.Gateway.Profiles.OwnsKey(kit.HospitalKey), Is.False);
        }

        [Test]
        public void Refusals_FollowG2()
        {
            using var kit = KitWithKeyFile(out _);
            var keys = kit.Gateway.Keys!;
            string Fail(Action a) => Assert.Throws<NhcxGatewayException>(() => a())!.Message;
            var (pem, cert) = NewKey(out _);
            var (_, otherCert) = NewKey(out _);
            Assert.That(Fail(() => keys.Stage("", cert)), Is.EqualTo("Paste the new private key (PEM)."));
            Assert.That(Fail(() => keys.Stage(pem, otherCert)), Is.EqualTo("the staged certificate does not carry the staged key's public half"));
            Assert.That(Fail(() => keys.Stage(kit.HospitalKey.ExportPkcs8PrivateKeyPem(), NhcxTestKit.CertificatePem(kit.HospitalKey, "h"))),
                Is.EqualTo("that is the active key already"));
            Assert.That(Fail(() => keys.Activate()), Is.EqualTo("no key is staged"));
            Assert.That(Fail(() => keys.Retire()), Is.EqualTo("no previous key is held"));
        }

        [Test]
        public void InlineKey_CannotBeActivated()
        {
            using var kit = new NhcxTestKit();
            Assert.That(kit.Gateway.Keys!.ActiveKeyInline, Is.True);
            var ex = Assert.Throws<NhcxGatewayException>(() => kit.Gateway.Keys.Activate());
            Assert.That(ex!.Message, Does.Contain("is inline PEM, not an @file reference"));
        }
    }
}
