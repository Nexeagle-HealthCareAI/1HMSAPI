using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// "Who can do what": everyone who belongs to the hospital, with the HR switches each holds. The
    /// Admin doctor can change them; HR managers can look.
    /// </summary>
    public class GetHrAccessHandler : IRequestHandler<GetHrAccessRequestModel, GetHrAccessResponseModel>
    {
        private readonly AppDbContext _context;
        public GetHrAccessHandler(AppDbContext context) => _context = context;

        public async Task<GetHrAccessResponseModel> Handle(GetHrAccessRequestModel request, CancellationToken cancellationToken)
        {
            var isHead = await CallerGuards.IsAdminAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
            if (!isHead)
            {
                var mine = await HrAccess.KeysAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken);
                if (!HrAccess.ManagerKeys.Any(mine.Contains) && !mine.Contains(HrAccess.Dashboard))
                    return new GetHrAccessResponseModel { Forbidden = true, Message = "Only the Admin doctor and HR managers can see HR access." };
            }
            return await HrAccessView.BuildAsync(_context, request.HospitalId, isHead, cancellationToken);
        }
    }

    /// <summary>
    /// Sets one person's HR switches. Only the Admin doctor may do this, never for themselves or another
    /// head of HR. The switches live in a role kept for that person at that hospital, so the API's normal
    /// permission checks apply to them with no special case.
    /// </summary>
    public class SetHrAccessHandler : IRequestHandler<SetHrAccessRequestModel, GetHrAccessResponseModel>
    {
        private readonly AppDbContext _context;
        public SetHrAccessHandler(AppDbContext context) => _context = context;

        public async Task<GetHrAccessResponseModel> Handle(SetHrAccessRequestModel request, CancellationToken cancellationToken)
        {
            if (!await CallerGuards.IsAdminAtHospitalAsync(_context, request.CallerUserId, request.HospitalId, cancellationToken))
                return new GetHrAccessResponseModel { Forbidden = true, Message = "Only the Admin doctor can change who manages HR." };
            if (request.TargetUserId == request.CallerUserId)
                return Fail("As head of HR you already have every HR switch.");
            if (!await CallerGuards.IsHospitalMemberAsync(_context, request.TargetUserId, request.HospitalId, cancellationToken))
                return new GetHrAccessResponseModel { Message = "That person does not belong to this hospital." };
            if ((await HrAccess.HeadsAsync(_context, request.HospitalId, new[] { request.TargetUserId }, cancellationToken)).Count > 0)
                return Fail("This person is also an Admin doctor and already has every HR switch.");

            var unknown = request.Keys.Where(k => !HrAccess.ManagerKeys.Contains(k)).ToList();
            if (unknown.Count > 0)
                return Fail($"Unknown HR switch: {string.Join(", ", unknown)}.");
            var keys = HrAccess.ManagerKeys.Where(request.Keys.Contains).ToList();

            var marker = HrAccess.RoleMarker(request.TargetUserId);
            var role = await _context.Roles
                .Include(r => r.RolePermissions)
                .FirstOrDefaultAsync(r => r.HospitalID == request.HospitalId && r.Description == marker, cancellationToken);

            if (keys.Count == 0)
            {
                if (role != null)
                {
                    _context.UserRoles.RemoveRange(_context.UserRoles.Where(ur => ur.RoleID == role.RoleID));
                    _context.RolePermissions.RemoveRange(role.RolePermissions);
                    _context.Roles.Remove(role);
                    await _context.SaveChangesAsync(cancellationToken);
                }
                return await HrAccessView.BuildAsync(_context, request.HospitalId, true, cancellationToken);
            }

            if (role == null)
            {
                var names = await HrAccess.NamesAsync(_context, new[] { request.TargetUserId }, cancellationToken);
                var baseName = "HR manager: " + (names.TryGetValue(request.TargetUserId, out var n) ? n : "staff");
                if (baseName.Length > 90) baseName = baseName[..90];
                var name = baseName;
                for (var i = 2; await _context.Roles.AnyAsync(r => r.HospitalID == request.HospitalId && r.RoleName == name, cancellationToken); i++)
                    name = $"{baseName} ({i})";

                role = new Role
                {
                    RoleID = Guid.NewGuid(),
                    HospitalID = request.HospitalId,
                    RoleName = name,
                    Description = marker,
                    IsSystemDefined = false,
                    IsActive = true,
                    CreatedByUserID = request.CallerUserId,
                    CreatedAt = DateTime.UtcNow,
                };
                _context.Roles.Add(role);
                _context.UserRoles.Add(new UserRole { UserID = request.TargetUserId, RoleID = role.RoleID });
            }
            else
            {
                _context.RolePermissions.RemoveRange(role.RolePermissions);
                if (!await _context.UserRoles.AnyAsync(ur => ur.RoleID == role.RoleID && ur.UserID == request.TargetUserId, cancellationToken))
                    _context.UserRoles.Add(new UserRole { UserID = request.TargetUserId, RoleID = role.RoleID });
            }

            // Any switch opens the HR page itself.
            foreach (var key in keys.Append(HrAccess.Dashboard))
                _context.RolePermissions.Add(new RolePermission { RoleID = role.RoleID, PermissionKey = key, IsAllowed = true });

            await _context.SaveChangesAsync(cancellationToken);
            return await HrAccessView.BuildAsync(_context, request.HospitalId, true, cancellationToken);
        }

        private static GetHrAccessResponseModel Fail(string message) => new() { Success = false, Message = message };
    }

    internal static class HrAccessView
    {
        public static async Task<GetHrAccessResponseModel> BuildAsync(AppDbContext context, Guid hospitalId, bool canEdit, CancellationToken ct)
        {
            var userIds = await context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.UserID).Distinct().ToListAsync(ct);

            var roleRows = await context.UserRoles
                .Where(ur => userIds.Contains(ur.UserID) && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId))
                .Select(ur => new
                {
                    ur.UserID,
                    ur.Role.RoleName,
                    ur.Role.Description,
                    Keys = ur.Role.RolePermissions.Where(p => p.IsAllowed && p.PermissionKey.StartsWith("hr.")).Select(p => p.PermissionKey).ToList(),
                })
                .ToListAsync(ct);

            var users = await context.Users
                .Where(u => userIds.Contains(u.UserID))
                .Select(u => new { u.UserID, u.MobileNumber, Name = u.UserProfiles.Select(p => p.FullName).FirstOrDefault() })
                .ToListAsync(ct);

            var staff = await context.HrEmployee
                .Where(e => e.HospitalId == hospitalId && e.UserId != null && userIds.Contains(e.UserId!.Value))
                .Select(e => new { UserId = e.UserId!.Value, e.Designation, e.FirstName, e.LastName })
                .ToListAsync(ct);

            var people = users.Select(u =>
            {
                var mine = roleRows.Where(r => r.UserID == u.UserID).ToList();
                var marker = HrAccess.RoleMarker(u.UserID);
                var own = mine.Where(r => r.Description == marker).SelectMany(r => r.Keys).Where(HrAccess.ManagerKeys.Contains).Distinct().ToList();
                var fromRoles = mine.Where(r => r.Description != marker).SelectMany(r => r.Keys).Where(HrAccess.ManagerKeys.Contains).Distinct().ToList();
                var isHead = mine.Any(r => HrAccess.IsHeadRole(r.RoleName));
                var s = staff.FirstOrDefault(x => x.UserId == u.UserID);
                var name = !string.IsNullOrWhiteSpace(u.Name) ? u.Name!.Trim()
                    : s != null ? $"{s.FirstName} {s.LastName}".Trim() : u.MobileNumber;
                return new HrAccessPersonDto
                {
                    UserId = u.UserID,
                    Name = name,
                    Mobile = u.MobileNumber,
                    Roles = mine.Where(r => r.Description != marker).Select(r => r.RoleName).Distinct().OrderBy(r => r).ToList(),
                    IsHead = isHead,
                    IsManager = !isHead && own.Concat(fromRoles).Any(),
                    Keys = HrAccess.ManagerKeys.Where(own.Contains).ToList(),
                    KeysFromRoles = HrAccess.ManagerKeys.Where(fromRoles.Contains).ToList(),
                    StaffDesignation = s?.Designation,
                };
            })
            .OrderByDescending(p => p.IsHead).ThenByDescending(p => p.IsManager).ThenBy(p => p.Name)
            .ToList();

            return new GetHrAccessResponseModel
            {
                Success = true,
                CanEdit = canEdit,
                SwitchKeys = HrAccess.ManagerKeys.ToList(),
                People = people,
            };
        }
    }
}
