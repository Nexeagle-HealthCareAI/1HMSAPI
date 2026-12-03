using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Data.Constants;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests
{
    [TestFixture]
    public class ClinicalAnalyticsHandlerTests
    {
        private static readonly DateTime Now = new(2026, 12, 2, 14, 0, 0);
        private Guid _hospital;

        private Admission Admit(AppDbContext db, string patientId, DateTime at, string status = "ADMITTED", DateTime? discharged = null)
        {
            var a = new Admission { AdmissionId = Guid.NewGuid(), HospitalId = _hospital, PatientId = patientId, AdmissionNo = patientId + at.Ticks, AdmittedAt = at, StatusCode = status, DischargedAt = discharged, AdmissionType = "EMERGENCY" };
            db.Admission.Add(a);
            return a;
        }

        private void Score(AppDbContext db, Admission a, DateTime at, int rr, decimal spo2, bool o2, int hr)
        {
            db.EarlyWarningScore.Add(new EarlyWarningScore
            {
                ScoreId = Guid.NewGuid(), HospitalId = _hospital, AdmissionId = a.AdmissionId, PatientId = a.PatientId,
                RespiratoryRate = rr, Spo2 = spo2, SupplementalOxygen = o2, SystolicBp = 124, Pulse = hr, ConsciousnessLevel = "ALERT", TemperatureC = 37m,
                RiskBand = "LOW", ScoredBy = "Nurse", ScoredAt = at, CreatedAt = at,
            });
        }

        [Test]
        public async Task Board_ranks_the_deteriorating_patient_first_and_the_track_record_counts_a_warned_event()
        {
            _hospital = Guid.NewGuid();
            using var db = InMemoryDbContextFactory.CreateContext();
            db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "P1", FullName = "Ramesh Yadav", Sex = "Male", Age = 68 });
            db.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "P2", FullName = "Farzana Begum", Sex = "Female", Age = 38 });

            var sick = Admit(db, "P1", Now.AddDays(-3));
            Score(db, sick, Now.AddHours(-12), 18, 97, false, 84);
            Score(db, sick, Now.AddHours(-1), 26, 91, true, 104);
            var well = Admit(db, "P2", Now.AddDays(-2));
            Score(db, well, Now.AddHours(-2), 16, 98, false, 78);

            // A past stay: warned (NEWS2 8) six hours before a rapid-response call.
            var past = Admit(db, "P3", Now.AddDays(-20), IpdConstants.AdmissionStatus.Discharged, Now.AddDays(-15));
            Score(db, past, Now.AddDays(-18).AddHours(-6), 25, 91, true, 98);
            db.RapidResponseActivation.Add(new RapidResponseActivation { ActivationId = Guid.NewGuid(), HospitalId = _hospital, AdmissionId = past.AdmissionId, TriggerReason = "NEWS2 8", CalledBy = "Nurse", CalledAt = Now.AddDays(-18), CreatedAt = Now, UpdatedAt = Now });
            await db.SaveChangesAsync();

            var board = await new GetClinicalBoardHandler(db).Handle(new GetClinicalBoardRequestModel { HospitalId = _hospital, AsOf = Now }, CancellationToken.None);
            Assert.That(board.Success, Is.True, board.Message);
            var rows = board.Data!.Worklist;
            Assert.That(rows.Select(r => r.PatientName), Is.EqualTo(new[] { "Ramesh Yadav", "Farzana Begum" }));
            Assert.That(rows[0].Band, Is.EqualTo("High"));
            Assert.That(rows[0].ChancePercent, Is.Null, "too little history to quote a percentage");
            Assert.That(rows[0].TopDrivers, Has.Count.EqualTo(3));
            Assert.That(board.Data.Attention.Single(a => a.Key == "worse").AdmissionIds, Is.EqualTo(new[] { sick.AdmissionId }));
            Assert.That(board.Data.Outcomes.Single(o => o.Key == "rrt").Value, Is.EqualTo(1));

            var record = await new GetClinicalTrackRecordHandler(db).Handle(new GetClinicalTrackRecordRequestModel { HospitalId = _hospital, Days = 90, AsOf = Now }, CancellationToken.None);
            Assert.That(record.Success, Is.True, record.Message);
            var det = record.Data.Single(m => m.Key == "deterioration");
            Assert.That(det.Kpis[0].Value, Is.EqualTo("1 of 1"));
            Assert.That(det.Kpis[1].Value, Is.EqualTo("6 h"));
            Assert.That(det.Misses, Is.Empty);
            Assert.That(det.Summary.Trust, Is.EqualTo("Learning"), "one event is not a track record");

            var explain = await new GetPatientRiskExplanationHandler(db).Handle(new GetPatientRiskExplanationRequestModel { HospitalId = _hospital, AdmissionId = sick.AdmissionId, AsOf = Now }, CancellationToken.None);
            Assert.That(explain.Success, Is.True, explain.Message);
            Assert.That(explain.Data!.Points.Sum(p => p.Points), Is.EqualTo(explain.Data.Patient.Score));
            Assert.That(explain.Data.DataUsed.Select(d => d.Item), Does.Contain("Breathing rate"));
            Assert.That(explain.Data.OverStay, Has.Count.EqualTo(2));

            var save = await new SaveClinicalPredictionFeedbackHandler(db).Handle(new SaveClinicalPredictionFeedbackRequestModel { HospitalId = _hospital, AdmissionId = sick.AdmissionId, Response = "disagree", Reason = "COPD baseline", Score = 16, Band = "High" }, CancellationToken.None);
            Assert.That(save.Success, Is.True, save.Message);
            var bad = await new SaveClinicalPredictionFeedbackHandler(db).Handle(new SaveClinicalPredictionFeedbackRequestModel { HospitalId = _hospital, AdmissionId = sick.AdmissionId, Response = "maybe" }, CancellationToken.None);
            Assert.That(bad.Success, Is.False);
            var again = await new GetPatientRiskExplanationHandler(db).Handle(new GetPatientRiskExplanationRequestModel { HospitalId = _hospital, AdmissionId = sick.AdmissionId, AsOf = Now }, CancellationToken.None);
            Assert.That(again.Data!.Feedback.Disagree, Is.EqualTo(1));
            Assert.That(again.Data.Feedback.RecentReasons, Is.EqualTo(new[] { "COPD baseline" }));
        }
    }
}
