using System.Security.Cryptography;
using System.Text;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>Settings for unclaimed doctors ("Unclaimed" in appsettings).</summary>
    public sealed class UnclaimedOptions
    {
        /// <summary>Signs the patient answer links. Unclaimed:LinkSecret; when not set, derived from Jwt:SecretKey for this purpose only.</summary>
        public string LinkSecret { get; init; } = "";
        /// <summary>Decision 2: while true, a profile is published only with the clinic's consent recorded.</summary>
        public bool ConsentRequired { get; init; } = true;

        public static UnclaimedOptions From(IConfiguration config)
        {
            static bool Set(string? v) => !string.IsNullOrWhiteSpace(v) && !v.StartsWith("<set-via", StringComparison.Ordinal);
            var secret = config["Unclaimed:LinkSecret"];
            if (!Set(secret))
            {
                var jwt = config["Jwt:SecretKey"];
                secret = Set(jwt) ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("unclaimed-links:" + jwt))) : "";
            }
            return new UnclaimedOptions
            {
                LinkSecret = secret!,
                ConsentRequired = !bool.TryParse(config["Unclaimed:ConsentRequired"], out var c) || c,
            };
        }
    }

    /// <summary>Reads and small writes shared by the Doctor Dekho side, the CMS side and the background job.</summary>
    public static class UnclaimedData
    {
        public static async Task<Dictionary<Guid, (string Name, string? Category)>> SpecialtiesAsync(AppDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
        {
            var list = ids.Distinct().ToList();
            return await db.MedicalSpecialities.AsNoTracking().Where(s => list.Contains(s.SpecialityId))
                .ToDictionaryAsync(s => s.SpecialityId, s => (s.PatientFacingName ?? s.Name, s.PatientFacingCategory), ct);
        }

        public static ClinicPublic ToPublic(UnclaimedClinic c) => new()
        {
            ClinicId = c.ClinicId, Name = c.Name, Kind = c.Kind, Address = c.Address, Landmark = c.Landmark, City = c.City, State = c.State,
            Latitude = c.Latitude, Longitude = c.Longitude, ReceptionPhone = c.ReceptionPhone, Has24x7Emergency = c.Has24x7Emergency,
            HasAmbulance = c.HasAmbulance, HasLab = c.HasLab, HasXray = c.HasXray, HasPharmacy = c.HasPharmacy, PmjayEmpanelled = c.PmjayEmpanelled,
        };

        /// <summary>Profiles with their chambers and clinics, in the given order.</summary>
        public static async Task<List<UnclaimedDoctorPublic>> ToPublicAsync(AppDbContext db, IReadOnlyList<UnclaimedDoctor> doctors, CancellationToken ct)
        {
            var ids = doctors.Select(d => d.DoctorId).ToList();
            var chambers = await db.UnclaimedChambers.AsNoTracking().Where(c => ids.Contains(c.DoctorId)).ToListAsync(ct);
            var clinicIds = chambers.Select(c => c.ClinicId).Distinct().ToList();
            var clinics = await db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).ToDictionaryAsync(c => c.ClinicId, ct);
            var specs = await SpecialtiesAsync(db, doctors.Select(d => d.SpecialityId), ct);
            return doctors.Select(d =>
            {
                var mine = chambers.Where(c => c.DoctorId == d.DoctorId && clinics.ContainsKey(c.ClinicId))
                    .OrderByDescending(c => c.IsPrimary).ThenBy(c => c.CreatedAt).ToList();
                specs.TryGetValue(d.SpecialityId, out var s);
                return new UnclaimedDoctorPublic
                {
                    Id = d.DoctorId, Name = d.FullName, Slug = d.Slug, Gender = d.Gender, PhotoUrl = d.PhotoUrl, Specialty = s.Name,
                    SpecialtyCategory = s.Category, FocusAreas = d.FocusAreas, Qualifications = d.Qualifications, ExperienceYears = d.ExperienceYears,
                    Languages = d.Languages, RegistrationChecked = d.RegistrationVerifiedAt != null, OwnerVerified = d.OwnerVerifiedAt != null, LastVerifiedAt = d.LastVerifiedAt,
                    AcceptsRequests = mine.Any(c => clinics[c.ClinicId].AcceptsRequests && clinics[c.ClinicId].Status == "active"),
                    Chambers = mine.Select(c => new ChamberPublic
                    {
                        ChamberId = c.ChamberId, IsPrimary = c.IsPrimary, Days = UnclaimedRules.ScheduleDays(c.ScheduleJson),
                        TokenStartTime = c.TokenStartTime, WalkInMode = c.WalkInMode, Fee = c.Fee, FreeFollowUpDays = c.FreeFollowUpDays,
                        Clinic = ToPublic(clinics[c.ClinicId]),
                    }).ToList(),
                };
            }).ToList();
        }

        /// <summary>Up to <paramref name="take"/> partner doctors of the same patient-facing specialty in the same town (listed, not
        /// delisted, at a listed hospital). Featured ones first.</summary>
        public static async Task<List<PartnerAlternative>> PartnersAsync(AppDbContext db, string? category, string? city, int take, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(city)) return new();
            var specIds = await db.MedicalSpecialities.AsNoTracking().Where(s => s.PatientFacingCategory == category).Select(s => s.SpecialityId).ToListAsync(ct);
            var hospitals = await db.Hospitals.AsNoTracking()
                .Where(h => h.City == city && h.IsPubliclyListed && h.IsActive && !h.IsArchived)
                .Select(h => new { h.HospitalID, h.Name, h.City }).ToListAsync(ct);
            var hospitalIds = hospitals.Select(h => h.HospitalID).ToList();
            var doctors = await db.Doctors.AsNoTracking()
                .Where(d => d.IsPubliclyListed && !d.IsDelistedByAdmin && d.HospitalId != null && hospitalIds.Contains(d.HospitalId.Value)
                    && d.PrimaryMedicalSpecialityId != null && specIds.Contains(d.PrimaryMedicalSpecialityId.Value))
                .OrderByDescending(d => d.IsFeatured)
                .Select(d => new
                {
                    d.DoctorID, d.HospitalId, d.PrimaryMedicalSpecialityId,
                    Name = d.User.UserProfiles.Select(p => p.FullName).FirstOrDefault(),
                })
                .Take(take).ToListAsync(ct);
            var specs = await SpecialtiesAsync(db, doctors.Select(d => d.PrimaryMedicalSpecialityId!.Value), ct);
            return doctors.Select(d =>
            {
                var h = hospitals.First(x => x.HospitalID == d.HospitalId);
                return new PartnerAlternative
                {
                    DoctorId = d.DoctorID, Name = d.Name ?? "Doctor", Specialty = specs.TryGetValue(d.PrimaryMedicalSpecialityId!.Value, out var s) ? s.Name : null,
                    HospitalName = h.Name, City = h.City,
                };
            }).ToList();
        }

        public static void AddEvent(AppDbContext db, AppointmentRequest r, string actorType, string? actorId, string? status, string? note, string? message, DateTime nowUtc) =>
            db.AppointmentRequestEvents.Add(new AppointmentRequestEvent
            {
                EventId = Guid.NewGuid(), RequestId = r.RequestId, At = nowUtc, ActorType = actorType, ActorId = Cut(actorId, 100), Status = status,
                Note = Cut(note, 500), MessageSent = message,
            });

        public static void AddEvent(AppDbContext db, HelpCall c, string actorType, string? actorId, string? status, string? note, string? message, DateTime nowUtc) =>
            db.HelpCallEvents.Add(new HelpCallEvent
            {
                EventId = Guid.NewGuid(), CallId = c.CallId, At = nowUtc, ActorType = actorType, ActorId = Cut(actorId, 100), Status = status,
                Note = Cut(note, 500), MessageSent = message,
            });

        /// <summary>Moves a request to a new status if the rules allow it, stamps it and writes the event. False when not allowed.</summary>
        public static bool Move(AppDbContext db, AppointmentRequest r, string to, string actorType, string? actorId, string? note, DateTime nowUtc)
        {
            if (!UnclaimedRules.CanMove(r.Status, to)) return false;
            r.Status = to;
            r.UpdatedAt = nowUtc;
            if (!UnclaimedRules.IsOpen(to) && to != UnclaimedRules.Confirmed) r.ClosedAt ??= nowUtc;
            AddEvent(db, r, actorType, actorId, to, note, null, nowUtc);
            return true;
        }

        public static async Task<UnclaimedMessages.RequestContext> ContextAsync(AppDbContext db, AppointmentRequest r, string linkSecret, CancellationToken ct)
        {
            var chamber = await db.UnclaimedChambers.AsNoTracking().FirstOrDefaultAsync(c => c.ChamberId == r.ChamberId, ct);
            var clinic = chamber == null ? null : await db.UnclaimedClinics.AsNoTracking().FirstOrDefaultAsync(c => c.ClinicId == chamber.ClinicId, ct);
            var doctorName = await db.UnclaimedDoctors.AsNoTracking().Where(d => d.DoctorId == r.DoctorId).Select(d => d.FullName).FirstOrDefaultAsync(ct);
            return new UnclaimedMessages.RequestContext
            {
                Request = r, Chamber = chamber, Clinic = clinic, DoctorName = doctorName ?? "Doctor",
                PatientToken = string.IsNullOrEmpty(linkSecret) ? "" : UnclaimedRules.PatientToken(r.RequestId, linkSecret),
            };
        }

        /// <summary>Sends one patient message about a request and notes it in the history.</summary>
        public static async Task<bool> NotifyAsync(AppDbContext db, IWhatsAppMessagingService whatsApp, string kind, AppointmentRequest r, string linkSecret,
            DateTime nowUtc, CancellationToken ct)
        {
            // Nothing goes to a number the patient hasn't proved until the team has called them.
            if (!r.MobileVerified)
            {
                AddEvent(db, r, UnclaimedRules.ActorSystem, null, null, "Not sent on WhatsApp: the number isn't verified yet", kind, nowUtc);
                return false;
            }
            var context = await ContextAsync(db, r, linkSecret, ct);
            var sent = await UnclaimedMessages.SendAsync(whatsApp, kind, context);
            AddEvent(db, r, UnclaimedRules.ActorSystem, null, null, sent.Accepted ? null : "WhatsApp did not accept the message", kind, nowUtc);
            return sent.Accepted;
        }

        public static async Task<string> UniqueReferenceAsync(AppDbContext db, string prefix, CancellationToken ct)
        {
            for (var i = 0; i < 20; i++)
            {
                var r = UnclaimedRules.NewReference(prefix);
                var taken = prefix == "HC"
                    ? await db.HelpCalls.AnyAsync(x => x.Reference == r, ct)
                    : await db.AppointmentRequests.AnyAsync(x => x.Reference == r, ct);
                if (!taken) return r;
            }
            return prefix + "-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        }

        public static string? Cut(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = s.Trim();
            return t.Length <= max ? t : t[..max];
        }

        public static string CleanLanguage(string? lang) => VisitMessages.CleanLanguage(lang) ?? "hi";
    }
}
