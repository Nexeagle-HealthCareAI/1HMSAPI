using System;
using System.Linq;
using System.Threading.Tasks;
using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Api.Controllers;
using EasyHMSAPI.Application.Services.HospitalLink;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using System.Text.Json;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    /// <summary>The connected-app link (NexMarket): what a key's permissions let through, and that only its hospital's data leaves 1HMS.</summary>
    [TestFixture]
    public class HospitalLinkTests
    {
        private AppDbContext _db = null!;
        private Guid _hospital, _otherHospital, _doctor, _otherDoctor;

        [SetUp]
        public void SetUp()
        {
            _db = InMemoryDbContextFactory.CreateContext();
            _hospital = Guid.NewGuid();
            _otherHospital = Guid.NewGuid();
            _doctor = Guid.NewGuid();
            _otherDoctor = Guid.NewGuid();
            _db.DoctorDepartments.Add(new DoctorDepartment { DoctorDepartmentID = Guid.NewGuid(), DoctorID = _doctor, DepartmentID = Guid.NewGuid(), HospitalId = _hospital });
            _db.DoctorDepartments.Add(new DoctorDepartment { DoctorDepartmentID = Guid.NewGuid(), DoctorID = _otherDoctor, DepartmentID = Guid.NewGuid(), HospitalId = _hospital });
            _db.Doctors.Add(new Doctor { DoctorID = _doctor, UserID = Guid.NewGuid(), LicenseNumber = "L1" });
            _db.Doctors.Add(new Doctor { DoctorID = _otherDoctor, UserID = Guid.NewGuid(), LicenseNumber = "L2" });
            Patient(_hospital, "P1", "Reena Kumari", "9876543210");
            Patient(_otherHospital, "P9", "Someone Else", "9876543210");
            _db.SaveChanges();
        }

        [TearDown]
        public void TearDown() { InMemoryDbContextFactory.Destroy(_db); _db.Dispose(); }

        private void Patient(Guid hospital, string pid, string name, string mobile) => _db.PatientRegistrations.Add(new PatientRegistration
        {
            RegistrationId = Guid.NewGuid(), HospitalId = hospital, PatientId = pid, FullName = name, Mobile = mobile, Age = 40, Sex = "F",
            Block = "Kasba", District = "Purnia", RegisteredAt = DateTime.UtcNow.AddDays(-30), MarketingConsent = true,
        });

        private Appointment Appt(Guid hospital, Guid doctor, string pid, int daysAgo) => new()
        {
            ApptId = Guid.NewGuid(), HospitalId = hospital, DoctorId = doctor, PatientId = pid, ApptDate = DateTime.UtcNow.Date.AddDays(-daysAgo),
            StartAt = DateTime.UtcNow, EndAt = DateTime.UtcNow, CurrentStatusCode = "COMPLETED", LastStatusCodeAt = DateTime.UtcNow.AddDays(-daysAgo), CreatedAt = DateTime.UtcNow, Reason = "Stone",
        };

        private LinkController Controller(LinkScopes scopes, string action)
        {
            var key = new HospitalLinkKey { KeyId = Guid.NewGuid(), HospitalId = _hospital, KeyHash = "h", ScopesJson = scopes.ToJson(), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _db.HospitalLinkKeys.Add(key);
            _db.SaveChanges();
            var c = new LinkController(_db, new Mock<IMediator>().Object, new Mock<IBlobStorageService>().Object, new ConfigurationBuilder().Build(), NullLogger<LinkController>.Instance);
            c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            c.HttpContext.Items[LinkKeyFilter.ItemKey] = new LinkContext(key.KeyId, _hospital, "NexMarket", scopes, action);
            return c;
        }

        private static JsonElement Body(IActionResult r) => JsonSerializer.SerializeToElement(((ObjectResult)r).Value);

        [Test]
        public void Nothing_is_allowed_unless_ticked()
        {
            var s = LinkScopes.Parse("not json");
            Assert.That(s.Names(), Is.Empty);
            Assert.That(s.Allows(LinkScopes.Needed("opd.pull")), Is.False);
            Assert.That(s.Allows(LinkScopes.Needed("whoami")), Is.True);
            Assert.That(s.Allows(LinkScopes.Needed("something.new")), Is.False);
        }

        [Test]
        public void Scopes_round_trip_and_name_what_is_ticked()
        {
            var s = new LinkScopes { BookOpd = true, Discharge = true, Opd = new LinkScopes.OpdScope { On = true, Contact = true } };
            var back = LinkScopes.Parse(s.ToJson());
            Assert.That(back.Names(), Is.EquivalentTo(new[] { "book_opd", "discharge", "opd_records" }));
            Assert.That(back.Opd.Contact, Is.True);
            Assert.That(back.Opd.Address, Is.False);
            Assert.That(back.Allows("documents"), Is.True);
            Assert.That(back.Allows("prescriptions"), Is.False);
        }

        [Test]
        public void Keys_look_right_and_hash_the_same()
        {
            var k = LinkKeys.NewKey();
            Assert.That(LinkKeys.LooksLikeKey(k), Is.True);
            Assert.That(LinkKeys.LooksLikeKey("hms_link_short"), Is.False);
            Assert.That(LinkKeys.Hash(k), Is.EqualTo(LinkKeys.Hash(" " + k + " ")));
            Assert.That(LinkKeys.NewKey(), Is.Not.EqualTo(k));
            Assert.That(LinkKeys.Mobile10("+91 98765-43210"), Is.EqualTo("9876543210"));
            Assert.That(LinkKeys.Mobile10("12345"), Is.Null);
        }

        [Test]
        public async Task Opd_records_carry_only_the_ticked_fields_and_only_this_hospital()
        {
            _db.Appointments.Add(Appt(_hospital, _doctor, "P1", 2));
            _db.Appointments.Add(Appt(_otherHospital, _doctor, "P9", 2));
            _db.SaveChanges();

            var counts = await Controller(new LinkScopes { Opd = new LinkScopes.OpdScope { On = true } }, "opd.pull").Opd(null, default);
            var items = Body(counts).GetProperty("items");
            Assert.That(items.GetArrayLength(), Is.EqualTo(1));
            Assert.That(items[0].GetProperty("contact").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(items[0].GetProperty("address").ValueKind, Is.EqualTo(JsonValueKind.Null));

            var full = await Controller(new LinkScopes { Opd = new LinkScopes.OpdScope { On = true, Contact = true, Address = true } }, "opd.pull").Opd(null, default);
            var row = Body(full).GetProperty("items")[0];
            Assert.That(row.GetProperty("contact").GetProperty("name").GetString(), Is.EqualTo("Reena Kumari"));
            Assert.That(row.GetProperty("address").GetProperty("block").GetString(), Is.EqualTo("Kasba"));
            Assert.That(row.GetProperty("marketingConsent").GetBoolean(), Is.True);
            Assert.That(_db.HospitalLinkCalls.Count(c => c.Action == "opd.pull" && c.Records == 1), Is.EqualTo(2));
        }

        [Test]
        public async Task Opd_records_keep_to_the_keys_doctors_and_start_date()
        {
            _db.Appointments.Add(Appt(_hospital, _doctor, "P1", 2));
            _db.Appointments.Add(Appt(_hospital, _otherDoctor, "P1", 2));
            _db.Appointments.Add(Appt(_hospital, _doctor, "P1", 400));
            _db.SaveChanges();
            var scopes = new LinkScopes { Opd = new LinkScopes.OpdScope { On = true }, DoctorIds = new() { _doctor }, RecordsFrom = DateTime.UtcNow.AddDays(-100) };
            var items = Body(await Controller(scopes, "opd.pull").Opd(null, default)).GetProperty("items");
            Assert.That(items.GetArrayLength(), Is.EqualTo(1));
            Assert.That(items[0].GetProperty("doctorId").GetGuid(), Is.EqualTo(_doctor));
        }

        [Test]
        public async Task Unsigned_discharge_summaries_and_unticked_prescriptions_are_never_listed()
        {
            var adm = new Admission { AdmissionId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "P1", AdmissionNo = "A1", PrimaryDoctorId = _doctor, AdmittedAt = DateTime.UtcNow.AddDays(-5), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _db.Admission.Add(adm);
            _db.DischargeSummary.Add(new DischargeSummary { DischargeSummaryId = Guid.NewGuid(), HospitalId = _hospital, AdmissionId = adm.AdmissionId, PatientId = "P1", IsSigned = true, SignedAt = DateTime.UtcNow, PdfBlobKey = "k1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            _db.DischargeSummary.Add(new DischargeSummary { DischargeSummaryId = Guid.NewGuid(), HospitalId = _hospital, AdmissionId = adm.AdmissionId, PatientId = "P1", IsSigned = false, PdfBlobKey = "k2", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            _db.PrescriptionAttachments.Add(new PrescriptionAttachment { AttachmentId = Guid.NewGuid(), ApptId = Guid.NewGuid(), PatientId = "P1", HospitalId = _hospital, DoctorId = _doctor, ReportType = "Prescription", UploadedAt = DateTime.UtcNow });
            _db.SaveChanges();

            var items = Body(await Controller(new LinkScopes { Discharge = true }, "documents.list").Documents("+91 98765 43210", default)).GetProperty("items");
            Assert.That(items.GetArrayLength(), Is.EqualTo(1));
            Assert.That(items[0].GetProperty("kind").GetString(), Is.EqualTo("discharge_letter"));

            var both = Body(await Controller(new LinkScopes { Discharge = true, Prescriptions = true }, "documents.list").Documents("9876543210", default)).GetProperty("items");
            Assert.That(both.GetArrayLength(), Is.EqualTo(2));
        }

        [Test]
        public async Task An_admission_request_needs_a_registered_patient_and_is_not_sent_twice()
        {
            var c = Controller(new LinkScopes { RequestAdmission = true }, "admission.request");
            var unknown = await c.RequestAdmission(new LinkController.AdmissionRequestBody { Mobile = "9000000000", DoctorId = _doctor, Reason = "Planned stone procedure" }, default);
            Assert.That(unknown, Is.InstanceOf<NotFoundObjectResult>());

            var ok = await c.RequestAdmission(new LinkController.AdmissionRequestBody { Mobile = "9876543210", DoctorId = _doctor, Reason = "Planned stone procedure", PlannedDate = DateTime.UtcNow.AddDays(3), AppRef = "lead-1" }, default);
            Assert.That(ok, Is.InstanceOf<OkObjectResult>());
            var r = _db.AdmissionReferrals.Single();
            Assert.That(r.HospitalId, Is.EqualTo(_hospital));
            Assert.That(r.PatientId, Is.EqualTo("P1"));
            Assert.That(r.StatusCode, Is.EqualTo("PENDING"));
            Assert.That(r.CaseType, Is.EqualTo("PLANNED"));
            Assert.That(r.Notes, Does.Contain("From NexMarket (ref lead-1)"));

            var again = await c.RequestAdmission(new LinkController.AdmissionRequestBody { Mobile = "9876543210", DoctorId = _doctor, Reason = "Again" }, default);
            Assert.That(again, Is.InstanceOf<ConflictObjectResult>());
        }

        [Test]
        public async Task A_doctor_outside_the_key_is_refused()
        {
            var c = Controller(new LinkScopes { RequestAdmission = true, DoctorIds = new() { _doctor } }, "admission.request");
            var r = await c.RequestAdmission(new LinkController.AdmissionRequestBody { Mobile = "9876543210", DoctorId = _otherDoctor, Reason = "x" }, default);
            Assert.That(((ObjectResult)r).StatusCode, Is.EqualTo(403));
            Assert.That(_db.AdmissionReferrals.Count(), Is.EqualTo(0));
        }

        [Test]
        public void Activity_lines_read_plainly()
        {
            Assert.That(ConnectedAppsController.Describe(new HospitalLinkCall { Action = "documents.list", Detail = "downloaded discharge letter", Result = "done" }), Is.EqualTo("Downloaded discharge letter"));
            Assert.That(ConnectedAppsController.Describe(new HospitalLinkCall { Action = "opd.pull", Records = 42, Result = "done" }), Is.EqualTo("Pulled 42 OPD records"));
            Assert.That(ConnectedAppsController.Describe(new HospitalLinkCall { Action = "ipd.pull", Result = "refused", Detail = "paused" }), Is.EqualTo("Pulled 0 IPD records (paused)"));
        }
    }
}
