using System;
using System.Collections.Generic;
using System.Linq;
using EasyHMSAPI.Application.Services.Unclaimed;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    /// <summary>The unclaimed-doctor rules: promise, routing, status moves, publishing, follow-up timing and signed links.</summary>
    [TestFixture]
    public class UnclaimedRulesTests
    {
        // India time is UTC+5:30, so an India clock time is written as Ist(...) and converted.
        private static DateTime Ist(int y, int m, int d, int h, int min = 0) => UnclaimedRules.FromIst(new DateTime(y, m, d, h, min, 0));

        private static UnclaimedClinic OptedIn() => new() { Name = "Seemanchal Nursing Home", City = "Purnea", WhatsAppOptIn = true, WhatsAppNumber = "9876543210", Status = "active" };

        [Test]
        public void Promise_is_two_hours_in_office_hours_and_next_morning_after_six()
        {
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.DueAt(Ist(2026, 12, 1, 11))), Is.EqualTo(new DateTime(2026, 12, 1, 13, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.DueAt(Ist(2026, 12, 1, 17, 30))), Is.EqualTo(new DateTime(2026, 12, 1, 19, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.DueAt(Ist(2026, 12, 1, 18, 30))), Is.EqualTo(new DateTime(2026, 12, 2, 10, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.DueAt(Ist(2026, 12, 1, 7))), Is.EqualTo(new DateTime(2026, 12, 1, 11, 0, 0)));
            Assert.That(UnclaimedRules.PromiseText(Ist(2026, 12, 1, 18, 30)), Is.EqualTo("by 10:00 am tomorrow"));
        }

        [Test]
        public void Only_an_opted_in_clinic_in_office_hours_gets_a_link()
        {
            Assert.That(UnclaimedRules.Route(OptedIn(), Ist(2026, 12, 1, 11)), Is.EqualTo(UnclaimedRules.RouteLink));
            Assert.That(UnclaimedRules.Route(OptedIn(), Ist(2026, 12, 1, 20)), Is.EqualTo(UnclaimedRules.RouteCall));
            var stopped = OptedIn(); stopped.WhatsAppOptedOutAt = DateTime.UtcNow;
            Assert.That(UnclaimedRules.Route(stopped, Ist(2026, 12, 1, 11)), Is.EqualTo(UnclaimedRules.RouteCall));
            var noNumber = OptedIn(); noNumber.WhatsAppNumber = null;
            Assert.That(UnclaimedRules.Route(noNumber, Ist(2026, 12, 1, 11)), Is.EqualTo(UnclaimedRules.RouteCall));
            Assert.That(UnclaimedRules.Route(new UnclaimedClinic { Name = "x", City = "y" }, Ist(2026, 12, 1, 11)), Is.EqualTo(UnclaimedRules.RouteCall));
        }

        [Test]
        public void Status_moves_are_checked()
        {
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.New, UnclaimedRules.Confirmed), Is.True);
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.Sent, UnclaimedRules.New), Is.True);
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.Confirmed, UnclaimedRules.New), Is.False);
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.Declined, UnclaimedRules.Confirmed), Is.False);
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.Confirmed, UnclaimedRules.Visited), Is.True);
            Assert.That(UnclaimedRules.CanMove(UnclaimedRules.Expired, UnclaimedRules.Cancelled), Is.False);
        }

        [Test]
        public void Link_waits_thirty_minutes_then_staff_call()
        {
            var sent = Ist(2026, 12, 1, 11);
            var r = new AppointmentRequest { Status = UnclaimedRules.Sent, Route = UnclaimedRules.RouteLink, LinkSentAt = sent };
            Assert.That(UnclaimedRules.LinkTimedOut(r, sent.AddMinutes(29)), Is.False);
            Assert.That(UnclaimedRules.LinkTimedOut(r, sent.AddMinutes(30)), Is.True);
            r.LinkAnsweredAt = sent.AddMinutes(5);
            Assert.That(UnclaimedRules.LinkTimedOut(r, sent.AddMinutes(40)), Is.False);
        }

        [Test]
        public void Delay_notice_and_expiry()
        {
            var created = Ist(2026, 12, 1, 11);
            var r = new AppointmentRequest { Status = UnclaimedRules.New, CreatedAt = created, DueAt = UnclaimedRules.DueAt(created) };
            Assert.That(UnclaimedRules.DelayNoticeDue(r, r.DueAt.AddMinutes(29)), Is.False);
            Assert.That(UnclaimedRules.DelayNoticeDue(r, r.DueAt.AddMinutes(30)), Is.True);
            Assert.That(UnclaimedRules.ShouldExpire(r, created.AddHours(23)), Is.False);
            Assert.That(UnclaimedRules.ShouldExpire(r, created.AddHours(24)), Is.True);
        }

        [Test]
        public void Publish_needs_a_chamber_with_days_a_recent_check_and_consent()
        {
            var now = Ist(2026, 12, 1, 11);
            var d = new UnclaimedDoctor { FullName = "Dr. S. Rahman", SpecialityId = Guid.NewGuid(), Source = "field_visit", LastVerifiedAt = now.AddDays(-10), ConsentStatus = "none" };
            var chamber = new UnclaimedChamber { ScheduleJson = "[{\"day\":\"Mon\",\"from\":\"17:00\",\"to\":\"20:00\"}]" };
            Assert.That(UnclaimedRules.PublishProblems(d, new List<UnclaimedChamber>(), now, false), Has.Count.EqualTo(1));
            Assert.That(UnclaimedRules.PublishProblems(d, new[] { chamber }, now, true), Has.Count.EqualTo(1));
            Assert.That(UnclaimedRules.PublishProblems(d, new[] { chamber }, now, false), Is.Empty);
            d.LastVerifiedAt = now.AddDays(-91);
            Assert.That(UnclaimedRules.PublishProblems(d, new[] { chamber }, now, false), Has.Count.EqualTo(1));
            Assert.That(UnclaimedRules.PublishProblems(d, new[] { new UnclaimedChamber { ScheduleJson = "[]" } }, now.AddDays(-100), false), Has.Count.EqualTo(1));
        }

        [Test]
        public void Rechecks_after_90_days_and_unpublishes_after_120()
        {
            var now = DateTime.UtcNow;
            var d = new UnclaimedDoctor { Status = UnclaimedRules.DoctorPublished, LastVerifiedAt = now.AddDays(-100) };
            Assert.That(UnclaimedRules.DueForRecheck(d, now), Is.True);
            Assert.That(UnclaimedRules.ShouldAutoUnpublish(d, now), Is.False);
            d.LastVerifiedAt = now.AddDays(-121);
            Assert.That(UnclaimedRules.ShouldAutoUnpublish(d, now), Is.True);
        }

        [Test]
        public void Schedule_is_read_safely()
        {
            var json = "[{\"day\":\"Monday\",\"from\":\"17:00\",\"to\":\"20:00\"},{\"day\":\"Thu\",\"from\":\"9:30\",\"to\":\"13:00\"},{\"day\":\"Xyz\",\"from\":\"1\",\"to\":\"2\"}]";
            var days = UnclaimedRules.ScheduleDays(json);
            Assert.That(days.Select(x => x.Day).ToList(), Is.EqualTo(new List<string> { "Mon", "Thu" }));
            Assert.That(UnclaimedRules.ScheduleDays("not json"), Is.Empty);
            Assert.That(UnclaimedRules.SitsOn(json, new DateTime(2026, 11, 30)), Is.True);   // a Monday
            Assert.That(UnclaimedRules.SitsOn(json, new DateTime(2026, 12, 1)), Is.False);   // a Tuesday
            Assert.That(UnclaimedRules.OpdStart(json, new DateTime(2026, 12, 3)), Is.EqualTo(new TimeSpan(9, 30, 0)));
        }

        private static AppointmentRequest ConfirmedFor(DateTime istDate, string? time, DateTime updatedUtc) => new()
        {
            Status = UnclaimedRules.Confirmed, ConfirmedDate = istDate, ConfirmedTime = time, UpdatedAt = updatedUtc,
        };

        [Test]
        public void Reminder_goes_at_six_the_evening_before_or_two_hours_before_a_same_day_visit()
        {
            var confirmedAt = Ist(2026, 12, 1, 11);
            var tomorrow = ConfirmedFor(new DateTime(2026, 12, 2), "17:30", confirmedAt);
            Assert.That(UnclaimedRules.ReminderDue(tomorrow, null, Ist(2026, 12, 1, 17)), Is.Null);
            Assert.That(UnclaimedRules.ReminderDue(tomorrow, null, Ist(2026, 12, 1, 18, 5)), Is.EqualTo("send"));

            var today = ConfirmedFor(new DateTime(2026, 12, 2), "17:30", Ist(2026, 12, 2, 9));
            Assert.That(UnclaimedRules.ReminderDue(today, null, Ist(2026, 12, 2, 14)), Is.Null);
            Assert.That(UnclaimedRules.ReminderDue(today, null, Ist(2026, 12, 2, 15, 40)), Is.EqualTo("send"));
            Assert.That(UnclaimedRules.ReminderDue(today, null, Ist(2026, 12, 2, 18)), Is.EqualTo("skip"));

            // Confirmed at 18:30 for tomorrow: the confirmation just said it all, the reminder waits.
            var late = ConfirmedFor(new DateTime(2026, 12, 2), null, Ist(2026, 12, 1, 18, 30));
            Assert.That(UnclaimedRules.ReminderDue(late, null, Ist(2026, 12, 1, 18, 45)), Is.Null);
            Assert.That(UnclaimedRules.ReminderDue(late, null, Ist(2026, 12, 1, 19, 45)), Is.EqualTo("send"));

            var past = ConfirmedFor(new DateTime(2026, 11, 30), null, confirmedAt);
            Assert.That(UnclaimedRules.ReminderDue(past, null, Ist(2026, 12, 1, 11)), Is.EqualTo("skip"));
        }

        [Test]
        public void Did_you_go_at_ten_next_morning_one_retry_then_staff()
        {
            var r = ConfirmedFor(new DateTime(2026, 12, 2), "17:30", Ist(2026, 12, 1, 11));
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 2, 20)), Is.Null);
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 3, 9)), Is.Null);
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 3, 10, 5)), Is.EqualTo("send"));
            r.VisitCheckSentAt = Ist(2026, 12, 3, 10, 5);
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 3, 17)), Is.Null);
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 3, 18, 5)), Is.EqualTo("retry"));
            r.VisitCheckRetriedAt = Ist(2026, 12, 3, 18, 5);
            Assert.That(UnclaimedRules.VisitCheckDue(r, Ist(2026, 12, 4, 10)), Is.Null);
            Assert.That(UnclaimedRules.VisitCheckNeedsStaff(r, Ist(2026, 12, 4, 10)), Is.True);

            var old = ConfirmedFor(new DateTime(2026, 11, 20), null, Ist(2026, 11, 19, 11));
            Assert.That(UnclaimedRules.VisitCheckDue(old, Ist(2026, 12, 3, 11)), Is.EqualTo("staff"));
        }

        [Test]
        public void Answers_set_status_and_free_follow_up()
        {
            var now = Ist(2026, 12, 3, 10, 10);
            var r = ConfirmedFor(new DateTime(2026, 12, 2), null, Ist(2026, 12, 1, 11));
            Assert.That(UnclaimedRules.ApplyVisitAnswer(r, UnclaimedRules.Went, 7, now), Is.EqualTo(UnclaimedRules.Visited));
            Assert.That(r.FollowUpDueOn, Is.EqualTo(new DateTime(2026, 12, 9)));
            Assert.That(UnclaimedRules.ApplyVisitAnswer(r, UnclaimedRules.DidNotGo, 7, now), Is.Null);

            var missed = ConfirmedFor(new DateTime(2026, 12, 2), null, Ist(2026, 12, 1, 11));
            Assert.That(UnclaimedRules.ApplyVisitAnswer(missed, UnclaimedRules.DidNotGo, 7, now), Is.EqualTo(UnclaimedRules.NoShow));
            Assert.That(missed.FollowUpDueOn, Is.Null);

            // Not before the visit day.
            var early = ConfirmedFor(new DateTime(2026, 12, 5), null, Ist(2026, 12, 1, 11));
            Assert.That(UnclaimedRules.ApplyVisitAnswer(early, UnclaimedRules.Went, 7, now), Is.Null);

            Assert.That(UnclaimedRules.ApplyFeedback(r, UnclaimedRules.NotGood, null, now), Is.True);
            Assert.That(UnclaimedRules.FeedbackNeedsStaff(r), Is.True);
            Assert.That(UnclaimedRules.ApplyFeedback(r, "great", "soon", now), Is.False);
        }

        [Test]
        public void Free_follow_up_reminder_two_days_before_it_ends()
        {
            var r = new AppointmentRequest { Status = UnclaimedRules.Visited, FollowUpDueOn = new DateTime(2026, 12, 11) };
            Assert.That(UnclaimedRules.FollowUpReminderDue(r, Ist(2026, 12, 8, 11)), Is.Null);
            Assert.That(UnclaimedRules.FollowUpReminderDue(r, Ist(2026, 12, 9, 9)), Is.Null);
            Assert.That(UnclaimedRules.FollowUpReminderDue(r, Ist(2026, 12, 9, 10, 30)), Is.EqualTo("send"));
            Assert.That(UnclaimedRules.FollowUpReminderDue(r, Ist(2026, 12, 12, 11)), Is.EqualTo("skip"));
        }

        [Test]
        public void Monthly_summary_once_a_month_to_clinics_that_can_be_messaged()
        {
            var c = OptedIn();
            Assert.That(UnclaimedRules.MonthlySummaryDue(c, Ist(2026, 12, 1, 9)), Is.False);
            Assert.That(UnclaimedRules.MonthlySummaryDue(c, Ist(2026, 12, 1, 10, 5)), Is.True);
            c.MonthlySummarySentAt = Ist(2026, 12, 1, 10, 5);
            Assert.That(UnclaimedRules.MonthlySummaryDue(c, Ist(2026, 12, 15, 11)), Is.False);
            Assert.That(UnclaimedRules.MonthlySummaryDue(c, Ist(2027, 1, 1, 10, 5)), Is.True);
            c.WhatsAppOptedOutAt = DateTime.UtcNow;
            Assert.That(UnclaimedRules.MonthlySummaryDue(c, Ist(2027, 1, 1, 10, 5)), Is.False);
            Assert.That(UnclaimedRules.SummaryMonth(Ist(2027, 1, 1, 10, 5)), Is.EqualTo(new DateTime(2026, 12, 1)));
        }

        [Test]
        public void Patient_links_are_signed()
        {
            var id = Guid.NewGuid();
            var token = UnclaimedRules.PatientToken(id, "secret-one");
            Assert.That(UnclaimedRules.ReadPatientToken(token, "secret-one"), Is.EqualTo(id));
            Assert.That(UnclaimedRules.ReadPatientToken(token, "secret-two"), Is.Null);
            var other = UnclaimedRules.PatientToken(Guid.NewGuid(), "secret-one");
            Assert.That(UnclaimedRules.ReadPatientToken(other.Split('.')[0] + "." + token.Split('.')[1], "secret-one"), Is.Null);
            Assert.That(UnclaimedRules.ReadPatientToken("garbage", "secret-one"), Is.Null);
            Assert.That(UnclaimedRules.ReadPatientToken(token, ""), Is.Null);

            var (clinicToken, hash) = UnclaimedRules.NewClinicToken();
            Assert.That(UnclaimedRules.HashToken(clinicToken), Is.EqualTo(hash));
            Assert.That(hash.Length, Is.EqualTo(64));
        }

        [Test]
        public void Mobiles_are_cleaned_and_masked()
        {
            Assert.That(UnclaimedRules.CleanMobile("+91 98765 43210"), Is.EqualTo("9876543210"));
            Assert.That(UnclaimedRules.CleanMobile("12345"), Is.Null);
            Assert.That(UnclaimedRules.CleanMobile("0123456789"), Is.Null);
            Assert.That(UnclaimedRules.CleanMobile("09876543210"), Is.EqualTo("9876543210"));
            Assert.That(UnclaimedRules.CleanMobile("06454-222333"), Is.Null);
            Assert.That(UnclaimedRules.MaskMobile("9876543210"), Is.EqualTo("98XXXXXX10"));
            Assert.That(UnclaimedRules.MaskMobile(null), Is.EqualTo("XXXXXXXXXX"));
        }

        [Test]
        public void Review_flag_and_sales_thresholds()
        {
            Assert.That(UnclaimedRules.ReviewFlag(2, 2), Is.Null);
            Assert.That(UnclaimedRules.ReviewFlag(3, 0), Is.Not.Null);
            Assert.That(UnclaimedRules.ReviewFlag(0, 3), Is.Not.Null);
            Assert.That(UnclaimedRules.ReadyForSales(4), Is.False);
            Assert.That(UnclaimedRules.ReadyForSales(5), Is.True);
        }

        [Test]
        public void Help_call_due_times()
        {
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.HelpCallDueAt("within_hour", Ist(2026, 12, 1, 11))), Is.EqualTo(new DateTime(2026, 12, 1, 12, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.HelpCallDueAt("within_hour", Ist(2026, 12, 1, 21))), Is.EqualTo(new DateTime(2026, 12, 2, 10, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.HelpCallDueAt("evening", Ist(2026, 12, 1, 11))), Is.EqualTo(new DateTime(2026, 12, 1, 19, 0, 0)));
            Assert.That(UnclaimedRules.ToIst(UnclaimedRules.HelpCallDueAt("tomorrow", Ist(2026, 12, 1, 11))), Is.EqualTo(new DateTime(2026, 12, 2, 13, 0, 0)));
        }

        [Test]
        public void Slug_matches_doctor_dekho()
        {
            var id = Guid.Parse("3f2b6c1e-0000-4000-8000-000000000001");
            Assert.That(UnclaimedRules.Slug("Dr. S. Rahman", "Urologist", "Purnea", id), Is.EqualTo("dr-s-rahman-urologist-purnea--" + id));
        }

        [Test]
        public void Import_days_are_understood()
        {
            Assert.That(UnclaimedAdminService.ParseDays("Mon-Sat"), Has.Count.EqualTo(6));
            Assert.That(UnclaimedAdminService.ParseDays("Mon, Wed, Fri"), Is.EqualTo(new List<string> { "Mon", "Wed", "Fri" }));
            Assert.That(UnclaimedAdminService.ParseDays("Fri-Mon"), Is.EqualTo(new List<string> { "Fri", "Sat", "Sun", "Mon" }));
            Assert.That(UnclaimedAdminService.ParseDays("Daily"), Has.Count.EqualTo(7));
            Assert.That(UnclaimedAdminService.ParseDays("sometimes"), Is.Empty);
        }

        [Test]
        public void Contact_numbers_are_checked_and_kept_tidy()
        {
            Assert.That(UnclaimedRules.ContactPhones(null, "the doctor's"), Is.EqualTo(((string?)null, (string?)null)));
            Assert.That(UnclaimedRules.ContactPhones(new[] { " ", "" }, "the doctor's").Stored, Is.Null);
            Assert.That(UnclaimedRules.ContactPhones(new[] { "+91  98765 43210", "06454-222333", "(0612) 2233445" }, "the doctor's").Stored,
                Is.EqualTo("+91 98765 43210; 06454-222333; (0612) 2233445"));
            Assert.That(UnclaimedRules.ContactPhones(new[] { "98765 43210", "9876543210" }, "the doctor's").Stored, Is.EqualTo("98765 43210"));
            Assert.That(UnclaimedRules.ContactPhones(new[] { "1", "2" }.Select(x => x + "23456789"), "the clinic's").Problem, Is.Null);
            Assert.That(UnclaimedRules.ContactPhones(new[] { "12345" }, "the clinic's").Problem, Is.EqualTo("Check the clinic's number \"12345\"."));
            Assert.That(UnclaimedRules.ContactPhones(new[] { "98765 4321O" }, "the doctor's").Problem, Does.StartWith("Check"));
            Assert.That(UnclaimedRules.ContactPhones(new[] { "9100000001", "9100000002", "9100000003", "9100000004" }, "the doctor's").Problem,
                Is.EqualTo("Keep up to 3 of the doctor's numbers."));
            Assert.That(UnclaimedRules.SplitPhones("98765 43210; 06454-222333"), Is.EqualTo(new List<string> { "98765 43210", "06454-222333" }));
            Assert.That(UnclaimedRules.SplitPhones(null), Is.Empty);
        }

        [Test]
        public void Import_specialty_spellings_are_matched_loosely()
        {
            MedicalSpeciality S(string name, string? facing, string? category) =>
                new() { SpecialityId = Guid.NewGuid(), Name = name, PatientFacingName = facing, PatientFacingCategory = category, QualificationTypeCode = "PG" };
            var derm = S("Dermatology, Venereology and Leprosy", "Dermatologist / Skin Doctor", "Dermatologist (Skin)");
            var ortho = S("Orthopaedics", "Orthopaedic Surgeon / Bone Doctor", "Orthopaedic Surgeon (Bone)");
            var paedOrtho = S("Paediatric Orthopaedics", "Paediatric Orthopaedic Surgeon", "Orthopaedic Surgeon (Bone)");
            var gyn = S("Obstetrics and Gynecology", "Gynaecologist / Obstetrician", "Gynaecologist");
            var eye = S("Ophthalmology", "Eye Specialist / Ophthalmologist", "Ophthalmologist (Eye)");
            var anatomy = S("Anatomy", null, null);
            var hand = S("Hand Surgery", "Hand Surgeon", "Orthopaedic Surgeon (Bone)");
            var gynOnc = S("Gynecological Oncology", "Gynaecologic Oncologist", null);
            var gm = S("General Medicine", "General Physician / Internist", "General Physician");
            var fm = S("Family Medicine", "Family Physician / General Physician", "General Physician");
            var gs = S("General Surgery", "General Surgeon", "General Surgeon");
            var gastro = S("Medical Gastroenterology", "Gastroenterologist", "Gastroenterologist");
            var all = new List<MedicalSpeciality> { anatomy, hand, gynOnc, paedOrtho, fm, derm, ortho, gyn, eye, gm, gs, gastro };
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Dermatologist"), Is.EqualTo(derm));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "skin"), Is.EqualTo(derm));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Orthopaedic"), Is.EqualTo(ortho));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Orthopedic surgeon"), Is.EqualTo(ortho));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Gynae"), Is.EqualTo(gyn));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Gynecologist"), Is.EqualTo(gyn));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Eye"), Is.EqualTo(eye));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "anatomy"), Is.EqualTo(anatomy));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Orthopaedic Surgeon"), Is.EqualTo(ortho));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Bone"), Is.EqualTo(ortho));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Hand surgeon"), Is.EqualTo(hand));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "General Physician"), Is.EqualTo(gm));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Physician"), Is.EqualTo(gm));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Family physician"), Is.EqualTo(fm));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Gastro"), Is.EqualTo(gastro));
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Surgeon"), Is.Null);
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, "Astrology"), Is.Null);
            Assert.That(UnclaimedAdminService.MatchSpecialty(all, ""), Is.Null);
        }

        [Test]
        public void Import_file_headers_and_times_are_read_loosely()
        {
            var csv = "Doctor,Speciality,Clinic,Town,OPD days,From,To,Fee,Other\n\"Dr. N. Alam\",Urologist,\"Heart Care Centre, Kishanganj\",Kishanganj,Mon-Sat,0.4166666667,14:00:00,400,x\n,,,,,,,,\n";
            using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv));
            var rows = UnclaimedImportFile.Read(stream, "doctors.csv");
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].Row, Is.EqualTo(2));
            Assert.That(rows[0].ClinicName, Is.EqualTo("Heart Care Centre, Kishanganj"));
            Assert.That(rows[0].From, Is.EqualTo("10:00"));
            Assert.That(rows[0].To, Is.EqualTo("14:00"));
            Assert.That(rows[0].Fee, Is.EqualTo(400m));
            Assert.That(UnclaimedImportFile.Time("10:00 AM"), Is.EqualTo("10:00"));
        }
    }
}
