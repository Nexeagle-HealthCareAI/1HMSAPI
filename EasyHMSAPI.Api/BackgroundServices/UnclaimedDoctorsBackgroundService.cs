using EasyHMSAPI.Application.Services.Unclaimed;
using EasyHMSAPI.Domain.Context;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Api.BackgroundServices
{
    // Every 5 minutes: the unclaimed-doctor request timers and follow-up messages (UnclaimedJobRunner). Switched on and off from the
    // CMS Night Jobs panel: the JobSettings row 'UnclaimedDoctors' (1HMSDatabase unclaimed_doctors_2026_11.sql) starts OFF, to be
    // switched on once the request_* WhatsApp templates are approved in Meta. A missing row means off.
    public class UnclaimedDoctorsBackgroundService : BackgroundService
    {
        public const string JobName = "UnclaimedDoctors";
        private static readonly TimeSpan RunInterval = TimeSpan.FromMinutes(5);
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<UnclaimedDoctorsBackgroundService> _logger;

        public UnclaimedDoctorsBackgroundService(IServiceScopeFactory scopeFactory, ILogger<UnclaimedDoctorsBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken); } catch (OperationCanceledException) { return; }
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var active = await db.Database
                        .SqlQuery<bool>($"SELECT IsActive AS Value FROM dbo.JobSettings WHERE JobName = {JobName}")
                        .ToListAsync(stoppingToken);
                    if (active.Count > 0 && active[0])
                    {
                        await scope.ServiceProvider.GetRequiredService<IUnclaimedJobRunner>().RunAsync(DateTime.UtcNow, stoppingToken);
                        await db.Database.ExecuteSqlInterpolatedAsync(
                            $"UPDATE dbo.JobSettings SET LastExecutionDateUTC = {DateTime.UtcNow}, UpdatedAtUtc = SYSUTCDATETIME() WHERE JobName = {JobName}", stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "{Job} run failed", JobName);
                }
                try { await Task.Delay(RunInterval, stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
