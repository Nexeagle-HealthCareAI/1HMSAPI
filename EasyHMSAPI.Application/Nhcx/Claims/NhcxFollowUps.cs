using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Claims
{
    /// <summary>
    /// Work a callback starts once its own write is committed, beside its answer to NHCX rather than inside it: the plan fetch
    /// after a validation in force (A3 plan_on_case_created) and the re-send of a check whose set changed while it was out (C2,
    /// C3). Each piece runs in its own scope and never raises into the callback.
    /// </summary>
    public interface INhcxFollowUps
    {
        void Run(string what, Func<IServiceProvider, CancellationToken, Task> work);
    }

    public sealed class NhcxFollowUps : INhcxFollowUps
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<NhcxFollowUps> _logger;

        public NhcxFollowUps(IServiceScopeFactory scopes, ILogger<NhcxFollowUps> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        public void Run(string what, Func<IServiceProvider, CancellationToken, Task> work)
        {
            _ = Task.Run(async () =>
            {
                using var scope = _scopes.CreateScope();
                try { await work(scope.ServiceProvider, CancellationToken.None); }
                catch (Exception ex) { _logger.LogWarning(ex, "NHCX follow-up '{What}' failed", what); }
            });
        }
    }
}
