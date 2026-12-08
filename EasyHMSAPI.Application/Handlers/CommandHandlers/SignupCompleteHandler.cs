using EasyHMSAPI.Application.RequestModels.CommandRequestModel;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// POST auth/signup/complete (decision B26): the one call that creates the account. It needs the signup token from
    /// auth/signup/otp/verify, and in ONE transaction creates the user, role, profile and history (the existing registration code),
    /// makes the account Active with its email and password, creates the clinic (the existing hospital registration code), and deletes
    /// the PendingSignups row. If any part fails, nothing is saved. The mobile number comes from the token, never from the request.
    ///
    /// A retry after a lost answer: the token is single-use because the row is deleted with the account. When the row is gone and the
    /// account exists, the answer is AlreadyCreated and the web app sends the person to the login page.
    /// </summary>
    public class SignupCompleteHandler : IRequestHandler<SignupCompleteRequestModel, SignupCompleteResponseModel>
    {
        private static readonly Regex LetterAndDigit = new(@"^(?=.*[A-Za-z])(?=.*\d).{8,}$", RegexOptions.Compiled);

        private readonly AppDbContext _context;
        private readonly IMediator _mediator;
        private readonly ISignupTokenService _signupTokens;
        private readonly IJwtAuthService _jwtAuthService;
        private readonly ILogger<SignupCompleteHandler> _logger;

        public SignupCompleteHandler(AppDbContext context, IMediator mediator, ISignupTokenService signupTokens, IJwtAuthService jwtAuthService, ILogger<SignupCompleteHandler> logger)
        {
            _context = context;
            _mediator = mediator;
            _signupTokens = signupTokens;
            _jwtAuthService = jwtAuthService;
            _logger = logger;
        }

        public async Task<SignupCompleteResponseModel> Handle(SignupCompleteRequestModel request, CancellationToken cancellationToken)
        {
            var proof = _signupTokens.Validate(request.SignupToken);
            if (proof == null)
                return new SignupCompleteResponseModel { Success = false, TokenInvalid = true, Message = "Your mobile number check has expired. Please verify your number again." };
            var (mobile, tokenId) = proof.Value;

            var pending = await _context.PendingSignups.FirstOrDefaultAsync(p => p.MobileNumber == mobile, cancellationToken);
            var userExists = await _context.Users.AsNoTracking().AnyAsync(u => u.MobileNumber == mobile, cancellationToken);

            if (pending == null)
            {
                // No pending row: either this very sign-up was already saved (the answer was lost) or the row was purged.
                return userExists
                    ? new SignupCompleteResponseModel { Success = false, AlreadyCreated = true, Message = "Your account was created. Please sign in." }
                    : new SignupCompleteResponseModel { Success = false, TokenInvalid = true, Message = "Your mobile number check has expired. Please verify your number again." };
            }
            if (pending.TokenId != tokenId || pending.VerifiedAt == null)
                return new SignupCompleteResponseModel { Success = false, TokenInvalid = true, Message = "Your mobile number check has expired. Please verify your number again." };
            if (userExists)
                return new SignupCompleteResponseModel { Success = false, Message = "User with this mobile number already exists." };

            var invalid = Validate(request);
            if (invalid != null)
                return new SignupCompleteResponseModel { Success = false, Message = invalid };

            // Practice details belong to a doctor; an Admin sign-up saves none of them.
            var treatsPatients = string.Equals(request.Role!.Trim(), "AdminDoctor", StringComparison.OrdinalIgnoreCase);
            if (treatsPatients)
            {
                var badPractice = await ValidatePracticeAsync(request, cancellationToken);
                if (badPractice != null)
                    return new SignupCompleteResponseModel { Success = false, Message = badPractice };
            }
            var degree = treatsPatients ? CleanDegree(request.Degree) : null;

            var email = request.Email!.Trim().ToLowerInvariant();
            if (await _context.Users.AsNoTracking().AnyAsync(u => u.Email == email, cancellationToken))
                return new SignupCompleteResponseModel { Success = false, Message = "Email is already in use by another user." };

            var fullName = request.FullName!.Trim();
            var strategy = _context.Database.CreateExecutionStrategy();
            try
            {
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await _context.Database.BeginTransactionAsync(cancellationToken);
                    try
                    {
                        var registered = await _mediator.Send(new UserRegistrationRequestModel { MobileNumber = mobile, Roles = request.Role!.Trim(), FullName = fullName }, cancellationToken);
                        if (!registered.Success || registered.UserId == null)
                        {
                            await tx.RollbackAsync(cancellationToken);
                            _context.ChangeTracker.Clear();
                            return new SignupCompleteResponseModel { Success = false, Message = registered.Message ?? "Could not create the account." };
                        }
                        var userId = registered.UserId.Value;

                        // The number is proved by the code, so the account starts Active, with its email and password.
                        var now = DateTime.UtcNow;
                        var user = await _context.Users.FirstAsync(u => u.UserID == userId, cancellationToken);
                        var auth = await _context.UserAuths.FirstAsync(a => a.UserID == userId, cancellationToken);
                        var profile = await _context.UserProfiles.FirstOrDefaultAsync(p => p.UserID == userId, cancellationToken);
                        user.Email = email;
                        user.UserStatusId = (int)UserStatusEnum.Active;
                        auth.UserStatusId = (int)UserStatusEnum.Active;
                        auth.IsLocked = false;
                        auth.IsOtpUsed = true;
                        auth.HashedPassword = PasswordHasher.Hash(request.Password!);
                        auth.PasswordSetAt = now;
                        if (profile != null) profile.UserStatusId = (int)UserStatusEnum.Active;
                        _context.UserHistories.Add(new UserHistory { UserId = userId, UserStatusId = (int)UserStatusEnum.Active, UpdatedBy = userId, UpdatedDate = now });
                        await _context.SaveChangesAsync(cancellationToken);

                        var hospital = await _mediator.Send(new HospitalRegisterRequestModel
                        {
                            UserId = userId,
                            Name = request.HospitalName!.Trim(),
                            Type = request.HospitalType!.Trim(),
                            RegistrationNumber = request.RegistrationNumber,
                            Email = email,
                            Contact = string.IsNullOrWhiteSpace(request.Contact) ? mobile : request.Contact.Trim(),
                            Location = request.Location ?? string.Empty,
                            City = request.City ?? string.Empty,
                            State = request.State ?? string.Empty,
                            Country = request.Country ?? string.Empty,
                            Pincode = request.Pincode ?? string.Empty,
                            TimeZone = request.TimeZone,
                            Latitude = request.Latitude,
                            Longitude = request.Longitude,
                            GstIn = request.GstIn,
                            ReferralCode = request.ReferralCode,
                            LoggedInUserName = fullName,
                            DepartmentId = treatsPatients ? request.DepartmentId : null,
                            SpecializationId = treatsPatients ? request.SpecializationId : null,
                            Degree = degree,
                            ConsultationFee = treatsPatients ? request.ConsultationFee : null,
                        }, cancellationToken);
                        if (!hospital.Success || hospital.HospitalId == null)
                        {
                            await tx.RollbackAsync(cancellationToken);
                            _context.ChangeTracker.Clear();
                            return new SignupCompleteResponseModel { Success = false, Message = hospital.Message ?? "Could not save the clinic." };
                        }

                        // The signup token is spent: no pending row, and the account now exists.
                        var spent = await _context.PendingSignups.FirstOrDefaultAsync(p => p.MobileNumber == mobile, cancellationToken);
                        if (spent != null) _context.PendingSignups.Remove(spent);
                        await _context.SaveChangesAsync(cancellationToken);

                        await tx.CommitAsync(cancellationToken);

                        var accessToken = _jwtAuthService.GenerateJwtToken(new List<Claim>
                        {
                            new Claim(ClaimTypes.MobilePhone, mobile),
                            new Claim("userId", userId.ToString()),
                        });
                        return new SignupCompleteResponseModel
                        {
                            Success = true,
                            Message = "Sign-up complete.",
                            UserId = userId,
                            AccessToken = accessToken,
                            HospitalId = hospital.HospitalId,
                            ReferralCodeApplied = hospital.ReferralCodeApplied,
                            ReferralCodeMessage = hospital.ReferralCodeMessage,
                        };
                    }
                    catch
                    {
                        // Undo everything and forget the unsaved rows, so a retry (the execution strategy may run this block again) starts clean.
                        try { await tx.RollbackAsync(CancellationToken.None); } catch { /* the failure that matters is rethrown below */ }
                        _context.ChangeTracker.Clear();
                        throw;
                    }
                });
            }
            catch (DbUpdateException ex)
            {
                // Typically two taps at the same moment: the other one won. Nothing from this attempt was saved.
                _logger.LogWarning(ex, "Sign-up complete failed on save; rolled back");
                return new SignupCompleteResponseModel { Success = false, Message = "Could not finish sign-up. Please try again." };
            }
        }

        private const int MaxDegreeLength = 150;      // Doctors.Qualification
        private const decimal MaxConsultationFee = 99999m;

        /// <summary>"MBBS ,MD" becomes "MBBS, MD", the shape the doctor profile saves. Null when empty.</summary>
        private static string? CleanDegree(string? degree)
        {
            var parts = (degree ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length == 0 ? null : string.Join(", ", parts);
        }

        /// <summary>
        /// The first thing wrong with the practice details that were sent, or null. Only the shared (not hospital-owned,
        /// not user-typed) departments and specialities offered by auth/signup/practice-options are accepted.
        /// </summary>
        private async Task<string?> ValidatePracticeAsync(SignupCompleteRequestModel r, CancellationToken cancellationToken)
        {
            if (CleanDegree(r.Degree)?.Length > MaxDegreeLength) return "Degree is too long (150 characters at most).";
            if (r.ConsultationFee is { } fee && (fee <= 0 || fee > MaxConsultationFee || fee != decimal.Truncate(fee)))
                return "Enter the consultation fee in whole rupees, from 1 to 99999.";

            if (r.DepartmentId == null)
                return r.SpecializationId == null ? null : "Choose a department for this speciality.";

            var departmentOk = await _context.Departments.AsNoTracking().AnyAsync(
                d => d.DepartmentID == r.DepartmentId && d.HospitalID == null && d.CreatedByUserID == null && d.IsActive, cancellationToken);
            if (!departmentOk) return "Choose a department from the list.";

            if (r.SpecializationId != null)
            {
                var specialityOk = await _context.Specializations.AsNoTracking().AnyAsync(
                    s => s.SpecializationID == r.SpecializationId && s.DepartmentID == r.DepartmentId
                         && s.HospitalID == null && s.CreatedByUserID == null && s.IsActive, cancellationToken);
                if (!specialityOk) return "Choose a speciality from the list.";
            }
            return null;
        }

        /// <summary>The first thing wrong with the request, or null.</summary>
        private static string? Validate(SignupCompleteRequestModel r)
        {
            var name = r.FullName?.Trim();
            if (string.IsNullOrEmpty(name)) return "Your name is required.";
            if (name.Length < 2 || name.Length > 100) return "Enter your full name (2 to 100 characters).";
            if (!UserRegistrationHandler.SignUpRoles.Contains(r.Role?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)) return "Invalid role specified.";
            if (string.IsNullOrWhiteSpace(r.Email) || !r.Email.Contains('@')) return "Email cannot be empty.";
            if (string.IsNullOrEmpty(r.Password)) return "Password cannot be empty";
            if (!LetterAndDigit.IsMatch(r.Password)) return "Use at least 8 characters with a letter and a number.";
            if (string.IsNullOrWhiteSpace(r.HospitalName) || string.IsNullOrWhiteSpace(r.HospitalType)) return "Clinic name and type are required.";
            if (r.Latitude.HasValue != r.Longitude.HasValue) return "The hospital location must have a valid latitude (-90 to 90) and longitude (-180 to 180).";
            return null;
        }
    }
}
