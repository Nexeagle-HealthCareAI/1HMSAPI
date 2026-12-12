using EasyHMSAPI.Application.RequestModels.CommandRequestModel;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Text.Json;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    public class HospitalRegisterHandler : IRequestHandler<HospitalRegisterRequestModel, HospitalRegisterResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<HospitalRegisterHandler> _logger;

        public HospitalRegisterHandler(AppDbContext context, IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<HospitalRegisterHandler> logger)
        {
            _context = context;
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _logger = logger;
        }

        private class ValidateReferralCodeResponse
        {
            public bool Valid { get; set; }
            public string? Message { get; set; }
            public string? RewardKind { get; set; }
            public decimal? RewardValue { get; set; }
            public string? ReferralCodeTypeName { get; set; }
        }

        // Server-to-server call to CMSAPI's referral code catalog, same X-Service-Key convention
        // SubscriptionController.GetPlans already uses. Never throws -- an invalid code, or CMS
        // being unreachable, must never block hospital registration; the caller just gets back a
        // "not applied" result with an explanatory message.
        private async Task<ValidateReferralCodeResponse> ValidateReferralCodeAsync(string referralCode, CancellationToken cancellationToken)
        {
            var baseUrl = _configuration["Cms:BaseUrl"];
            var serviceKey = _configuration["Cms:ServiceApiKey"];
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(serviceKey))
            {
                _logger.LogError("Cms:BaseUrl or Cms:ServiceApiKey is not configured; cannot validate referral code.");
                return new ValidateReferralCodeResponse { Valid = false, Message = "Referral codes are not available right now." };
            }

            try
            {
                var client = _httpClientFactory.CreateClient();
                var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/v1/ReferralCodes/service/validate?code={Uri.EscapeDataString(referralCode)}");
                request.Headers.Add("X-Service-Key", serviceKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var response = await client.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Referral code validation request failed with {StatusCode}.", response.StatusCode);
                    return new ValidateReferralCodeResponse { Valid = false, Message = "Referral code could not be verified." };
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<ValidateReferralCodeResponse>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return result ?? new ValidateReferralCodeResponse { Valid = false, Message = "Referral code could not be verified." };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error validating referral code with CMS.");
                return new ValidateReferralCodeResponse { Valid = false, Message = "Referral code could not be verified." };
            }
        }

        public async Task<HospitalRegisterResponseModel> Handle(HospitalRegisterRequestModel request, CancellationToken cancellationToken)
        {
            var user = await _context.Users
                .Where(u => u.UserID == request.UserId && u.UserStatusId != (int)UserStatusEnum.Revoked)
                .FirstOrDefaultAsync(cancellationToken);

            if (user == null)
            {
                return new HospitalRegisterResponseModel
                {
                    Success = false,
                    Message = "User not found.",
                    HospitalId = null,
                    HospitalUserId = null
                };
            }
            else if (request.Latitude.HasValue != request.Longitude.HasValue
                     || (request.Latitude.HasValue && (request.Latitude < -90m || request.Latitude > 90m || request.Longitude < -180m || request.Longitude > 180m)))
            {
                return new HospitalRegisterResponseModel
                {
                    Success = false,
                    Message = "The hospital location must have a valid latitude (-90 to 90) and longitude (-180 to 180).",
                    HospitalId = null,
                    HospitalUserId = null
                };
            }
            else
            {
                // Chain onboarding: only the chain owner may add a hospital into their chain.
                if (request.ChainId.HasValue)
                {
                    var chain = await _context.HospitalChains
                        .FirstOrDefaultAsync(c => c.ChainId == request.ChainId.Value, cancellationToken);
                    if (chain == null)
                        return new HospitalRegisterResponseModel { Success = false, Message = "Chain not found.", HospitalId = null, HospitalUserId = null };
                    if (chain.OwnerUserId != request.UserId)
                        return new HospitalRegisterResponseModel { Success = false, Message = "You are not the owner of this chain.", HospitalId = null, HospitalUserId = null };
                }
                var hospitalId = Guid.NewGuid();
                var hospital = new Hospital
                {
                    ChainId = request.ChainId,
                    HospitalID = hospitalId,
                    Name = request.Name ?? string.Empty,
                    Type = request.Type ?? string.Empty,
                    Email = request.Email ?? string.Empty,
                    Contact = request.Contact ?? string.Empty,
                    Location = request.Location ?? string.Empty,
                    City = request.City ?? string.Empty,
                    State = request.State ?? string.Empty,
                    Country = request.Country ?? string.Empty,
                    Pincode = request.Pincode ?? string.Empty,
                    RegistrationNumber = request.RegistrationNumber ?? string.Empty,
                    CreatedByUserID = request.UserId,
                    CreatedAt = DateTime.UtcNow,
                    LastUpdatedAt = DateTime.UtcNow,
                    TimeZone = request.TimeZone ?? string.Empty,
                    Latitude = request.Latitude,
                    Longitude = request.Longitude,
                    GSTIN = request.GstIn ?? string.Empty,
                    PAN = request.PanNumber ?? string.Empty,
                    NABH_NABL = request.NabhNabl ?? string.Empty
                };
                hospital.HospitalCode = await HospitalCodeHelper.GenerateUniqueCodeAsync(_context, cancellationToken);
                _context.Hospitals.Add(hospital);

                var employeeId = await _context.UserProfiles
                    .Where(up => up.UserID == request.UserId)
                    .Select(up => up.EmployeeID)
                    .FirstOrDefaultAsync(cancellationToken);

                var hospitalUser = new HospitalUser
                {
                    HospitalUserID = Guid.NewGuid(),
                    HospitalID = hospitalId,
                    UserID = request.UserId,
                    EmployeeID = employeeId ?? string.Empty,
                    // The owner's first hospital is primary; hospitals onboarded into a chain are not.
                    IsPrimary = !request.ChainId.HasValue,
                    CreatedAt = DateTime.UtcNow
                };
                _context.HospitalUsers.Add(hospitalUser);
                
                int isBasicInfoComplete = (!string.IsNullOrEmpty(hospital.Name) && !string.IsNullOrEmpty(hospital.Type)) ? 1 : 0;
                int isContactInfoComplete = (!string.IsNullOrEmpty(hospital.Contact) && !string.IsNullOrEmpty(hospital.Email)) ? 1 : 0;
                int isLocationInfoComplete = (!string.IsNullOrEmpty(hospital.Location) && !string.IsNullOrEmpty(hospital.City) && !string.IsNullOrEmpty(hospital.State) && !string.IsNullOrEmpty(hospital.Country) && !string.IsNullOrEmpty(hospital.Pincode)) ? 1 : 0;
                int totalCompletedSections = isBasicInfoComplete + isContactInfoComplete + isLocationInfoComplete;
                int profileCompletionPercent = (int)((totalCompletedSections / 3.0) * 100);

                var hospitalProfileStatus = new HospitalProfileStatus
                {
                    HospitalID = hospitalId,
                    IsBasicInfoComplete = isBasicInfoComplete == 1,
                    IsContactInfoComplete = isContactInfoComplete == 1,
                    IsLocationInfoComplete = isLocationInfoComplete == 1,
                    
                    ProfileCompletionPercent = profileCompletionPercent,
                    LastUpdatedAt = DateTime.UtcNow
                };
                _context.HospitalProfileStatuses.Add(hospitalProfileStatus);

                var invoiceSetting = new InvoicePrintSettings
                {
                    InvoicePrintId = Guid.NewGuid(),
                    HospitalId = hospitalId,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    CreatedByUserId = request.UserId
                };
                _context.InvoicePrintSettings.Add(invoiceSetting);

                var billingPolicy = new BillingPolicy
                {
                    BillingPolicyId = Guid.NewGuid(),
                    HospitalId = hospitalId,
                    CreatedAt = DateTime.UtcNow,
                    CreatedBy = request.LoggedInUserName,
                    UpdatedAt = DateTime.UtcNow,
                    UpdatedBy = request.LoggedInUserName
                };
                _context.BillingPolicy.Add(billingPolicy);

                // --- Add/Update UserRoles with hospitalId ---
                // Only for a first/standalone hospital. For a chain onboarding we must NOT move the
                // owner's existing role onto the new hospital (per-hospital roles arrive in a later phase).
                if (!request.ChainId.HasValue)
                {
                    var userRole = await _context.UserRoles
                        .Include(ur => ur.Role)
                        .FirstOrDefaultAsync(ur => ur.UserID == request.UserId, cancellationToken);
                    if (userRole != null && userRole.Role != null
                        && (userRole.Role.HospitalID == null || userRole.Role.HospitalID == Guid.Empty))
                    {
                        // BUG FIX: this used to mutate userRole.Role.HospitalID directly. That Role row
                        // is a shared global template -- every user who registers with this RoleName
                        // (UserRegistrationHandler.cs) gets linked to the SAME row -- so mutating it in
                        // place silently "hijacked" the global role for whichever hospital happened to
                        // register first, permanently freezing that hospital on whatever RolePermissions
                        // existed at that moment while every subsequent grant to the (now orphaned, since
                        // a global-lookup no longer finds it) global role never reached it. Confirmed live:
                        // hospital 024835b8...'s AdminDoctor role was frozen at 5 permissions this way while
                        // a freshly re-seeded global AdminDoctor row had 17.
                        //
                        // Correct behavior: clone a hospital-scoped Role (with the global role's current
                        // permissions) and repoint only THIS user's own UserRole to the clone -- never touch
                        // the shared global row. RoleID is part of UserRole's composite PK, so it can't be
                        // reassigned on the tracked entity in place; remove + re-add instead.
                        var globalRole = userRole.Role;
                        var hospitalRole = await _context.Roles.FirstOrDefaultAsync(
                            r => r.HospitalID == hospitalId && r.RoleName == globalRole.RoleName, cancellationToken);

                        if (hospitalRole == null)
                        {
                            hospitalRole = new Role
                            {
                                RoleID = Guid.NewGuid(),
                                HospitalID = hospitalId,
                                RoleName = globalRole.RoleName,
                                Description = globalRole.Description,
                                IsSystemDefined = globalRole.IsSystemDefined,
                                IsActive = true,
                                CreatedByUserID = request.UserId,
                                CreatedAt = DateTime.UtcNow
                            };
                            _context.Roles.Add(hospitalRole);

                            var globalPermissions = await _context.RolePermissions
                                .Where(rp => rp.RoleID == globalRole.RoleID)
                                .ToListAsync(cancellationToken);
                            foreach (var perm in globalPermissions)
                            {
                                _context.RolePermissions.Add(new RolePermission
                                {
                                    RoleID = hospitalRole.RoleID,
                                    PermissionKey = perm.PermissionKey,
                                    IsAllowed = perm.IsAllowed
                                });
                            }
                        }

                        _context.UserRoles.Remove(userRole);
                        _context.UserRoles.Add(new UserRole { UserID = request.UserId, RoleID = hospitalRole.RoleID });
                    }
                }
                // --- End UserRoles update ---

                // --- Initialize 1-Month Trial Subscription ---
                var trialSub = new HospitalSubscription
                {
                    HospitalSubscriptionId = Guid.NewGuid(),
                    HospitalId = hospitalId,
                    Status = "Trial",
                    TrialStartDate = DateTime.UtcNow,
                    TrialEndDate = DateTime.UtcNow.AddMonths(1),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                // --- Optional referral code ---
                bool referralCodeApplied = false;
                string? referralCodeMessage = null;
                if (!string.IsNullOrWhiteSpace(request.ReferralCode))
                {
                    var validation = await ValidateReferralCodeAsync(request.ReferralCode.Trim(), cancellationToken);
                    if (validation.Valid)
                    {
                        trialSub.ReferralCode = request.ReferralCode.Trim().ToUpperInvariant();
                        trialSub.ReferralCodeRewardKind = validation.RewardKind;
                        trialSub.ReferralCodeRewardValue = validation.RewardValue;
                        referralCodeApplied = true;
                        referralCodeMessage = $"Referral code applied: {validation.ReferralCodeTypeName}.";
                    }
                    else
                    {
                        referralCodeMessage = validation.Message ?? "Referral code not recognized.";
                    }
                }
                _context.HospitalSubscriptions.Add(trialSub);

                // --- Automatically Setup Doctor profile and Default Department if AdminDoctor/Doctor ---
                var userRolesList = await _context.UserRoles
                    .Include(ur => ur.Role)
                    .Where(ur => ur.UserID == request.UserId)
                    .ToListAsync(cancellationToken);

                bool isDoctorOrAdminDoctor = userRolesList.Any(ur => ur.Role != null && 
                    (ur.Role.RoleName == "Doctor" || ur.Role.RoleName == "AdminDoctor"));

                if (isDoctorOrAdminDoctor)
                {
                    // The department chosen at sign-up (a shared one), linked to this hospital so booking lists it.
                    // Without a choice, create a default department (every hospital gets its own).
                    // A department typed at sign-up belongs to this clinic only; it is created here and linked like a standard one.
                    var customDepartment = !request.DepartmentId.HasValue && !string.IsNullOrWhiteSpace(request.DepartmentName);
                    var doctorDeptId = request.DepartmentId ?? Guid.NewGuid();
                    if (!request.DepartmentId.HasValue)
                    {
                        _context.Departments.Add(new Department
                        {
                            DepartmentID = doctorDeptId,
                            Name = customDepartment ? request.DepartmentName!.Trim() : "General Medicine",
                            Description = customDepartment ? "Added at sign-up" : "Default department created during hospital registration",
                            HospitalID = hospitalId,
                            IsActive = true,
                            CreatedByUserID = request.UserId,
                            CreatedAt = DateTime.UtcNow
                        });
                    }
                    if (request.DepartmentId.HasValue || customDepartment)
                    {
                        _context.HospitalDepartmentMappings.Add(new HospitalDepartmentMapping
                        {
                            MappingID = Guid.NewGuid(),
                            HospitalID = hospitalId,
                            DepartmentID = doctorDeptId,
                            IsActive = true,
                            MappedAt = DateTime.UtcNow
                        });
                    }

                    // Reuse the doctor's existing single Doctor row when this isn't their first
                    // hospital (e.g. adding a 2nd+ branch to a chain) — Doctors.UserID is globally
                    // unique (UQ_Doctors_User), so inserting a second row for the same user
                    // violates that constraint and crashes with a 500 on SaveChangesAsync.
                    var existingDoctor = await _context.Doctors.FirstOrDefaultAsync(d => d.UserID == request.UserId, cancellationToken);
                    Guid doctorId;
                    if (existingDoctor != null)
                    {
                        doctorId = existingDoctor.DoctorID;
                    }
                    else
                    {
                        doctorId = Guid.NewGuid();
                        var doctor = new Doctor
                        {
                            DoctorID = doctorId,
                            UserID = request.UserId,
                            LicenseNumber = "PENDING", // Needs to be updated later
                            HospitalId = hospitalId,
                            CreatedAt = DateTime.UtcNow,
                            PrimaryDepartmentID = doctorDeptId,
                            Qualification = request.Degree,
                            // Same weights as the doctor profile: qualification 15, department 10.
                            ProfileCompletionPercent = (request.DepartmentId.HasValue || customDepartment)
                                ? 10 + (string.IsNullOrWhiteSpace(request.Degree) ? 0 : 15)
                                : 0
                        };
                        _context.Doctors.Add(doctor);
                    }

                    // Map doctor to the department at this hospital
                    var docDept = new DoctorDepartment
                    {
                        DoctorID = doctorId,
                        DepartmentID = doctorDeptId,
                        HospitalId = hospitalId
                    };
                    _context.DoctorDepartments.Add(docDept);

                    // Standard specialities are linked as they are. Typed ones are created for this clinic only, so they never reach the shared list.
                    var standardSpecialities = (request.SpecializationIds ?? new List<Guid>())
                        .Concat(request.SpecializationId.HasValue ? new[] { request.SpecializationId.Value } : Array.Empty<Guid>())
                        .Distinct();
                    foreach (var specialityId in standardSpecialities)
                    {
                        _context.DoctorSpecializations.Add(new DoctorSpecialization
                        {
                            DoctorSpecializationID = Guid.NewGuid(),
                            DoctorID = doctorId,
                            SpecializationID = specialityId,
                            HospitalId = hospitalId,
                            AssignedAt = DateTime.UtcNow
                        });
                    }
                    foreach (var name in (request.CustomSpecialities ?? new List<string>()).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var own = new Specialization
                        {
                            SpecializationID = Guid.NewGuid(),
                            DepartmentID = doctorDeptId,
                            HospitalID = hospitalId,
                            Name = name,
                            IsActive = true,
                            CreatedByUserID = request.UserId,
                            CreatedAt = DateTime.UtcNow
                        };
                        _context.Specializations.Add(own);
                        _context.DoctorSpecializations.Add(new DoctorSpecialization
                        {
                            DoctorSpecializationID = Guid.NewGuid(),
                            DoctorID = doctorId,
                            SpecializationID = own.SpecializationID,
                            HospitalId = hospitalId,
                            AssignedAt = DateTime.UtcNow
                        });
                    }

                    if (request.ConsultationFee.HasValue)
                    {
                        var feeAt = DateTime.UtcNow;
                        _context.DoctorFees.Add(new DoctorFee
                        {
                            DoctorFeeId = Guid.NewGuid(),
                            HospitalId = hospitalId,
                            DoctorId = doctorId,
                            FeeType = "OPD_CONSULT",
                            Amount = request.ConsultationFee.Value,
                            IsActive = true,
                            CreatedAt = feeAt,
                            CreatedBy = request.LoggedInUserName,
                            UpdatedAt = feeAt,
                            UpdatedBy = request.LoggedInUserName
                        });
                    }
                }
                // --- End Doctor setup ---

                await _context.SaveChangesAsync(cancellationToken);

                return new HospitalRegisterResponseModel
                {
                    Success = true,
                    Message = "Hospital registered successfully.",
                    HospitalId = hospitalId,
                    HospitalUserId = hospitalUser.HospitalUserID,
                    ReferralCodeApplied = referralCodeApplied,
                    ReferralCodeMessage = referralCodeMessage
                };
            }
        }
    }
}