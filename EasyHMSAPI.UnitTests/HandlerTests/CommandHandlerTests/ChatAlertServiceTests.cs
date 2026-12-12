using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.Services.Models;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class ChatAlertServiceTests
    {
        // ─── Web Push crypto ────────────────────────────────────────────────────

        /// <summary>Decrypts an aes128gcm body as a browser would (RFC 8291 and 8188), to prove Encrypt is right.</summary>
        private static byte[] BrowserDecrypt(byte[] body, ECDiffieHellman ua, byte[] authSecret)
        {
            var salt = body[..16];
            var idLen = body[20];
            var asPublic = body[21..(21 + idLen)];
            var cipher = body[(21 + idLen)..];
            using var server = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] },
            });
            var uaPublic = new byte[] { 4 }.Concat(ua.ExportParameters(false).Q.X!).Concat(ua.ExportParameters(false).Q.Y!).ToArray();
            var shared = ua.DeriveRawSecretAgreement(server.PublicKey);
            var keyInfo = Encoding.ASCII.GetBytes("WebPush: info\0").Concat(uaPublic).Concat(asPublic).ToArray();
            var ikm = HKDF.Expand(HashAlgorithmName.SHA256, HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret), 32, keyInfo);
            var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
            var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
            var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
            var plain = new byte[cipher.Length - 16];
            using (var gcm = new AesGcm(cek, 16)) gcm.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);
            Assert.That(plain[^1], Is.EqualTo(2), "last record delimiter");
            return plain[..^1];
        }

        [Test]
        public void Encrypt_GivesABodyTheBrowserCanRead()
        {
            using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var p = ua.ExportParameters(false);
            var p256dh = WebPushCrypto.ToBase64Url(new byte[] { 4 }.Concat(p.Q.X!).Concat(p.Q.Y!).ToArray());
            var auth = RandomNumberGenerator.GetBytes(16);
            var payload = "{\"title\":\"Neha Tirkey tagged you\",\"body\":\"In Ward 3 nurses\"}";

            var body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes(payload), p256dh, WebPushCrypto.ToBase64Url(auth));

            Assert.That(body.Length, Is.EqualTo(16 + 4 + 1 + 65 + payload.Length + 1 + 16));
            Assert.That(Encoding.UTF8.GetString(BrowserDecrypt(body, ua, auth)), Is.EqualTo(payload));
        }

        [Test]
        public void Vapid_SignsAJwtThatThePublicKeyVerifies()
        {
            var (pub, priv) = WebPushCrypto.NewVapidKeys();
            var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            var header = WebPushCrypto.VapidAuthorization("https://fcm.googleapis.com/fcm/send/abc", "mailto:it@hospital.in", pub, priv, now);

            Assert.That(header, Does.StartWith("vapid t=").And.EndWith($", k={pub}"));
            var jwt = header["vapid t=".Length..header.IndexOf(", k=", StringComparison.Ordinal)].Split('.');
            var claims = JsonDocument.Parse(WebPushCrypto.FromBase64Url(jwt[1])).RootElement;
            Assert.That(claims.GetProperty("aud").GetString(), Is.EqualTo("https://fcm.googleapis.com"));
            Assert.That(claims.GetProperty("exp").GetInt64(), Is.EqualTo(now.AddHours(12).ToUnixTimeSeconds()));

            var key = WebPushCrypto.FromBase64Url(pub);
            using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[1..33], Y = key[33..65] } });
            Assert.That(ecdsa.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), WebPushCrypto.FromBase64Url(jwt[2]), HashAlgorithmName.SHA256), Is.True);
        }

        // ─── Rules ──────────────────────────────────────────────────────────────

        [Test]
        public void Decide_OffDutyPeopleHearOnlyUrgentAndTags_MutedChatsStayQuiet()
        {
            Guid onDuty = Guid.NewGuid(), offDuty = Guid.NewGuid(), mutedOnDuty = Guid.NewGuid(), taggedOff = Guid.NewGuid();
            var duty = new HashSet<Guid> { onDuty, mutedOnDuty };

            var plain = ChatAlertService.Decide(new[] { onDuty, offDuty, mutedOnDuty, taggedOff }, new HashSet<Guid> { taggedOff }, new HashSet<Guid> { mutedOnDuty }, duty, urgent: false, direct: false);
            Assert.That(plain.Single(x => x.UserId == onDuty).Push, Is.True);
            Assert.That(plain.Single(x => x.UserId == offDuty).Push, Is.False);
            Assert.That(plain.Single(x => x.UserId == mutedOnDuty).Push, Is.False);
            var tag = plain.Single(x => x.UserId == taggedOff);
            Assert.That(tag.Push && tag.Reason == ChatAlertService.Mention, Is.True);
            Assert.That(tag.FollowUp, Is.False, "an off-duty tag is pushed but not chased on WhatsApp");

            var urgent = ChatAlertService.Decide(new[] { offDuty, mutedOnDuty }, new HashSet<Guid>(), new HashSet<Guid> { mutedOnDuty }, duty, urgent: true, direct: false);
            Assert.That(urgent.All(x => x.Push && x.FollowUp && x.Reason == ChatAlertService.Urgent), Is.True);
        }

        [Test]
        public void InShift_CoversNightShiftsAcrossMidnight_WithHalfAnHourEitherSide()
        {
            var night = new DateOnly(2026, 12, 7);
            Assert.That(ChatAlertService.InShift(night, new TimeOnly(20, 0), new TimeOnly(8, 0), new DateTime(2026, 12, 8, 3, 0, 0)), Is.True);
            Assert.That(ChatAlertService.InShift(night, new TimeOnly(20, 0), new TimeOnly(8, 0), new DateTime(2026, 12, 7, 19, 40, 0)), Is.True);
            Assert.That(ChatAlertService.InShift(night, new TimeOnly(20, 0), new TimeOnly(8, 0), new DateTime(2026, 12, 8, 9, 0, 0)), Is.False);
            Assert.That(ChatAlertService.InShift(night, new TimeOnly(8, 0), new TimeOnly(14, 0), new DateTime(2026, 12, 7, 15, 0, 0)), Is.False);
        }

        [Test]
        public void LockScreenWords_NeverCarryTheMessage()
        {
            var (t, b) = ChatAlertService.Words(ChatAlertService.Mention, "Neha Tirkey", "Ward 3 nurses", "GROUP");
            Assert.That(t, Is.EqualTo("Neha Tirkey tagged you"));
            Assert.That(b, Is.EqualTo("In Ward 3 nurses. Open 1HMS to read it."));
            Assert.That(ChatAlertService.Words(ChatAlertService.Urgent, "Dr Avinash Kumar", "Hospital announcements", "ANNOUNCEMENT").Title, Is.EqualTo("Urgent announcement from Dr Avinash Kumar"));
        }

        // ─── End to end with fakes ──────────────────────────────────────────────

        private sealed class FakePush : IWebPushSender
        {
            public bool IsConfigured => true;
            public string? PublicKey => "key";
            public List<(string Endpoint, string Payload, bool Urgent)> Sent { get; } = new();
            public HashSet<string> GoneEndpoints { get; } = new();
            public Task<WebPushOutcome> SendAsync(WebPushTarget target, string payloadJson, bool urgent, CancellationToken ct)
            {
                if (GoneEndpoints.Contains(target.Endpoint)) return Task.FromResult(WebPushOutcome.Gone);
                Sent.Add((target.Endpoint, payloadJson, urgent));
                return Task.FromResult(WebPushOutcome.Sent);
            }
        }

        private sealed class FakeWhatsApp : IWhatsAppMessagingService
        {
            public List<(string Mobile, string Template, Dictionary<string, string> Values)> Sent { get; } = new();
            public Task<WhatsAppSendResult> SendNamedTemplateTrackedAsync(string mobileNumber, string templateName, IReadOnlyList<KeyValuePair<string, string>> parameters)
            {
                Sent.Add((mobileNumber, templateName, parameters.ToDictionary(p => p.Key, p => p.Value)));
                return Task.FromResult(new WhatsAppSendResult { Accepted = true, MessageId = "wamid.1" });
            }
            public Task<WhatsAppSendResult> SendTemplateWithButtonsAsync(string m, string t, string l, IReadOnlyList<KeyValuePair<string, string>> p, IReadOnlyList<string> b) => throw new NotImplementedException();
            public Task<bool> SendOtpAsync(string m, string o) => throw new NotImplementedException();
            public Task<bool> SendInvitationAsync(string m, string h, string r, string u) => throw new NotImplementedException();
            public Task<bool> SendLoginDetailsAsync(string m, string h, string l, string p) => throw new NotImplementedException();
            public Task<bool> SendAppointmentConfirmationAsync(string a, string b, string c, string d, string e, string f, string g) => throw new NotImplementedException();
            public Task<bool> SendPrescriptionAsync(string a, string b, string c, string d, string e) => throw new NotImplementedException();
            public Task<bool> SendDischargeNotificationAsync(string a, string b, string c, string d) => throw new NotImplementedException();
            public Task<bool> SendDischargeSummaryAsync(string a, string b, string c, string d, string e) => throw new NotImplementedException();
            public Task<bool> SendPayslipNotificationAsync(string a, string b, string c, decimal d, string e) => throw new NotImplementedException();
            public Task<bool> SendLabReportAsync(string a, string b, string c, string d, string e) => throw new NotImplementedException();
            public Task<bool> SendDoctorNewOnlineAppointmentAlertAsync(string a, string b, string c, string d, string e, string f) => throw new NotImplementedException();
            public Task<bool> SendHealthWikiInviteAsync(string a, string b, string c, string d) => throw new NotImplementedException();
            public Task<bool> SendHealthWikiTemplateAsync(string a, string b, IReadOnlyList<KeyValuePair<string, string>> c) => throw new NotImplementedException();
            public Task<WhatsAppSendResult> SendHealthWikiTemplateTrackedAsync(string a, string b, IReadOnlyList<KeyValuePair<string, string>> c) => throw new NotImplementedException();
        }

        private sealed class FakeSms : ISmsService
        {
            public List<(string Mobile, string Text)> Sent { get; } = new();
            public Task<bool> SendOtpSmsAsync(string mobileNumber, string otp) => throw new NotImplementedException();
            public Task<bool> SendInvitationSmsAsync(string mobileNumber, string message) { Sent.Add((mobileNumber, message)); return Task.FromResult(true); }
        }

        private AppDbContext _context = null!;
        private ChatService _chat = null!;
        private ChatAlertService _alerts = null!;
        private FakePush _push = null!;
        private FakeWhatsApp _wa = null!;
        private FakeSms _sms = null!;
        private Guid _hospital, _mary, _neha, _ravi;
        private readonly CancellationToken _ct = CancellationToken.None;
        // 7 Dec 2026, 10:00 India time
        private static readonly DateTime Morning = new(2026, 12, 7, 4, 30, 0, DateTimeKind.Utc);

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _chat = new ChatService(_context);
            _push = new FakePush();
            _wa = new FakeWhatsApp();
            _sms = new FakeSms();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WebApp:BaseUrl"] = "https://1hms.nexeagle.com" }).Build();
            _alerts = new ChatAlertService(_context, _push, config, _wa, _sms);
            _hospital = Guid.NewGuid();
            var role = new Role { RoleID = Guid.NewGuid(), HospitalID = _hospital, RoleName = "Nurse" };
            _context.Roles.Add(role);
            _mary = Person("Mary Thomas", "9800000001", role);
            _neha = Person("Neha Tirkey", "9800000002", role);
            _ravi = Person("Ravi Ekka", "9800000003", role);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Guid Person(string name, string mobile, Role role)
        {
            var id = Guid.NewGuid();
            _context.Users.Add(new User { UserID = id, MobileNumber = mobile, UserStatusId = 1 });
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = id, FullName = name, UserStatusId = 1 });
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = _hospital, UserID = id });
            _context.UserRoles.Add(new UserRole { UserID = id, RoleID = role.RoleID });
            _context.ChatPushSubscriptions.Add(new ChatPushSubscription { UserId = id, Endpoint = $"https://push.example/{mobile}", EndpointHash = ChatAlertService.Hash($"https://push.example/{mobile}"), P256dh = "k", Auth = "a" });
            return id;
        }

        /// <summary>Ravi works nights only: off duty in the morning.</summary>
        private void RaviOnNights()
        {
            var emp = new HrEmployee
            {
                HrEmployeeId = Guid.NewGuid(), HospitalId = _hospital, UserId = _ravi, EmployeeCode = "EMP-9", FirstName = "Ravi", LastName = "Ekka",
                Gender = "Male", ContactNumber = "9800000003", EmploymentType = "FULL_TIME_SALARIED", Designation = "Staff Nurse",
                PanNumber = "ABCDE1234F", PayrollTrack = "TRACK_A_SALARIED", IsActive = true, Status = "ACTIVE",
            };
            var night = new HrHospitalShift { HospitalId = _hospital, ShiftCode = "SFT_N", ShiftName = "Night", StartTime = new TimeOnly(20, 0), EndTime = new TimeOnly(8, 0), IsActive = true };
            _context.HrEmployee.Add(emp);
            _context.Set<HrHospitalShift>().Add(night);
            _context.Set<HrDutyRoster>().Add(new HrDutyRoster { HospitalId = _hospital, HrEmployeeId = emp.HrEmployeeId, HrHospitalShiftId = night.HrHospitalShiftId, RosterDate = new DateOnly(2026, 12, 7) });
            _context.SaveChanges();
        }

        private async Task<(Guid Group, Guid Message)> Post(string text)
        {
            var g = await _chat.CreateGroupAsync(_mary, _hospital, "Ward 3 nurses", new[] { _neha, _ravi }, false, _ct);
            var m = await _chat.SendAsync(_mary, _hospital, g.Data!.Id, text, false, null, _ct);
            Assert.That(m.Success, Is.True, m.Message);
            return (g.Data.Id, m.Data!.Id);
        }

        [Test]
        public async Task AMessage_ReachesOnDutyStaff_AndATagReachesOffDutyStaff_WithoutTheText()
        {
            RaviOnNights();
            var (_, plainMsg) = await Post("Drip chart for today is up");
            await _alerts.HandleMessageAsync(plainMsg, Morning, _ct);
            Assert.That(_push.Sent.Select(s => s.Endpoint), Is.EquivalentTo(new[] { "https://push.example/9800000002" }), "Neha only: Ravi is off duty");

            _push.Sent.Clear();
            var g = _context.ChatConversations.Single().ChatConversationId;
            var tag = await _chat.SendAsync(_mary, _hospital, g, $"@[Ravi Ekka](user:{_ravi}) please check bed 9 tonight", false, null, _ct);
            await _alerts.HandleMessageAsync(tag.Data!.Id, Morning.AddMinutes(5), _ct);

            var toRavi = _push.Sent.Single(s => s.Endpoint.EndsWith("0003"));
            Assert.That(toRavi.Urgent, Is.True);
            Assert.That(toRavi.Payload, Does.Contain("Mary Thomas tagged you").And.Contain("Ward 3 nurses").And.Not.Contain("bed 9"));
            Assert.That(_context.ChatAlerts.Count(), Is.EqualTo(0), "off-duty tags are not chased");
        }

        [Test]
        public async Task ABusyGroup_NotifiesOnceAMinute()
        {
            var (g, first) = await Post("one");
            await _alerts.HandleMessageAsync(first, Morning, _ct);
            var second = await _chat.SendAsync(_mary, _hospital, g, "two", false, null, _ct);
            await _alerts.HandleMessageAsync(second.Data!.Id, Morning.AddSeconds(20), _ct);
            var third = await _chat.SendAsync(_mary, _hospital, g, "three", false, null, _ct);
            await _alerts.HandleMessageAsync(third.Data!.Id, Morning.AddSeconds(90), _ct);

            Assert.That(_push.Sent.Count(s => s.Endpoint.EndsWith("0002")), Is.EqualTo(2));
        }

        [Test]
        public async Task AnUnreadTag_GoesToWhatsAppAfterFiveMinutes_ThenSms_AndAReadOneStops()
        {
            var (g, _) = await Post("hello");
            var tag = await _chat.SendAsync(_mary, _hospital, g, $"@[Neha Tirkey](user:{_neha}) @[Ravi Ekka](user:{_ravi}) BP round now", false, null, _ct);
            var sentAt = _context.ChatMessages.Single(m => m.ChatMessageId == tag.Data!.Id).CreatedAt;
            await _alerts.HandleMessageAsync(tag.Data!.Id, sentAt, _ct);
            Assert.That(_context.ChatAlerts.Count(), Is.EqualTo(2));

            await _alerts.FollowUpAsync(sentAt.AddMinutes(4), _ct);
            Assert.That(_wa.Sent, Is.Empty, "too early");

            await _chat.MarkReadAsync(_neha, _hospital, g, _ct); // Neha opens the chat
            await _alerts.FollowUpAsync(sentAt.AddMinutes(5), _ct);
            var wa = _wa.Sent.Single();
            Assert.That(wa.Mobile, Is.EqualTo("9800000003"));
            Assert.That(wa.Template, Is.EqualTo(ChatAlertService.WhatsAppTemplate));
            Assert.That(wa.Values["sender_name"], Is.EqualTo("Mary Thomas"));
            Assert.That(wa.Values["chat_name"], Is.EqualTo("Ward 3 nurses"));
            Assert.That(wa.Values["link"], Is.EqualTo($"https://1hms.nexeagle.com/chat?c={g}"));
            Assert.That(string.Join(" ", wa.Values.Values), Does.Not.Contain("BP round"));

            await _alerts.FollowUpAsync(sentAt.AddMinutes(10), _ct);
            var sms = _sms.Sent.Single();
            Assert.That(sms.Text, Is.EqualTo($"1HMS: Mary Thomas tagged you in Ward 3 nurses. Open https://1hms.nexeagle.com/chat?c={g}"));
            Assert.That(_context.ChatAlerts.All(a => a.ClosedAt != null), Is.True);
            Assert.That(_context.ChatAlerts.Single(a => a.UserId == _neha).ClosedReason, Is.EqualTo("READ"));

            await _alerts.FollowUpAsync(sentAt.AddMinutes(20), _ct);
            Assert.That(_wa.Sent.Count + _sms.Sent.Count, Is.EqualTo(2), "nothing sent twice");
        }

        [Test]
        public async Task AGoneDevice_IsForgotten_AndSigningOutRemovesThisDevice()
        {
            _push.GoneEndpoints.Add("https://push.example/9800000002");
            var (_, m) = await Post("hi");
            await _alerts.HandleMessageAsync(m, Morning, _ct);
            Assert.That(_context.ChatPushSubscriptions.Any(s => s.UserId == _neha), Is.False);

            Assert.That(await _alerts.UnsubscribeAsync(_ravi, "https://push.example/9800000003", _ct), Is.True);
            Assert.That(_context.ChatPushSubscriptions.Any(s => s.UserId == _ravi), Is.False);
        }
    }
}
