using EasyHMSAPI.Application.Exceptions;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>What the caller sent along with a patient correction.</summary>
    public sealed class PatientChangeContext
    {
        public Guid HospitalId { get; init; }
        public Guid? CallerUserId { get; init; }
        public Guid? AppointmentId { get; init; }
        /// <summary>"appointment-edit", "patient-profile" or "public-update".</summary>
        public string Source { get; init; } = "appointment-edit";
        public string? Reason { get; init; }
        public bool IdentityDocumentSeen { get; init; }
        /// <summary>Public update has no signed-in staff: a major change there is always refused.</summary>
        public bool CallerIsPublic { get; init; }
    }

    /// <summary>Applies PatientDetailChangeRules to a saved patient and writes the change log row (appointment standardisation step 1).</summary>
    public static class PatientDetailChangeGuard
    {
        private static readonly string[] AdminRoles = { "admin", "admindoctor" };

        public static async Task<bool> IsAdminAtHospitalAsync(AppDbContext db, Guid? userId, Guid hospitalId, CancellationToken ct)
        {
            if (userId is null || userId == Guid.Empty) return false;
            if (!await db.HospitalUsers.AnyAsync(h => h.UserID == userId && h.HospitalID == hospitalId, ct)) return false;
            var roles = await db.UserRoles
                .Where(ur => ur.UserID == userId && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId))
                .Select(ur => ur.Role.RoleName)
                .ToListAsync(ct);
            return roles.Any(r => !string.IsNullOrWhiteSpace(r) && AdminRoles.Contains(r.Trim().ToLowerInvariant()));
        }

        /// <summary>
        /// Checks the proposed name, age, gender and mobile against the patient as saved. Throws PatientChangeException when
        /// a reason, an approval or the ABHA lock stops it; otherwise adds a PatientDetailChangeLog row (saved with the caller's own SaveChanges).
        /// Does not change the patient: the caller still applies the update.
        /// </summary>
        public static async Task CheckAndLogAsync(AppDbContext db, PatientRegistration patient, Patient incoming, PatientChangeContext c, DateTime nowUtc, CancellationToken ct)
        {
            // The age on a patient is only as old as its last correction: look for it in the log.
            DateTime? ageRecordedAt = patient.RegisteredAt;
            var lastAge = await db.PatientDetailChangeLogs
                .Where(l => l.HospitalId == patient.HospitalId && l.PatientId == patient.PatientId && l.NewAge != null)
                .OrderByDescending(l => l.ChangedAt)
                .FirstOrDefaultAsync(ct);
            if (lastAge is not null && lastAge.NewAge == patient.Age) ageRecordedAt = lastAge.ChangedAt;

            var e = PatientDetailChangeRules.Evaluate(
                patient.FullName, patient.Age, patient.AgeUnit, patient.Sex, patient.Mobile, ageRecordedAt,
                incoming.FullName, incoming.Age, incoming.AgeUnit, incoming.Sex, incoming.Mobile, nowUtc);

            if (!e.AnyLoggedChange) return;

            var visits = await db.Appointments.CountAsync(a => a.HospitalId == patient.HospitalId && a.PatientId == patient.PatientId, ct);
            PatientChangeException Make(string code, string message) => new(code, message)
            {
                PatientId = patient.PatientId ?? string.Empty,
                MajorFields = e.MajorFields,
                OldName = patient.FullName, NewName = incoming.FullName,
                OldAge = patient.Age is null ? null : $"{patient.Age} {patient.AgeUnit}",
                NewAge = incoming.Age is null ? null : $"{incoming.Age} {incoming.AgeUnit ?? patient.AgeUnit}",
                OldSex = patient.Sex, NewSex = incoming.Sex,
                VisitCount = visits,
            };

            // A patient whose details come from the ABHA: name, age and gender are the ABHA's, not ours to retype.
            if (!string.IsNullOrWhiteSpace(patient.AbhaId) && (e.NameChanged || e.GenderChanged || e.AgeChanged))
                throw Make("ABHA_LOCKED", "This patient's name, age and gender come from their ABHA, so they cannot be changed here. If this is the wrong patient, please cancel the visit and book it again for the right person.");

            var severity = "minor";
            Guid? approvedBy = null;
            var reason = string.IsNullOrWhiteSpace(c.Reason) ? null : c.Reason.Trim();
            if (reason is { Length: > 500 }) reason = reason[..500];

            if (e.MajorCount == 1)
            {
                if (c.CallerIsPublic)
                    throw Make("APPROVAL_REQUIRED", "This change needs a member of the clinic's staff. Please contact the clinic and they will be glad to help.");
                if (reason is null || reason.Length < 5)
                    throw Make("REASON_REQUIRED", $"Please give a reason for changing the patient's {e.MajorFields[0]}.");
                severity = "major";
            }
            else if (e.MajorCount >= 2)
            {
                var admin = !c.CallerIsPublic && await IsAdminAtHospitalAsync(db, c.CallerUserId, patient.HospitalId, ct);
                if (!admin)
                    throw Make("APPROVAL_REQUIRED", "More than one of the name, gender and age has changed, so this may be a different person. An admin needs to approve this after seeing an identity document. If it is the wrong patient, please cancel the visit and book it again.");
                if (reason is null || reason.Length < 5 || !c.IdentityDocumentSeen)
                    throw Make("APPROVAL_DETAILS_REQUIRED", "To approve this change, please give the reason and confirm that you have seen an identity document.");
                severity = "approved";
                approvedBy = c.CallerUserId;
            }

            db.PatientDetailChangeLogs.Add(new PatientDetailChangeLog
            {
                HospitalId = patient.HospitalId,
                PatientId = patient.PatientId ?? string.Empty,
                AppointmentId = c.AppointmentId,
                Source = c.Source,
                OldName = Cut(patient.FullName, 200), NewName = Cut(incoming.FullName, 200),
                OldAge = patient.Age, OldAgeUnit = patient.AgeUnit,
                NewAge = incoming.Age, NewAgeUnit = incoming.AgeUnit ?? patient.AgeUnit,
                OldSex = patient.Sex, NewSex = incoming.Sex,
                OldMobile = Cut(patient.Mobile, 20), NewMobile = Cut(incoming.Mobile, 20),
                Severity = severity,
                MajorChangeCount = e.MajorCount,
                Reason = reason,
                ApprovedBy = approvedBy,
                IdentityDocumentSeen = c.IdentityDocumentSeen,
                ChangedBy = c.CallerUserId,
                ChangedAt = nowUtc,
            });
        }

        private static string? Cut(string? s, int max) => s is null ? null : (s.Length <= max ? s : s[..max]);
    }
}
