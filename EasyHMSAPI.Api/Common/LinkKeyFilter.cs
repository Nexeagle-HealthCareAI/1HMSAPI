using EasyHMSAPI.Application.Services.HospitalLink;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Api.Common
{
    /// <summary>Names the /link action a controller method performs, so LinkKeyFilter can check the key's permission for it.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class LinkActionAttribute : Attribute
    {
        public string Action { get; }
        public LinkActionAttribute(string action) { Action = action; }
    }

    /// <summary>The key a /link request came with, once LinkKeyFilter has accepted it.</summary>
    public sealed record LinkContext(Guid KeyId, Guid HospitalId, string AppName, LinkScopes Scopes, string Action);

    /// <summary>
    /// Gate for /link (connected apps such as NexMarket). The X-Link-Key header is required and must be an active
    /// HospitalLinkKey: the key decides the hospital, and its scopes decide what the call may do. A paused key gets 403
    /// with code "paused", a revoked or unknown key 401, a call outside the key's permissions 403 with code "not_allowed".
    /// Keys are looked up by hash and cached for 30 seconds, so a pause or revoke takes effect within a minute.
    /// Every refusal is written to HospitalLinkCall, like every call the controller completes.
    /// </summary>
    [ExcludeFromCodeCoverage]
    public class LinkKeyFilter : IAsyncActionFilter
    {
        public const string HeaderName = "X-Link-Key";
        public const string ItemKey = "HospitalLinkContext";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

        private readonly AppDbContext _db;
        private readonly IMemoryCache _cache;

        public LinkKeyFilter(AppDbContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        private sealed record CachedKey(Guid KeyId, Guid HospitalId, string AppName, string ScopesJson, bool Paused, bool Revoked, DateTime? LastUsedAt);

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var raw = context.HttpContext.Request.Headers[HeaderName].ToString();
            if (!LinkKeys.LooksLikeKey(raw))
            {
                context.Result = new ObjectResult(new { code = "invalid_key", message = "Send the key from 1HMS › Settings › Connected apps in the X-Link-Key header." }) { StatusCode = StatusCodes.Status401Unauthorized };
                return;
            }

            var hash = LinkKeys.Hash(raw);
            var cacheKey = "linkkey:" + hash;
            if (!_cache.TryGetValue(cacheKey, out CachedKey? key))
            {
                key = await _db.HospitalLinkKeys.AsNoTracking().Where(k => k.KeyHash == hash)
                    .Select(k => new CachedKey(k.KeyId, k.HospitalId, k.AppName, k.ScopesJson, k.PausedAt != null, k.RevokedAt != null, k.LastUsedAt))
                    .FirstOrDefaultAsync();
                _cache.Set(cacheKey, key, CacheTtl);
            }
            if (key == null || key.Revoked)
            {
                context.Result = new ObjectResult(new { code = "invalid_key", message = "This key is unknown or was revoked in 1HMS." }) { StatusCode = StatusCodes.Status401Unauthorized };
                return;
            }

            var action = context.ActionDescriptor.EndpointMetadata.OfType<LinkActionAttribute>().FirstOrDefault()?.Action ?? "unknown";
            if (key.Paused)
            {
                await LogAsync(key, action, "refused", "paused");
                context.Result = new ObjectResult(new { code = "paused", message = "The hospital's 1HMS admin has paused this link." }) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }

            var scopes = LinkScopes.Parse(key.ScopesJson);
            var needed = LinkScopes.Needed(action);
            if (!scopes.Allows(needed))
            {
                await LogAsync(key, action, "refused", "not allowed: " + needed);
                context.Result = new ObjectResult(new { code = "not_allowed", permission = needed, message = "The 1HMS admin hasn't given this app that permission." }) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }

            context.HttpContext.Items[ItemKey] = new LinkContext(key.KeyId, key.HospitalId, key.AppName, scopes, action);

            // Last used, at most once a minute per key.
            if (key.LastUsedAt == null || key.LastUsedAt < DateTime.UtcNow.AddMinutes(-1))
            {
                var row = await _db.HospitalLinkKeys.FirstOrDefaultAsync(k => k.KeyId == key.KeyId);
                if (row != null) { row.LastUsedAt = DateTime.UtcNow; await _db.SaveChangesAsync(); }
                _cache.Set(cacheKey, key with { LastUsedAt = DateTime.UtcNow }, CacheTtl);
            }

            await next();
        }

        private async Task LogAsync(CachedKey key, string action, string result, string? detail)
        {
            _db.HospitalLinkCalls.Add(new HospitalLinkCall
            {
                CallId = Guid.NewGuid(), KeyId = key.KeyId, HospitalId = key.HospitalId, At = DateTime.UtcNow,
                Action = action, Result = result, Detail = detail,
            });
            await _db.SaveChangesAsync();
        }
    }
}
