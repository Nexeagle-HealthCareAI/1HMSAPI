using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    public sealed class ClaimBody
    {
        public string? ClaimantName { get; set; }
        /// <summary>doctor or clinic_staff.</summary>
        public string? ClaimantRole { get; set; }
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public string? Corrections { get; set; }
        public bool WantsOneHms { get; set; }
    }

    public sealed class ClaimVerifyBody
    {
        public string? Code { get; set; }
        /// <summary>The clinic agrees to receive request links on the number the code went to.</summary>
        public bool RequestLinksConsent { get; set; }
    }

    /// <summary>What the claimant sees after starting: where the code went (masked), or that staff will call.</summary>
    public sealed record ClaimStarted(Guid ClaimId, string Status, string? SentTo);

    public sealed class ClaimRow
    {
        public Guid ClaimId { get; set; }
        public Guid DoctorId { get; set; }
        public string DoctorName { get; set; } = "";
        public string? ClinicName { get; set; }
        public string? City { get; set; }
        public string ClaimantName { get; set; } = "";
        public string ClaimantRole { get; set; } = "";
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public string? OurRegistrationNumber { get; set; }
        public bool? RegistrationMatches { get; set; }
        public string? Corrections { get; set; }
        public bool WantsOneHms { get; set; }
        public string? OneHmsStatus { get; set; }
        public string? CodeSentTo { get; set; }
        public DateTime? CodeVerifiedAt { get; set; }
        public bool RequestLinksConsent { get; set; }
        public string Status { get; set; } = "";
        public string? ReviewedBy { get; set; }
        public DateTime? ReviewedAt { get; set; }
        public string? ReviewNote { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool Claimed { get; set; }
    }

    public sealed class LinkCandidate
    {
        public Guid DoctorId { get; set; }
        public string Name { get; set; } = "";
        public string? HospitalName { get; set; }
        public string? City { get; set; }
        public string? LicenseNumber { get; set; }
        public bool RegistrationMatches { get; set; }
        public double NameScore { get; set; }
        public double Score { get; set; }
    }

    public sealed class ClaimDecisionBody
    {
        public string? Note { get; set; }
    }

    public sealed class OneHmsBody
    {
        /// <summary>interested, demo_booked, joined, not_now.</summary>
        public string? Status { get; set; }
    }

    /// <summary>
    /// "Claim and join 1HMS" (claude/unclaimed-doctors-plan.md). A doctor or the clinic's staff claims a profile on Doctor Dekho;
    /// the code goes to the clinic's number on file; staff approve in the CMS, which takes the "not yet claimed" notice off, switches
    /// on request links when the clinic agreed, and sends the clinic its 30-day numbers with a 1HMS demo offer. When the hospital
    /// joins 1HMS, staff link the profile to its 1HMS doctor (suggested by registration number and name; a person confirms).
    /// </summary>
    public interface IUnclaimedClaimService
    {
        Task<Result> StartAsync(Guid doctorId, ClaimBody body, CancellationToken ct);
        Task<Result> VerifyAsync(Guid claimId, ClaimVerifyBody body, CancellationToken ct);
        Task<Result> ResendAsync(Guid claimId, CancellationToken ct);

        Task<List<ClaimRow>> ListAsync(string? view, CancellationToken ct);
        Task<Result> ApproveAsync(Guid claimId, string? note, string actor, CancellationToken ct);
        Task<Result> RejectAsync(Guid claimId, string? note, string actor, CancellationToken ct);
        Task<Result> SetOneHmsAsync(Guid claimId, string? status, string actor, CancellationToken ct);
        Task<List<LinkCandidate>> LinkCandidatesAsync(Guid doctorId, CancellationToken ct);
        Task<int> ExpireAsync(DateTime nowUtc, CancellationToken ct);
    }

    public class UnclaimedClaimService : IUnclaimedClaimService
    {
        public const string ApprovedTemplate = "claim_approved_en";
        private readonly AppDbContext _db;
        private readonly IWhatsAppMessagingService _whatsApp;
        private readonly ILogger<UnclaimedClaimService> _logger;
        private readonly IDoctorDekhoRefresher? _refresher;
        /// <summary>The clock (tests set it).</summary>
        public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public UnclaimedClaimService(AppDbContext db, IWhatsAppMessagingService whatsApp, ILogger<UnclaimedClaimService> logger, IDoctorDekhoRefresher? refresher = null)
        {
            _db = db;
            _whatsApp = whatsApp;
            _logger = logger;
            _refresher = refresher;
        }

        private async Task<List<UnclaimedClinic>> ClinicsOfAsync(Guid doctorId, CancellationToken ct)
        {
            var ids = await _db.UnclaimedChambers.AsNoTracking().Where(c => c.DoctorId == doctorId).OrderByDescending(c => c.IsPrimary).Select(c => c.ClinicId).ToListAsync(ct);
            var clinics = await _db.UnclaimedClinics.AsNoTracking().Where(c => ids.Contains(c.ClinicId)).ToListAsync(ct);
            return ids.Select(id => clinics.FirstOrDefault(c => c.ClinicId == id)).Where(c => c != null).Select(c => c!).ToList();
        }

        private async Task<bool> SendCodeAsync(DoctorClaim c, DateTime now)
        {
            var code = ClaimRules.NewCode();
            c.CodeHash = ClaimRules.HashCode(c.ClaimId, code);
            c.CodeExpiresAt = now + ClaimRules.CodeLife;
            c.CodeSends++;
            c.UpdatedAt = now;
            try
            {
                return await _whatsApp.SendOtpAsync(c.CodeSentTo!, code);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Claim code for {ClaimId} not sent", c.ClaimId);
                return false;
            }
        }

        // ---- Doctor Dekho ---------------------------------------------------------------------------------------------------

        public async Task<Result> StartAsync(Guid doctorId, ClaimBody b, CancellationToken ct)
        {
            var name = UnclaimedData.Cut(b.ClaimantName, 150);
            if (name == null) return Result.Bad("Please give your name.");
            var role = b.ClaimantRole == ClaimRules.RoleClinicStaff ? ClaimRules.RoleClinicStaff : ClaimRules.RoleDoctor;
            if (role == ClaimRules.RoleDoctor && string.IsNullOrWhiteSpace(b.RegistrationNumber)) return Result.Bad("Please give your registration number.");
            var doctor = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(d => d.DoctorId == doctorId, ct);
            if (doctor == null || doctor.Status != UnclaimedRules.DoctorPublished) return Result.Bad("This profile can't be claimed here.", 404);

            var now = Now();
            var since = now.AddDays(-1);
            if (await _db.DoctorClaims.CountAsync(c => c.DoctorId == doctorId && c.CreatedAt >= since, ct) >= ClaimRules.MaxClaimsPerDoctorPerDay)
                return Result.Bad("This profile has been claimed several times today. Please try again tomorrow, or wait for our call.", 429);

            var claim = new DoctorClaim
            {
                ClaimId = Guid.NewGuid(), DoctorId = doctorId, ClaimantName = name, ClaimantRole = role,
                RegistrationNumber = UnclaimedData.Cut(b.RegistrationNumber, 50), RegistrationCouncil = UnclaimedData.Cut(b.RegistrationCouncil, 100),
                RegistrationMatches = ClaimRules.RegistrationMatches(doctor.RegistrationNumber, b.RegistrationNumber),
                Corrections = UnclaimedData.Cut(b.Corrections, 1000), WantsOneHms = b.WantsOneHms, OneHmsStatus = b.WantsOneHms ? "interested" : null,
                CreatedAt = now, UpdatedAt = now,
            };
            claim.CodeSentTo = ClaimRules.CodeNumber(await ClinicsOfAsync(doctorId, ct));
            _db.DoctorClaims.Add(claim);
            if (claim.CodeSentTo == null)
            {
                claim.Status = ClaimRules.NeedsCall;
            }
            else
            {
                claim.Status = ClaimRules.CodeSent;
                if (!await SendCodeAsync(claim, now)) claim.Status = ClaimRules.NeedsCall;
            }
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new ClaimStarted(claim.ClaimId, claim.Status, claim.Status == ClaimRules.CodeSent ? UnclaimedRules.MaskMobile(claim.CodeSentTo) : null));
        }

        public async Task<Result> VerifyAsync(Guid claimId, ClaimVerifyBody b, CancellationToken ct)
        {
            var c = await _db.DoctorClaims.FirstOrDefaultAsync(x => x.ClaimId == claimId, ct);
            if (c == null) return Result.Bad("Claim not found.", 404);
            var now = Now();
            var check = ClaimRules.CheckCode(c, b.Code, now);
            c.UpdatedAt = now;
            switch (check)
            {
                case "ok":
                    c.Status = ClaimRules.Verified;
                    c.CodeVerifiedAt = now;
                    c.CodeHash = null;
                    c.RequestLinksConsent = b.RequestLinksConsent;
                    c.ConsentText = b.RequestLinksConsent ? ClaimRules.ConsentText : null;
                    await _db.SaveChangesAsync(ct);
                    return Result.Fine(new { status = c.Status });
                case "wrong":
                    if (c.CodeAttempts >= ClaimRules.MaxAttempts) { c.Status = ClaimRules.NeedsCall; c.CodeHash = null; }
                    await _db.SaveChangesAsync(ct);
                    return Result.Bad(c.CodeAttempts >= ClaimRules.MaxAttempts ? "Too many wrong codes. Our team will call the clinic instead." : "That code is not right. Please check and try again.");
                case "expired":
                    return Result.Bad("The code has expired. Ask for a new one.", 410);
                case "locked":
                    return Result.Bad("Too many wrong codes. Our team will call the clinic instead.", 429);
                default:
                    return Result.Bad("This claim is not waiting for a code.", 409);
            }
        }

        public async Task<Result> ResendAsync(Guid claimId, CancellationToken ct)
        {
            var c = await _db.DoctorClaims.FirstOrDefaultAsync(x => x.ClaimId == claimId, ct);
            if (c == null) return Result.Bad("Claim not found.", 404);
            var now = Now();
            if (!ClaimRules.CanResend(c, now)) return Result.Bad("Please wait a little before asking for another code.", 429);
            var sent = await SendCodeAsync(c, now);
            await _db.SaveChangesAsync(ct);
            return sent ? Result.Fine(new { sentTo = UnclaimedRules.MaskMobile(c.CodeSentTo) }) : Result.Bad("The code could not be sent. Our team will call the clinic.", 502);
        }

        // ---- CMS ------------------------------------------------------------------------------------------------------------

        public async Task<List<ClaimRow>> ListAsync(string? view, CancellationToken ct)
        {
            var q = _db.DoctorClaims.AsNoTracking();
            q = view switch
            {
                "approved" => q.Where(c => c.Status == ClaimRules.Approved),
                "rejected" => q.Where(c => c.Status == ClaimRules.Rejected || c.Status == ClaimRules.Expired),
                "hms" => q.Where(c => c.OneHmsStatus != null && c.OneHmsStatus != "joined" && c.OneHmsStatus != "not_now"),
                "waiting" => q.Where(c => c.Status == ClaimRules.CodeSent),
                _ => q.Where(c => c.Status == ClaimRules.Verified || c.Status == ClaimRules.NeedsCall),
            };
            var claims = await q.OrderByDescending(c => c.CreatedAt).Take(300).ToListAsync(ct);
            var doctorIds = claims.Select(c => c.DoctorId).Distinct().ToList();
            var doctors = await _db.UnclaimedDoctors.AsNoTracking().Where(d => doctorIds.Contains(d.DoctorId)).ToDictionaryAsync(d => d.DoctorId, ct);
            var rows = new List<ClaimRow>();
            foreach (var c in claims)
            {
                doctors.TryGetValue(c.DoctorId, out var d);
                var clinic = (await ClinicsOfAsync(c.DoctorId, ct)).FirstOrDefault();
                rows.Add(new ClaimRow
                {
                    ClaimId = c.ClaimId, DoctorId = c.DoctorId, DoctorName = d?.FullName ?? "", ClinicName = clinic?.Name, City = clinic?.City,
                    ClaimantName = c.ClaimantName, ClaimantRole = c.ClaimantRole, RegistrationNumber = c.RegistrationNumber, RegistrationCouncil = c.RegistrationCouncil,
                    OurRegistrationNumber = d?.RegistrationNumber, RegistrationMatches = c.RegistrationMatches, Corrections = c.Corrections,
                    WantsOneHms = c.WantsOneHms, OneHmsStatus = c.OneHmsStatus, CodeSentTo = c.CodeSentTo == null ? null : UnclaimedRules.MaskMobile(c.CodeSentTo),
                    CodeVerifiedAt = c.CodeVerifiedAt, RequestLinksConsent = c.RequestLinksConsent, Status = c.Status, ReviewedBy = c.ReviewedBy,
                    ReviewedAt = c.ReviewedAt, ReviewNote = c.ReviewNote, CreatedAt = c.CreatedAt, Claimed = d?.Status == UnclaimedRules.DoctorClaimed,
                });
            }
            return rows;
        }

        public async Task<Result> ApproveAsync(Guid claimId, string? note, string actor, CancellationToken ct)
        {
            var c = await _db.DoctorClaims.FirstOrDefaultAsync(x => x.ClaimId == claimId, ct);
            if (c == null) return Result.Bad("Claim not found.", 404);
            if (c.Status is not (ClaimRules.Verified or ClaimRules.NeedsCall)) return Result.Bad("Only a verified claim, or one waiting for a call, can be approved.", 409);
            var d = await _db.UnclaimedDoctors.FirstOrDefaultAsync(x => x.DoctorId == c.DoctorId, ct);
            if (d == null) return Result.Bad("Doctor not found.", 404);
            var now = Now();
            c.Status = ClaimRules.Approved;
            c.ReviewedBy = UnclaimedData.Cut(actor, 100);
            c.ReviewedAt = now;
            c.ReviewNote = UnclaimedData.Cut(note, 500);
            c.UpdatedAt = now;
            d.OwnerVerifiedAt = now;
            d.OwnerClaimId = c.ClaimId;
            d.UpdatedAt = now;
            d.UpdatedBy = actor;
            if (string.IsNullOrWhiteSpace(d.RegistrationNumber) && c.ClaimantRole == ClaimRules.RoleDoctor)
            {
                d.RegistrationNumber = c.RegistrationNumber;
                d.RegistrationCouncil = c.RegistrationCouncil;
            }

            // The clinic agreed (on the number the code went to) to receive request links.
            if (c.RequestLinksConsent && c.CodeSentTo != null)
            {
                var clinicIds = await _db.UnclaimedChambers.Where(x => x.DoctorId == d.DoctorId).Select(x => x.ClinicId).ToListAsync(ct);
                foreach (var clinic in await _db.UnclaimedClinics.Where(x => clinicIds.Contains(x.ClinicId)).ToListAsync(ct))
                {
                    var matches = UnclaimedRules.CleanMobile(clinic.WhatsAppNumber) == c.CodeSentTo || UnclaimedRules.CleanMobile(clinic.ReceptionPhone) == c.CodeSentTo;
                    if (!matches || clinic.WhatsAppOptedOutAt != null) continue;
                    clinic.WhatsAppOptIn = true;
                    clinic.WhatsAppNumber = c.CodeSentTo;
                    clinic.WhatsAppOptInAt ??= now;
                    clinic.WhatsAppOptInBy = UnclaimedData.Cut($"claim by {c.ClaimantName}", 100);
                    clinic.AcceptsRequests = true;
                    clinic.UpdatedAt = now;
                }
            }
            await _db.SaveChangesAsync(ct);

            // Profile claimed, with the clinic's 30-day numbers (counts only) and the 1HMS demo offer.
            if (c.CodeSentTo != null)
            {
                var since = now - UnclaimedRules.FlagWindow;
                var requests = await _db.AppointmentRequests.CountAsync(r => r.DoctorId == d.DoctorId && r.CreatedAt >= since, ct);
                var visits = await _db.AppointmentRequests.CountAsync(r => r.DoctorId == d.DoctorId && r.CreatedAt >= since && r.Status == UnclaimedRules.Visited, ct);
                var p = new List<KeyValuePair<string, string>>
                {
                    new("doctor_name", d.FullName), new("requests", requests.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new("visits", visits.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                };
                var sent = await _whatsApp.SendTemplateWithButtonsAsync(c.CodeSentTo, ApprovedTemplate, "en", p, Array.Empty<string>());
                if (!sent.Accepted) _logger.LogInformation("Claim approved message for {ClaimId} not accepted by WhatsApp", c.ClaimId);
            }
            if (_refresher != null) await _refresher.RefreshUnclaimedAsync(ct);
            return Result.Fine(new { status = c.Status });
        }

        public async Task<Result> RejectAsync(Guid claimId, string? note, string actor, CancellationToken ct)
        {
            var c = await _db.DoctorClaims.FirstOrDefaultAsync(x => x.ClaimId == claimId, ct);
            if (c == null) return Result.Bad("Claim not found.", 404);
            if (c.Status is ClaimRules.Approved or ClaimRules.Rejected) return Result.Bad("This claim is already decided.", 409);
            if (string.IsNullOrWhiteSpace(note)) return Result.Bad("Say why, for the record.");
            var now = Now();
            c.Status = ClaimRules.Rejected;
            c.ReviewedBy = UnclaimedData.Cut(actor, 100);
            c.ReviewedAt = now;
            c.ReviewNote = UnclaimedData.Cut(note, 500);
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { status = c.Status });
        }

        public async Task<Result> SetOneHmsAsync(Guid claimId, string? status, string actor, CancellationToken ct)
        {
            var c = await _db.DoctorClaims.FirstOrDefaultAsync(x => x.ClaimId == claimId, ct);
            if (c == null) return Result.Bad("Claim not found.", 404);
            if (!ClaimRules.OneHmsStatuses.Contains(status ?? "")) return Result.Bad("Unknown 1HMS status.");
            c.OneHmsStatus = status;
            c.UpdatedAt = Now();
            c.ReviewNote = UnclaimedData.Cut(string.Join(" · ", new[] { c.ReviewNote, $"1HMS: {status} ({actor})" }.Where(x => !string.IsNullOrWhiteSpace(x))), 500);
            await _db.SaveChangesAsync(ct);
            return Result.Fine(new { oneHmsStatus = c.OneHmsStatus });
        }

        /// <summary>1HMS doctors who could be this unclaimed doctor: at hospitals in the clinic's town (or the hospital the clinic is
        /// already linked to), scored by registration number and name. Never linked automatically.</summary>
        public async Task<List<LinkCandidate>> LinkCandidatesAsync(Guid doctorId, CancellationToken ct)
        {
            var d = await _db.UnclaimedDoctors.AsNoTracking().FirstOrDefaultAsync(x => x.DoctorId == doctorId, ct);
            if (d == null) return new();
            var claimReg = await _db.DoctorClaims.AsNoTracking().Where(c => c.DoctorId == doctorId && c.Status == ClaimRules.Approved)
                .Select(c => c.RegistrationNumber).FirstOrDefaultAsync(ct);
            var ourReg = d.RegistrationNumber ?? claimReg;
            var clinics = await ClinicsOfAsync(doctorId, ct);
            var cities = clinics.Select(c => c.City).Distinct().ToList();
            var linked = clinics.Where(c => c.LinkedHospitalId != null).Select(c => c.LinkedHospitalId!.Value).ToList();
            var hospitals = await _db.Hospitals.AsNoTracking().Where(h => h.IsActive && !h.IsArchived && (cities.Contains(h.City) || linked.Contains(h.HospitalID)))
                .Select(h => new { h.HospitalID, h.Name, h.City }).ToListAsync(ct);
            var hospitalIds = hospitals.Select(h => h.HospitalID).ToList();
            var doctors = await _db.Doctors.AsNoTracking().Where(x => x.HospitalId != null && hospitalIds.Contains(x.HospitalId.Value))
                .Select(x => new { x.DoctorID, x.HospitalId, x.LicenseNumber, Name = x.User.UserProfiles.Select(p => p.FullName).FirstOrDefault() })
                .Take(2000).ToListAsync(ct);
            return doctors.Select(x =>
            {
                var h = hospitals.First(y => y.HospitalID == x.HospitalId);
                var regMatch = ClaimRules.RegistrationMatches(ourReg, x.LicenseNumber) == true;
                var nameScore = DoctorNameMatcher.Score(d.FullName, x.Name);
                return new LinkCandidate
                {
                    DoctorId = x.DoctorID, Name = x.Name ?? "Doctor", HospitalName = h.Name, City = h.City, LicenseNumber = x.LicenseNumber,
                    RegistrationMatches = regMatch, NameScore = nameScore, Score = (regMatch ? 1 : 0) + nameScore,
                };
            })
            .Where(x => x.RegistrationMatches || x.NameScore >= 0.6)
            .OrderByDescending(x => x.Score).Take(5).ToList();
        }

        public async Task<int> ExpireAsync(DateTime nowUtc, CancellationToken ct)
        {
            var cutoff = nowUtc - ClaimRules.ClaimLife;
            var old = await _db.DoctorClaims.Where(c => c.Status == ClaimRules.CodeSent && c.CreatedAt < cutoff).Take(500).ToListAsync(ct);
            foreach (var c in old) { c.Status = ClaimRules.Expired; c.CodeHash = null; c.UpdatedAt = nowUtc; }
            return old.Count;
        }
    }
}
