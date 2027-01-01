using EasyHMSAPI.Domain.Context;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace EasyHMSAPI.Api.Common
{
    /// <summary>
    /// Marks what a hospital login with no role may use: signing in, their profile, their own leave and attendance,
    /// and team chat. On an action, <c>[OpenToEveryLogin(false)]</c> closes it again on an open controller.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    public sealed class OpenToEveryLoginAttribute : Attribute
    {
        public bool Open { get; }
        public OpenToEveryLoginAttribute(bool open = true) => Open = open;
    }

    /// <summary>
    /// Closed by default for hospital members who hold no role, such as a ward boy given a login only to apply for
    /// leave. Many controllers ask only for a signed-in hospital member, which was safe while every login had a job in
    /// 1HMS. People with any role, patients, contributors and someone still registering a hospital are not touched.
    /// </summary>
    public class RoleFreeLoginFilter : IAsyncActionFilter
    {
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
        private readonly AppDbContext _db;
        private readonly IMemoryCache _cache;

        public RoleFreeLoginFilter(AppDbContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var metadata = context.ActionDescriptor.EndpointMetadata;
            var userId = UserContextHelper.GetUserId(context.HttpContext.User);
            if (userId == null || IsOpen(metadata) || !await IsRoleFreeMemberAsync(userId.Value))
            {
                await next();
                return;
            }
            context.Result = new ObjectResult(new { message = "Your login opens only your own leave and attendance. Ask an administrator for a role to use this." })
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }

        /// <summary>The action's own mark wins over its controller's (metadata runs from controller to action).</summary>
        internal static bool IsOpen(IList<object> metadata) =>
            metadata.OfType<IAllowAnonymous>().Any() || metadata.OfType<OpenToEveryLoginAttribute>().LastOrDefault()?.Open == true;

        internal async Task<bool> IsRoleFreeMemberAsync(Guid userId)
        {
            var key = $"rolefree:{userId}";
            if (_cache.TryGetValue(key, out bool cached)) return cached;
            var roleFree = await _db.HospitalUsers.AsNoTracking().AnyAsync(h => h.UserID == userId)
                && !await _db.UserRoles.AsNoTracking().AnyAsync(r => r.UserID == userId);
            _cache.Set(key, roleFree, CacheTtl);
            return roleFree;
        }
    }
}
