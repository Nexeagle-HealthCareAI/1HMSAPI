using EasyHMSAPI.Application.Nhcx.Gateway;

namespace EasyHMSAPI.Api.BackgroundServices
{
    /// <summary>
    /// The two NHCX gateway loops (G1 start): every minute the session token of each participant is kept fresh, so the
    /// first send does not pay for it; every hour ledger rows older than Nhcx:Ledger:RetentionDays are pruned. Both do
    /// nothing while the gateway is closed (NHCX not enabled or not configured).
    /// </summary>
    public class NhcxGatewayBackgroundService : BackgroundService
    {
        private readonly NhcxGateway _gateway;
        private readonly ILogger<NhcxGatewayBackgroundService> _logger;

        public NhcxGatewayBackgroundService(NhcxGateway gateway, ILogger<NhcxGatewayBackgroundService> logger)
        {
            _gateway = gateway;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _gateway.LogStartup();
            if (!_gateway.IsOpen) return;

            var nextSweep = DateTimeOffset.UtcNow;
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var profile in _gateway.Profiles!.All)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        cts.CancelAfter(TimeSpan.FromSeconds(30));
                        await _gateway.Client!.TokenAsync(profile, cts.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("NHCX session token refresh failed for {Participant}: {Error}", profile.Code, ex.Message);
                    }
                }

                if (DateTimeOffset.UtcNow >= nextSweep)
                {
                    try
                    {
                        var removed = await _gateway.Ledger.SweepAsync(DateTimeOffset.UtcNow, stoppingToken);
                        if (removed > 0) _logger.LogInformation("NHCX ledger pruned: {Count} row(s)", removed);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError("NHCX ledger pruning failed: {Error}", ex.Message);
                    }
                    nextSweep = DateTimeOffset.UtcNow.AddHours(1);
                }

                try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
