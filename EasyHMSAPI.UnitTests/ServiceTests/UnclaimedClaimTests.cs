using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.Services.Models;
using EasyHMSAPI.Application.Services.Unclaimed;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    /// <summary>Claiming an unclaimed profile: the code goes only to the clinic's number on file, the registration is compared, staff
    /// approve (notice off, request links on, 1HMS offer), and Link to 1HMS suggests the right 1HMS doctor.</summary>
    [TestFixture]
    public class UnclaimedClaimTests
    {
        private sealed class FakeWhatsApp : IWhatsAppMessagingService
        {
            public readonly List<(string To, string Code)> Codes = new();
            public readonly List<(string To, string Template)> Templates = new();
            public bool AcceptOtp = true;
            public Task<bool> SendOtpAsync(string mobileNumber, string otp) { Codes.Add((mobileNumber, otp)); return Task.FromResult(AcceptOtp); }
            public Task<WhatsAppSendResult> SendTemplateWithButtonsAsync(string mobileNumber, string templateName, string languageCode,
                IReadOnlyList<KeyValuePair<string, string>> parameters, IReadOnlyList<string> buttonUrlSuffixes)
            {
                Templates.Add((mobileNumber, templateName));
                return Task.FromResult(new WhatsAppSendResult { Accepted = true, MessageId = "m" });
            }
            public Task<bool> SendInvitationAsync(string mobileNumber, string hospitalName, string role, string registrationUrl) => Task.FromResult(false);
            public Task<bool> SendLoginDetailsAsync(string mobileNumber, string hospitalName, string loginId, string password) => Task.FromResult(false);
            public Task<bool> SendAppointmentConfirmationAsync(string mobileNumber, string patientName, string hospitalName, string doctorName, string tokenNumber, string appointmentDate, string appointmentTime) => Task.FromResult(false);
            public Task<bool> SendPrescriptionAsync(string mobileNumber, string documentLink, string fileName, string hospitalName, string doctorName) => Task.FromResult(false);
            public Task<bool> SendDischargeNotificationAsync(string mobileNumber, string patientName, string hospitalName, string dischargeDate) => Task.FromResult(false);
            public Task<bool> SendDischargeSummaryAsync(string mobileNumber, string documentLink, string fileName, string hospitalName, string doctorName) => Task.FromResult(false);
            public Task<bool> SendPayslipNotificationAsync(string mobileNumber, string employeeName, string monthYear, decimal netSalary, string hospitalName) => Task.FromResult(false);
            public Task<bool> SendLabReportAsync(string mobileNumber, string documentLink, string fileName, string hospitalName, string patientName) => Task.FromResult(false);
            public Task<bool> SendDoctorNewOnlineAppointmentAlertAsync(string mobileNumber, string doctorName, string patientName, string maskedPatientMobile, string patientAddress, string loginUrl) => Task.FromResult(false);
            public Task<bool> SendHealthWikiInviteAsync(string mobileNumber, string contributorName, string task, string url) => Task.FromResult(false);
            public Task<bool> SendHealthWikiTemplateAsync(string mobileNumber, string templateName, IReadOnlyList<KeyValuePair<string, string>> parameters) => Task.FromResult(false);
            public Task<WhatsAppSendResult> SendHealthWikiTemplateTrackedAsync(string mobileNumber, string templateName, IReadOnlyList<KeyValuePair<string, string>> parameters) => Task.FromResult(WhatsAppSendResult.Refused);
            public Task<WhatsAppSendResult> SendNamedTemplateTrackedAsync(string mobileNumber, string templateName, IReadOnlyList<KeyValuePair<string, string>> parameters) => Task.FromResult(WhatsAppSendResult.Refused);
        }

        private static readonly CancellationToken None = CancellationToken.None;
        private AppDbContext _db = null!;
        private FakeWhatsApp _wa = null!;
        private UnclaimedClaimService _claims = null!;
        private DateTime _now = new(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
        private Guid _doctorId, _clinicId;

        [SetUp]
        public void SetUp()
        {
            _db = InMemoryDbContextFactory.CreateContext();
            _wa = new FakeWhatsApp();
            _claims = new UnclaimedClaimService(_db, _wa, NullLogger<UnclaimedClaimService>.Instance) { Now = () => _now };
            _doctorId = Guid.NewGuid();
            _clinicId = Guid.NewGuid();
            _db.UnclaimedClinics.Add(new UnclaimedClinic { ClinicId = _clinicId, Name = "Seemanchal Nursing Home", City = "Purnea", Status = "active", ReceptionPhone = "+91 98765 00010", CreatedAt = _now, UpdatedAt = _now });
            _db.UnclaimedDoctors.Add(new UnclaimedDoctor { DoctorId = _doctorId, FullName = "Dr. S. Rahman", Slug = "s--" + _doctorId, SpecialityId = Guid.NewGuid(), Status = UnclaimedRules.DoctorPublished, RegistrationNumber = "BMC-41207", CreatedAt = _now, UpdatedAt = _now });
            _db.UnclaimedChambers.Add(new UnclaimedChamber { ChamberId = Guid.NewGuid(), DoctorId = _doctorId, ClinicId = _clinicId, IsPrimary = true, CreatedAt = _now, UpdatedAt = _now });
            _db.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_db);
            _db.Dispose();
        }

        private ClaimBody Body(string reg = "bmc 41207") => new() { ClaimantName = "Dr. S. Rahman", ClaimantRole = "doctor", RegistrationNumber = reg, RegistrationCouncil = "Bihar", Corrections = "Also Friday evenings", WantsOneHms = true };

        [Test]
        public void The_code_goes_only_to_a_mobile_we_have()
        {
            var wa = new UnclaimedClinic { Name = "a", City = "b", Status = "active", WhatsAppNumber = "9876500099", ReceptionPhone = "9876500010" };
            Assert.That(ClaimRules.CodeNumber(new[] { wa }), Is.EqualTo("9876500099"));
            var landline = new UnclaimedClinic { Name = "a", City = "b", Status = "active", ReceptionPhone = "06454-222333" };
            Assert.That(ClaimRules.CodeNumber(new[] { landline }), Is.Null);
            Assert.That(ClaimRules.RegistrationMatches("BMC-41207", "bmc 41207"), Is.True);
            Assert.That(ClaimRules.RegistrationMatches("BMC-41207", "41207"), Is.True);
            Assert.That(ClaimRules.RegistrationMatches("BMC-41207", "41208"), Is.False);
            Assert.That(ClaimRules.RegistrationMatches(null, "41207"), Is.Null);
        }

        [Test]
        public async Task A_claim_is_checked_by_code_then_approved_by_staff()
        {
            var started = await _claims.StartAsync(_doctorId, Body(), None);
            Assert.That(started.Ok, Is.True, started.Error);
            var s = (ClaimStarted)started.Data!;
            Assert.That(s.Status, Is.EqualTo(ClaimRules.CodeSent));
            Assert.That(s.SentTo, Is.EqualTo("98XXXXXX10"));
            Assert.That(_wa.Codes.Single().To, Is.EqualTo("9876500010"));
            var claim = _db.DoctorClaims.Single();
            Assert.That(claim.RegistrationMatches, Is.True);
            Assert.That(claim.CodeHash, Is.Not.EqualTo(_wa.Codes[0].Code));

            Assert.That((await _claims.VerifyAsync(claim.ClaimId, new ClaimVerifyBody { Code = "000000" == _wa.Codes[0].Code ? "111111" : "000000" }, None)).Ok, Is.False);
            var ok = await _claims.VerifyAsync(claim.ClaimId, new ClaimVerifyBody { Code = _wa.Codes[0].Code, RequestLinksConsent = true }, None);
            Assert.That(ok.Ok, Is.True, ok.Error);
            Assert.That(claim.Status, Is.EqualTo(ClaimRules.Verified));

            var list = await _claims.ListAsync(null, None);
            Assert.That(list.Single().CodeSentTo, Is.EqualTo("98XXXXXX10"));

            var approved = await _claims.ApproveAsync(claim.ClaimId, "Called reception", "asha", None);
            Assert.That(approved.Ok, Is.True, approved.Error);
            var doctor = _db.UnclaimedDoctors.Single(d => d.DoctorId == _doctorId);
            Assert.That(doctor.OwnerVerifiedAt, Is.Not.Null);
            var clinic = _db.UnclaimedClinics.Single();
            Assert.That(clinic.WhatsAppOptIn, Is.True);
            Assert.That(clinic.WhatsAppNumber, Is.EqualTo("9876500010"));
            Assert.That(_wa.Templates.Single().Template, Is.EqualTo("claim_approved_en"));
            Assert.That((await _claims.ListAsync("hms", None)).Single().OneHmsStatus, Is.EqualTo("interested"));
            Assert.That((await _claims.RejectAsync(claim.ClaimId, "x", "asha", None)).Code, Is.EqualTo(409));
        }

        [Test]
        public async Task Five_wrong_codes_hand_the_claim_to_staff()
        {
            await _claims.StartAsync(_doctorId, Body(), None);
            var claim = _db.DoctorClaims.Single();
            var wrong = _wa.Codes[0].Code == "123456" ? "654321" : "123456";
            for (var i = 0; i < ClaimRules.MaxAttempts; i++) await _claims.VerifyAsync(claim.ClaimId, new ClaimVerifyBody { Code = wrong }, None);
            Assert.That(claim.Status, Is.EqualTo(ClaimRules.NeedsCall));
            Assert.That((await _claims.VerifyAsync(claim.ClaimId, new ClaimVerifyBody { Code = _wa.Codes[0].Code }, None)).Ok, Is.False);
        }

        [Test]
        public async Task With_only_a_landline_staff_call_instead()
        {
            _db.UnclaimedClinics.Single().ReceptionPhone = "06454-222333";
            _db.SaveChanges();
            var started = await _claims.StartAsync(_doctorId, Body(), None);
            Assert.That(((ClaimStarted)started.Data!).Status, Is.EqualTo(ClaimRules.NeedsCall));
            Assert.That(_wa.Codes, Is.Empty);
            Assert.That((await _claims.ListAsync(null, None)).Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Too_many_claims_in_a_day_are_refused_and_old_codes_expire()
        {
            for (var i = 0; i < ClaimRules.MaxClaimsPerDoctorPerDay; i++) Assert.That((await _claims.StartAsync(_doctorId, Body(), None)).Ok, Is.True);
            Assert.That((await _claims.StartAsync(_doctorId, Body(), None)).Code, Is.EqualTo(429));
            var expired = await _claims.ExpireAsync(_now.AddHours(25), None);
            _db.SaveChanges();
            Assert.That(expired, Is.EqualTo(3));
        }

        [Test]
        public async Task Link_to_1HMS_suggests_the_registration_match_first()
        {
            var owner = TestDataFactory.SeedUser(_db, email: "owner@example.com", phone: "9000000000");
            var hospital = TestDataFactory.SeedHospital(_db, owner.UserID, city: "Purnea", state: "Bihar");
            Doctor D(string name, string license, string phone)
            {
                var user = TestDataFactory.SeedUser(_db, email: $"{phone}@example.com", phone: phone, role: "Doctor");
                _db.UserProfiles.Add(new UserProfile { UserID = user.UserID, FullName = name, UserStatusId = 1 });
                var doctor = TestDataFactory.SeedDoctor(_db, user);
                doctor.HospitalId = hospital.HospitalID;
                doctor.LicenseNumber = license;
                _db.SaveChanges();
                return doctor;
            }
            var right = D("Dr. Shamim Rahman", "BMC 41207", "9000000001");
            D("Dr. S. Rehman", "BMC 99999", "9000000002");
            D("Dr. P. Sinha", "BMC 11111", "9000000003");
            var list = await _claims.LinkCandidatesAsync(_doctorId, None);
            Assert.That(list.First().DoctorId, Is.EqualTo(right.DoctorID));
            Assert.That(list.First().RegistrationMatches, Is.True);
            Assert.That(list.Any(x => x.Name == "Dr. P. Sinha"), Is.False);
        }
    }
}
