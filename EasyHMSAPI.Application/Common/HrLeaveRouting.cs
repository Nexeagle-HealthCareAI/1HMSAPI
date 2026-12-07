using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Common
{
    /// <summary>
    /// Who decides a leave request. Staff leave goes to an HR manager who may approve leave (or the
    /// Admin doctor). An HR manager's own leave goes to the Admin doctor. The Admin doctor's own leave
    /// is recorded straight away. Nobody decides their own request.
    /// </summary>
    public static class HrLeaveRouting
    {
        public const string HeadLabel = "the Admin doctor";

        public static bool CanDecide(Guid callerUserId, Guid? applicantUserId, bool applicantIsHead, bool applicantIsManager, bool callerIsHead, bool callerApprovesLeave)
        {
            if (applicantUserId.HasValue && applicantUserId.Value == callerUserId) return false;
            if (applicantIsHead) return false;
            if (applicantIsManager) return callerIsHead;
            return callerIsHead || callerApprovesLeave;
        }

        /// <summary>The people who approve ordinary staff leave: HR managers holding the approve-leave switch.</summary>
        public static async Task<List<string>> LeaveApproverNamesAsync(AppDbContext context, Guid hospitalId, CancellationToken ct)
        {
            var members = await context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.UserID).ToListAsync(ct);
            var holders = await context.UserRoles
                .Where(ur => members.Contains(ur.UserID) && (ur.Role.HospitalID == null || ur.Role.HospitalID == hospitalId)
                    && ur.Role.RolePermissions.Any(p => p.IsAllowed && p.PermissionKey == HrAccess.ApproveLeave))
                .Select(ur => ur.UserID).Distinct().ToListAsync(ct);
            var heads = await HrAccess.HeadsAsync(context, hospitalId, holders, ct);
            var names = await HrAccess.NamesAsync(context, holders.Where(h => !heads.Contains(h)), ct);
            return names.Values.OrderBy(n => n).ToList();
        }

        public static async Task<string> ApproverTextAsync(AppDbContext context, Guid hospitalId, bool applicantIsHead, bool applicantIsManager, CancellationToken ct)
        {
            if (applicantIsHead) return "Recorded straight away. As head of HR your leave needs no approval.";
            if (applicantIsManager) return "Goes to " + HeadLabel + " for approval.";
            var names = await LeaveApproverNamesAsync(context, hospitalId, ct);
            return names.Count switch
            {
                0 => "Goes to " + HeadLabel + " for approval.",
                1 => $"Goes to {names[0]} for approval.",
                _ => $"Goes to {string.Join(", ", names.Take(names.Count - 1))} or {names[^1]} for approval.",
            };
        }

        /// <summary>
        /// Fills who decides each request and whether the caller may decide it. Requests are from one hospital.
        /// </summary>
        public static async Task AnnotateAsync(AppDbContext context, Guid hospitalId, Guid callerUserId, List<HrLeaveRequestDto> rows, CancellationToken ct)
        {
            if (rows.Count == 0) return;
            var applicants = rows.Where(r => r.ApplicantUserId.HasValue).Select(r => r.ApplicantUserId!.Value).Distinct().ToList();
            var heads = await HrAccess.HeadsAsync(context, hospitalId, applicants.Append(callerUserId), ct);
            var managers = await HrAccess.ManagersAsync(context, hospitalId, applicants, ct);
            var callerIsHead = heads.Contains(callerUserId);
            var callerApproves = await CallerGuards.HasPermissionAtHospitalAsync(context, callerUserId, hospitalId, HrAccess.ApproveLeave, ct);
            var deciders = await HrAccess.NamesAsync(context, rows.Where(r => r.ApprovedById.HasValue).Select(r => r.ApprovedById!.Value), ct);

            foreach (var r in rows)
            {
                var a = r.ApplicantUserId;
                var aHead = a.HasValue && heads.Contains(a.Value);
                var aManager = a.HasValue && managers.Contains(a.Value);
                r.DecidedBy = aManager ? "ADMIN_DOCTOR" : aHead ? "RECORDED" : "HR";
                r.CanDecide = r.Status == "PENDING" && CanDecide(callerUserId, a, aHead, aManager, callerIsHead, callerApproves);
                if (r.ApprovedById.HasValue && deciders.TryGetValue(r.ApprovedById.Value, out var n)) r.ApprovedByName = n;
            }
        }
    }
}
