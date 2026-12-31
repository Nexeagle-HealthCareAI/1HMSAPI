using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// A contributor fills in their profile after the first sign-in. INVITED becomes PENDING (waiting for the team to check
    /// the registration). A VERIFIED doctor who changes the registration number, council or year goes back to PENDING,
    /// so the badge never carries a registration nobody checked.
    /// </summary>
    public class RegisterContributorHandler : IRequestHandler<RegisterContributorRequestModel, RegisterContributorResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IHealthWikiNotifier _notifier;

        public RegisterContributorHandler(AppDbContext context, IHealthWikiNotifier notifier)
        {
            _context = context;
            _notifier = notifier;
        }

        public async Task<RegisterContributorResponseModel> Handle(RegisterContributorRequestModel r, CancellationToken ct)
        {
            var c = await _context.HealthWikiContributors.FirstOrDefaultAsync(x => x.ContributorId == r.ContributorId, ct);
            if (c == null) return RegisterContributorResponseModel.Fail(404, "Profile not found.");
            if (c.Status == HealthWikiContributor.StatusRejected) return RegisterContributorResponseModel.Fail(403, "This account cannot be changed.");
            if (c.Type is HealthWikiContributor.TypeHospitalDoctor or HealthWikiContributor.TypeStaff)
                return RegisterContributorResponseModel.Fail(403, "Hospital doctors and NexEagle staff use the EasyHMS app and the CMS.");

            var doctor = HealthArticleRules.IsDoctorType(c.Type);
            var name = r.FullName?.Trim();
            if (string.IsNullOrEmpty(name)) return RegisterContributorResponseModel.Fail(400, "Enter your full name.");
            if (name.Length > 200) return RegisterContributorResponseModel.Fail(400, "Your name is too long (max 200 characters).");
            if (!r.Consent) return RegisterContributorResponseModel.Fail(400, "Please confirm the consent.");
            if (!ContributorPortalRules.IsHttpsOrEmpty(r.PhotoUrl)) return RegisterContributorResponseModel.Fail(400, "The photo must be an https link.");
            var bio = Clean(r.Bio, 1000);
            if (r.Bio != null && bio == null && r.Bio.Trim().Length > 1000) return RegisterContributorResponseModel.Fail(400, "The bio is too long (max 1000 characters).");

            int? year = null;
            string? regNo = null, council = null, speciality = null, qualification = null;
            if (doctor)
            {
                regNo = Clean(r.RegistrationNumber, 50);
                council = Clean(r.RegistrationCouncil, 150);
                speciality = Clean(r.Speciality, 150);
                qualification = Clean(r.Qualification, 200);
                if (regNo == null || council == null) return RegisterContributorResponseModel.Fail(400, "Registration number and council are required for doctors.");
                if (speciality == null || qualification == null) return RegisterContributorResponseModel.Fail(400, "Enter your speciality and qualification.");
                if (!ContributorPortalRules.TryParseRegistrationYear(r.RegistrationYear, out var y))
                    return RegisterContributorResponseModel.Fail(400, $"Enter the year of registration ({ContributorPortalRules.MinRegistrationYear} to {DateTime.UtcNow.Year}).");
                year = y;
            }
            else if (Clean(r.RoleTitle, 150) == null)
            {
                return RegisterContributorResponseModel.Fail(400, "Enter your job title.");
            }

            var firstRegistration = c.Status == HealthWikiContributor.StatusInvited;
            var registrationChanged = doctor && (c.RegistrationNumber != regNo || c.RegistrationCouncil != council || c.RegistrationYear != year);
            var now = DateTime.UtcNow;

            c.FullName = name;
            c.PhotoUrl = Clean(r.PhotoUrl, 500);
            c.Bio = bio;
            c.Speciality = speciality;
            c.Qualification = qualification;
            c.RegistrationNumber = regNo;
            c.RegistrationCouncil = council;
            c.RegistrationYear = year;
            c.RoleTitle = doctor ? null : Clean(r.RoleTitle, 150);
            c.Organisation = doctor ? null : Clean(r.Organisation, 200);
            c.FieldOfWork = doctor ? null : Clean(r.FieldOfWork, 300);
            // An older page does not send it: what is saved then stays.
            if (doctor) c.Profession = null;
            else if (r.Profession != null) c.Profession = ContributorPortalRules.NormalizeProfession(r.Profession);
            c.ConsentAt = now;
            c.ConsentVersion = ContributorPortalRules.ConsentVersion;
            c.UpdatedAt = now;

            if (c.Status == HealthWikiContributor.StatusInvited)
                c.Status = HealthWikiContributor.StatusPending;
            else if (c.Status == HealthWikiContributor.StatusVerified && registrationChanged)
            {
                c.Status = HealthWikiContributor.StatusPending;
                c.VerifiedAt = null;
                c.VerifiedBy = null;
            }

            HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityContributor, c.ContributorId, "REGISTERED", HealthWikiAudit.ActorContributor, c.FullName,
                registrationChanged && c.Status == HealthWikiContributor.StatusPending ? "Registration details changed" : null);
            await _context.SaveChangesAsync(ct);
            // Only the first time: someone changing their bio later does not get "thank you for joining" again (N15).
            if (firstRegistration) await _notifier.RegistrationReceivedAsync(c, ct);
            return RegisterContributorResponseModel.Ok(ContributorPortalMapper.ToMe(c));
        }

        private static string? Clean(string? value, int max)
        {
            var v = value?.Trim();
            return string.IsNullOrEmpty(v) || v.Length > max ? null : v;
        }
    }

    /// <summary>
    /// A contributor edits what readers see on their public page: photo, bio and links (LinkedIn, ORCID, Google Scholar, website).
    /// Open to every kind of contributor, hospital doctors included, once the profile exists. It never touches the name, the
    /// registration or the status, so it cannot change who is verified. A field left out is not changed; an empty one is cleared.
    /// </summary>
    /// <summary>
    /// A signed-in contributor proves an email with a code and can then sign in with it too. The code comes from otp/send for that
    /// email and is checked the way sign-in checks it. An email that already signs in to another account is refused: accounts are
    /// never merged. A wrong code answers 400, not 401: the person is signed in, and 401 would tell Doctor Dekho their session had ended.
    /// </summary>
    public class LinkContributorEmailHandler : IRequestHandler<LinkContributorEmailRequestModel, RegisterContributorResponseModel>
    {
        private const string WrongCode = "That code is wrong or has expired. Request a new one.";
        private readonly AppDbContext _context;
        private readonly IConfiguration _configuration;

        public LinkContributorEmailHandler(AppDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        public async Task<RegisterContributorResponseModel> Handle(LinkContributorEmailRequestModel r, CancellationToken ct)
        {
            var email = ContributorSecurity.NormalizeEmail(r.Email);
            var code = new string((r.Code ?? string.Empty).Where(char.IsDigit).ToArray());
            if (email == null) return RegisterContributorResponseModel.Fail(400, "Enter a valid email address.");
            if (code.Length != ContributorSecurity.OtpLength) return RegisterContributorResponseModel.Fail(400, WrongCode);
            var secret = ContributorOtpSendHandler.OtpSecret(_configuration);
            if (secret == null) return RegisterContributorResponseModel.Fail(503, "This is not available right now.");

            var c = await _context.HealthWikiContributors.FirstOrDefaultAsync(x => x.ContributorId == r.ContributorId, ct);
            if (c == null) return RegisterContributorResponseModel.Fail(404, "Profile not found.");
            if (c.Status == HealthWikiContributor.StatusRejected) return RegisterContributorResponseModel.Fail(403, "This account cannot be changed.");

            var now = DateTime.UtcNow;
            var otp = await _context.ContributorOtps.Where(o => o.Email == email && o.ConsumedAt == null && o.ExpiresAt > now)
                .OrderByDescending(o => o.CreatedAt).FirstOrDefaultAsync(ct);
            if (otp == null) return RegisterContributorResponseModel.Fail(400, WrongCode);
            if (otp.Attempts >= ContributorSecurity.MaxOtpAttempts || !ContributorSecurity.OtpMatches(otp.CodeHash, email, code, secret))
            {
                otp.Attempts++;
                if (otp.Attempts >= ContributorSecurity.MaxOtpAttempts) otp.ConsumedAt = now;
                await _context.SaveChangesAsync(ct);
                return RegisterContributorResponseModel.Fail(400, WrongCode);
            }
            otp.ConsumedAt = now;

            if (await _context.HealthWikiContributors.AnyAsync(x => x.LoginEmail == email && x.ContributorId != c.ContributorId, ct))
            {
                await _context.SaveChangesAsync(ct);
                return RegisterContributorResponseModel.Fail(409, "That email already signs in to another Health Wiki account. Use a different email.");
            }

            c.LoginEmail = email;
            if (string.IsNullOrWhiteSpace(c.Email)) c.Email = email;
            c.UpdatedAt = now;
            HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityContributor, c.ContributorId, "LOGIN_EMAIL_SET", HealthWikiAudit.ActorContributor, c.FullName, "Added an email to sign in with.");
            try { await _context.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return RegisterContributorResponseModel.Fail(409, "That email already signs in to another Health Wiki account. Use a different email."); }
            return RegisterContributorResponseModel.Ok(ContributorPortalMapper.ToMe(c));
        }
    }

    public class UpdateContributorProfileHandler : IRequestHandler<UpdateContributorProfileRequestModel, RegisterContributorResponseModel>
    {
        private readonly AppDbContext _context;

        public UpdateContributorProfileHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<RegisterContributorResponseModel> Handle(UpdateContributorProfileRequestModel r, CancellationToken ct)
        {
            var c = await _context.HealthWikiContributors.FirstOrDefaultAsync(x => x.ContributorId == r.ContributorId, ct);
            if (c == null) return RegisterContributorResponseModel.Fail(404, "Profile not found.");
            if (c.Status == HealthWikiContributor.StatusRejected) return RegisterContributorResponseModel.Fail(403, "This account cannot be changed.");
            if (c.Status == HealthWikiContributor.StatusInvited) return RegisterContributorResponseModel.Fail(409, "Finish your profile first.");

            if (r.PhotoUrl != null)
            {
                var photo = r.PhotoUrl.Trim();
                if (photo.Length > 0 && !HealthArticleRules.IsHttpsUrl(photo)) return RegisterContributorResponseModel.Fail(400, "The photo must be an https link.");
                c.PhotoUrl = photo.Length == 0 ? null : photo;
            }
            if (r.Bio != null)
            {
                var bio = r.Bio.Trim();
                if (bio.Length > ContributorPortalRules.MaxBioLength)
                    return RegisterContributorResponseModel.Fail(400, $"The bio is too long (max {ContributorPortalRules.MaxBioLength} characters).");
                c.Bio = bio.Length == 0 ? null : bio;
            }
            if (r.LinkedInUrl != null)
            {
                var v = r.LinkedInUrl.Trim();
                var url = ContributorPortalRules.NormalizeProfileUrl(v, "linkedin.com");
                if (v.Length > 0 && url == null) return RegisterContributorResponseModel.Fail(400, "Enter your LinkedIn address, for example https://www.linkedin.com/in/your-name.");
                c.LinkedInUrl = url;
            }
            if (r.OrcidId != null)
            {
                var v = r.OrcidId.Trim();
                var id = ContributorPortalRules.NormalizeOrcid(v);
                if (v.Length > 0 && id == null) return RegisterContributorResponseModel.Fail(400, "That ORCID iD does not look right. It has 16 characters, for example 0000-0002-1825-0097.");
                c.OrcidId = id;
            }
            if (r.ScholarUrl != null)
            {
                var v = r.ScholarUrl.Trim();
                var url = ContributorPortalRules.NormalizeScholarUrl(v);
                if (v.Length > 0 && url == null) return RegisterContributorResponseModel.Fail(400, "Enter the address of your Google Scholar profile (it starts with https://scholar.google).");
                c.ScholarUrl = url;
            }
            if (r.WebsiteUrl != null)
            {
                var v = r.WebsiteUrl.Trim();
                var url = ContributorPortalRules.NormalizeProfileUrl(v);
                if (v.Length > 0 && url == null) return RegisterContributorResponseModel.Fail(400, "Enter a website address that starts with https://.");
                c.WebsiteUrl = url;
            }

            c.UpdatedAt = DateTime.UtcNow;
            HealthWikiAuditLog.Add(_context, HealthWikiAudit.EntityContributor, c.ContributorId, "PROFILE_UPDATED", HealthWikiAudit.ActorContributor, c.FullName, null);
            await _context.SaveChangesAsync(ct);
            return RegisterContributorResponseModel.Ok(ContributorPortalMapper.ToMe(c));
        }
    }

    public class GetContributorMeHandler : IRequestHandler<GetContributorMeRequestModel, GetContributorMeResponseModel>
    {
        private readonly AppDbContext _context;

        public GetContributorMeHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<GetContributorMeResponseModel> Handle(GetContributorMeRequestModel request, CancellationToken ct)
        {
            var c = await _context.HealthWikiContributors.AsNoTracking().FirstOrDefaultAsync(x => x.ContributorId == request.ContributorId, ct);
            return c == null ? GetContributorMeResponseModel.Fail(404, "Profile not found.") : GetContributorMeResponseModel.Ok(ContributorPortalMapper.ToMe(c));
        }
    }
}
