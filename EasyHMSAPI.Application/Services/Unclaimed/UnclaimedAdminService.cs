using System.Text.Json;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>What the CMS calls (/internal/unclaimed, through NexeagleCMSAPI with the shared key). The actor is the CMS user who
    /// acted, written on every change. Patient mobiles are returned only when the CMS says the user may see them (requests.handle).</summary>
    public interface IUnclaimedAdminService
    {
        Task<List<SpecialtyOption>> SpecialtiesAsync(CancellationToken ct);
        Task<List<ClinicPublic>> ListClinicsAsync(string? city, string? search, CancellationToken ct);
        Task<UnclaimedClinic?> GetClinicAsync(Guid id, CancellationToken ct);
        Task<Result> SaveClinicAsync(ClinicWrite body, string actor, CancellationToken ct);

        Task<(List<DoctorRow> Rows, int Total)> ListDoctorsAsync(string? status, string? city, Guid? specialityId, bool recheck, bool flagged, string? search, int page, int pageSize, CancellationToken ct);
        Task<DoctorAdmin?> GetDoctorAsync(Guid id, CancellationToken ct);
        Task<Result> SaveDoctorAsync(Guid? id, DoctorWrite body, string actor, CancellationToken ct);
        Task<Result> PublishAsync(Guid id, string actor, CancellationToken ct);
        Task<Result> DelistAsync(Guid id, string? reason, string actor, CancellationToken ct);
        Task<Result> MarkVerifiedAsync(Guid id, string actor, CancellationToken ct);
        Task<Result> MarkRegistrationCheckedAsync(Guid id, string actor, CancellationToken ct);
        Task<Result> ClearFlagAsync(Guid id, string actor, CancellationToken ct);
        Task<Result> ClaimAsync(Guid id, Guid partnerDoctorId, string actor, CancellationToken ct);
        Task<Result> ImportAsync(List<ImportRow> rows, bool commit, string actor, CancellationToken ct);

        Task<List<RequestRow>> RequestQueueAsync(string? status, bool overdueOnly, string? assignedTo, bool showMobile, CancellationToken ct);
        Task<RequestDetail?> GetRequestAsync(Guid id, bool showMobile, CancellationToken ct);
        Task<Result> AssignRequestAsync(Guid id, string? to, string actor, CancellationToken ct);
        Task<Result> RequestOutcomeAsync(Guid id, OutcomeBody body, string actor, CancellationToken ct);

        Task<List<HelpCallRow>> HelpCallQueueAsync(string? status, string? assignedTo, bool showMobile, CancellationToken ct);
        Task<object?> GetHelpCallAsync(Guid id, bool showMobile, CancellationToken ct);
        Task<Result> AssignHelpCallAsync(Guid id, string? to, string actor, CancellationToken ct);
        Task<Result> HelpCallOutcomeAsync(Guid id, HelpCallOutcomeBody body, string actor, CancellationToken ct);

        Task<FollowUpCounts> FollowUpCountsAsync(CancellationToken ct);
        Task<List<FollowUpRow>> FollowUpsAsync(string view, bool showMobile, CancellationToken ct);
        Task<List<ClinicSalesRow>> SalesReadyAsync(CancellationToken ct);
        Task<Result> MarkFollowUpHandledAsync(Guid id, string? note, string actor, CancellationToken ct);
        Task<UnclaimedSummary> SummaryAsync(CancellationToken ct);
    }

    public class UnclaimedAdminService : IUnclaimedAdminService
    {
        private readonly AppDbContext _db;
        private readonly IWhatsAppMessagingService _whatsApp;
        private readonly UnclaimedPublicService _public;
        private readonly ILogger<UnclaimedAdminService> _logger;
        private readonly UnclaimedOptions _options;
        private readonly IDoctorDekhoRefresher? _refresher;
        /// <summary>The clock (tests set it).</summary>
        public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public UnclaimedAdminService(AppDbContext db, IWhatsAppMessagingService whatsApp, IConfiguration config, ILoggerFactory loggers, IDoctorDekhoRefresher? refresher = null)
        {
            _refresher = refresher;
            _db = db;
            _whatsApp = whatsApp;
            _logger = loggers.CreateLogger<UnclaimedAdminService>();
            _options = UnclaimedOptions.From(config);
            _public = new UnclaimedPublicService(db, whatsApp, config, loggers.CreateLogger<UnclaimedPublicService>());
            _public.Now = () => Now();
        }

        /// <summary>The specialties a profile can have, for the CMS picker and Quick add matching.</summary>
        public async Task<List<SpecialtyOption>> SpecialtiesAsync(CancellationToken ct) =>
            (await _db.MedicalSpecialities.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct))
                .Select(s => new SpecialtyOption(s.SpecialityId, s.Name, s.PatientFacingName, s.PatientFacingCategory))
                .OrderBy(s => s.Category ?? "~").ThenBy(s => s.PatientFacingName ?? s.Name).ToList();

        // ---- Clinics ----------------------------------------------------------------------------------------------------------

        public async Task<List<ClinicPublic>> ListClinicsAsync(string? city, string? search, CancellationToken ct)
        {
            var q = _db.UnclaimedClinics.AsNoTracking().Where(c => c.Status == "active");
            if (!string.IsNullOrWhiteSpace(city)) q = q.Where(c => c.City == city.Trim());
            if (!string.IsNullOrWhiteSpace(search)) q = q.Where(c => c.Name.Contains(search.Trim()));
            return (await q.OrderBy(c => c.City).ThenBy(c => c.Name).Take(200).ToListAsync(ct)).Select(UnclaimedData.ToPublic).ToList();
        }

        public Task<UnclaimedClinic?> GetClinicAsync(Guid id, CancellationToken ct) =>
            _db.UnclaimedClinics.AsNoTracking().FirstOrDefaultAsync(c => c.ClinicId == id, ct);

        public async Task<Result> SaveClinicAsync(ClinicWrite body, string actor, CancellationToken ct)
        {
            var (clinic, error) = await UpsertClinicAsync(body, actor, ct);
            if (clinic == null) return Result.Bad(error!);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { clinicId = clinic.ClinicId });
        }

        private async Task<(UnclaimedClinic? Clinic, string? Error)> UpsertClinicAsync(ClinicWrite b, string actor, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.City)) return (null, "Clinic name and town are needed.");
            var now = Now();
            UnclaimedClinic? c = null;
            if (b.ClinicId != null)
            {
                c = await _db.UnclaimedClinics.FirstOrDefaultAsync(x => x.ClinicId == b.ClinicId.Value, ct);
                if (c == null) return (null, "Clinic not found.");
            }
            if (c == null)
            {
                c = new UnclaimedClinic { ClinicId = Guid.NewGuid(), CreatedAt = now, CreatedBy = actor, Name = "", City = "" };
                _db.UnclaimedClinics.Add(c);
            }
            c.Name = UnclaimedData.Cut(b.Name, 200)!;
            c.Kind = b.Kind is "hospital" or "clinic" or "nursing_home" or "diagnostic_centre" ? b.Kind : "clinic";
            c.Address = UnclaimedData.Cut(b.Address, 400);
            c.Landmark = UnclaimedData.Cut(b.Landmark, 200);
            c.City = UnclaimedData.Cut(b.City, 100)!;
            c.State = UnclaimedData.Cut(b.State, 100);
            c.Pincode = UnclaimedData.Cut(b.Pincode, 10);
            c.Latitude = b.Latitude;
            c.Longitude = b.Longitude;
            c.ReceptionPhone = UnclaimedData.Cut(b.ReceptionPhone, 20);
            if (b.OtherPhones != null)
            {
                var (others, problem) = UnclaimedRules.ContactPhones(b.OtherPhones, "the clinic's");
                if (problem != null) return (null, problem);
                c.OtherPhones = others;
            }
            c.Website = UnclaimedData.Cut(b.Website, 300);
            c.Has24x7Emergency = b.Has24x7Emergency; c.HasAmbulance = b.HasAmbulance; c.HasLab = b.HasLab; c.HasXray = b.HasXray;
            c.HasPharmacy = b.HasPharmacy; c.PmjayEmpanelled = b.PmjayEmpanelled;
            c.NabhStatus = UnclaimedData.Cut(b.NabhStatus, 20);
            c.PaymentModes = UnclaimedData.Cut(b.PaymentModes, 200);
            c.AcceptsRequests = b.AcceptsRequests;
            c.RequestPhone = UnclaimedData.Cut(b.RequestPhone, 20);
            c.Source = ValidSource(b.Source) ?? c.Source;
            c.SourceNote = UnclaimedData.Cut(b.SourceNote, 500);
            c.EvidencePhotoUrl = UnclaimedData.Cut(b.EvidencePhotoUrl, 500) ?? c.EvidencePhotoUrl;
            var consent = b.ConsentStatus is "none" or "verbal_on_visit" or "written" ? b.ConsentStatus : c.ConsentStatus;
            if (consent != c.ConsentStatus) { c.ConsentStatus = consent; c.ConsentAt = consent == "none" ? null : now; c.ConsentBy = consent == "none" ? null : actor; }

            // Opt-in to WhatsApp request links: who, when and on which number. Turning it off again is an opt-out.
            var number = UnclaimedRules.CleanMobile(b.WhatsAppNumber);
            if (b.WhatsAppOptIn && number == null) return (null, "Give the clinic's WhatsApp number to turn on request links.");
            if (b.WhatsAppOptIn && (!c.WhatsAppOptIn || c.WhatsAppNumber != number || c.WhatsAppOptedOutAt != null))
            {
                c.WhatsAppOptIn = true; c.WhatsAppNumber = number; c.WhatsAppOptInAt = now; c.WhatsAppOptInBy = actor; c.WhatsAppOptedOutAt = null;
            }
            else if (!b.WhatsAppOptIn && c.WhatsAppOptIn)
            {
                c.WhatsAppOptIn = false; c.WhatsAppOptedOutAt = now;
            }
            if (b.Verified) { c.LastVerifiedAt = now; c.LastVerifiedBy = actor; }
            c.UpdatedAt = now;
            c.UpdatedBy = actor;
            return (c, null);
        }

        private static string? ValidSource(string? s) => s is "field_visit" or "clinic_website" or "signboard" or "visiting_list" or "other" ? s : null;

        // ---- Doctors ----------------------------------------------------------------------------------------------------------

        public async Task<(List<DoctorRow> Rows, int Total)> ListDoctorsAsync(string? status, string? city, Guid? specialityId, bool recheck, bool flagged,
            string? search, int page, int pageSize, CancellationToken ct)
        {
            var now = Now();
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var q = _db.UnclaimedDoctors.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where(d => d.Status == status);
            if (specialityId != null) q = q.Where(d => d.SpecialityId == specialityId.Value);
            if (flagged) q = q.Where(d => d.ReviewFlaggedAt != null);
            if (recheck)
            {
                var cutoff = now - UnclaimedRules.RecheckAfter;
                q = q.Where(d => d.Status == UnclaimedRules.DoctorPublished && (d.LastVerifiedAt == null || d.LastVerifiedAt < cutoff));
            }
            if (!string.IsNullOrWhiteSpace(search)) q = q.Where(d => d.FullName.Contains(search.Trim()));
            if (!string.IsNullOrWhiteSpace(city))
            {
                var clinicIds = await _db.UnclaimedClinics.AsNoTracking().Where(c => c.City == city.Trim()).Select(c => c.ClinicId).ToListAsync(ct);
                var ids = await _db.UnclaimedChambers.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).Select(c => c.DoctorId).Distinct().ToListAsync(ct);
                q = q.Where(d => ids.Contains(d.DoctorId));
            }
            var total = await q.CountAsync(ct);
            var doctors = await q.OrderByDescending(d => d.UpdatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
            var profiles = await UnclaimedData.ToPublicAsync(_db, doctors, ct);
            var doctorIds = doctors.Select(d => d.DoctorId).ToList();
            var since = now - UnclaimedRules.FlagWindow;
            var counts = await _db.AppointmentRequests.AsNoTracking().Where(r => doctorIds.Contains(r.DoctorId) && r.CreatedAt >= since)
                .GroupBy(r => r.DoctorId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
            var rows = doctors.Select((d, i) => new DoctorRow
            {
                Id = d.DoctorId, Name = d.FullName, Specialty = profiles[i].Specialty, City = profiles[i].Chambers.FirstOrDefault()?.Clinic.City,
                ClinicName = profiles[i].Chambers.FirstOrDefault()?.Clinic.Name, Status = d.Status, LastVerifiedAt = d.LastVerifiedAt,
                DueForRecheck = UnclaimedRules.DueForRecheck(d, now), Flagged = d.ReviewFlaggedAt != null, FlagReason = d.ReviewFlagReason, Requests30 = counts.GetValueOrDefault(d.DoctorId),
            }).ToList();
            return (rows, total);
        }

        public async Task<DoctorAdmin?> GetDoctorAsync(Guid id, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return null;
            var now = Now();
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.DoctorId == id).ToListAsync(ct);
            var since = now - UnclaimedRules.FlagWindow;
            var clinicIds = chambers.Select(c => c.ClinicId).Distinct().ToList();
            var clinicPhones = await _db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId) && c.OtherPhones != null)
                .Select(c => new { c.ClinicId, c.OtherPhones }).ToListAsync(ct);
            return new DoctorAdmin
            {
                Profile = (await UnclaimedData.ToPublicAsync(_db, new[] { d }, ct))[0], Status = d.Status, SpecialityId = d.SpecialityId,
                ContactPhones = UnclaimedRules.SplitPhones(d.ContactPhones),
                ClinicPhones = clinicPhones.Select(c => new ClinicPhones(c.ClinicId, UnclaimedRules.SplitPhones(c.OtherPhones))).ToList(),
                RegistrationNumber = d.RegistrationNumber, RegistrationCouncil = d.RegistrationCouncil, RegistrationYear = d.RegistrationYear,
                RegistrationVerifiedAt = d.RegistrationVerifiedAt, RegistrationVerifiedBy = d.RegistrationVerifiedBy, DelistReason = d.DelistReason,
                ReviewFlaggedAt = d.ReviewFlaggedAt, ReviewFlagReason = d.ReviewFlagReason, Source = d.Source, SourceNote = d.SourceNote,
                EvidencePhotoUrl = d.EvidencePhotoUrl, ConsentStatus = d.ConsentStatus, LastVerifiedBy = d.LastVerifiedBy, CreatedBy = d.CreatedBy,
                CreatedAt = d.CreatedAt, PublishedAt = d.PublishedAt, DueForRecheck = UnclaimedRules.DueForRecheck(d, now),
                PublishProblems = UnclaimedRules.PublishProblems(d, chambers, now, _options.ConsentRequired),
                Requests30 = await _db.AppointmentRequests.CountAsync(r => r.DoctorId == id && r.CreatedAt >= since, ct),
                Visits30 = await _db.AppointmentRequests.CountAsync(r => r.DoctorId == id && r.Status == UnclaimedRules.Visited && r.CreatedAt >= since, ct),
                Leads30 = await _db.UnclaimedLeads.CountAsync(l => l.DoctorId == id && l.At >= since && l.Action != "profile_view", ct),
            };
        }

        public async Task<Result> SaveDoctorAsync(Guid? id, DoctorWrite b, string actor, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(b.FullName)) return Result.Bad("Name is needed.");
            var spec = await _db.MedicalSpecialities.AsNoTracking().FirstOrDefaultAsync(s => s.SpecialityId == b.SpecialityId, ct);
            if (spec == null) return Result.Bad("Choose a specialty.");
            var now = Now();
            UnclaimedDoctor? d;
            if (id != null)
            {
                d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id.Value, ct);
                if (d == null) return Result.Bad("Doctor not found.", 404);
                if (d.Status == UnclaimedRules.DoctorClaimed) return Result.Bad("This doctor has been claimed; edit them as a partner doctor.", 409);
            }
            else
            {
                d = new UnclaimedDoctor { DoctorId = Guid.NewGuid(), CreatedAt = now, CreatedBy = actor, Status = UnclaimedRules.DoctorDraft, FullName = "", Slug = "" };
                _db.UnclaimedDoctors.Add(d);
            }
            d.FullName = UnclaimedData.Cut(b.FullName, 150)!;
            d.Gender = b.Gender is "male" or "female" or "other" ? b.Gender : null;
            d.PhotoUrl = UnclaimedData.Cut(b.PhotoUrl, 500);
            d.SpecialityId = spec.SpecialityId;
            d.FocusAreas = UnclaimedData.Cut(b.FocusAreas, 500);
            d.Qualifications = UnclaimedData.Cut(b.Qualifications, 300);
            d.ExperienceYears = b.ExperienceYears is >= 0 and < 70 ? b.ExperienceYears : null;
            d.Languages = UnclaimedData.Cut(b.Languages, 200);
            if (b.ContactPhones != null)
            {
                var (phones, problem) = UnclaimedRules.ContactPhones(b.ContactPhones, "the doctor's");
                if (problem != null) return Result.Bad(problem);
                d.ContactPhones = phones;
            }
            if (d.RegistrationNumber != UnclaimedData.Cut(b.RegistrationNumber, 50)) { d.RegistrationVerifiedAt = null; d.RegistrationVerifiedBy = null; }
            d.RegistrationNumber = UnclaimedData.Cut(b.RegistrationNumber, 50);
            d.RegistrationCouncil = UnclaimedData.Cut(b.RegistrationCouncil, 100);
            d.RegistrationYear = b.RegistrationYear is > 1940 and < 2100 ? b.RegistrationYear : null;
            d.Source = ValidSource(b.Source) ?? d.Source;
            d.SourceNote = UnclaimedData.Cut(b.SourceNote, 500);
            d.EvidencePhotoUrl = UnclaimedData.Cut(b.EvidencePhotoUrl, 500) ?? d.EvidencePhotoUrl;
            var consent = b.ConsentStatus is "none" or "verbal_on_visit" or "written" ? b.ConsentStatus : d.ConsentStatus;
            if (consent != d.ConsentStatus) { d.ConsentStatus = consent; d.ConsentAt = consent == "none" ? null : now; d.ConsentBy = consent == "none" ? null : actor; }
            if (b.Verified) { d.LastVerifiedAt = now; d.LastVerifiedBy = actor; }
            d.UpdatedAt = now;
            d.UpdatedBy = actor;

            // Chambers: the list sent is the whole list. Ones not sent are removed unless a request points at them.
            var existing = await _db.UnclaimedChambers.Where(c => c.DoctorId == d.DoctorId).ToListAsync(ct);
            var keep = new List<UnclaimedChamber>();
            string? firstCity = null;
            foreach (var cw in b.Chambers)
            {
                Guid clinicId;
                var listed = cw.ClinicId != null ? await _db.UnclaimedClinics.FirstOrDefaultAsync(c => c.ClinicId == cw.ClinicId.Value, ct) : null;
                if (listed != null)
                {
                    clinicId = listed.ClinicId;
                    if (cw.ClinicOtherPhones != null)
                    {
                        var (others, problem) = UnclaimedRules.ContactPhones(cw.ClinicOtherPhones, "the clinic's");
                        if (problem != null) return Result.Bad(problem);
                        if (listed.OtherPhones != others) { listed.OtherPhones = others; listed.UpdatedAt = now; listed.UpdatedBy = actor; }
                    }
                }
                else if (cw.NewClinic != null)
                {
                    var (clinic, error) = await UpsertClinicAsync(cw.NewClinic, actor, ct);
                    if (clinic == null) return Result.Bad(error!);
                    clinicId = clinic.ClinicId;
                }
                else return Result.Bad("Each chamber needs a clinic.");
                if (keep.Any(k => k.ClinicId == clinicId)) return Result.Bad("The same clinic is listed twice.");
                var days = cw.Days.Where(x => UnclaimedRules.ParseTime(x.From) != null && UnclaimedRules.ParseTime(x.To) != null).ToList();
                var ch = existing.FirstOrDefault(x => x.ChamberId == cw.ChamberId) ?? existing.FirstOrDefault(x => x.ClinicId == clinicId);
                if (ch == null)
                {
                    ch = new UnclaimedChamber { ChamberId = Guid.NewGuid(), DoctorId = d.DoctorId, CreatedAt = now };
                    _db.UnclaimedChambers.Add(ch);
                }
                ch.ClinicId = clinicId;
                ch.IsPrimary = cw.IsPrimary;
                ch.ScheduleJson = JsonSerializer.Serialize(days.Select(x => new { day = x.Day, from = x.From, to = x.To }));
                ch.TokenStartTime = UnclaimedData.Cut(cw.TokenStartTime, 10);
                ch.WalkInMode = cw.WalkInMode is "walk_in" or "call_first" or "both" ? cw.WalkInMode : "both";
                ch.Fee = cw.Fee is >= 0 ? cw.Fee : null;
                ch.FreeFollowUpDays = cw.FreeFollowUpDays is >= 1 and <= 60 ? cw.FreeFollowUpDays : null;
                ch.Notes = UnclaimedData.Cut(cw.Notes, 500);
                ch.UpdatedAt = now;
                keep.Add(ch);
                firstCity ??= (await _db.UnclaimedClinics.FirstOrDefaultAsync(c => c.ClinicId == clinicId, ct))?.City
                    ?? _db.UnclaimedClinics.Local.FirstOrDefault(c => c.ClinicId == clinicId)?.City;
            }
            if (keep.Count > 0 && !keep.Any(k => k.IsPrimary)) keep[0].IsPrimary = true;
            foreach (var old in existing.Where(x => !keep.Contains(x)))
            {
                if (await _db.AppointmentRequests.AnyAsync(r => r.ChamberId == old.ChamberId, ct)) return Result.Bad("A chamber with requests can't be removed; change its days instead.", 409);
                _db.UnclaimedChambers.Remove(old);
            }
            d.Slug = UnclaimedRules.Slug(d.FullName, spec.PatientFacingName ?? spec.Name, firstCity, d.DoctorId);

            // A published profile edited into a state that can't be published goes back to draft.
            if (d.Status == UnclaimedRules.DoctorPublished && UnclaimedRules.PublishProblems(d, keep, now, _options.ConsentRequired).Count > 0)
                d.Status = UnclaimedRules.DoctorDraft;
            var wasLive = d.PublishedAt != null; // it has been on Doctor Dekho: its page changes
            await _db.SaveChangesAsync(ct);
            if (wasLive) await Refresh(ct);
            return Result.Fine(new SavedDoctor(d.DoctorId, d.Status));
        }

        public async Task<Result> PublishAsync(Guid id, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.DoctorId == id).ToListAsync(ct);
            var problems = UnclaimedRules.PublishProblems(d, chambers, Now(), _options.ConsentRequired);
            if (problems.Count > 0) return new Result { Ok = false, Code = 422, Error = string.Join(" ", problems), Data = new { problems } };
            d.Status = UnclaimedRules.DoctorPublished;
            d.DelistReason = null;
            d.PublishedAt ??= Now();
            d.UpdatedAt = Now();
            d.UpdatedBy = actor;
            await _db.SaveChangesAsync(ct);
            await Refresh(ct);
            return Result.Fine(new { status = d.Status, slug = d.Slug });
        }

        public async Task<Result> DelistAsync(Guid id, string? reason, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            if (d.Status == UnclaimedRules.DoctorClaimed) return Result.Bad("This doctor has been claimed.", 409);
            d.Status = UnclaimedRules.DoctorDelisted;
            d.DelistReason = reason is "doctor_asked" or "wrong_data" or "repeated_failures" or "not_rechecked" ? reason : "other";
            d.UpdatedAt = Now();
            d.UpdatedBy = actor;
            await _db.SaveChangesAsync(ct);
            await Refresh(ct);
            return Result.Fine(new { status = d.Status });
        }

        public async Task<Result> MarkVerifiedAsync(Guid id, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            d.LastVerifiedAt = Now(); d.LastVerifiedBy = actor; d.UpdatedAt = Now(); d.UpdatedBy = actor;
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { lastVerifiedAt = d.LastVerifiedAt });
        }

        public async Task<Result> MarkRegistrationCheckedAsync(Guid id, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            if (string.IsNullOrWhiteSpace(d.RegistrationNumber) || string.IsNullOrWhiteSpace(d.RegistrationCouncil))
                return Result.Bad("Add the registration number and council first.");
            d.RegistrationVerifiedAt = Now(); d.RegistrationVerifiedBy = actor; d.UpdatedAt = Now(); d.UpdatedBy = actor;
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { registrationVerifiedAt = d.RegistrationVerifiedAt });
        }

        public async Task<Result> ClearFlagAsync(Guid id, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            d.ReviewFlaggedAt = null; d.ReviewFlagReason = null; d.UpdatedAt = Now(); d.UpdatedBy = actor;
            await _db.SaveChangesAsync(ct);
            return Result.Fine();
        }

        /// <summary>The clinic joined 1HMS: link this profile to the doctor's new 1HMS record. The public page then redirects there.</summary>
        public async Task<Result> ClaimAsync(Guid id, Guid partnerDoctorId, string actor, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == id, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            var partner = await _db.Doctors.AsNoTracking().Where(x => x.DoctorID == partnerDoctorId).Select(x => new { x.DoctorID, x.HospitalId }).FirstOrDefaultAsync(ct);
            if (partner == null) return Result.Bad("1HMS doctor not found.");
            var now = Now();
            d.Status = UnclaimedRules.DoctorClaimed;
            d.ClaimedDoctorId = partner.DoctorID;
            d.ClaimedAt = now;
            d.UpdatedAt = now;
            d.UpdatedBy = actor;
            if (partner.HospitalId != null)
            {
                var clinicIds = await _db.UnclaimedChambers.Where(c => c.DoctorId == id).Select(c => c.ClinicId).ToListAsync(ct);
                foreach (var c in await _db.UnclaimedClinics.Where(c => clinicIds.Contains(c.ClinicId) && c.LinkedHospitalId == null).ToListAsync(ct))
                {
                    c.LinkedHospitalId = partner.HospitalId; c.UpdatedAt = now; c.UpdatedBy = actor;
                }
            }
            await _db.SaveChangesAsync(ct);
            await Refresh(ct);
            return Result.Fine(new { status = d.Status, claimedDoctorId = d.ClaimedDoctorId });
        }

        private Task Refresh(CancellationToken ct) => _refresher?.RefreshUnclaimedAsync(ct) ?? Task.CompletedTask;

        // ---- Import -----------------------------------------------------------------------------------------------------------

        private static readonly string[] Week = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        /// <summary>
        /// Finds the specialty a sheet means, loosely: a whole name first, then a part of one ("Dermatologist" in
        /// "Dermatologist / Skin Doctor", "Skin" in "Dermatologist (Skin)"), then the start of a name ("Orthopaedic" for
        /// "Orthopaedics", "Gynae" for "Gynaecologist", "Gastro" for "Gastroenterologist"), then one word starting a word in a
        /// name ("Physician" in "General Physician"), with "ae" and "e" spellings treated alike. Within each, a main specialty
        /// (one with a patient-facing category) comes first, then the plainest in its category (its patient-facing name starts
        /// with the category), its own name before its patient-facing name before the category, the one matched in more of its
        /// names, and the shortest name: so "Orthopaedic" is Orthopaedics, not Hand Surgery. A single word that fits main
        /// specialties of different kinds ("Surgeon", "Doctor") matches none, so the row asks for a clearer specialty.
        /// </summary>
        public static MedicalSpeciality? MatchSpecialty(IEnumerable<MedicalSpeciality> specs, string? text)
        {
            static string N(string? v) => string.Join(' ', (v ?? "").ToLowerInvariant().Replace("ae", "e")
                .Split(new[] { ' ', '.', '-', ',' }, StringSplitOptions.RemoveEmptyEntries));
            static List<string> Parts(string? v) => string.IsNullOrWhiteSpace(v) ? new List<string>()
                : v.Split(new[] { '/', '(', ')', '&' }, StringSplitOptions.RemoveEmptyEntries).Append(v).Select(N).Where(x => x.Length > 0).ToList();
            var t = N(text);
            if (t.Length == 0) return null;
            // How a field matches: 0 whole, 1 a part, 2 the start of a part, 3 the start of a word in a part, null not at all.
            int? How(string? field)
            {
                if (N(field) == t) return 0;
                var parts = Parts(field);
                if (parts.Contains(t)) return 1;
                if (t.Length >= 4 && parts.Any(x => x.StartsWith(t) || (t.Length >= 6 && x.Length >= 6 && t.StartsWith(x)))) return 2;
                if (t.Length >= 4 && !t.Contains(' ') && parts.Any(x => x.Split(' ').Any(w => w.StartsWith(t)))) return 3;
                return null;
            }
            var ranked = specs
                .Select(x =>
                {
                    var f = new[] { How(x.Name), How(x.PatientFacingName), How(x.PatientFacingCategory) };
                    var hit = f.Where(v => v != null).Select(v => v!.Value).ToList();
                    if (hit.Count == 0) return null;
                    var kind = hit.Min();
                    var head = N((x.PatientFacingCategory ?? "").Split('(')[0]);
                    return new
                    {
                        x, kind, main = string.IsNullOrWhiteSpace(x.PatientFacingCategory) ? 1 : 0,
                        plain = head.Length > 0 && N(x.PatientFacingName).StartsWith(head) ? 0 : 1,
                        field = Array.FindIndex(f, v => v == kind), count = hit.Count,
                    };
                })
                .Where(m => m != null).Select(m => m!)
                .OrderBy(m => m.kind).ThenBy(m => m.main).ThenBy(m => m.plain).ThenBy(m => m.field)
                .ThenByDescending(m => m.count).ThenBy(m => m.x.Name.Length)
                .ToList();
            if (ranked.Count == 0) return null;
            if (ranked[0].kind == 3 && ranked.Where(m => m.kind == 3 && m.main == 0 && m.plain == 0)
                    .Select(m => m.x.PatientFacingCategory).Distinct().Count() != 1) return null;
            return ranked[0].x;
        }

        /// <summary>"Mon-Sat", "Mon, Wed, Fri", "Daily" -> day names.</summary>
        public static List<string> ParseDays(string? text)
        {
            var t = (text ?? "").Trim();
            if (t.Length == 0) return new();
            if (t.Equals("daily", StringComparison.OrdinalIgnoreCase) || t.Equals("all days", StringComparison.OrdinalIgnoreCase)) return Week.ToList();
            var result = new List<string>();
            foreach (var part in t.Split(new[] { ',', '/', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var range = part.Split(new[] { '-', '–' }, StringSplitOptions.RemoveEmptyEntries);
                int Idx(string s) => Array.FindIndex(Week, w => s.Trim().StartsWith(w, StringComparison.OrdinalIgnoreCase));
                if (range.Length == 2)
                {
                    int a = Idx(range[0]), b = Idx(range[1]);
                    if (a < 0 || b < 0) return new();
                    for (var i = a; ; i = (i + 1) % 7) { result.Add(Week[i]); if (i == b) break; }
                }
                else
                {
                    var i = Idx(part);
                    if (i < 0) return new();
                    result.Add(Week[i]);
                }
            }
            return result.Distinct().ToList();
        }

        /// <summary>Numbers typed in one sheet cell, split at commas, semicolons, slashes or new lines.</summary>
        public static List<string> SplitCell(string? cell) =>
            (cell ?? "").Split(new[] { ',', ';', '/', '\n', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        public async Task<Result> ImportAsync(List<ImportRow> rows, bool commit, string actor, CancellationToken ct)
        {
            if (rows.Count > 500) return Result.Bad("Import up to 500 rows at a time.");
            var specs = await _db.MedicalSpecialities.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct);
            var results = new List<ImportRowResult>();
            var plans = new List<(ImportRow Row, Guid SpecId, List<string> Days)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var res = new ImportRowResult { Row = row.Row };
                if (string.IsNullOrWhiteSpace(row.DoctorName)) res.Problems.Add("Doctor name is missing.");
                if (string.IsNullOrWhiteSpace(row.ClinicName)) res.Problems.Add("Clinic name is missing.");
                if (string.IsNullOrWhiteSpace(row.City)) res.Problems.Add("Town is missing.");
                var s = (row.Specialty ?? "").Trim();
                var spec = MatchSpecialty(specs, s);
                if (spec == null) res.Problems.Add($"Unknown specialty \"{s}\".");
                var days = ParseDays(row.Days);
                if (days.Count == 0) res.Problems.Add("OPD days not understood (for example Mon-Sat or Mon, Wed, Fri).");
                if (UnclaimedRules.ParseTime(row.From) == null || UnclaimedRules.ParseTime(row.To) == null) res.Problems.Add("OPD hours not understood (for example 10:00 and 14:00).");
                if (UnclaimedRules.ContactPhones(SplitCell(row.DoctorPhones), "the doctor's").Problem is { } dp) res.Problems.Add(dp);
                if (UnclaimedRules.ContactPhones(SplitCell(row.OtherClinicPhones), "the clinic's").Problem is { } cp) res.Problems.Add(cp);
                var key = $"{row.DoctorName?.Trim()}|{row.ClinicName?.Trim()}|{row.City?.Trim()}";
                if (!seen.Add(key)) res.Problems.Add("The same doctor and clinic appear twice in the file.");
                else if (!string.IsNullOrWhiteSpace(row.DoctorName) && !string.IsNullOrWhiteSpace(row.ClinicName))
                {
                    var name = row.DoctorName.Trim();
                    var dup = await (from d in _db.UnclaimedDoctors.AsNoTracking()
                                     join ch in _db.UnclaimedChambers.AsNoTracking() on d.DoctorId equals ch.DoctorId
                                     join cl in _db.UnclaimedClinics.AsNoTracking() on ch.ClinicId equals cl.ClinicId
                                     where d.FullName == name && cl.Name == row.ClinicName.Trim() && cl.City == row.City!.Trim()
                                     select d.DoctorId).AnyAsync(ct);
                    if (dup) res.Problems.Add("This doctor is already listed at this clinic.");
                }
                res.Ok = res.Problems.Count == 0;
                results.Add(res);
                if (res.Ok) plans.Add((row, spec!.SpecialityId, days));
            }
            if (!commit) return Result.Fine(new { results, ready = plans.Count, committed = false });

            var created = 0;
            foreach (var (row, specId, days) in plans)
            {
                var clinic = await _db.UnclaimedClinics.FirstOrDefaultAsync(c => c.Name == row.ClinicName!.Trim() && c.City == row.City!.Trim(), ct)
                    ?? _db.UnclaimedClinics.Local.FirstOrDefault(c => c.Name == row.ClinicName!.Trim() && c.City == row.City!.Trim());
                var write = new DoctorWrite
                {
                    FullName = row.DoctorName, SpecialityId = specId, Qualifications = row.Qualifications, Source = ValidSource(row.Source) ?? "other",
                    ContactPhones = SplitCell(row.DoctorPhones),
                    Chambers = new List<ChamberWrite>
                    {
                        new()
                        {
                            ClinicId = clinic?.ClinicId, IsPrimary = true, Fee = row.Fee,
                            NewClinic = clinic == null ? new ClinicWrite { Name = row.ClinicName, City = row.City, Address = row.Address, ReceptionPhone = row.ReceptionPhone, OtherPhones = SplitCell(row.OtherClinicPhones), Source = ValidSource(row.Source) ?? "other" } : null,
                            // A clinic already listed keeps the numbers it has; the sheet's numbers fill them in only when it has none.
                            ClinicOtherPhones = clinic != null && string.IsNullOrWhiteSpace(clinic.OtherPhones) && !string.IsNullOrWhiteSpace(row.OtherClinicPhones) ? SplitCell(row.OtherClinicPhones) : null,
                            Days = days.Select(x => new UnclaimedRules.ScheduleDay(x, row.From!.Trim(), row.To!.Trim())).ToList(),
                        },
                    },
                };
                var saved = await SaveDoctorAsync(null, write, actor, ct);
                var res = results.First(x => x.Row == row.Row);
                if (saved.Ok) { created++; res.DoctorId = (saved.Data as SavedDoctor)?.DoctorId; }
                else { res.Ok = false; res.Problems.Add(saved.Error ?? "Could not save."); }
            }
            return Result.Fine(new { results, ready = plans.Count, created, committed = true });
        }

        // ---- Requests ---------------------------------------------------------------------------------------------------------

        private async Task<List<RequestRow>> RowsAsync(List<AppointmentRequest> list, bool showMobile, CancellationToken ct)
        {
            var now = Now();
            var doctorIds = list.Select(r => r.DoctorId).Distinct().ToList();
            var chamberIds = list.Select(r => r.ChamberId).Distinct().ToList();
            var names = await _db.UnclaimedDoctors.AsNoTracking().Where(d => doctorIds.Contains(d.DoctorId)).ToDictionaryAsync(d => d.DoctorId, d => d.FullName, ct);
            var chambers = await _db.UnclaimedChambers.AsNoTracking().Where(c => chamberIds.Contains(c.ChamberId)).ToDictionaryAsync(c => c.ChamberId, ct);
            var clinicIds = chambers.Values.Select(c => c.ClinicId).Distinct().ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => clinicIds.Contains(c.ClinicId)).ToDictionaryAsync(c => c.ClinicId, ct);
            var requestIds = list.Where(r => r.Route == UnclaimedRules.RouteLink).Select(r => r.RequestId).ToList();
            var links = await _db.ClinicRequestLinks.AsNoTracking().Where(l => requestIds.Contains(l.RequestId)).ToListAsync(ct);
            return list.Select(r =>
            {
                chambers.TryGetValue(r.ChamberId, out var ch);
                var clinic = ch != null && clinics.TryGetValue(ch.ClinicId, out var c) ? c : null;
                var link = links.Where(l => l.RequestId == r.RequestId).OrderByDescending(l => l.CreatedAt).FirstOrDefault();
                return new RequestRow
                {
                    Id = r.RequestId, Reference = r.Reference, Patient = r.PatientName ?? "", Mobile = showMobile ? r.PatientMobile ?? "" : UnclaimedRules.MaskMobile(r.PatientMobile),
                    DoctorName = names.GetValueOrDefault(r.DoctorId, "Doctor"), ClinicName = clinic?.Name ?? "", ClinicPhone = clinic?.RequestPhone ?? clinic?.ReceptionPhone,
                    PreferredDate = r.PreferredDate, PreferredSlot = r.PreferredSlot, Status = r.Status, Route = r.Route, MobileVerified = r.MobileVerified,
                    LinkState = link == null ? null : link.UsedAt != null ? "answered" : r.MovedToCallAt != null ? "no reply" : link.OpenedAt != null ? "opened" : "sent",
                    DueAt = r.DueAt, Overdue = UnclaimedRules.IsOverdue(r, now), AssignedTo = r.AssignedTo, CreatedAt = r.CreatedAt,
                    ConfirmedDate = r.ConfirmedDate, ConfirmedTime = r.ConfirmedTime, VisitOutcome = r.VisitOutcome, FeedbackOverall = r.FeedbackOverall,
                    FeedbackOnTime = r.FeedbackOnTime, FollowUpDueOn = r.FollowUpDueOn, Language = r.Language, Reason = r.Reason,
                    Days = UnclaimedRules.ScheduleDays(ch?.ScheduleJson),
                };
            }).ToList();
        }

        public async Task<List<RequestRow>> RequestQueueAsync(string? status, bool overdueOnly, string? assignedTo, bool showMobile, CancellationToken ct)
        {
            var now = Now();
            var q = _db.AppointmentRequests.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where(r => r.Status == status);
            else q = q.Where(r => r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling || r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested);
            if (overdueOnly) q = q.Where(r => r.DueAt <= now);
            if (!string.IsNullOrWhiteSpace(assignedTo)) q = q.Where(r => r.AssignedTo == assignedTo);
            // A link still waiting for the clinic is the clinic's turn, not staff's: it joins the queue when it times out.
            var list = await q.OrderBy(r => r.DueAt).Take(300).ToListAsync(ct);
            return await RowsAsync(list, showMobile, ct);
        }

        public async Task<RequestDetail?> GetRequestAsync(Guid id, bool showMobile, CancellationToken ct)
        {
            var r = await _db.AppointmentRequests.AsNoTracking().FirstOrDefaultAsync(x => x.RequestId == id, ct);
            if (r == null) return null;
            var history = await _db.AppointmentRequestEvents.AsNoTracking().Where(e => e.RequestId == id).OrderBy(e => e.At)
                .Select(e => new AppointmentRequestEventRow(e.At, e.ActorType, e.ActorId, e.Status, e.Note, e.MessageSent)).ToListAsync(ct);
            return new RequestDetail
            {
                Request = (await RowsAsync(new List<AppointmentRequest> { r }, showMobile, ct))[0],
                History = history,
                Alternatives = await _public.AlternativesAsync(r.DoctorId, ct),
            };
        }

        public async Task<Result> AssignRequestAsync(Guid id, string? to, string actor, CancellationToken ct)
        {
            var r = await _db.AppointmentRequests.FirstOrDefaultAsync(x => x.RequestId == id, ct);
            if (r == null) return Result.Bad("Request not found.", 404);
            r.AssignedTo = UnclaimedData.Cut(to, 100);
            r.UpdatedAt = Now();
            UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorStaff, actor, null, r.AssignedTo == null ? "Unassigned" : "Assigned to " + r.AssignedTo, null, Now());
            await _db.SaveChangesAsync(ct);
            return Result.Fine();
        }

        /// <summary>Staff record what the clinic (or the patient) said, and the patient gets the matching message.</summary>
        public async Task<Result> RequestOutcomeAsync(Guid id, OutcomeBody b, string actor, CancellationToken ct)
        {
            var r = await _db.AppointmentRequests.FirstOrDefaultAsync(x => x.RequestId == id, ct);
            if (r == null) return Result.Bad("Request not found.", 404);
            var now = Now();
            var to = (b.Status ?? "").Trim().ToLowerInvariant();
            string? message = null;
            switch (to)
            {
                case UnclaimedRules.Confirmed:
                    r.ConfirmedDate = (b.Date ?? r.SuggestedDate ?? r.PreferredDate).Date;
                    r.ConfirmedTime = UnclaimedRules.ParseTime(b.Time) != null ? b.Time!.Trim() : null;
                    r.TokenNote = UnclaimedData.Cut(b.TokenNote, 200);
                    message = UnclaimedMessages.Confirmed;
                    break;
                case UnclaimedRules.Suggested:
                    if (b.Date == null) return Result.Bad("Give the day the clinic suggested.");
                    r.SuggestedDate = b.Date.Value.Date;
                    r.SuggestedTime = UnclaimedRules.ParseTime(b.Time) != null ? b.Time!.Trim() : null;
                    message = UnclaimedMessages.AlternativeTime;
                    break;
                case UnclaimedRules.Declined:
                    r.ClinicResponseNote = UnclaimedData.Cut(b.Note, 500);
                    message = UnclaimedMessages.Declined;
                    break;
                case UnclaimedRules.Visited:
                case UnclaimedRules.NoShow:
                    if (r.Status == UnclaimedRules.Confirmed)
                    {
                        var days = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.ChamberId == r.ChamberId).Select(c => c.FreeFollowUpDays).FirstOrDefaultAsync(ct);
                        if (UnclaimedRules.ApplyVisitAnswer(r, to == UnclaimedRules.Visited ? UnclaimedRules.Went : UnclaimedRules.DidNotGo, days, now) == null)
                            return Result.Bad("The visit day hasn't come yet.", 409);
                        UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorStaff, actor, r.Status, b.Note, null, now);
                        await _db.SaveChangesAsync(ct);
                        return Result.Fine(new { status = r.Status });
                    }
                    r.VisitOutcome = to == UnclaimedRules.Visited ? UnclaimedRules.Went : UnclaimedRules.DidNotGo;
                    break;
                case UnclaimedRules.Calling:
                case UnclaimedRules.Cancelled:
                case UnclaimedRules.New:
                    break;
                default:
                    return Result.Bad("Unknown outcome.");
            }
            if (to == UnclaimedRules.Calling && r.Route == UnclaimedRules.RouteLink) r.MovedToCallAt ??= now;
            if (!UnclaimedData.Move(_db, r, to, UnclaimedRules.ActorStaff, actor, b.Note, now))
                return Result.Bad($"A request that is {r.Status.Replace('_', ' ')} can't become {to.Replace('_', ' ')}.", 409);
            r.AssignedTo ??= actor;
            // The team calls an unverified patient before settling a request, so an outcome from staff means the number is real.
            if (!r.MobileVerified && to is UnclaimedRules.Confirmed or UnclaimedRules.Suggested or UnclaimedRules.Declined or UnclaimedRules.Visited) r.MobileVerified = true;
            if (message != null && b.Notify) await UnclaimedData.NotifyAsync(_db, _whatsApp, message, r, _options.LinkSecret, now, ct);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { status = r.Status });
        }

        // ---- Help calls -------------------------------------------------------------------------------------------------------

        private HelpCallRow Row(HelpCall c, bool showMobile, DateTime now) => new()
        {
            Id = c.CallId, Reference = c.Reference, Patient = c.PatientName ?? "", Mobile = showMobile ? c.PatientMobile ?? "" : UnclaimedRules.MaskMobile(c.PatientMobile),
            Town = c.Town, Topic = c.Topic, Words = c.Words, Language = c.Language, CallBy = c.CallBy, FromPage = c.FromPage, Status = c.Status, DueAt = c.DueAt,
            Overdue = UnclaimedRules.IsHelpCallOpen(c.Status) && now > c.DueAt, Attempts = c.Attempts, AssignedTo = c.AssignedTo, CreatedAt = c.CreatedAt,
            RequestId = c.RequestId, AppointmentId = c.AppointmentId,
        };

        public async Task<List<HelpCallRow>> HelpCallQueueAsync(string? status, string? assignedTo, bool showMobile, CancellationToken ct)
        {
            var now = Now();
            var q = _db.HelpCalls.AsNoTracking().AsQueryable();
            q = string.IsNullOrWhiteSpace(status) ? q.Where(c => c.Status == "new" || c.Status == "calling" || c.Status == "no_answer") : q.Where(c => c.Status == status);
            if (!string.IsNullOrWhiteSpace(assignedTo)) q = q.Where(c => c.AssignedTo == assignedTo);
            return (await q.OrderBy(c => c.DueAt).Take(300).ToListAsync(ct)).Select(c => Row(c, showMobile, now)).ToList();
        }

        public async Task<object?> GetHelpCallAsync(Guid id, bool showMobile, CancellationToken ct)
        {
            var c = await _db.HelpCalls.AsNoTracking().FirstOrDefaultAsync(x => x.CallId == id, ct);
            if (c == null) return null;
            var history = await _db.HelpCallEvents.AsNoTracking().Where(e => e.CallId == id).OrderBy(e => e.At)
                .Select(e => new AppointmentRequestEventRow(e.At, e.ActorType, e.ActorId, e.Status, e.Note, e.MessageSent)).ToListAsync(ct);
            return new { call = Row(c, showMobile, Now()), history };
        }

        public async Task<Result> AssignHelpCallAsync(Guid id, string? to, string actor, CancellationToken ct)
        {
            var c = await _db.HelpCalls.FirstOrDefaultAsync(x => x.CallId == id, ct);
            if (c == null) return Result.Bad("Help call not found.", 404);
            c.AssignedTo = UnclaimedData.Cut(to, 100);
            c.UpdatedAt = Now();
            UnclaimedData.AddEvent(_db, c, UnclaimedRules.ActorStaff, actor, null, c.AssignedTo == null ? "Unassigned" : "Assigned to " + c.AssignedTo, null, Now());
            await _db.SaveChangesAsync(ct);
            return Result.Fine();
        }

        public async Task<Result> HelpCallOutcomeAsync(Guid id, HelpCallOutcomeBody b, string actor, CancellationToken ct)
        {
            var c = await _db.HelpCalls.FirstOrDefaultAsync(x => x.CallId == id, ct);
            if (c == null) return Result.Bad("Help call not found.", 404);
            var to = (b.Status ?? "").Trim().ToLowerInvariant();
            if (!UnclaimedRules.HelpCallStatuses.Contains(to)) return Result.Bad("Unknown outcome.");
            var now = Now();
            string? message = null;
            switch (to)
            {
                case "calling":
                    c.Attempts++;
                    break;
                case "no_answer":
                    c.Attempts++;
                    if (c.Attempts >= 2)
                    {
                        var sent = await UnclaimedMessages.SendHelpCallAsync(_whatsApp, UnclaimedMessages.HelpCallMissed, c);
                        message = UnclaimedMessages.HelpCallMissed;
                        if (!sent.Accepted) message += " (not accepted)";
                    }
                    break;
                case "booked":
                    c.AppointmentId = b.AppointmentId;
                    break;
                case "requested":
                {
                    if (b.Request == null || c.PatientMobile == null) return Result.Bad("Choose the doctor, place and day for the request.");
                    b.Request.Consent = true;
                    b.Request.ConsentText ??= c.ConsentText;
                    b.Request.PatientName ??= c.PatientName;
                    b.Request.Language ??= c.Language;
                    var made = await _public.CreateAsync(c.PatientMobile, b.Request, "help_call", null, c.CallId, UnclaimedRules.ActorStaff, actor, ct);
                    if (!made.Ok) return made;
                    c.RequestId = (made.Data as CreatedRequest)?.RequestId;
                    break;
                }
                case "visit_details_sent":
                {
                    var ch = await _db.UnclaimedChambers.AsNoTracking().FirstOrDefaultAsync(x => x.ChamberId == b.ChamberId && x.DoctorId == b.DoctorId, ct);
                    var clinic = ch == null ? null : await _db.UnclaimedClinics.AsNoTracking().FirstOrDefaultAsync(x => x.ClinicId == ch.ClinicId, ct);
                    var name = await _db.UnclaimedDoctors.AsNoTracking().Where(x => x.DoctorId == b.DoctorId).Select(x => x.FullName).FirstOrDefaultAsync(ct);
                    if (ch == null || clinic == null || name == null || c.PatientMobile == null) return Result.Bad("Choose the doctor and clinic to send.");
                    var sent = await UnclaimedMessages.SendVisitDetailsAsync(_whatsApp, c.PatientMobile, c.Language, name, clinic, ch);
                    message = UnclaimedMessages.VisitDetails + (sent.Accepted ? "" : " (not accepted)");
                    break;
                }
            }
            c.Status = to;
            c.AssignedTo ??= actor;
            c.UpdatedAt = now;
            if (!UnclaimedRules.IsHelpCallOpen(to)) c.ClosedAt ??= now;
            UnclaimedData.AddEvent(_db, c, UnclaimedRules.ActorStaff, actor, to, b.Note, message, now);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { status = c.Status, requestId = c.RequestId });
        }

        // ---- Follow-ups -------------------------------------------------------------------------------------------------------

        private IQueryable<AppointmentRequest> FollowUpQuery(string view, DateTime now)
        {
            var today = UnclaimedRules.ToIst(now).Date;
            var since = now - UnclaimedRules.FlagWindow;
            var staleAnswer = now.AddHours(-12);
            var q = _db.AppointmentRequests.AsNoTracking();
            return view switch
            {
                "today" => q.Where(r => r.Status == UnclaimedRules.Confirmed && r.ConfirmedDate == today),
                "waiting" => q.Where(r => r.Status == UnclaimedRules.Confirmed && r.VisitOutcome == null && r.FollowUpHandledAt == null
                    && r.ConfirmedDate < today && (r.VisitCheckRetriedAt != null && r.VisitCheckRetriedAt <= staleAnswer || r.ConfirmedDate < today.AddDays(-3))),
                "noshow" => q.Where(r => r.Status == UnclaimedRules.NoShow && r.VisitAnsweredAt >= since && r.FollowUpHandledAt == null),
                "feedback" => q.Where(r => r.Status == UnclaimedRules.Visited && r.FollowUpHandledAt == null
                    && (r.FeedbackOverall == UnclaimedRules.NotGood || r.FeedbackOnTime == UnclaimedRules.WaitedLong)),
                "due" => q.Where(r => r.Status == UnclaimedRules.Visited && r.FollowUpDueOn != null && r.FollowUpDueOn >= today
                    && r.FollowUpDueOn <= today.AddDays(UnclaimedRules.FollowUpReminderDaysBefore + 1) && r.FollowUpHandledAt == null),
                _ => q.Where(r => false),
            };
        }

        public async Task<FollowUpCounts> FollowUpCountsAsync(CancellationToken ct)
        {
            var now = Now();
            return new FollowUpCounts
            {
                Today = await FollowUpQuery("today", now).CountAsync(ct),
                Waiting = await FollowUpQuery("waiting", now).CountAsync(ct),
                NoShow = await FollowUpQuery("noshow", now).CountAsync(ct),
                Feedback = await FollowUpQuery("feedback", now).CountAsync(ct),
                Due = await FollowUpQuery("due", now).CountAsync(ct),
                Sales = (await SalesReadyAsync(ct)).Count,
            };
        }

        public async Task<List<FollowUpRow>> FollowUpsAsync(string view, bool showMobile, CancellationToken ct)
        {
            var now = Now();
            var list = await FollowUpQuery(view, now).OrderBy(r => r.ConfirmedDate).Take(300).ToListAsync(ct);
            var rows = await RowsAsync(list, showMobile, ct);
            var ids = list.Select(r => r.RequestId).ToList();
            var rebooked = await _db.AppointmentRequests.AsNoTracking().Where(x => x.RebookOfRequestId != null && ids.Contains(x.RebookOfRequestId.Value))
                .Select(x => new { Of = x.RebookOfRequestId!.Value, x.Reference, x.PreferredDate }).ToListAsync(ct);
            var lastNotes = (await _db.AppointmentRequestEvents.AsNoTracking().Where(e => ids.Contains(e.RequestId) && e.Note != null)
                    .Select(e => new { e.RequestId, e.At, e.Note }).ToListAsync(ct))
                .GroupBy(e => e.RequestId).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.At).First().Note);
            return list.Select((r, i) =>
            {
                var row = rows[i];
                var rb = rebooked.FirstOrDefault(x => x.Of == r.RequestId);
                var what = view switch
                {
                    "today" => r.ReminderSentAt != null ? "Reminder sent" : "Reminder not sent yet",
                    "waiting" => r.VisitCheckSentAt == null ? "Not asked yet" : "Asked twice on WhatsApp, no answer",
                    "noshow" => rb != null ? $"New request {rb.Reference} for {rb.PreferredDate:ddd d MMM}" : lastNotes.GetValueOrDefault(r.RequestId) ?? "No reply to \"another time?\"",
                    "feedback" => string.Join(" · ", new[] { r.FeedbackOverall == UnclaimedRules.NotGood ? "Not good" : r.FeedbackOverall == UnclaimedRules.Ok ? "OK" : r.FeedbackOverall == UnclaimedRules.Good ? "Good" : null,
                        r.FeedbackOnTime == UnclaimedRules.WaitedLong ? "waited over an hour" : null }.Where(x => x != null)),
                    "due" => r.FollowUpReminderSentAt != null ? "Asked if they want it arranged" : "Reminder goes 2 days before",
                    _ => "",
                };
                return new FollowUpRow
                {
                    Id = r.RequestId, Reference = r.Reference, Patient = row.Patient, Mobile = row.Mobile, DoctorName = row.DoctorName, ClinicName = row.ClinicName,
                    Visit = view == "due" && r.FollowUpDueOn != null ? $"Free until {r.FollowUpDueOn:ddd d MMM}" : UnclaimedMessages.When(r, null),
                    Status = r.Status, What = what,
                };
            }).ToList();
        }

        /// <summary>Clinics with 5 or more Doctor Dekho visits in 30 days: the evidence for the 1HMS pitch.</summary>
        public async Task<List<ClinicSalesRow>> SalesReadyAsync(CancellationToken ct)
        {
            var since = Now() - UnclaimedRules.FlagWindow;
            var perClinic = await (from r in _db.AppointmentRequests.AsNoTracking()
                                   join ch in _db.UnclaimedChambers.AsNoTracking() on r.ChamberId equals ch.ChamberId
                                   where r.CreatedAt >= since
                                   group r by ch.ClinicId into g
                                   select new { ClinicId = g.Key, Requests = g.Count(), Visits = g.Count(x => x.Status == UnclaimedRules.Visited) }).ToListAsync(ct);
            var ready = perClinic.Where(x => UnclaimedRules.ReadyForSales(x.Visits)).ToList();
            var ids = ready.Select(x => x.ClinicId).ToList();
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => ids.Contains(c.ClinicId) && c.LinkedHospitalId == null).ToListAsync(ct);
            return clinics.Select(c =>
            {
                var n = ready.First(x => x.ClinicId == c.ClinicId);
                return new ClinicSalesRow { ClinicId = c.ClinicId, ClinicName = c.Name, City = c.City, Requests30 = n.Requests, Visits30 = n.Visits, WhatsAppOptIn = UnclaimedRules.CanMessageClinic(c), MonthlySummarySentAt = c.MonthlySummarySentAt };
            }).OrderByDescending(x => x.Visits30).ToList();
        }

        public async Task<Result> MarkFollowUpHandledAsync(Guid id, string? note, string actor, CancellationToken ct)
        {
            var r = await _db.AppointmentRequests.FirstOrDefaultAsync(x => x.RequestId == id, ct);
            if (r == null) return Result.Bad("Request not found.", 404);
            r.FollowUpHandledAt = Now();
            r.FollowUpHandledBy = actor;
            r.UpdatedAt = Now();
            UnclaimedData.AddEvent(_db, r, UnclaimedRules.ActorStaff, actor, null, note ?? "Follow-up handled", null, Now());
            await _db.SaveChangesAsync(ct);
            return Result.Fine();
        }

        public async Task<UnclaimedSummary> SummaryAsync(CancellationToken ct)
        {
            var now = Now();
            var since = now - UnclaimedRules.FlagWindow;
            var recheckCutoff = now - UnclaimedRules.RecheckAfter;
            var recent = await _db.AppointmentRequests.AsNoTracking().Where(r => r.CreatedAt >= since)
                .Select(r => new { r.RequestId, r.Status, r.CreatedAt }).ToListAsync(ct);
            var recentIds = recent.Select(r => r.RequestId).ToList();
            var confirmedAt = await _db.AppointmentRequestEvents.AsNoTracking()
                .Where(e => recentIds.Contains(e.RequestId) && e.Status == UnclaimedRules.Confirmed)
                .GroupBy(e => e.RequestId).Select(g => new { g.Key, At = g.Min(e => e.At) }).ToListAsync(ct);
            var minutes = confirmedAt.Join(recent, c => c.Key, r => r.RequestId, (c, r) => (c.At - r.CreatedAt).TotalMinutes).OrderBy(x => x).ToList();
            return new UnclaimedSummary
            {
                Published = await _db.UnclaimedDoctors.CountAsync(d => d.Status == UnclaimedRules.DoctorPublished, ct),
                Drafts = await _db.UnclaimedDoctors.CountAsync(d => d.Status == UnclaimedRules.DoctorDraft, ct),
                DueForRecheck = await _db.UnclaimedDoctors.CountAsync(d => d.Status == UnclaimedRules.DoctorPublished && (d.LastVerifiedAt == null || d.LastVerifiedAt < recheckCutoff), ct),
                Flagged = await _db.UnclaimedDoctors.CountAsync(d => d.ReviewFlaggedAt != null, ct),
                OpenRequests = await _db.AppointmentRequests.CountAsync(r => r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling || r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested, ct),
                OverdueRequests = await _db.AppointmentRequests.CountAsync(r => (r.Status == UnclaimedRules.New || r.Status == UnclaimedRules.Calling || r.Status == UnclaimedRules.Sent || r.Status == UnclaimedRules.Suggested) && r.DueAt <= now, ct),
                OpenHelpCalls = await _db.HelpCalls.CountAsync(c => c.Status == "new" || c.Status == "calling" || c.Status == "no_answer", ct),
                ClaimsToCheck = await _db.DoctorClaims.CountAsync(c => c.Status == ClaimRules.Verified || c.Status == ClaimRules.NeedsCall, ct),
                FollowUps = await FollowUpCountsAsync(ct),
                Requests30 = recent.Count,
                Confirmed30 = confirmedAt.Count,
                Visits30 = recent.Count(r => r.Status == UnclaimedRules.Visited),
                MedianMinutesToConfirm30 = minutes.Count == 0 ? null : Math.Round(minutes[minutes.Count / 2], 0),
                Leads30 = await _db.UnclaimedLeads.CountAsync(l => l.At >= since && l.Action != "profile_view", ct),
            };
        }
    }
}
