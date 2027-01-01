using EasyHMSAPI.Application.Handlers.CommandHandlers;
using MediatR;

namespace EasyHMSAPI.Api.BackgroundServices
{
    // Every few minutes: emails a writer's followers about an article that has just gone live (also one whose publishing date has now come),
    // and forgets addresses that were never confirmed. Each article is announced once. Switch off with HealthWiki:FollowerMailEnabled = false.
    public class HealthWikiFollowerMailBackgroundService : BackgroundService
    {
        private static readonly TimeSpan RunInterval = TimeSpan.FromMinutes(10);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<HealthWikiFollowerMailBackgroundService> _logger;

        public HealthWikiFollowerMailBackgroundService(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<HealthWikiFollowerMailBackgroundService> logger)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (string.Equals(_configuration["HealthWiki:FollowerMailEnabled"]?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Health Wiki follower emails are switched off (HealthWiki:FollowerMailEnabled).");
                return;
            }

            try { await Task.Delay(TimeSpan.FromMinutes(4), stoppingToken); } catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var r = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new SendFollowerMailsRequestModel(), stoppingToken);
                    if (r.Articles > 0 || r.PendingRemoved > 0)
                        _logger.LogInformation("Health Wiki follower emails: {Articles} articles looked at, {Sent} emails sent, {NotSent} not sent, {Removed} unconfirmed addresses forgotten.",
                            r.Articles, r.Sent, r.NotSent, r.PendingRemoved);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Health Wiki follower emails failed.");
                }

                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var n = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new SendWriterNoticesRequestModel(), stoppingToken);
                    if (n.CommentEmails > 0 || n.HindiEmails > 0 || n.NotSent > 0)
                        _logger.LogInformation("Health Wiki notices: {Comments} emails about readers' comments, {Hindi} about Hindi versions to check, {NotSent} not sent.",
                            n.CommentEmails, n.HindiEmails, n.NotSent);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Health Wiki notices to writers failed.");
                }

                try { await Task.Delay(RunInterval, stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
