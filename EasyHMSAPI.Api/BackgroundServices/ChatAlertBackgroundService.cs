using EasyHMSAPI.Application.Services.Implementations;

namespace EasyHMSAPI.Api.BackgroundServices
{
    // Team chat notifications. Sending a message only queues its id; this sends the phone and desktop
    // notifications for it, and once a minute follows up unread urgent messages and tags on WhatsApp,
    // then by SMS (ChatAlertService has the rules). Chat:FollowUpEnabled=false stops the follow-ups.
    public class ChatAlertBackgroundService : BackgroundService
    {
        private static readonly TimeSpan FollowUpEvery = TimeSpan.FromMinutes(1);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IChatAlertQueue _queue;
        private readonly ILogger<ChatAlertBackgroundService> _logger;

        public ChatAlertBackgroundService(IServiceScopeFactory scopeFactory, IChatAlertQueue queue, ILogger<ChatAlertBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _queue = queue;
            _logger = logger;
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.WhenAll(SendLoop(stoppingToken), FollowUpLoop(stoppingToken));

        private async Task SendLoop(CancellationToken ct)
        {
            try
            {
                await foreach (var messageId in _queue.Reader.ReadAllAsync(ct))
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<ChatAlertService>().HandleMessageAsync(messageId, DateTime.UtcNow, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Team chat notifications failed for message {MessageId}", messageId);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task FollowUpLoop(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var acted = await scope.ServiceProvider.GetRequiredService<ChatAlertService>().FollowUpAsync(DateTime.UtcNow, ct);
                    if (acted > 0) _logger.LogInformation("Team chat follow-ups sent: {Count}", acted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Team chat follow-up run failed");
                }
                try { await Task.Delay(FollowUpEvery, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
