using EasyHMSAPI.Application.Nhcx.Claims;

namespace EasyHMSAPI.Api.BackgroundServices
{
    // NHCX: withdraws an approved pre-authorisation when the patient was not admitted within Nhcx:PreauthAutoCancelHours
    // (default 72, 0 turns it off) of the approval. Every 15 minutes; does nothing while the gateway is closed.
    public class NhcxPreauthWithdrawBackgroundService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<NhcxPreauthWithdrawBackgroundService> _logger;

        public NhcxPreauthWithdrawBackgroundService(IServiceScopeFactory scopeFactory, ILogger<NhcxPreauthWithdrawBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var sent = await scope.ServiceProvider.GetRequiredService<NhcxCancels>().WithdrawUnadmittedAsync(stoppingToken);
                    if (sent > 0) _logger.LogInformation("NHCX: {Count} pre-authorisation(s) withdrawn, patient not admitted in time.", sent);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError("NHCX automatic withdrawal sweep failed: {Error}.", ex.GetType().Name);
                }
                try { await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
