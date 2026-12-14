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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    /// <summary>Unclaimed doctors end to end against the in-memory database: listing, a request and its routing, the clinic link, the
    /// staff queue, the job (timers, reminder, "did you go"), the patient's answers, help calls and the import check.</summary>
    [TestFixture]
    public class UnclaimedServiceTests
    {
        private sealed class FakeWhatsApp : IWhatsAppMessagingService
        {
            public readonly List<(string To, string Template, List<KeyValuePair<string, string>> Parameters, List<string> Buttons)> Sent = new();
            public bool Accept = true;

            public Task<WhatsAppSendResult> SendTemplateWithButtonsAsync(string mobileNumber, string templateName, string languageCode,
                IReadOnlyList<KeyValuePair<string, string>> parameters, IReadOnlyList<string> buttonUrlSuffixes)
            {
                Sent.Add((mobileNumber, templateName, parameters.ToList(), buttonUrlSuffixes.ToList()));
                return Task.FromResult(Accept ? new WhatsAppSendResult { Accepted = true, MessageId = "m" + Sent.Count } : WhatsAppSendResult.Refused);
            }

            public Task<bool> SendOtpAsync(string mobileNumber, string otp) => Task.FromResult(false);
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

        private const string Patient = "9876500011";
        private const string Secret = "test-link-secret";
        private static readonly CancellationToken None = CancellationToken.None;

        private AppDbContext _db = null!;
        private FakeWhatsApp _wa = null!;
        private UnclaimedPublicService _pub = null!;
        private UnclaimedAdminService _admin = null!;
        private UnclaimedJobRunner _job = null!;
        private DateTime _now;

        private Guid _specId, _doctorId, _chamberId, _clinicId, _partnerId;

        // India clock time to UTC.
        private static DateTime Ist(int y, int m, int d, int h, int min = 0) => UnclaimedRules.FromIst(new DateTime(y, m, d, h, min, 0));

        [SetUp]
        public void SetUp()
        {
            _db = InMemoryDbContextFactory.CreateContext();
            _wa = new FakeWhatsApp();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Unclaimed:LinkSecret"] = Secret,
                ["Unclaimed:ConsentRequired"] = "true",
            }).Build();
            _now = Ist(2026, 11, 30, 11); // a Monday, 11 am India time
            _pub = new UnclaimedPublicService(_db, _wa, config, NullLogger<UnclaimedPublicService>.Instance) { Now = () => _now };
            _admin = new UnclaimedAdminService(_db, _wa, config, NullLoggerFactory.Instance) { Now = () => _now };
            _job = new UnclaimedJobRunner(_db, _wa, config, NullLogger<UnclaimedJobRunner>.Instance);
            Seed(optedIn: true);
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_db);
            _db.Dispose();
        }

        private void Seed(bool optedIn)
        {
            _specId = Guid.NewGuid();
            _db.MedicalSpecialities.Add(new MedicalSpeciality { SpecialityId = _specId, QualificationTypeCode = "MCH", Name = "Urology", PatientFacingName = "Urologist", PatientFacingCategory = "Urologist (Kidney & Urinary)" });
            _clinicId = Guid.NewGuid();
            _db.UnclaimedClinics.Add(new UnclaimedClinic
            {
                ClinicId = _clinicId, Name = "Seemanchal Nursing Home", City = "Purnea", AcceptsRequests = true, Status = "active",
                WhatsAppOptIn = optedIn, WhatsAppNumber = optedIn ? "9876500099" : null, CreatedAt = _now, UpdatedAt = _now,
            });
            _doctorId = Guid.NewGuid();
            _db.UnclaimedDoctors.Add(new UnclaimedDoctor
            {
                DoctorId = _doctorId, FullName = "Dr. S. Rahman", Slug = "dr-s-rahman-urologist-purnea--" + Guid.NewGuid(), SpecialityId = _specId,
                Status = UnclaimedRules.DoctorPublished, Source = "field_visit", ConsentStatus = "verbal_on_visit", LastVerifiedAt = _now.AddDays(-5), CreatedAt = _now, UpdatedAt = _now,
            });
            _chamberId = Guid.NewGuid();
            _db.UnclaimedChambers.Add(new UnclaimedChamber
            {
                ChamberId = _chamberId, DoctorId = _doctorId, ClinicId = _clinicId, IsPrimary = true, FreeFollowUpDays = 7, Fee = 400,
                ScheduleJson = "[{\"day\":\"Mon\",\"from\":\"17:00\",\"to\":\"20:00\"},{\"day\":\"Wed\",\"from\":\"17:00\",\"to\":\"20:00\"}]",
                CreatedAt = _now, UpdatedAt = _now,
            });
            // A draft that must never show.
            _db.UnclaimedDoctors.Add(new UnclaimedDoctor { DoctorId = Guid.NewGuid(), FullName = "Dr. Draft", Slug = "draft--" + Guid.NewGuid(), SpecialityId = _specId, Status = UnclaimedRules.DoctorDraft, CreatedAt = _now, UpdatedAt = _now });
            _db.SaveChanges();
        }

        // The clinic's monthly summary can go out in the same job run, so job tests look at the patient's messages only.
        private string LastToPatient() => _wa.Sent.Last(m => m.To == Patient).Template;

        private CreateRequestBody Body(DateTime istDate) => new()
        {
            DoctorId = _doctorId, ChamberId = _chamberId, PreferredDate = istDate, PreferredSlot = "evening", PatientName = "Rukhsana Kumari",
            PatientAge = 34, PatientGender = "female", Language = "hi", Consent = true,
        };

        private async Task<AppointmentRequest> NewRequestAsync()
        {
            var r = await _pub.CreateRequestAsync(Patient, Body(new DateTime(2026, 12, 2)), None);
            Assert.That(r.Ok, Is.True, r.Error);
            var id = ((CreatedRequest)r.Data!).RequestId;
            return _db.AppointmentRequests.Single(x => x.RequestId == id);
        }

        // ---- Listing ------------------------------------------------------------------------------------------------------

        [Test]
        public async Task Only_published_doctors_are_listed_and_a_claimed_one_redirects()
        {
            var list = await _pub.ListAsync("Purnea", "Urologist (Kidney & Urinary)", null, 1, 20, None);
            Assert.That(list.Total, Is.EqualTo(1));
            Assert.That(list.Items[0].Kind, Is.EqualTo("unclaimed"));
            Assert.That(list.Items[0].Chambers[0].Days, Has.Count.EqualTo(2));
            Assert.That((await _pub.ListAsync("Kishanganj", null, null, 1, 20, None)).Total, Is.EqualTo(0));

            var d = _db.UnclaimedDoctors.Single(x => x.DoctorId == _doctorId);
            d.Status = UnclaimedRules.DoctorClaimed;
            d.ClaimedDoctorId = Guid.NewGuid();
            _db.SaveChanges();
            var got = await _pub.GetAsync(_doctorId, None);
            Assert.That(got!.ClaimedDoctorId, Is.EqualTo(d.ClaimedDoctorId));
            Assert.That(got.Name, Is.EqualTo(""));
        }

        // ---- A request and its route --------------------------------------------------------------------------------------

        [Test]
        public async Task Request_to_an_opted_in_clinic_goes_by_link()
        {
            var r = await NewRequestAsync();
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Sent));
            Assert.That(r.Route, Is.EqualTo(UnclaimedRules.RouteLink));
            Assert.That(r.DueAt, Is.EqualTo(_now.AddHours(2)));
            Assert.That(_db.ClinicRequestLinks.Count(l => l.RequestId == r.RequestId), Is.EqualTo(1));
            Assert.That(_wa.Sent.Select(s => s.Template).ToList(), Is.EqualTo(new List<string> { "clinic_request_en", "request_received_hi" }));
            // The clinic is never sent the patient's mobile.
            Assert.That(_wa.Sent[0].Parameters.Any(p => p.Value.Contains(Patient)), Is.False);
        }

        [Test]
        public async Task Request_to_any_other_clinic_goes_to_the_staff_queue()
        {
            var c = _db.UnclaimedClinics.Single();
            c.WhatsAppOptIn = false;
            _db.SaveChanges();
            var r = await NewRequestAsync();
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.New));
            Assert.That(r.Route, Is.EqualTo(UnclaimedRules.RouteCall));
            Assert.That(_wa.Sent.Select(s => s.Template).ToList(), Is.EqualTo(new List<string> { "request_received_hi" }));
            var queue = await _admin.RequestQueueAsync(null, false, null, false, None);
            Assert.That(queue, Has.Count.EqualTo(1));
            Assert.That(queue[0].Mobile, Is.EqualTo("98XXXXXX11"));
            Assert.That((await _admin.RequestQueueAsync(null, false, null, true, None))[0].Mobile, Is.EqualTo(Patient));
        }

        [Test]
        public async Task A_request_is_refused_without_consent_on_a_day_off_or_for_a_draft()
        {
            var body = Body(new DateTime(2026, 12, 2));
            body.Consent = false;
            Assert.That((await _pub.CreateRequestAsync(Patient, body, None)).Ok, Is.False);
            Assert.That((await _pub.CreateRequestAsync(Patient, Body(new DateTime(2026, 12, 1)), None)).Error, Does.Contain("doesn't sit"));
            var draft = Body(new DateTime(2026, 12, 2));
            draft.DoctorId = _db.UnclaimedDoctors.Single(d => d.Status == UnclaimedRules.DoctorDraft).DoctorId;
            Assert.That((await _pub.CreateRequestAsync(Patient, draft, None)).Code, Is.EqualTo(404));
            Assert.That(_db.AppointmentRequests.Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task The_same_request_twice_returns_the_first()
        {
            var first = await NewRequestAsync();
            var again = await _pub.CreateRequestAsync(Patient, Body(new DateTime(2026, 12, 2)), None);
            Assert.That(((CreatedRequest)again.Data!).Reference, Is.EqualTo(first.Reference));
            Assert.That(((CreatedRequest)again.Data!).Existing, Is.True);
            Assert.That(_db.AppointmentRequests.Count(), Is.EqualTo(1));
        }

        // ---- The clinic link ----------------------------------------------------------------------------------------------

        [Test]
        public async Task Clinic_confirms_by_link_and_only_then_sees_the_mobile()
        {
            var r = await NewRequestAsync();
            var token = _wa.Sent[0].Buttons[0];
            var view = (ClinicLinkView)(await _pub.GetClinicLinkAsync(token, None)).Data!;
            Assert.That(view.PatientMobile, Is.Null);
            Assert.That(view.PatientFirstName, Is.EqualTo("Rukhsana"));

            var answer = await _pub.AnswerClinicLinkAsync(token, new ClinicAnswerBody { Action = "confirm", Time = "17:30", TokenNote = "Token 12" }, None);
            Assert.That(answer.Ok, Is.True, answer.Error);
            Assert.That(((ClinicLinkView)answer.Data!).PatientMobile, Is.EqualTo(Patient));
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Confirmed));
            Assert.That(r.ConfirmedDate, Is.EqualTo(new DateTime(2026, 12, 2)));
            Assert.That(_wa.Sent.Last().Template, Is.EqualTo("request_confirmed_hi"));
            Assert.That((await _pub.AnswerClinicLinkAsync(token, new ClinicAnswerBody { Action = "decline" }, None)).Code, Is.EqualTo(409));
            Assert.That((await _pub.GetClinicLinkAsync("not-a-token", None)).Code, Is.EqualTo(404));
        }

        [Test]
        public async Task Stop_link_opts_the_clinic_out()
        {
            await NewRequestAsync();
            var token = _wa.Sent[0].Buttons[0];
            Assert.That((await _pub.StopClinicMessagesAsync(token, None)).Ok, Is.True);
            Assert.That(_db.UnclaimedClinics.Single().WhatsAppOptedOutAt, Is.Not.Null);
            var second = await _pub.CreateRequestAsync("9876500022", Body(new DateTime(2026, 12, 2)), None);
            Assert.That(_db.AppointmentRequests.Single(x => x.RequestId == ((CreatedRequest)second.Data!).RequestId).Route, Is.EqualTo(UnclaimedRules.RouteCall));
        }

        // ---- Staff ----------------------------------------------------------------------------------------------------------

        [Test]
        public async Task Staff_record_outcomes_and_wrong_moves_are_refused()
        {
            var r = await NewRequestAsync();
            var done = await _admin.RequestOutcomeAsync(r.RequestId, new OutcomeBody { Status = "confirmed", Time = "18:00" }, "asha", None);
            Assert.That(done.Ok, Is.True, done.Error);
            Assert.That(r.AssignedTo, Is.EqualTo("asha"));
            Assert.That(_wa.Sent.Last().Template, Is.EqualTo("request_confirmed_hi"));
            Assert.That((await _admin.RequestOutcomeAsync(r.RequestId, new OutcomeBody { Status = "declined" }, "asha", None)).Code, Is.EqualTo(409));
            var detail = await _admin.GetRequestAsync(r.RequestId, false, None);
            Assert.That(detail!.History.Any(h => h.ActorId == "asha" && h.Status == UnclaimedRules.Confirmed), Is.True);
        }

        // ---- Booking with a phone number and no WhatsApp code -----------------------------------------------------------------

        [Test]
        public async Task A_request_by_phone_goes_to_the_team_and_nothing_goes_to_the_number()
        {
            var body = Body(new DateTime(2026, 12, 2));
            body.Mobile = "+91 98765 00011";
            var made = await _pub.CreateUnverifiedRequestAsync(body, None);
            Assert.That(made.Ok, Is.True, made.Error);
            var r = _db.AppointmentRequests.Single();
            Assert.That(r.MobileVerified, Is.False);
            Assert.That(r.PatientMobile, Is.EqualTo(Patient));
            // The clinic is opted in, but an unverified request never goes to it by link, and the number gets no WhatsApp.
            Assert.That(r.Route, Is.EqualTo(UnclaimedRules.RouteCall));
            Assert.That(_wa.Sent.Count, Is.EqualTo(0));
            var detail = (await _admin.GetRequestAsync(r.RequestId, false, None))!;
            Assert.That(detail.History.Any(h => h.Note == "Number not verified: call the patient first"), Is.True);

            var today = (await Today().ListAsync(null, true, None)).Single(i => i.Type == "request");
            Assert.That(today.CallWho, Is.EqualTo("the patient"));
            Assert.That(today.CallNumber, Is.EqualTo(Patient));
            Assert.That(today.Why, Does.Contain("number not verified"));
            Assert.That((await _admin.RequestQueueAsync(null, false, null, false, None))[0].MobileVerified, Is.False);

            // The job's delay notice is held back too.
            await _job.RunAsync(r.DueAt.AddMinutes(31), None);
            Assert.That(_wa.Sent.Count(m => m.To == Patient), Is.EqualTo(0));

            // Once the team has spoken to the patient and settled it, messages go as usual.
            var done = await _admin.RequestOutcomeAsync(r.RequestId, new OutcomeBody { Status = "confirmed", Time = "18:00" }, "asha", None);
            Assert.That(done.Ok, Is.True, done.Error);
            Assert.That(r.MobileVerified, Is.True);
            Assert.That(LastToPatient(), Is.EqualTo("request_confirmed_hi"));
        }

        [Test]
        public async Task A_request_by_phone_needs_a_name_a_real_mobile_and_consent()
        {
            var body = Body(new DateTime(2026, 12, 2));
            body.Mobile = "12345";
            Assert.That((await _pub.CreateUnverifiedRequestAsync(body, None)).Error, Does.Contain("10-digit"));
            body.Mobile = null;
            Assert.That((await _pub.CreateUnverifiedRequestAsync(body, None)).Ok, Is.False);
            body.Mobile = Patient;
            body.PatientName = " ";
            Assert.That((await _pub.CreateUnverifiedRequestAsync(body, None)).Error, Does.Contain("name"));
            body.PatientName = "Rukhsana Kumari";
            body.Consent = false;
            Assert.That((await _pub.CreateUnverifiedRequestAsync(body, None)).Ok, Is.False);
            Assert.That(_db.AppointmentRequests.Count(), Is.EqualTo(0));

            // A number nobody has proved can have only a few open requests at a time.
            foreach (var d in new[] { 2, 7, 9 })
            {
                var each = Body(new DateTime(2026, 12, d));
                each.Mobile = Patient;
                Assert.That((await _pub.CreateUnverifiedRequestAsync(each, None)).Ok, Is.True);
            }
            var fourth = Body(new DateTime(2026, 12, 14));
            fourth.Mobile = Patient;
            Assert.That((await _pub.CreateUnverifiedRequestAsync(fourth, None)).Code, Is.EqualTo(429));
        }

        [Test]
        public async Task A_signed_in_request_is_still_verified_and_goes_by_link()
        {
            var r = await NewRequestAsync();
            Assert.That(r.MobileVerified, Is.True);
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Sent));
        }

        // ---- The job ----------------------------------------------------------------------------------------------------------

        [Test]
        public async Task An_unanswered_link_joins_the_queue_and_an_old_request_expires()
        {
            var r = await NewRequestAsync();
            await _job.RunAsync(_now.AddMinutes(31), None);
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.New));
            Assert.That(r.MovedToCallAt, Is.Not.Null);

            await _job.RunAsync(r.DueAt.AddMinutes(31), None);
            Assert.That(r.DelayNoticeSentAt, Is.Not.Null);
            Assert.That(LastToPatient(), Is.EqualTo("request_delayed_hi"));

            await _job.RunAsync(_now.AddHours(25), None);
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Expired));
            Assert.That(LastToPatient(), Is.EqualTo("request_declined_hi"));
        }

        [Test]
        public async Task Reminder_then_did_you_go_then_private_feedback()
        {
            var r = await NewRequestAsync();
            await _admin.RequestOutcomeAsync(r.RequestId, new OutcomeBody { Status = "confirmed", Time = "17:30", TokenNote = "Token 12" }, "asha", None);

            await _job.RunAsync(Ist(2026, 12, 1, 18, 5), None);
            Assert.That(LastToPatient(), Is.EqualTo("request_visit_reminder_hi"));
            var count = _wa.Sent.Count(m => m.To == Patient);
            await _job.RunAsync(Ist(2026, 12, 1, 18, 10), None);
            Assert.That(_wa.Sent.Count(m => m.To == Patient), Is.EqualTo(count));

            await _job.RunAsync(Ist(2026, 12, 3, 10, 5), None);
            Assert.That(LastToPatient(), Is.EqualTo("request_visit_check_hi"));
            var token = _wa.Sent.Last(m => m.To == Patient).Buttons[0];

            _now = Ist(2026, 12, 3, 10, 20);
            var went = await _pub.AnswerAsync(token, new AnswerBody { Action = "went" }, None);
            Assert.That(went.Ok, Is.True, went.Error);
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Visited));
            Assert.That(r.FollowUpDueOn, Is.EqualTo(new DateTime(2026, 12, 9)));
            Assert.That((await _pub.AnswerAsync(token, new AnswerBody { Action = "didnt_go" }, None)).Code, Is.EqualTo(409));

            Assert.That((await _pub.AnswerAsync(token, new AnswerBody { Action = "feedback", Overall = "not_good", OnTime = "waited_long" }, None)).Ok, Is.True);
            var feedback = await _admin.FollowUpsAsync("feedback", false, None);
            Assert.That(feedback, Has.Count.EqualTo(1));
            Assert.That(feedback[0].What, Is.EqualTo("Not good · waited over an hour"));

            await _job.RunAsync(Ist(2026, 12, 7, 10, 30), None);
            Assert.That(LastToPatient(), Is.EqualTo("request_followup_reminder_hi"));
        }

        [Test]
        public async Task Didnt_go_offers_another_time_linked_to_the_missed_request()
        {
            var r = await NewRequestAsync();
            await _admin.RequestOutcomeAsync(r.RequestId, new OutcomeBody { Status = "confirmed" }, "asha", None);
            _now = Ist(2026, 12, 3, 11);
            var token = UnclaimedRules.PatientToken(r.RequestId, Secret);
            Assert.That((await _pub.AnswerAsync(token, new AnswerBody { Action = "didnt_go" }, None)).Ok, Is.True);
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.NoShow));

            var again = await _pub.AnswerAsync(token, new AnswerBody { Action = "rebook", Choice = "same_doctor", PreferredDate = new DateTime(2026, 12, 7), PreferredSlot = "evening" }, None);
            Assert.That(again.Ok, Is.True, again.Error);
            var next = _db.AppointmentRequests.Single(x => x.RebookOfRequestId == r.RequestId);
            Assert.That(next.Source, Is.EqualTo("rebook"));
            var noshow = await _admin.FollowUpsAsync("noshow", false, None);
            Assert.That(noshow[0].What, Does.StartWith("New request " + next.Reference));
        }

        // ---- Help calls ---------------------------------------------------------------------------------------------------

        [Test]
        public async Task Help_call_is_received_and_two_missed_calls_send_a_message()
        {
            var made = await _pub.CreateHelpCallAsync(Patient, new HelpCallBody { Town = "Purnea", Words = "Pain on one side", CallBy = "within_hour", Consent = true }, None);
            Assert.That(made.Ok, Is.True, made.Error);
            var call = _db.HelpCalls.Single();
            Assert.That(call.Reference, Does.StartWith("HC-"));
            Assert.That(call.DueAt, Is.EqualTo(_now.AddHours(1)));
            Assert.That(_wa.Sent.Last().Template, Is.EqualTo("help_call_received_hi"));

            await _admin.HelpCallOutcomeAsync(call.CallId, new HelpCallOutcomeBody { Status = "no_answer" }, "asha", None);
            Assert.That(_wa.Sent.Last().Template, Is.EqualTo("help_call_received_hi"));
            await _admin.HelpCallOutcomeAsync(call.CallId, new HelpCallOutcomeBody { Status = "no_answer" }, "asha", None);
            Assert.That(_wa.Sent.Last().Template, Is.EqualTo("help_call_missed_hi"));

            var requested = await _admin.HelpCallOutcomeAsync(call.CallId, new HelpCallOutcomeBody
            {
                Status = "requested", Request = new CreateRequestBody { DoctorId = _doctorId, ChamberId = _chamberId, PreferredDate = new DateTime(2026, 12, 2), PreferredSlot = "evening" },
            }, "asha", None);
            Assert.That(requested.Ok, Is.True, requested.Error);
            Assert.That(_db.AppointmentRequests.Single().HelpCallId, Is.EqualTo(call.CallId));
            Assert.That((await _pub.CreateHelpCallAsync(Patient, new HelpCallBody { Consent = false }, None)).Ok, Is.False);
        }

        // ---- CMS: profile, publish, import ----------------------------------------------------------------------------------

        [Test]
        public async Task Publish_is_checked_by_the_api()
        {
            var saved = await _admin.SaveDoctorAsync(null, new DoctorWrite
            {
                FullName = "Dr. A. Kumar", SpecialityId = _specId, Source = "signboard", Verified = true,
                Chambers = new List<ChamberWrite> { new() { ClinicId = _clinicId, Days = new List<UnclaimedRules.ScheduleDay> { new("Tue", "10:00", "14:00") } } },
            }, "asha", None);
            Assert.That(saved.Ok, Is.True, saved.Error);
            var id = ((SavedDoctor)saved.Data!).DoctorId;
            var blocked = await _admin.PublishAsync(id, "asha", None);
            Assert.That(blocked.Code, Is.EqualTo(422));
            Assert.That(blocked.Error, Does.Contain("consent"));

            var d = _db.UnclaimedDoctors.Single(x => x.DoctorId == id);
            Assert.That(d.Slug, Does.StartWith("dr-a-kumar-urologist-purnea--"));
            d.ConsentStatus = "written";
            _db.SaveChanges();
            Assert.That((await _admin.PublishAsync(id, "asha", None)).Ok, Is.True);
            Assert.That(d.Status, Is.EqualTo(UnclaimedRules.DoctorPublished));
        }

        [Test]
        public async Task Contact_numbers_are_kept_for_the_team_and_never_published()
        {
            var saved = await _admin.SaveDoctorAsync(null, new DoctorWrite
            {
                FullName = "Dr. Contact Test", SpecialityId = _specId, Source = "signboard", ConsentStatus = "written", Verified = true,
                ContactPhones = new List<string> { "98765 43210", "", "+91 98765 43210", "06454-222333" },
                Chambers = new List<ChamberWrite>
                {
                    new()
                    {
                        NewClinic = new ClinicWrite { Name = "Second Clinic", City = "Purnea", ReceptionPhone = "06454-111222", OtherPhones = new List<string> { "91234 56789", "06454-333444" } },
                        Days = new List<UnclaimedRules.ScheduleDay> { new("Tue", "10:00", "14:00") },
                    },
                },
            }, "asha", None);
            Assert.That(saved.Ok, Is.True, saved.Error);
            var id = ((SavedDoctor)saved.Data!).DoctorId;
            Assert.That(_db.UnclaimedDoctors.Single(x => x.DoctorId == id).ContactPhones, Is.EqualTo("98765 43210; 06454-222333"));

            var admin = (await _admin.GetDoctorAsync(id, None))!;
            Assert.That(admin.ContactPhones, Is.EqualTo(new List<string> { "98765 43210", "06454-222333" }));
            Assert.That(admin.ClinicPhones.Single().OtherPhones, Is.EqualTo(new List<string> { "91234 56789", "06454-333444" }));

            Assert.That((await _admin.PublishAsync(id, "asha", None)).Ok, Is.True);
            var page = System.Text.Json.JsonSerializer.Serialize(await _pub.GetAsync(id, None));
            Assert.That(page, Does.Contain("06454-111222"));
            foreach (var hidden in new[] { "43210", "222333", "56789", "333444" }) Assert.That(page.Contains(hidden), Is.False, hidden);

            // Leaving the list out keeps the numbers; a bad number or a fourth number is refused and nothing changes.
            var keep = await _admin.SaveDoctorAsync(id, new DoctorWrite { FullName = "Dr. Contact Test", SpecialityId = _specId, ConsentStatus = "written", Chambers = new List<ChamberWrite> { new() { ClinicId = admin.Profile.Chambers[0].Clinic.ClinicId, Days = new List<UnclaimedRules.ScheduleDay> { new("Tue", "10:00", "14:00") } } } }, "asha", None);
            Assert.That(keep.Ok, Is.True, keep.Error);
            Assert.That((await _admin.GetDoctorAsync(id, None))!.ContactPhones, Has.Count.EqualTo(2));
            var bad = await _admin.SaveDoctorAsync(id, new DoctorWrite { FullName = "Dr. Contact Test", SpecialityId = _specId, ContactPhones = new List<string> { "call me" } }, "asha", None);
            Assert.That(bad.Ok, Is.False);
            Assert.That(bad.Error, Is.EqualTo("Check the doctor's number \"call me\"."));
        }

        [Test]
        public async Task Import_checks_every_row_before_saving()
        {
            var rows = new List<ImportRow>
            {
                new() { Row = 2, DoctorName = "Dr. N. Alam", Specialty = "Urologist", ClinicName = "Heart Care Centre", City = "Kishanganj", Days = "Mon-Sat", From = "10:00", To = "14:00" },
                new() { Row = 3, DoctorName = "Dr. P. Sinha", Specialty = "Skin magic", ClinicName = "Skin Clinic", City = "Purnea", Days = "sometimes", From = "10", To = "14:00" },
                new() { Row = 4, DoctorName = "Dr. S. Rahman", Specialty = "Urology", ClinicName = "Seemanchal Nursing Home", City = "Purnea", Days = "Mon", From = "17:00", To = "20:00" },
            };
            var preview = await _admin.ImportAsync(rows, false, "asha", None);
            Assert.That(preview.Ok, Is.True);
            Assert.That(_db.UnclaimedDoctors.Count(), Is.EqualTo(2));

            var commit = await _admin.ImportAsync(rows, true, "asha", None);
            Assert.That(commit.Ok, Is.True);
            Assert.That(_db.UnclaimedDoctors.Count(), Is.EqualTo(3));
            var added = _db.UnclaimedDoctors.Single(d => d.FullName == "Dr. N. Alam");
            Assert.That(added.Status, Is.EqualTo(UnclaimedRules.DoctorDraft));
            Assert.That(_db.UnclaimedClinics.Count(c => c.City == "Kishanganj"), Is.EqualTo(1));
        }

        [Test]
        public async Task Import_takes_the_doctors_and_clinics_numbers_from_the_sheet()
        {
            var rows = new List<ImportRow>
            {
                new() { Row = 2, DoctorName = "Dr. N. Alam", Specialty = "Urologist", ClinicName = "Phone Clinic", City = "Kishanganj", Days = "Mon", From = "10:00", To = "14:00",
                        DoctorPhones = "98765 43210, 06456-222333", OtherClinicPhones = "91234 56789 / 06456-444555" },
                new() { Row = 3, DoctorName = "Dr. P. Sinha", Specialty = "Urologist", ClinicName = "Phone Clinic", City = "Kishanganj", Days = "Tue", From = "10:00", To = "14:00",
                        DoctorPhones = "ring me" },
            };
            var preview = await _admin.ImportAsync(rows, false, "asha", None);
            var json = System.Text.Json.JsonSerializer.Serialize(preview.Data);
            Assert.That(json, Does.Contain("Check the doctor\\u0027s number"));
            var commit = await _admin.ImportAsync(rows.Take(1).ToList(), true, "asha", None);
            Assert.That(commit.Ok, Is.True);
            var d = _db.UnclaimedDoctors.Single(x => x.FullName == "Dr. N. Alam");
            Assert.That(d.ContactPhones, Is.EqualTo("98765 43210; 06456-222333"));
            Assert.That(_db.UnclaimedClinics.Single(c => c.Name == "Phone Clinic").OtherPhones, Is.EqualTo("91234 56789; 06456-444555"));
            Assert.That(UnclaimedImportFile.Field("Doctor's phones"), Is.EqualTo("DoctorPhones"));
            Assert.That(UnclaimedImportFile.Field("More clinic phones"), Is.EqualTo("OtherClinicPhones"));
            Assert.That(UnclaimedImportFile.Field("Phone"), Is.EqualTo("ReceptionPhone"));
        }

        [Test]
        public async Task A_listed_clinics_numbers_can_be_changed_from_a_doctors_page()
        {
            var saved = await _admin.SaveDoctorAsync(null, new DoctorWrite
            {
                FullName = "Dr. Listed Clinic", SpecialityId = _specId,
                Chambers = new List<ChamberWrite> { new() { NewClinic = new ClinicWrite { Name = "Listed Clinic", City = "Purnea", OtherPhones = new List<string> { "91234 56789" } }, Days = new List<UnclaimedRules.ScheduleDay> { new("Mon", "10:00", "14:00") } } },
            }, "asha", None);
            var id = ((SavedDoctor)saved.Data!).DoctorId;
            var clinicId = _db.UnclaimedClinics.Single(c => c.Name == "Listed Clinic").ClinicId;
            ChamberWrite Chamber(List<string>? phones) => new() { ClinicId = clinicId, ClinicOtherPhones = phones, Days = new List<UnclaimedRules.ScheduleDay> { new("Mon", "10:00", "14:00") } };

            var keep = await _admin.SaveDoctorAsync(id, new DoctorWrite { FullName = "Dr. Listed Clinic", SpecialityId = _specId, Chambers = new List<ChamberWrite> { Chamber(null) } }, "asha", None);
            Assert.That(keep.Ok, Is.True, keep.Error);
            Assert.That(_db.UnclaimedClinics.Single(c => c.ClinicId == clinicId).OtherPhones, Is.EqualTo("91234 56789"));

            var change = await _admin.SaveDoctorAsync(id, new DoctorWrite { FullName = "Dr. Listed Clinic", SpecialityId = _specId, Chambers = new List<ChamberWrite> { Chamber(new List<string> { "06454-111222", "91234 56789" }) } }, "asha", None);
            Assert.That(change.Ok, Is.True, change.Error);
            Assert.That(_db.UnclaimedClinics.Single(c => c.ClinicId == clinicId).OtherPhones, Is.EqualTo("06454-111222; 91234 56789"));

            var bad = await _admin.SaveDoctorAsync(id, new DoctorWrite { FullName = "Dr. Listed Clinic", SpecialityId = _specId, Chambers = new List<ChamberWrite> { Chamber(new List<string> { "123" }) } }, "asha", None);
            Assert.That(bad.Ok, Is.False);
            Assert.That(bad.Error, Is.EqualTo("Check the clinic's number \"123\"."));
        }

        // ---- Today: one list, most urgent first ----------------------------------------------------------------------------

        private UnclaimedTodayService Today() =>
            new(_db, _admin, new UnclaimedClaimService(_db, _wa, NullLogger<UnclaimedClaimService>.Instance) { Now = () => _now }) { Now = () => _now };

        [Test]
        public void A_flag_says_whether_a_patient_reported_it_and_in_their_words()
        {
            Assert.That(TodayRules.FlagTitle("Dr. A", "Reported as incorrect: the fee shown is wrong"), Is.EqualTo("Dr. A: a patient reported a problem"));
            Assert.That(TodayRules.FlagWhy("Reported as incorrect: the fee shown is wrong"), Is.EqualTo("Reported as incorrect: the fee shown is wrong"));
            Assert.That(TodayRules.FlagTitle("Dr. A", "Doctor asked to be removed (delist within 48 hours)"), Is.EqualTo("Dr. A asked to be removed"));
            Assert.That(TodayRules.FlagTitle("Dr. A", "3 no-shows this month"), Is.EqualTo("Dr. A is flagged"));
            Assert.That(TodayRules.FlagWhy(null), Does.Contain("no-shows"));
        }

        [Test]
        public async Task Today_puts_a_late_request_above_a_recheck_and_says_why()
        {
            var r = await NewRequestAsync();
            r.Status = UnclaimedRules.New;
            r.DueAt = _now.AddMinutes(-20);
            var old = _db.UnclaimedDoctors.Single(d => d.DoctorId == _doctorId);
            old.LastVerifiedAt = _now.AddDays(-95);
            _db.SaveChanges();

            var list = await Today().ListAsync(null, false, None);
            Assert.That(list.Select(i => i.Type), Is.EqualTo(new[] { "request", "recheck" }));
            Assert.That(list[0].Late, Is.True);
            Assert.That(list[0].Why, Does.Contain("20 min ago"));
            Assert.That(list[0].PreferredDate, Is.EqualTo("2026-12-02"));
            Assert.That(list[1].Why, Does.Contain("past 90 days"));
        }

        [Test]
        public async Task Today_leaves_a_link_with_the_clinic_out_until_it_is_late_and_mine_hides_others_work()
        {
            var r = await NewRequestAsync();
            Assert.That(r.Status, Is.EqualTo(UnclaimedRules.Sent));
            Assert.That((await Today().ListAsync(null, false, None)).Any(i => i.Type == "request"), Is.False);
            r.DueAt = _now.AddMinutes(-1);
            r.AssignedTo = "ravi";
            _db.SaveChanges();
            Assert.That((await Today().ListAsync(null, false, None)).Single(i => i.Type == "request").Why, Does.Contain("didn't answer the WhatsApp link"));
            Assert.That((await Today().ListAsync("asha", false, None)).Any(i => i.Type == "request"), Is.False);
            Assert.That((await Today().ListAsync("ravi", false, None)).Any(i => i.Type == "request"), Is.True);
        }

        [Test]
        public void Today_scores_late_work_first_and_busier_rechecks_higher()
        {
            Assert.That(TodayRules.Promised(_now.AddMinutes(-5), _now, false), Is.GreaterThan(TodayRules.Promised(_now.AddMinutes(5), _now, false)));
            Assert.That(TodayRules.Promised(_now.AddMinutes(30), _now, true), Is.GreaterThan(TodayRules.Promised(_now.AddMinutes(30), _now, false)));
            Assert.That(TodayRules.Recheck(_now.AddDays(-100), 10, _now), Is.GreaterThan(TodayRules.Recheck(_now.AddDays(-100), 0, _now)));
            Assert.That(TodayRules.Minutes(-75), Is.EqualTo("1 h 15 min late"));
            Assert.That(TodayRules.Reg("bmc-41 207"), Is.EqualTo(TodayRules.Reg("BMC 41207")));
        }

        [Test]
        public async Task Duplicates_are_found_by_registration_anywhere_or_by_name_in_the_same_town()
        {
            var d = _db.UnclaimedDoctors.Single(x => x.DoctorId == _doctorId);
            d.RegistrationNumber = "BMC 41207";
            _db.SaveChanges();
            var t = Today();
            Assert.That((await t.DuplicatesAsync("Dr. Somebody Else", "bmc-41207", "Kishanganj", null, None)).Single().Reason, Is.EqualTo("registration"));
            Assert.That((await t.DuplicatesAsync("Dr S Rahman", null, "Purnea", null, None)).Single().Reason, Is.EqualTo("name"));
            Assert.That(await t.DuplicatesAsync("Dr S Rahman", null, "Kishanganj", null, None), Is.Empty);
            Assert.That(await t.DuplicatesAsync("Dr S Rahman", null, "Purnea", _doctorId, None), Is.Empty);
        }

        // ---- Doctor Dekho overview ------------------------------------------------------------------------------------------

        private sealed class FakePartners : IPartnerDirectory
        {
            public Task<List<string>> SpecialtiesInAsync(string town, CancellationToken ct) =>
                Task.FromResult(town == "Purnea" ? new List<string> { "cardiology", "general" } : new List<string>());
        }

        private DoctorDekhoOverviewService Overview() =>
            new(_db, new FakePartners(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()) { Now = () => _now };

        [Test]
        public async Task Overview_counts_requests_against_the_period_before_and_the_promise()
        {
            var r = await NewRequestAsync();
            _db.AppointmentRequestEvents.Add(new AppointmentRequestEvent { EventId = Guid.NewGuid(), RequestId = r.RequestId, At = r.CreatedAt.AddMinutes(40), Status = UnclaimedRules.Confirmed });
            r.Status = UnclaimedRules.Visited;
            _db.SaveChanges();

            var o = await Overview().GetAsync(30, None);
            Assert.That(o.Tiles.Single(t => t.Key == "requests").Value, Is.EqualTo("1"));
            Assert.That(o.Tiles.Single(t => t.Key == "promise").Value, Is.EqualTo("100%"));
            Assert.That(o.Tiles.Single(t => t.Key == "promise").Note, Is.EqualTo("median 40 min to confirm"));
            Assert.That(o.Tiles.Single(t => t.Key == "doctors").Note, Does.StartWith("2 on 1HMS"));
            Assert.That(o.Funnel.Select(f => f.Count).Skip(2), Is.EqualTo(new[] { 1, 1, 1 }));
        }

        [Test]
        public async Task Overview_marks_a_page_people_visited_with_nobody_listed()
        {
            foreach (var path in new[] { "/specialties/psychiatry/purnia-bihar", "/specialties/psychiatry/purnea-bihar/line-bazar?x=1", "/specialties/cardiology/purnea-bihar" })
                _db.WebsiteVisits.Add(new WebsiteVisit { VisitId = Guid.NewGuid(), VisitedAt = _now.AddDays(-1), PagePath = path, Site = "doctordekho" });
            _db.WebsiteVisits.Add(new WebsiteVisit { VisitId = Guid.NewGuid(), VisitedAt = _now.AddDays(-1), PagePath = "/specialties/psychiatry/purnea-bihar", Site = "doctordekho", IsAutomated = true });
            _db.SaveChanges();

            var o = await Overview().GetAsync(30, None);
            var purnea = o.Coverage.Single(c => c.Town == "Purnea");
            var psych = purnea.Cells.Single(c => c.Specialty == "psychiatry");
            Assert.That(psych.PageVisits, Is.EqualTo(2));
            Assert.That(psych.FoundNobody, Is.True);
            Assert.That(purnea.Cells.Single(c => c.Specialty == "cardiology").FoundNobody, Is.False);
            Assert.That(o.Coverage.Single(c => c.Town == "Kishanganj").Cells.All(c => !c.FoundNobody), Is.True);
        }

        [Test]
        public void Overview_finds_the_biggest_drop_and_reads_page_addresses()
        {
            var steps = new List<FunnelStep> { new("a", 1000), new("b", 400), new("c", 20), new("d", 18), new("e", 10) };
            Assert.That(DoctorDekhoOverviewService.BiggestDrop(steps), Is.EqualTo(2));
            Assert.That(DoctorDekhoSpecialties.FromPath("/specialties/urology/Purnia-Bihar/line-bazar"), Is.EqualTo(("urology", "purneabihar")));
            Assert.That(DoctorDekhoSpecialties.SameTown("purneabihar", DoctorDekhoSpecialties.TownKey("Purnea")), Is.True);
            Assert.That(DoctorDekhoSpecialties.SameTown("kishanganjbihar", DoctorDekhoSpecialties.TownKey("Purnea")), Is.False);
            Assert.That(DoctorDekhoSpecialties.FromPath("/doctors/x"), Is.Null);
            Assert.That(DoctorDekhoSpecialties.SlugFor("Cardiologist (Heart)"), Is.EqualTo("cardiology"));
        }
    }
}
