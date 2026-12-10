using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModel;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Sign-up option A (decision B26): the three new calls, the signup token and the tester reset. See docs in decision-log B26.</summary>
    [TestFixture]
    public class SignupOptionATests
    {
        private const string Mobile = "9876543210";
        private const string Secret = "unit-test-secret-key-that-is-long-enough-123456";
        private const string Issuer = "test-issuer";
        private const string Audience = "test-audience";

        private AppDbContext _context = null!;
        private Mock<IWhatsAppMessagingService> _whatsApp = null!;
        private Mock<IMaskingService> _masking = null!;
        private Dictionary<string, string?> _settings = null!;
        private IConfiguration _config = null!;
        private SignupTokenService _tokens = null!;
        private SignupOtpSendHandler _send = null!;
        private SignupOtpVerifyHandler _verify = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _whatsApp = new Mock<IWhatsAppMessagingService>();
            _whatsApp.Setup(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            _masking = new Mock<IMaskingService>();
            _masking.Setup(m => m.IsMaskingEnabled()).Returns(false);
            _masking.Setup(m => m.Mask(It.IsAny<string>())).Returns((string s) => s);

            _settings = new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = Secret,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
            };
            _config = BuildConfig();
            _tokens = new SignupTokenService(_config);
            _send = new SignupOtpSendHandler(_context, _whatsApp.Object, _config, _masking.Object);
            _verify = new SignupOtpVerifyHandler(_context, _masking.Object, _tokens);
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context?.Dispose();
        }

        private IConfiguration BuildConfig()
        {
            var mock = new Mock<IConfiguration>();
            mock.Setup(c => c[It.IsAny<string>()]).Returns((string key) => _settings.TryGetValue(key, out var v) ? v : null);
            return mock.Object;
        }

        private void MakeDevServerWithTester(string mobile)
        {
            _settings["ASPNETCORE_ENVIRONMENT"] = "Development";
            _settings[TesterAccounts.MobilesKey] = mobile;
            _config = BuildConfig();
            _send = new SignupOtpSendHandler(_context, _whatsApp.Object, _config, _masking.Object);
        }

        private Task<ResponseSend> Send(string? mobile = Mobile) => SendAsync(mobile);
        private async Task<ResponseSend> SendAsync(string? mobile) =>
            new ResponseSend(await _send.Handle(new SignupOtpSendRequestModel { MobileNumber = mobile }, CancellationToken.None));
        private sealed record ResponseSend(EasyHMSAPI.Application.ResponseModels.CommandResponseModels.SignupOtpSendResponseModel R);

        /// <summary>A number with sends made at the given minutes ago (positive = in the past).</summary>
        private async Task SeedSends(string mobile, params double[] minutesAgo)
        {
            var now = DateTime.UtcNow;
            _context.PendingSignups.Add(new PendingSignup { MobileNumber = mobile, CreatedAt = now.AddDays(-1), UpdatedAt = now });
            foreach (var m in minutesAgo)
                _context.PendingSignupSends.Add(new PendingSignupSend { MobileNumber = mobile, SentAt = now.AddMinutes(-m) });
            await _context.SaveChangesAsync();
        }

        private static string StoredCode(AppDbContext c, string mobile) => c.PendingSignups.AsNoTracking().First(p => p.MobileNumber == mobile).OtpHash!;

        // ---------- send ----------

        [Test]
        public async Task Send_FirstCode_CreatesPendingRow_LogsTheSend_AndMessagesWhatsApp()
        {
            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
            Assert.That(r.DevCode, Is.Null);
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.PendingSignupSends.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0), "no account may be created");
            _whatsApp.Verify(w => w.SendOtpAsync(Mobile, It.Is<string>(c => c.Length == 6)), Times.Once);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("12345")]
        [TestCase("98765abcde")]
        [TestCase("٩٨٧٦٥٤٣٢١٠")] // Arabic-Indic digits: a look-alike of 9876543210 must not be a second number
        [TestCase("９８７６５４３２１０")] // fullwidth digits
        public async Task Send_InvalidMobile_IsRefused(string? mobile)
        {
            var r = (await Send(mobile)).R;
            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("INVALID_MOBILE"));
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Send_NumberWithAnAccount_GetsTheRegisterMessage_AndNothingIsStored()
        {
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = Mobile, UserStatusId = (int)UserStatusEnum.Active });
            await _context.SaveChangesAsync();

            var r = (await Send()).R;

            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("ALREADY_EXISTS"));
            Assert.That(r.Message, Is.EqualTo("User with this mobile number already exists."));
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(0));
            _whatsApp.Verify(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Send_DeactivatedAccount_GetsTheDeactivatedMessage()
        {
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = Mobile, UserStatusId = (int)UserStatusEnum.Revoked });
            await _context.SaveChangesAsync();

            var r = (await Send()).R;

            Assert.That(r.ErrorCode, Is.EqualTo("DEACTIVATED"));
            Assert.That(r.Message, Does.StartWith("This mobile number belongs to a deactivated account."));
        }

        [Test]
        public async Task Send_LegacyInactiveAccount_IsTreatedAsExisting()
        {
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = Mobile, UserStatusId = (int)UserStatusEnum.Inactive });
            await _context.SaveChangesAsync();

            var r = (await Send()).R;

            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("ALREADY_EXISTS"));
        }

        [Test]
        public async Task Send_SecondCodeWithin30Seconds_IsRefusedWithTheWait()
        {
            await SeedSends(Mobile, 0.1); // 6 seconds ago

            var r = (await Send()).R;

            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("TOO_SOON"));
            Assert.That(r.RetryAfterSeconds, Is.InRange(1, 30));
            Assert.That(await _context.PendingSignupSends.CountAsync(), Is.EqualTo(1), "a refused send is not logged");
        }

        [Test]
        public async Task Send_SixthCodeInTenMinutes_IsRefused_WithTheMinutesToWait()
        {
            await SeedSends(Mobile, 9, 7, 5, 3, 1); // five in the last ten minutes, the oldest 9 minutes ago

            var r = (await Send()).R;

            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("TOO_MANY_CODES"));
            Assert.That(r.RetryAfterMinutes, Is.EqualTo(1), "the 9-minute-old code leaves the window in about a minute");
            Assert.That(r.RetryAfterSeconds, Is.InRange(50, 61));
            _whatsApp.Verify(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Send_FiveCodesOlderThanTenMinutes_DoNotCount()
        {
            await SeedSends(Mobile, 15, 14, 13, 12, 11);

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
        }

        [Test]
        public async Task Send_FourCodesInTenMinutes_AllowsTheFifth()
        {
            await SeedSends(Mobile, 9, 7, 5, 3);

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
            Assert.That(await _context.PendingSignupSends.CountAsync(), Is.EqualTo(5));
        }

        [Test]
        public async Task Send_TwentyCodesInADay_IsRefusedWithTheDailyReason()
        {
            // 20 sends spread over the last 23 hours, none in the last 10 minutes, so only the daily ceiling applies.
            await SeedSends(Mobile, Enumerable.Range(0, 20).Select(i => 30.0 + i * 68).ToArray());

            var r = (await Send()).R;

            Assert.That(r.Success, Is.False);
            Assert.That(r.ErrorCode, Is.EqualTo("DAILY_LIMIT"));
            Assert.That(r.RetryAfterMinutes, Is.GreaterThan(0));
        }

        [Test]
        public async Task Send_NineteenCodesInADay_StillAllowsOne()
        {
            await SeedSends(Mobile, Enumerable.Range(0, 19).Select(i => 30.0 + i * 68).ToArray());

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
        }

        [Test]
        public async Task Send_CodesOlderThanADay_DoNotCountTowardTheDailyCeiling()
        {
            await SeedSends(Mobile, Enumerable.Range(0, 25).Select(i => 25 * 60.0 + i).ToArray());

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
        }

        [Test]
        public async Task Send_TesterNumberOnDev_IsExemptFromTheLimits_AndGetsTheCodeBack()
        {
            MakeDevServerWithTester(Mobile);
            await SeedSends(Mobile, 0.1, 1, 2, 3, 4, 5); // inside the gap AND over the cap

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
            Assert.That(r.DevCode, Does.Match(@"^\d{6}$"));
            Assert.That(StoredCode(_context, Mobile), Is.EqualTo(r.DevCode));
            _whatsApp.Verify(w => w.SendOtpAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Send_TesterListedOnAProductionServer_IsNotExempt()
        {
            _settings[TesterAccounts.MobilesKey] = Mobile; // no ASPNETCORE_ENVIRONMENT=Development
            _config = BuildConfig();
            _send = new SignupOtpSendHandler(_context, _whatsApp.Object, _config, _masking.Object);
            await SeedSends(Mobile, 0.1);

            var r = (await Send()).R;

            Assert.That(r.ErrorCode, Is.EqualTo("TOO_SOON"));
            Assert.That(r.DevCode, Is.Null);
        }

        [Test]
        public async Task Send_NewCode_ClearsTheLock_ButKeepsAnEarlierSignupToken()
        {
            await SeedSends(Mobile, 20);
            var row = _context.PendingSignups.First();
            var tokenId = Guid.NewGuid();
            var verifiedAt = DateTime.UtcNow.AddMinutes(-5);
            row.IsLocked = true; row.FailedAttempts = 5; row.VerifiedAt = verifiedAt; row.TokenId = tokenId; row.IsOtpUsed = true;
            await _context.SaveChangesAsync();

            var r = (await Send()).R;

            Assert.That(r.Success, Is.True);
            var after = _context.PendingSignups.AsNoTracking().First();
            Assert.That(after.IsLocked, Is.False);
            Assert.That(after.FailedAttempts, Is.EqualTo(0));
            Assert.That(after.IsOtpUsed, Is.False);
            // The send call is anonymous: asking for a code must not cancel somebody's sign-up in progress.
            Assert.That(after.VerifiedAt, Is.EqualTo(verifiedAt));
            Assert.That(after.TokenId, Is.EqualTo(tokenId));
        }

        // ---------- verify ----------

        private async Task<string> SendAndGetCode()
        {
            await Send();
            return StoredCode(_context, Mobile);
        }

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.SignupOtpVerifyResponseModel> Verify(string otp, string mobile = Mobile) =>
            _verify.Handle(new SignupOtpVerifyRequestModel { MobileNumber = mobile, Otp = otp }, CancellationToken.None);

        [Test]
        public async Task Verify_RightCode_ReturnsASignupToken_ForThisNumberOnly_AndCreatesNoAccount()
        {
            var code = await SendAndGetCode();

            var r = await Verify(code);

            Assert.That(r.Success, Is.True);
            Assert.That(r.ExpiresInSeconds, Is.EqualTo(3600));
            var proof = _tokens.Validate(r.SignupToken);
            Assert.That(proof, Is.Not.Null);
            Assert.That(proof!.Value.MobileNumber, Is.EqualTo(Mobile));
            Assert.That(_context.PendingSignups.AsNoTracking().First().TokenId, Is.EqualTo(proof.Value.TokenId));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Verify_WrongCodes_CountUp_AndTheFifthLocksEvenAgainstTheRightCode()
        {
            var code = await SendAndGetCode();
            var wrong = code == "111111" ? "222222" : "111111";

            for (var i = 1; i <= 4; i++)
            {
                var r = await Verify(wrong);
                Assert.That(r.Success, Is.False);
                Assert.That(r.Message, Is.EqualTo("Invalid or already used OTP."));
            }
            var fifth = await Verify(wrong);
            Assert.That(fifth.Message, Does.StartWith("Too many incorrect attempts"));

            var rightButLocked = await Verify(code);
            Assert.That(rightButLocked.Success, Is.False);
            Assert.That(rightButLocked.SignupToken, Is.Null);
        }

        [Test]
        public async Task Verify_ExpiredCode_IsRefused()
        {
            var code = await SendAndGetCode();
            var row = _context.PendingSignups.First();
            row.OtpExpireAt = DateTime.UtcNow.AddSeconds(-1);
            await _context.SaveChangesAsync();

            var r = await Verify(code);

            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Is.EqualTo("OTP has expired."));
        }

        [Test]
        public async Task Verify_CodeCannotBeUsedTwice()
        {
            var code = await SendAndGetCode();
            Assert.That((await Verify(code)).Success, Is.True);

            var again = await Verify(code);

            Assert.That(again.Success, Is.False);
        }

        [Test]
        public async Task Verify_NumberWithNoPendingRow_IsRefused()
        {
            var r = await Verify("123456");
            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Is.EqualTo("Please request a new OTP."));
        }

        // ---------- the signup token ----------

        [Test]
        public void Token_IsRefusedByTheLoginValidation_SoNoAuthorizeEndpointAcceptsIt()
        {
            var token = _tokens.Issue(Mobile, Guid.NewGuid());

            // The same parameters Program.cs gives AddJwtBearer for every [Authorize] endpoint.
            var loginRules = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
                ClockSkew = TimeSpan.FromMinutes(2),
            };

            Assert.Throws<SecurityTokenInvalidAudienceException>(() => new JwtSecurityTokenHandler().ValidateToken(token, loginRules, out _));
        }

        [Test]
        public void Token_CarriesNoUserId()
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(_tokens.Issue(Mobile, Guid.NewGuid()));
            Assert.That(jwt.Claims.Any(c => c.Type == "userId"), Is.False);
            Assert.That(jwt.Audiences, Is.EquivalentTo(new[] { Audience + "/signup" }));
        }

        [Test]
        public void Token_ALoginTokenIsNotASignupToken()
        {
            var login = new JwtAuthService(_config).GenerateJwtToken(new List<Claim> { new(ClaimTypes.MobilePhone, Mobile), new("userId", Guid.NewGuid().ToString()) });
            Assert.That(_tokens.Validate(login), Is.Null);
        }

        [Test]
        public void Token_TamperedOrWrongKeyOrJunk_IsRefused()
        {
            var token = _tokens.Issue(Mobile, Guid.NewGuid());
            Assert.That(_tokens.Validate(token + "x"), Is.Null);
            Assert.That(_tokens.Validate("not-a-token"), Is.Null);
            Assert.That(_tokens.Validate(null), Is.Null);
            Assert.That(_tokens.Validate(""), Is.Null);

            _settings["Jwt:SecretKey"] = "another-secret-key-that-is-long-enough-654321";
            Assert.That(new SignupTokenService(BuildConfig()).Validate(token), Is.Null);
        }

        [Test]
        public void Token_LifetimeFollowsTheSetting_DefaultSixtyMinutes()
        {
            Assert.That(_tokens.Lifetime, Is.EqualTo(TimeSpan.FromMinutes(60)));
            _settings["Signup:TokenMinutes"] = "15";
            Assert.That(new SignupTokenService(BuildConfig()).Lifetime, Is.EqualTo(TimeSpan.FromMinutes(15)));
        }

        // ---------- complete: the doctor's practice details ----------

        private async Task<(Guid Department, Guid Speciality, Guid OtherSpeciality)> SeedPractice()
        {
            var department = new Department { DepartmentID = Guid.NewGuid(), Name = "Dermatology", IsActive = true };
            var other = new Department { DepartmentID = Guid.NewGuid(), Name = "Cardiology", IsActive = true };
            var speciality = new Specialization { SpecializationID = Guid.NewGuid(), DepartmentID = department.DepartmentID, Name = "Dermatologist", IsActive = true };
            var otherSpeciality = new Specialization { SpecializationID = Guid.NewGuid(), DepartmentID = other.DepartmentID, Name = "Cardiologist", IsActive = true };
            _context.Departments.AddRange(department, other);
            _context.Specializations.AddRange(speciality, otherSpeciality);
            await _context.SaveChangesAsync();
            return (department.DepartmentID, speciality.SpecializationID, otherSpeciality.SpecializationID);
        }

        [Test]
        public async Task Complete_AdminDoctor_SavesDepartmentSpecialityDegreeAndFee()
        {
            await SeedRoles();
            var (department, speciality, _) = await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentId = department;
                x.SpecializationId = speciality;
                x.Degree = " MBBS ,MD ";
                x.ConsultationFee = 500m;
            }), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            var doctor = await _context.Doctors.AsNoTracking().SingleAsync();
            Assert.That(doctor.PrimaryDepartmentID, Is.EqualTo(department));
            Assert.That(doctor.Qualification, Is.EqualTo("MBBS, MD"));
            Assert.That((await _context.DoctorDepartments.AsNoTracking().SingleAsync()).DepartmentID, Is.EqualTo(department));
            Assert.That((await _context.DoctorSpecializations.AsNoTracking().SingleAsync()).SpecializationID, Is.EqualTo(speciality));
            Assert.That((await _context.HospitalDepartmentMappings.AsNoTracking().SingleAsync()).DepartmentID, Is.EqualTo(department));
            var fee = await _context.DoctorFees.AsNoTracking().SingleAsync();
            Assert.That(fee.FeeType, Is.EqualTo("OPD_CONSULT"));
            Assert.That(fee.Amount, Is.EqualTo(500m));
            Assert.That(await _context.Departments.CountAsync(d => d.HospitalID != null), Is.EqualTo(0), "no extra General Medicine");
        }

        [Test]
        public async Task Complete_Admin_SavesNoPracticeDetails()
        {
            await SeedRoles();
            var (department, speciality, _) = await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.Role = "Admin";
                x.DepartmentId = department;
                x.SpecializationId = speciality;
                x.Degree = "MBBS";
                x.ConsultationFee = 500m;
            }), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            Assert.That(await _context.Doctors.CountAsync(), Is.EqualTo(0));
            Assert.That(await _context.DoctorFees.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_SpecialityFromAnotherDepartment_IsRefused_AndSavesNothing()
        {
            await SeedRoles();
            var (department, _, otherSpeciality) = await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentId = department;
                x.SpecializationId = otherSpeciality;
            }), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [TestCase(0)]
        [TestCase(-5)]
        [TestCase(100000)]
        [TestCase(10.5)]
        public async Task Complete_FeeMustBeWholeRupeesWithinRange(double fee)
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x => x.ConsultationFee = (decimal)fee), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task PracticeOptions_ReturnStandardRowsOnly()
        {
            var (department, speciality, _) = await SeedPractice();
            var typedBy = Guid.NewGuid();
            _context.Departments.Add(new Department { DepartmentID = Guid.NewGuid(), Name = "Hospital's own", HospitalID = Guid.NewGuid(), IsActive = true });
            _context.Specializations.Add(new Specialization { SpecializationID = Guid.NewGuid(), DepartmentID = department, Name = "Typed by a user", CreatedByUserID = typedBy, IsActive = true });
            await _context.SaveChangesAsync();

            var r = await new GetSignupPracticeOptionsHandler(_context).Handle(new GetSignupPracticeOptionsRequestModel(), CancellationToken.None);

            Assert.That(r.Departments.Select(d => d.Name), Is.EqualTo(new[] { "Cardiology", "Dermatology" }));
            Assert.That(r.Departments.Single(d => d.Id == department).Specialities.Select(x => x.Id), Is.EqualTo(new[] { speciality }));
        }

        // ---------- complete: several specialities, and a department or speciality the person types ----------

        [Test]
        public async Task Complete_SeveralStandardSpecialities_AreAllSaved()
        {
            await SeedRoles();
            var (department, speciality, _) = await SeedPractice();
            var second = new Specialization { SpecializationID = Guid.NewGuid(), DepartmentID = department, Name = "Cosmetic Dermatology", IsActive = true };
            _context.Specializations.Add(second);
            await _context.SaveChangesAsync();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentId = department;
                x.SpecializationIds = new List<Guid> { speciality, second.SpecializationID };
            }), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            var saved = await _context.DoctorSpecializations.AsNoTracking().Select(d => d.SpecializationID).ToListAsync();
            Assert.That(saved, Is.EquivalentTo(new[] { speciality, second.SpecializationID }));
        }

        [Test]
        public async Task Complete_CustomDepartmentAndSpecialities_BelongToTheClinicOnly()
        {
            await SeedRoles();
            await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentName = "  Ayurveda  ";
                x.CustomSpecialities = new List<string> { "Panchakarma", "Kerala massage", "panchakarma" };
            }), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            var own = await _context.Departments.AsNoTracking().SingleAsync(d => d.HospitalID == r.HospitalId);
            Assert.That(own.Name, Is.EqualTo("Ayurveda"));
            Assert.That(await _context.HospitalDepartmentMappings.AsNoTracking().SingleAsync(), Has.Property("DepartmentID").EqualTo(own.DepartmentID));
            Assert.That((await _context.DoctorDepartments.AsNoTracking().SingleAsync()).DepartmentID, Is.EqualTo(own.DepartmentID));
            Assert.That((await _context.Doctors.AsNoTracking().SingleAsync()).PrimaryDepartmentID, Is.EqualTo(own.DepartmentID));
            var specialities = await _context.Specializations.AsNoTracking().Where(s => s.DepartmentID == own.DepartmentID).ToListAsync();
            Assert.That(specialities.Select(s => s.Name), Is.EquivalentTo(new[] { "Panchakarma", "Kerala massage" }));
            Assert.That(specialities.All(s => s.HospitalID == r.HospitalId), Is.True, "typed specialities are the clinic's own");
            Assert.That(await _context.DoctorSpecializations.CountAsync(), Is.EqualTo(2));
            // The shared lists are untouched.
            Assert.That(await _context.Departments.CountAsync(d => d.HospitalID == null), Is.EqualTo(2));
            Assert.That(await _context.Specializations.CountAsync(s => s.HospitalID == null), Is.EqualTo(2));
        }

        [Test]
        public async Task Complete_TypedNamesThatMatchStandardOnes_UseTheStandardOnes()
        {
            await SeedRoles();
            var (department, speciality, _) = await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentName = " dermatology ";
                x.CustomSpecialities = new List<string> { "DERMATOLOGIST", "Hair transplant" };
            }), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            Assert.That(await _context.Departments.CountAsync(d => d.HospitalID != null), Is.EqualTo(0), "no copy of a standard department");
            Assert.That((await _context.DoctorDepartments.AsNoTracking().SingleAsync()).DepartmentID, Is.EqualTo(department));
            var own = await _context.Specializations.AsNoTracking().Where(s => s.HospitalID == r.HospitalId).ToListAsync();
            Assert.That(own.Select(s => s.Name), Is.EqualTo(new[] { "Hair transplant" }));
            Assert.That(own.Single().DepartmentID, Is.EqualTo(department));
            var linked = await _context.DoctorSpecializations.AsNoTracking().Select(d => d.SpecializationID).ToListAsync();
            Assert.That(linked, Does.Contain(speciality));
            Assert.That(linked, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Complete_CustomDepartmentWithAStandardSpeciality_IsRefused()
        {
            await SeedRoles();
            var (_, speciality, _) = await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentName = "Ayurveda";
                x.SpecializationIds = new List<Guid> { speciality };
            }), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [TestCase("x")]
        [TestCase("<script>alert(1)</script>")]
        public async Task Complete_BadTypedNames_AreRefused(string name)
        {
            await SeedRoles();
            await SeedPractice();
            var token = await VerifiedToken();

            var department = await BuildComplete().Handle(Complete(token, x => x.DepartmentName = name), CancellationToken.None);
            var speciality = await BuildComplete().Handle(Complete(token, x => { x.DepartmentName = "Ayurveda"; x.CustomSpecialities = new List<string> { name }; }), CancellationToken.None);

            Assert.That(department.Success, Is.False);
            Assert.That(speciality.Success, Is.False);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_MoreThanTenSpecialities_IsRefused()
        {
            await SeedRoles();
            await SeedPractice();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x =>
            {
                x.DepartmentName = "Ayurveda";
                x.CustomSpecialities = Enumerable.Range(1, 11).Select(i => $"Speciality {i}").ToList();
            }), CancellationToken.None);

            Assert.That(r.Success, Is.False);
        }

        // ---------- complete ----------

        private SignupCompleteHandler BuildComplete()
        {
            var registration = new UserRegistrationHandler(_context, _config, new Mock<IJwtAuthService>().Object);
            var hospital = new HospitalRegisterHandler(_context, new Mock<IHttpClientFactory>().Object, _config, new Mock<ILogger<HospitalRegisterHandler>>().Object);

            var mediator = new Mock<IMediator>();
            mediator.Setup(m => m.Send(It.IsAny<UserRegistrationRequestModel>(), It.IsAny<CancellationToken>()))
                .Returns((UserRegistrationRequestModel r, CancellationToken c) => registration.Handle(r, c));
            mediator.Setup(m => m.Send(It.IsAny<HospitalRegisterRequestModel>(), It.IsAny<CancellationToken>()))
                .Returns((HospitalRegisterRequestModel r, CancellationToken c) => hospital.Handle(r, c));

            var jwt = new Mock<IJwtAuthService>();
            jwt.Setup(j => j.GenerateJwtToken(It.IsAny<List<Claim>>())).Returns("login-token");
            return new SignupCompleteHandler(_context, mediator.Object, _tokens, jwt.Object, new Mock<ILogger<SignupCompleteHandler>>().Object);
        }

        private async Task SeedRoles()
        {
            foreach (var name in new[] { "Admin", "AdminDoctor", "Doctor" })
                _context.Roles.Add(new Role { RoleID = Guid.NewGuid(), RoleName = name, HospitalID = null, IsActive = true });
            await _context.SaveChangesAsync();
        }

        private async Task<string> VerifiedToken()
        {
            var code = await SendAndGetCode();
            return (await Verify(code)).SignupToken!;
        }

        private static SignupCompleteRequestModel Complete(string token, Action<SignupCompleteRequestModel>? change = null)
        {
            var r = new SignupCompleteRequestModel
            {
                SignupToken = token,
                FullName = "Asha Rao",
                Role = "AdminDoctor",
                Email = "Asha@Example.com",
                Password = "Passw0rdOK",
                HospitalName = "Rao Clinic",
                HospitalType = "Clinic",
                Location = "12 Main Road",
                City = "Pune",
                State = "Maharashtra",
                Country = "India",
                Pincode = "411001",
                Latitude = 18.5204m,
                Longitude = 73.8567m,
            };
            change?.Invoke(r);
            return r;
        }

        [Test]
        public async Task Complete_CreatesTheWholeAccountAndClinic_AndSpendsTheToken()
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
            Assert.That(r.AccessToken, Is.EqualTo("login-token"));
            var user = await _context.Users.AsNoTracking().SingleAsync();
            Assert.That(user.MobileNumber, Is.EqualTo(Mobile), "the number comes from the token");
            Assert.That(user.Email, Is.EqualTo("asha@example.com"));
            Assert.That(user.UserStatusId, Is.EqualTo((int)UserStatusEnum.Active));
            var auth = await _context.UserAuths.AsNoTracking().SingleAsync();
            Assert.That(auth.HashedPassword, Is.Not.Null.And.Not.EqualTo("Passw0rdOK"));
            Assert.That(auth.UserStatusId, Is.EqualTo((int)UserStatusEnum.Active));
            Assert.That(auth.IsLocked, Is.False);
            Assert.That((await _context.UserProfiles.AsNoTracking().SingleAsync()).FullName, Is.EqualTo("Asha Rao"));
            Assert.That(await _context.UserHistories.CountAsync(h => h.UserStatusId == (int)UserStatusEnum.Active), Is.EqualTo(1));
            var hospital = await _context.Hospitals.AsNoTracking().SingleAsync();
            Assert.That(hospital.Name, Is.EqualTo("Rao Clinic"));
            Assert.That(hospital.Contact, Is.EqualTo(Mobile), "contact defaults to the verified mobile");
            Assert.That(hospital.CreatedByUserID, Is.EqualTo(user.UserID));
            Assert.That(r.HospitalId, Is.EqualTo(hospital.HospitalID));
            Assert.That(await _context.HospitalUsers.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.HospitalSubscriptions.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(0), "the pending row goes with the account");
            Assert.That(await _context.PendingSignupSends.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_AdminRole_IsAccepted()
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x => x.Role = "Admin"), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
        }

        [Test]
        public async Task Complete_RetryAfterALostAnswer_SaysAlreadyCreated_AndMakesNoDuplicate()
        {
            await SeedRoles();
            var token = await VerifiedToken();
            var handler = BuildComplete();
            Assert.That((await handler.Handle(Complete(token), CancellationToken.None)).Success, Is.True);

            var retry = await handler.Handle(Complete(token), CancellationToken.None);

            Assert.That(retry.Success, Is.False);
            Assert.That(retry.AlreadyCreated, Is.True);
            Assert.That(retry.Message, Is.EqualTo("Your account was created. Please sign in."));
            Assert.That(retry.AccessToken, Is.Null, "no sign-in is handed out on a retry");
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.Hospitals.CountAsync(), Is.EqualTo(1));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("garbage")]
        public async Task Complete_MissingOrBadToken_AsksToVerifyAgain_AndSavesNothing(string? token)
        {
            await SeedRoles();

            var r = await BuildComplete().Handle(Complete(token!), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.TokenInvalid, Is.True);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_ALoginTokenCannotBeUsedInsteadOfASignupToken()
        {
            await SeedRoles();
            await VerifiedToken();
            var login = new JwtAuthService(_config).GenerateJwtToken(new List<Claim> { new(ClaimTypes.MobilePhone, Mobile) });

            var r = await BuildComplete().Handle(Complete(login), CancellationToken.None);

            Assert.That(r.TokenInvalid, Is.True);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_AnotherPersonAskingForACode_DoesNotCancelAVerifiedSignUp()
        {
            await SeedRoles();
            var token = await VerifiedToken();
            foreach (var send in _context.PendingSignupSends) send.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _context.SaveChangesAsync();
            Assert.That((await Send()).R.Success, Is.True); // a third party asks for a code for the same number

            var r = await BuildComplete().Handle(Complete(token), CancellationToken.None);

            Assert.That(r.Success, Is.True, r.Message);
        }

        [Test]
        public async Task Complete_OldToken_StopsWorkingOnceANewerCodeIsVerified()
        {
            await SeedRoles();
            var oldToken = await VerifiedToken();
            foreach (var send in _context.PendingSignupSends) send.SentAt = DateTime.UtcNow.AddMinutes(-2);
            await _context.SaveChangesAsync();
            var newCode = await SendAndGetCode(); // sends again (after the 30-second gap) and returns the stored code
            Assert.That((await Verify(newCode)).Success, Is.True);

            var r = await BuildComplete().Handle(Complete(oldToken), CancellationToken.None);

            Assert.That(r.TokenInvalid, Is.True);
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_TokenForAnUnverifiedRow_IsRefused()
        {
            await SeedRoles();
            var token = await VerifiedToken();
            var row = _context.PendingSignups.First();
            row.VerifiedAt = null;
            await _context.SaveChangesAsync();

            var r = await BuildComplete().Handle(Complete(token), CancellationToken.None);

            Assert.That(r.TokenInvalid, Is.True);
        }

        [TestCase("Doctor")]
        [TestCase("SuperAdmin")]
        [TestCase("Nurse")]
        [TestCase("")]
        [TestCase(null)]
        public async Task Complete_OnlyAdminAndAdminDoctorCanBeChosen(string? role)
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x => x.Role = role), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Is.EqualTo("Invalid role specified."));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(1), "the verified number is kept so the person can fix the form");
        }

        [TestCase("short1", "Use at least 8")]
        [TestCase("allletters", "Use at least 8")]
        [TestCase("12345678", "Use at least 8")]
        [TestCase("", "Password cannot be empty")]
        public async Task Complete_WeakPassword_IsRefused(string password, string message)
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x => x.Password = password), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Does.StartWith(message));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_MissingClinic_IsRefused_AndSavesNothing()
        {
            await SeedRoles();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token, x => x.HospitalName = " "), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Is.EqualTo("Clinic name and type are required."));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(0));
            Assert.That(await _context.Hospitals.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_EmailAlreadyUsed_IsRefused_AndSavesNothingNew()
        {
            await SeedRoles();
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = "9000000001", Email = "asha@example.com", UserStatusId = (int)UserStatusEnum.Active });
            await _context.SaveChangesAsync();
            var token = await VerifiedToken();

            var r = await BuildComplete().Handle(Complete(token), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.Message, Is.EqualTo("Email is already in use by another user."));
            Assert.That(await _context.Users.CountAsync(), Is.EqualTo(1));
            Assert.That(await _context.Hospitals.CountAsync(), Is.EqualTo(0));
        }

        [Test]
        public async Task Complete_NumberTakenByAnAccountInTheMeantime_IsRefused()
        {
            await SeedRoles();
            var token = await VerifiedToken();
            _context.Users.Add(new User { UserID = Guid.NewGuid(), MobileNumber = Mobile, UserStatusId = (int)UserStatusEnum.Inactive });
            await _context.SaveChangesAsync();

            var r = await BuildComplete().Handle(Complete(token), CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(r.AlreadyCreated, Is.False, "the pending row is still there, so this is not a lost answer");
            Assert.That(await _context.Hospitals.CountAsync(), Is.EqualTo(0));
        }

        // ---------- tester reset ----------

        [Test]
        public async Task TesterReset_AlsoDeletesThePendingSignupAndItsSends_ForANumberWithNoAccount()
        {
            MakeDevServerWithTester(Mobile);
            await SeedSends(Mobile, 1, 2, 3);
            await SeedSends("9000000099", 1); // somebody else's pending row stays
            var reset = new ResetTesterAccountHandler(_context, _config, new Mock<ILogger<ResetTesterAccountHandler>>().Object);

            var r = await reset.Handle(new ResetTesterAccountRequestModel { MobileNumber = Mobile }, CancellationToken.None);

            Assert.That(r.Success, Is.True);
            Assert.That(await _context.PendingSignups.AnyAsync(p => p.MobileNumber == Mobile), Is.False);
            Assert.That(await _context.PendingSignupSends.AnyAsync(s => s.MobileNumber == Mobile), Is.False);
            Assert.That(await _context.PendingSignups.AnyAsync(p => p.MobileNumber == "9000000099"), Is.True);
        }

        [Test]
        public async Task TesterReset_DryRun_ChangesNothing()
        {
            MakeDevServerWithTester(Mobile);
            await SeedSends(Mobile, 1);
            var reset = new ResetTesterAccountHandler(_context, _config, new Mock<ILogger<ResetTesterAccountHandler>>().Object);

            await reset.Handle(new ResetTesterAccountRequestModel { MobileNumber = Mobile, DryRun = true }, CancellationToken.None);

            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(1));
        }

        [Test]
        public async Task TesterReset_NotATesterNumber_LeavesThePendingRowAlone()
        {
            MakeDevServerWithTester("9111111111");
            await SeedSends(Mobile, 1);
            var reset = new ResetTesterAccountHandler(_context, _config, new Mock<ILogger<ResetTesterAccountHandler>>().Object);

            var r = await reset.Handle(new ResetTesterAccountRequestModel { MobileNumber = Mobile }, CancellationToken.None);

            Assert.That(r.Success, Is.False);
            Assert.That(await _context.PendingSignups.CountAsync(), Is.EqualTo(1));
        }
    }
}
