using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Integrations.YouTube;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Caching.Memory;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Keeps the YouTube Music browse snapshots fresh. Sections refresh every eight hours
/// and categories once a day (or when the market changes); independent deadlines mean
/// a category failure cannot re-trigger or postpone the homepage refresh.
/// </summary>
public sealed class YouTubeBrowseRefreshHostedService(IServiceScopeFactory scopes, ILogger<YouTubeBrowseRefreshHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(90);
    private readonly BrowseRefreshSchedule _sectionsSchedule = new(TimeSpan.FromHours(8), TimeSpan.FromMinutes(1));
    private readonly BrowseRefreshSchedule _categoriesSchedule = new(TimeSpan.FromHours(24), TimeSpan.FromMinutes(1));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? previousMarket = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_sectionsSchedule.IsDue(now) && !_categoriesSchedule.IsDue(now))
            {
                var delay = _sectionsSchedule.DelayUntil(now) < _categoriesSchedule.DelayUntil(now)
                    ? _sectionsSchedule.DelayUntil(now)
                    : _categoriesSchedule.DelayUntil(now);
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                continue;
            }

            try
            {
                using var scope = scopes.CreateScope();
                var settingsService = scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>();
                var settings = settingsService.LoadSettings();
                var market = $"{settings.YouTubeMusicCountry}:{settings.DeezerCountry}:{settings.DeezerLanguage}";
                if (previousMarket is not null && previousMarket != market)
                {
                    _sectionsSchedule.DueNow();
                    _categoriesSchedule.DueNow();
                }
                previousMarket = market;

                var controller = new YouTubeBrowseApiController(
                    scope.ServiceProvider.GetRequiredService<YouTubeMusicSearchClient>(),
                    settingsService,
                    scope.ServiceProvider.GetRequiredService<IMemoryCache>(),
                    scope.ServiceProvider.GetRequiredService<ILogger<YouTubeBrowseApiController>>(),
                    scope.ServiceProvider.GetService<IWebHostEnvironment>());

                if (_sectionsSchedule.IsDue(DateTimeOffset.UtcNow))
                {
                    await RefreshOneAsync(
                        _sectionsSchedule,
                        token => controller.LoadAsync("sections", null, token, refresh: true),
                        "YouTube Music browse",
                        stoppingToken);
                }
                if (_categoriesSchedule.IsDue(DateTimeOffset.UtcNow))
                {
                    await RefreshOneAsync(
                        _categoriesSchedule,
                        token => controller.LoadAsync("categories", null, token, refresh: true),
                        "YouTube Music categories",
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "YouTube Music browse background refresh failed.");
                if (_sectionsSchedule.IsDue(DateTimeOffset.UtcNow)) _sectionsSchedule.MarkFailed(DateTimeOffset.UtcNow);
                if (_categoriesSchedule.IsDue(DateTimeOffset.UtcNow)) _categoriesSchedule.MarkFailed(DateTimeOffset.UtcNow);
            }
        }
    }

    private async Task RefreshOneAsync(
        BrowseRefreshSchedule schedule,
        Func<CancellationToken, Task> refresh,
        string label,
        CancellationToken stoppingToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(RefreshTimeout);
            await refresh(deadline.Token);
            schedule.MarkSucceeded(DateTimeOffset.UtcNow);
            logger.LogInformation("{Label} background cache refreshed.", label);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
        {
            schedule.MarkFailed(DateTimeOffset.UtcNow);
            logger.LogWarning(exception, "{Label} background refresh failed.", label);
        }
    }
}
