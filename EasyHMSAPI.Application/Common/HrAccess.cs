using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Common
{
    /// <summary>
    /// Who may do what in HR. The Admin doctor (an Admin or AdminDoctor role at the hospital) is head of
    /// HR. They pick one or two HR managers and switch on what each may do; everyone else only uses
    /// their own leave and attendance. The six switches are permission keys, granted to an HR manager
    /// through a role the access screen keeps for that one person at that hospital.
    /// </summary>
    public static class HrAccess
    {
        public const string ApproveLeave = "hr.manage_leaves";
        public const string Attendance = "hr.manage_attendance";
        public const string Staff = "hr.manage_employees";
        public const string Roster = "hr.manage_roster";
        public const string Payroll = "hr.manage_payroll";
        public const string Salaries = "hr.view_salaries";
        public const string Dashboard = "hr.view_dashboard";

        /// <summary>The switches on the "Who can do what" screen, in the order shown.</summary>
        public static readonly string[] ManagerKeys = { ApproveLeave, Attendance, Staff, Roster, Payroll, Salaries };

        /// <summary>Marks the role that holds one person's HR switches: "hr-access:{userId}".</summary>
        public static string RoleMarker(Guid userId) => $"hr-access:{userId:D}";

        /// <summary>The HR keys <paramref name="userId"/> holds at the hospital, from any role that applies there.</summary>
        public static async Task<HashSet<string>> KeysAtHospitalAsync(AppDbContext context, Guid userId, Guid hospitalId, CancellationToken ct)
        {
            var keys = await context.UserRoles
                .Where(ur => ur.UserID == userId && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId))
                .SelectMany(ur => ur.Role.RolePermissions)
                .Where(p => p.IsAllowed && p.PermissionKey.StartsWith("hr."))
                .Select(p => p.PermissionKey)
                .Distinct()
                .ToListAsync(ct);
            return new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Of <paramref name="userIds"/>, those who are heads of HR at the hospital (Admin or AdminDoctor role).
        /// </summary>
        public static async Task<HashSet<Guid>> HeadsAsync(AppDbContext context, Guid hospitalId, IEnumerable<Guid> userIds, CancellationToken ct)
        {
            var ids = userIds.Where(i => i != Guid.Empty).Distinct().ToList();
            if (ids.Count == 0) return new HashSet<Guid>();
            var rows = await context.UserRoles
                .Where(ur => ids.Contains(ur.UserID) && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId))
                .Select(ur => new { ur.UserID, ur.Role.RoleName })
                .ToListAsync(ct);
            return rows.Where(r => IsHeadRole(r.RoleName)).Select(r => r.UserID).ToHashSet();
        }

        /// <summary>
        /// Of <paramref name="userIds"/>, those who are HR managers at the hospital: they hold any of the
        /// six HR switches and are not a head of HR. Their own leave goes to the Admin doctor.
        /// </summary>
        public static async Task<HashSet<Guid>> ManagersAsync(AppDbContext context, Guid hospitalId, IEnumerable<Guid> userIds, CancellationToken ct)
        {
            var ids = userIds.Where(i => i != Guid.Empty).Distinct().ToList();
            if (ids.Count == 0) return new HashSet<Guid>();
            var holders = await context.UserRoles
                .Where(ur => ids.Contains(ur.UserID) && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId)
                    && ur.Role.RolePermissions.Any(p => p.IsAllowed && ManagerKeys.Contains(p.PermissionKey)))
                .Select(ur => ur.UserID)
                .Distinct()
                .ToListAsync(ct);
            var heads = await HeadsAsync(context, hospitalId, holders, ct);
            return holders.Where(h => !heads.Contains(h)).ToHashSet();
        }

        public static bool IsHeadRole(string? roleName)
        {
            var n = roleName?.Trim().ToLowerInvariant();
            return n == "admin" || n == "admindoctor";
        }

        /// <summary>
        /// Display names for users: the profile's full name, else the mobile number. Users without either are left out.
        /// </summary>
        public static async Task<Dictionary<Guid, string>> NamesAsync(AppDbContext context, IEnumerable<Guid> userIds, CancellationToken ct)
        {
            var ids = userIds.Where(i => i != Guid.Empty).Distinct().ToList();
            if (ids.Count == 0) return new Dictionary<Guid, string>();
            var rows = await context.Users
                .Where(u => ids.Contains(u.UserID))
                .Select(u => new { u.UserID, u.MobileNumber, Name = u.UserProfiles.Select(p => p.FullName).FirstOrDefault() })
                .ToListAsync(ct);
            return rows.ToDictionary(r => r.UserID, r => !string.IsNullOrWhiteSpace(r.Name) ? r.Name!.Trim() : r.MobileNumber);
        }
    }
}

namespace EasyHMSAPI.Application.Common
{
    /// <summary>Salaries are seen by the Admin doctor and by HR managers with "see salaries" or "prepare payroll".</summary>
    public static class HrSalaryVisibility
    {
        public static async Task<bool> CanSeeAsync(AppDbContext context, Guid callerUserId, Guid hospitalId, CancellationToken ct)
        {
            if (await CallerGuards.IsAdminAtHospitalAsync(context, callerUserId, hospitalId, ct)) return true;
            var keys = await HrAccess.KeysAtHospitalAsync(context, callerUserId, hospitalId, ct);
            return keys.Contains(HrAccess.Salaries) || keys.Contains(HrAccess.Payroll);
        }
    }
}
