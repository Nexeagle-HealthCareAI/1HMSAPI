using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.Services.Models;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>
    /// A user changing their OWN mobile number or e-mail: the new value is saved only after the code sent to it is entered,
    /// plus the current password (or a code to the current mobile for an account with no password).
    /// </summary>
    [TestFixture]
    public class ContactChangeOtpTests
    {
        private const string Password = "Correct-Horse-9";

        private AppDbContext _context = null!;
        private Mock<IWhatsAppMessagingService> _whatsApp = null!;
        private Mock<IEmailService> _email = null!;
        private Mock<IMaskingService> _masking = null!;
        private IConfiguration _config = null!;
        private ContactChangeRequestHandler _request = null!;
        private ContactChangeConfirmHandler _confirm = null!;

        // Codes the handlers "sent", by destination.
        private readonly Dictionary<string, string> _sent = new();

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _sent.Clear();
            _whatsApp = new Mock<IWhatsAppMessagingService>();
            _whatsApp.Setup(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((to, code) => _sent[to] = code).ReturnsAsync(true);
            _email = new Mock<IEmailService>();
            _email.Setup(e => e.SendOtpEmailAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((to, code) => _sent[to] = code).ReturnsAsync(true);
            _masking = new Mock<IMaskingService>();
            _masking.Setup(m => m.IsMaskingEnabled()).Returns(false);
            _masking.Setup(m => m.Mask(It.IsAny<string>())).Returns((string s) => s);
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

            _request = new ContactChangeRequestHandler(_context, _whatsApp.Object, _email.Object, _config, _masking.Object);
            _confirm = new ContactChangeConfirmHandler(_context, _masking.Object, _whatsApp.Object, _config);
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        /// <summary>Admin by default (strict proof); pass admin:false for a staff member or doctor (one code to the new value).</summary>
        private User SeedUser(string mobile, string email, bool withPassword, bool admin = true)
        {
            var user = new User { UserID = Guid.NewGuid(), UserStatusId = (int)UserStatusEnum.Active, MobileNumber = mobile, Email = email, CreatedAt = DateTime.UtcNow };
            _context.Users.Add(user);
            _context.UserAuths.Add(new UserAuth
            {
                UserAuthID = Guid.NewGuid(),
                UserID = user.UserID,
                UserStatusId = (int)UserStatusEnum.Active,
                HashedPassword = withPassword ? PasswordHasher.Hash(Password, 1000) : null,
            });
            var roleId = Guid.NewGuid();
            _context.Roles.Add(new Role { RoleID = roleId, HospitalID = null, RoleName = admin ? "admindoctor" : "receptionist" });
            _context.UserRoles.Add(new UserRole { UserID = user.UserID, RoleID = roleId });
            _context.SaveChanges();
            return user;
        }

        private async Task<string> MobileOf(Guid id) => (await _context.Users.AsNoTracking().FirstAsync(u => u.UserID == id)).MobileNumber;

        [Test]
        public async Task Mobile_NothingIsSavedUntilTheCodeIsEntered_ThenItIs()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = Password }, CancellationToken.None);

            Assert.That(req.Success, Is.True, req.Message);
            Assert.That(req.NeedsCurrentOtp, Is.False);
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9000000001"), "the number must not change when the code is only sent");

            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9111111111"));
            var log = await _context.UserContactChangeLogs.SingleAsync();
            Assert.That(log.OldValue, Is.EqualTo("9000000001"));
            Assert.That(log.NewValue, Is.EqualTo("9111111111"));
            Assert.That(log.ChangedBy, Is.EqualTo(user.UserID));
            Assert.That(await _context.PendingContactChanges.AnyAsync(), Is.False, "the request is single use");
        }

        [Test]
        public async Task Mobile_Change_TellsTheOldNumber_WithTheNameAndNewNumber()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = user.UserID, FullName = "Aquib" });
            await _context.SaveChangesAsync();
            IReadOnlyList<KeyValuePair<string, string>>? args = null;
            string? to = null, template = null;
            _whatsApp.Setup(w => w.SendNamedTemplateTrackedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<KeyValuePair<string, string>>>()))
                .Callback<string, string, IReadOnlyList<KeyValuePair<string, string>>>((m, t, p) => { to = m; template = t; args = p; })
                .ReturnsAsync(WhatsAppSendResult.Refused);

            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That(to, Is.EqualTo("9000000001"), "the notice goes to the number the account had before");
            Assert.That(template, Is.EqualTo(ContactChangeConfirmHandler.NoticeTemplate));
            Assert.That(args!.Single(a => a.Key == ContactChangeConfirmHandler.NoticeNameParam).Value, Is.EqualTo("Aquib"));
            Assert.That(args!.Single(a => a.Key == ContactChangeConfirmHandler.NoticeWhatParam).Value, Is.EqualTo("mobile number"));
            Assert.That(args!.Single(a => a.Key == ContactChangeConfirmHandler.NoticeNewValueParam).Value, Is.EqualTo("9111111111"));
        }

        [Test]
        public async Task Email_Change_TellsTheAccountsMobile_WithWhatChanged()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);
            IReadOnlyList<KeyValuePair<string, string>>? args = null;
            string? to = null;
            _whatsApp.Setup(w => w.SendNamedTemplateTrackedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<KeyValuePair<string, string>>>()))
                .Callback<string, string, IReadOnlyList<KeyValuePair<string, string>>>((m, t, p) => { to = m; args = p; })
                .ReturnsAsync(WhatsAppSendResult.Refused);

            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "email", NewValue = "new@example.com" }, CancellationToken.None);
            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "email", Otp = _sent["new@example.com"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That(to, Is.EqualTo("9000000001"), "an e-mail change is told to the account's mobile number");
            Assert.That(args!.Single(a => a.Key == ContactChangeConfirmHandler.NoticeWhatParam).Value, Is.EqualTo("e-mail"));
            Assert.That(args!.Single(a => a.Key == ContactChangeConfirmHandler.NoticeNewValueParam).Value, Is.EqualTo("new@example.com"));
        }

        [Test]
        public async Task Mobile_Change_StillSaves_WhenTheNoticeFails()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);
            _whatsApp.Setup(w => w.SendNamedTemplateTrackedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<KeyValuePair<string, string>>>()))
                .ThrowsAsync(new InvalidOperationException("meta down"));

            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9111111111"));
        }

        [Test]
        public async Task Mobile_Change_OfATesterNumber_SendsNoNotice()
        {
            var tester = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["StaffAuth:TesterMobiles"] = "9000000001", ["ASPNETCORE_ENVIRONMENT"] = "Development" }).Build();
            var confirmHandler = new ContactChangeConfirmHandler(_context, _masking.Object, _whatsApp.Object, tester);
            var requestHandler = new ContactChangeRequestHandler(_context, _whatsApp.Object, _email.Object, tester, _masking.Object);
            var user = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);

            var req = await requestHandler.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            var code = req.DevCode ?? _sent["9111111111"];
            await confirmHandler.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = code }, CancellationToken.None);

            _whatsApp.Verify(w => w.SendNamedTemplateTrackedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<KeyValuePair<string, string>>>()), Times.Never);
        }

        [Test]
        public async Task Staff_NeedOnlyTheCodeToTheNewNumber_EvenWithAPassword()
        {
            var staff = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);

            // No password given: a staff member is not asked for one.
            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = staff.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);

            Assert.That(req.Success, Is.True, req.Message);
            Assert.That(req.NeedsCurrentOtp, Is.False);
            Assert.That(_sent.ContainsKey("9000000001"), Is.False, "no code goes to the current number for staff");
            Assert.That(await MobileOf(staff.UserID), Is.EqualTo("9000000001"), "still nothing saved until the code is entered");

            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = staff.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That(await MobileOf(staff.UserID), Is.EqualTo("9111111111"));
        }

        [Test]
        public async Task Staff_WithNoPassword_AlsoNeedOnlyOneCode()
        {
            var staff = SeedUser("9000000001", "a@example.com", withPassword: false, admin: false);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = staff.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = staff.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(req.NeedsCurrentOtp, Is.False);
            Assert.That(confirm.Success, Is.True, confirm.Message);
        }

        [Test]
        public async Task Staff_WrongCode_StillSavesNothing()
        {
            var staff = SeedUser("9000000001", "a@example.com", withPassword: true, admin: false);
            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = staff.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            var right = _sent["9111111111"];

            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = staff.UserID, Channel = "mobile", Otp = right == "123456" ? "654321" : "123456" }, CancellationToken.None);

            Assert.That(confirm.Success, Is.False);
            Assert.That(await MobileOf(staff.UserID), Is.EqualTo("9000000001"));
        }

        [Test]
        public async Task WrongPassword_SendsNothing_AndSavesNothing()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = "not-it" }, CancellationToken.None);

            Assert.That(req.Success, Is.False);
            Assert.That(req.ErrorCode, Is.EqualTo("WRONG_PASSWORD"));
            Assert.That(_sent, Is.Empty);
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9000000001"));
        }

        [Test]
        public async Task MissingPassword_WhenTheAccountHasOne_IsRefused()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);

            Assert.That(req.ErrorCode, Is.EqualTo("PASSWORD_REQUIRED"));
            Assert.That(_sent, Is.Empty);
        }

        [Test]
        public async Task FiveWrongPasswords_LockNewRequests()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);
            var bad = new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = "nope" };

            for (var i = 0; i < ContactChangeRequestHandler.MaxPasswordFailures; i++)
                await _request.Handle(bad, CancellationToken.None);
            var good = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = Password }, CancellationToken.None);

            Assert.That(good.Success, Is.False);
            Assert.That(good.ErrorCode, Is.EqualTo("PASSWORD_LOCKED"));
            Assert.That(_sent, Is.Empty);
        }

        [Test]
        public async Task AccountWithNoPassword_NeedsBothCodes()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: false);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111" }, CancellationToken.None);
            Assert.That(req.Success, Is.True, req.Message);
            Assert.That(req.NeedsCurrentOtp, Is.True);
            Assert.That(_sent.ContainsKey("9000000001"), Is.True, "a code goes to the CURRENT number");

            var onlyNew = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);
            Assert.That(onlyNew.Success, Is.False, "the code from the new number alone is not enough: that is the unattended-session hole");
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9000000001"));

            var both = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"], CurrentOtp = _sent["9000000001"] }, CancellationToken.None);
            Assert.That(both.Success, Is.True, both.Message);
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9111111111"));
        }

        [Test]
        public async Task WrongCode_DoesNotSave_AndFiveWrongLockTheRequest()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);
            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = Password }, CancellationToken.None);
            var right = _sent["9111111111"];
            var wrong = right == "123456" ? "654321" : "123456";

            for (var i = 0; i < ContactChangeConfirmHandler.MaxFailedAttempts; i++)
                await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = wrong }, CancellationToken.None);
            var afterLock = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = right }, CancellationToken.None);

            Assert.That(afterLock.Success, Is.False);
            Assert.That(afterLock.ErrorCode, Is.EqualTo("LOCKED"));
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9000000001"));
        }

        [Test]
        public async Task ExpiredCode_IsRefused()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);
            await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = Password }, CancellationToken.None);
            var pending = await _context.PendingContactChanges.SingleAsync();
            pending.NewOtpExpireAt = DateTime.UtcNow.AddMinutes(-1);
            await _context.SaveChangesAsync();

            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "mobile", Otp = _sent["9111111111"] }, CancellationToken.None);

            Assert.That(confirm.ErrorCode, Is.EqualTo("EXPIRED"));
            Assert.That(await MobileOf(user.UserID), Is.EqualTo("9000000001"));
        }

        [Test]
        public async Task NumberUsedByAnotherAccount_IsRefusedAtRequest()
        {
            var a = SeedUser("9000000001", "a@example.com", withPassword: true);
            SeedUser("9000000002", "b@example.com", withPassword: true);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = a.UserID, Channel = "mobile", NewValue = "9000000002", CurrentPassword = Password }, CancellationToken.None);

            Assert.That(req.ErrorCode, Is.EqualTo("ALREADY_EXISTS"));
            Assert.That(_sent, Is.Empty);
        }

        [Test]
        public async Task BadFormat_IsRefused()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);

            var mobile = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "12345", CurrentPassword = Password }, CancellationToken.None);
            var email = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "email", NewValue = "not-an-email", CurrentPassword = Password }, CancellationToken.None);

            Assert.That(mobile.ErrorCode, Is.EqualTo("INVALID_MOBILE"));
            Assert.That(email.ErrorCode, Is.EqualTo("INVALID_EMAIL"));
        }

        [Test]
        public async Task Email_GoesThroughTheSameFlow()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);

            var req = await _request.Handle(new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "email", NewValue = "new@example.com", CurrentPassword = Password }, CancellationToken.None);
            Assert.That(req.Success, Is.True, req.Message);
            Assert.That((await _context.Users.AsNoTracking().FirstAsync(u => u.UserID == user.UserID)).Email, Is.EqualTo("a@example.com"));

            var confirm = await _confirm.Handle(new ContactChangeConfirmRequestModel { CallerUserId = user.UserID, Channel = "email", Otp = _sent["new@example.com"] }, CancellationToken.None);

            Assert.That(confirm.Success, Is.True, confirm.Message);
            Assert.That((await _context.Users.AsNoTracking().FirstAsync(u => u.UserID == user.UserID)).Email, Is.EqualTo("new@example.com"));
        }

        [Test]
        public async Task SecondRequestWithinThirtySeconds_IsRefused()
        {
            var user = SeedUser("9000000001", "a@example.com", withPassword: true);
            var model = new ContactChangeRequestRequestModel { CallerUserId = user.UserID, Channel = "mobile", NewValue = "9111111111", CurrentPassword = Password };

            await _request.Handle(model, CancellationToken.None);
            var again = await _request.Handle(model, CancellationToken.None);

            Assert.That(again.ErrorCode, Is.EqualTo("TOO_SOON"));
        }
    }
}
