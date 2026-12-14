using System;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Constants;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.ServiceTests
{
    [TestFixture]
    public class AppointmentMoveRulesTests
    {
        [TestCase("VITALS_REQUIRED", true)]
        [TestCase("READY", true)]
        [TestCase("FUTURE", true)]
        [TestCase("PRE_APPOINTMENT", true)]
        [TestCase(null, true)]
        [TestCase("UNDER_CONSULT", false)]
        [TestCase("LAB_REQUIRED", false)]
        [TestCase("AWAITING_RECONSULT", false)]
        [TestCase("COMPLETED", false)]
        [TestCase("CANCELLED", false)]
        public void StatusAllowsMove_FollowsDecisionD03(string? status, bool allowed)
            => Assert.That(AppointmentMoveRules.StatusAllowsMove(status), Is.EqualTo(allowed));

        [Test]
        public void BlockedMessage_IsPoliteAndSaysWhatToDo()
        {
            Assert.That(AppointmentMoveRules.BlockedMessage(AppConstants.AppointmentStatus_UnderConsult), Does.Contain("Please"));
            Assert.That(AppointmentMoveRules.BlockedMessage(AppConstants.AppointmentStatus_Cancelled), Does.Contain("book a new visit"));
            Assert.That(AppointmentMoveRules.BlockedMessage(AppConstants.AppointmentStatus_Completed), Does.Contain("completed"));
        }

        [Test]
        public void IstNow_IsFiveAndAHalfHoursAheadOfUtc()
            => Assert.That(AppointmentMoveRules.IstNow(new DateTime(2026, 12, 14, 18, 30, 0)), Is.EqualTo(new DateTime(2026, 12, 15, 0, 0, 0)));

        [Test]
        public void SameMinute_IgnoresSeconds_ButNotTheMinuteOrTheDay()
        {
            Assert.That(AppointmentMoveRules.SameMinute(new DateTime(2026, 12, 14, 9, 0, 0), new DateTime(2026, 12, 14, 9, 0, 40)), Is.True);
            Assert.That(AppointmentMoveRules.SameMinute(new DateTime(2026, 12, 14, 9, 0, 0), new DateTime(2026, 12, 14, 9, 1, 0)), Is.False);
            Assert.That(AppointmentMoveRules.SameMinute(new DateTime(2026, 12, 14, 9, 0, 0), new DateTime(2026, 12, 15, 9, 0, 0)), Is.False);
        }

        [Test]
        public void HasEnded_ASlotRunningRightNowCanStillBeUsed_AnEndedOneCannot()
        {
            var now = new DateTime(2026, 12, 14, 10, 5, 0);
            Assert.That(AppointmentMoveRules.HasEnded(new DateTime(2026, 12, 14, 10, 0, 0), 10, now), Is.False); // 10:00 to 10:10, running
            Assert.That(AppointmentMoveRules.HasEnded(new DateTime(2026, 12, 14, 9, 50, 0), 10, now), Is.True);  // ended at 10:00
            Assert.That(AppointmentMoveRules.HasEnded(new DateTime(2026, 12, 14, 10, 30, 0), 10, now), Is.False);
            Assert.That(AppointmentMoveRules.HasEnded(new DateTime(2026, 12, 13, 23, 0, 0), 0, now), Is.True);   // yesterday, default 15 minutes
        }

        [TestCase("New", "Old/No-Fee", "FEE_BECAME_FREE")]
        [TestCase("Old/Fee", "Old/No-Fee", "FEE_BECAME_FREE")]
        [TestCase("Old/No-Fee", "Old/Fee", "FEE_NOW_APPLIES")]
        [TestCase("Old/No-Fee", "New", "FEE_NOW_APPLIES")]
        public void FeeTypeChangeWarning_FeeToFreeAndFreeToFee_GiveANote(string before, string after, string code)
            => Assert.That(AppointmentMoveRules.FeeTypeChangeWarning(before, after)!.Code, Is.EqualTo(code));

        [TestCase("New", "Old/Fee")]
        [TestCase("Old/Fee", "New")]
        [TestCase("Old/No-Fee", "Old/No-Fee")]
        [TestCase("Old/Fee", "Old/Fee")]
        [TestCase(null, "Old/Fee")]
        [TestCase("Old/Fee", null)]
        public void FeeTypeChangeWarning_NoChangeOfKind_GivesNoNote(string? before, string? after)
            => Assert.That(AppointmentMoveRules.FeeTypeChangeWarning(before, after), Is.Null);

        [Test]
        public void FeeTypeChangeMessages_AreInPlainEnglish_AndNameTheNextStep()
        {
            Assert.That(AppointmentMoveRules.FeeBecameFreeMessage, Does.Contain("cancel this visit and book again"));
            Assert.That(AppointmentMoveRules.FeeNowAppliesMessage, Does.Contain("Bill button"));
        }

        [Test]
        public void DoctorOffMessage_NamesTheDay()
            => Assert.That(AppointmentMoveRules.DoctorOffMessage(new DateTime(2026, 12, 15)), Does.Contain("15 Dec 2026"));
    }
}
