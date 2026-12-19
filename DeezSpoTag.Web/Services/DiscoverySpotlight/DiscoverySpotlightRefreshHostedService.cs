using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services.DiscoverySpotlight;

/// <summary>
/// Proactively refreshes the held Discovery Spotlight generation at its
/// eight-hour expiry (deferred to 06:00 during quiet hours) so a replacement
/// set is ready before the next homepage request. The service itself owns
/// all timing decisions; this loop only sleeps, clamped to short wake-ups
/// so shutdown and settings changes are noticed promptly.
/// </summary>
public sealed class DiscoverySpotlightRefreshHostedService(
    IServiceScopeFactory scopes,
    ILogger<DiscoverySpotlightRefreshHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromMinutes(1);
            try
            {
                using var scope = scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<DiscoverySpotlightService>();
                delay = await service.RefreshIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception)
                || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "Discovery Spotlight refresh check failed.");
                delay = TimeSpan.FromMinutes(1);
            }

            if (delay < TimeSpan.FromSeconds(15))
            {
                delay = TimeSpan.FromSeconds(15);
            }
            else if (delay > TimeSpan.FromHours(1))
            {
                delay = TimeSpan.FromHours(1);
            }

            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
