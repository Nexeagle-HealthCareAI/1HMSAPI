using System.Security.Cryptography;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Data.Enums;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>
    /// Creates a login with no role, so it opens only My leave and attendance; an administrator adds a role under
    /// Team members when someone needs more. Nobody is told a password: a random one is stored and the person sets
    /// their own with Forgot password, which sends a code to the mobile on their staff record.
    /// </summary>
    public class GiveStaffLoginsHandler : IRequestHandler<GiveStaffLoginsRequestModel, GiveStaffLoginsResponseModel>
    {
        private readonly AppDbContext _context;
        public GiveStaffLoginsHandler(AppDbContext context) => _context = context;

        public async Task<GiveStaffLoginsResponseModel> Handle(GiveStaffLoginsRequestModel request, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.HasPermissionAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, HrStaffRecordGuard.ManageEmployees, cancellationToken))
                return new GiveStaffLoginsResponseModel { Forbidden = true, Message = "You don't have permission to give staff a login at this hospital." };
            if (request.EmployeeIds.Count is 0 or > 500)
                return new GiveStaffLoginsResponseModel { Message = "Choose between 1 and 500 staff." };

            var everyone = await _context.HrEmployee.Where(e => e.HospitalId == request.HospitalId && e.IsActive && e.Status != "EXITED").ToListAsync(cancellationToken);
            var shared = everyone.Select(e => Mobile(e.ContactNumber)).Where(m => m != null).GroupBy(m => m).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var chosen = everyone.Where(e => request.EmployeeIds.Contains(e.HrEmployeeId)).OrderBy(e => e.FirstName).ThenBy(e => e.LastName).ToList();

            var response = new GiveStaffLoginsResponseModel { Success = true };
            foreach (var employee in chosen)
            {
                var result = new StaffLoginResultDto
                {
                    EmployeeId = employee.HrEmployeeId,
                    Name = $"{employee.FirstName} {employee.LastName}".Trim(),
                    Mobile = Mobile(employee.ContactNumber),
                };
                response.Results.Add(result);
                result.Problem = await GiveAsync(employee, result.Mobile, shared, request, cancellationToken);
                result.Done = result.Problem == null;
            }
            await _context.SaveChangesAsync(cancellationToken);
            var done = response.Results.Count(r => r.Done);
            response.Message = done == 1 ? "1 person can now sign in." : $"{done} staff can now sign in.";
            return response;
        }

        private async Task<string?> GiveAsync(HrEmployee employee, string? mobile, HashSet<string?> shared, GiveStaffLoginsRequestModel request, CancellationToken ct)
        {
            if (employee.UserId != null) return "Already has a login.";
            if (mobile == null) return "The mobile number is not a valid 10-digit number.";
            if (shared.Contains(mobile)) return "Another staff record has the same mobile number.";

            // Logins keep the number in different shapes (+91, spaces), so compare the last ten digits.
            var same = await _context.Users
                .Where(u => u.UserStatusId != (int)UserStatusEnum.Revoked && u.MobileNumber != null && u.MobileNumber.EndsWith(mobile))
                .Select(u => u.UserID).ToListAsync(ct);
            if (same.Count > 0)
            {
                var member = same.Count == 1 && await CallerGuards.IsHospitalMemberAsync(_context, same[0], request.HospitalId, ct);
                // A login from elsewhere may carry roles there, so only an administrator brings it into this hospital.
                if (!member) return "This number already signs in to 1HMS elsewhere. An administrator can add them under Team members.";
                if (await _context.HrEmployee.AnyAsync(e => e.HospitalId == request.HospitalId && e.UserId == same[0], ct))
                    return "This number's login belongs to another staff record.";
                employee.UserId = same[0];
                employee.UpdatedAt = DateTime.UtcNow;
                return null;
            }

            var now = DateTime.UtcNow;
            var userId = Guid.NewGuid();
            _context.Users.Add(new User { UserID = userId, MobileNumber = mobile, UserStatusId = (int)UserStatusEnum.Active, CreatedAt = now });
            _context.UserAuths.Add(new UserAuth
            {
                UserAuthID = Guid.NewGuid(), UserID = userId, UserStatusId = (int)UserStatusEnum.Active, LoginMethod = "PASSWORD", CreatedAt = now,
                HashedPassword = PasswordHasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            });
            _context.UserProfiles.Add(new UserProfile
            {
                UserProfileID = Guid.NewGuid(), UserID = userId, UserStatusId = (int)UserStatusEnum.Active,
                FullName = $"{employee.FirstName} {employee.LastName}".Trim(), Language = "en-US", EmployeeID = employee.EmployeeCode, CreatedAt = now, UpdatedAt = now,
            });
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = request.HospitalId, UserID = userId, EmployeeID = employee.EmployeeCode, CreatedAt = now });
            _context.UserHistories.Add(new UserHistory { UserId = userId, UserStatusId = (int)UserStatusEnum.Active, UpdatedBy = request.CallerUserId, UpdatedDate = now });
            employee.UserId = userId;
            employee.UpdatedAt = now;
            employee.UpdatedBy = request.CallerUserId.ToString();
            return null;
        }

        /// <summary>An Indian mobile as ten digits, or null. Eleven digits is a typing mistake, not a number to cut down.</summary>
        public static string? Mobile(string? value)
        {
            var d = new string((value ?? "").Where(char.IsDigit).ToArray());
            if (d.Length == 12 && d.StartsWith("91")) d = d[2..];
            else if (d.Length == 11 && d[0] == '0') d = d[1..];
            return d.Length == 10 && d[0] >= '6' ? d : null;
        }
    }
}
