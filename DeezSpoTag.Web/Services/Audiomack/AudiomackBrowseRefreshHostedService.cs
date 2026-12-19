using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.Extensions.Caching.Memory;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>
/// Keeps Audiomack's homepage snapshots warm for every market a browser has asked
/// for, plus the configured market. Trending and playlists refresh every eight hours
/// and hubs once a day; each market/kind has its own deadline so one failure cannot
/// disturb another. Refresh failures propagate from the controller helpers, so a
/// failed or empty upstream response schedules a retry instead of looking successful.
/// </summary>
public sealed class AudiomackBrowseRefreshHostedService(
    IServiceScopeFactory scopes,
    ILogger<AudiomackBrowseRefreshHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TrackingRetention = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await RefreshDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "Audiomack browse background refresh failed.");
                delay = ScanInterval;
            }

            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    private async Task<TimeSpan> RefreshDueAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        var settings = settingsService.LoadSettings();
        var configuredMarket = AudiomackMarketResolver.Resolve(null, settings.DeezerCountry).CountryCode;
        AudiomackHomeBrowseRegistry.Track(configuredMarket);
        AudiomackHomeBrowseRegistry.PruneOlderThan(DateTimeOffset.UtcNow - TrackingRetention);

        var now = DateTimeOffset.UtcNow;
        var due = AudiomackHomeBrowseRegistry.Snapshot()
            .SelectMany(state => Enum.GetValues<AudiomackHomeBrowseKind>()
                .Select(kind => (State: state, Kind: kind, Schedule: state.ScheduleFor(kind)))
                .Where(job => job.Schedule.IsDue(now)))
            .ToArray();

        if (due.Length == 0)
        {
            var next = ScanInterval;
            foreach (var state in AudiomackHomeBrowseRegistry.Snapshot())
            {
                var candidate = state.DelayUntil(now);
                if (candidate > TimeSpan.Zero && candidate < next) next = candidate;
            }
            return next;
        }

        var controller = new AudiomackBrowseApiController(
            scope.ServiceProvider.GetRequiredService<AudiomackApiClient>(),
            settingsService,
            scope.ServiceProvider.GetRequiredService<IMemoryCache>(),
            scope.ServiceProvider.GetRequiredService<ITrackIdentityResolver>(),
            scope.ServiceProvider.GetRequiredService<ILogger<AudiomackBrowseApiController>>());

        foreach (var job in due)
        {
            if (stoppingToken.IsCancellationRequested) return TimeSpan.Zero;
            var label = job.Kind switch
            {
                AudiomackHomeBrowseKind.Trending => "Audiomack trending",
                AudiomackHomeBrowseKind.Playlists => "Audiomack top playlists",
                _ => "Audiomack categories"
            };
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(RefreshTimeout);
                switch (job.Kind)
                {
                    case AudiomackHomeBrowseKind.Trending:
                        await controller.RefreshHomeTrendingAsync(job.State.CountryCode, deadline.Token);
                        break;
                    case AudiomackHomeBrowseKind.Playlists:
                        await controller.RefreshHomePlaylistsAsync(job.State.CountryCode, deadline.Token);
                        break;
                    default:
                        await controller.RefreshHomeCategoriesAsync(job.State.CountryCode, deadline.Token);
                        break;
                }
                job.Schedule.MarkSucceeded(DateTimeOffset.UtcNow);
                logger.LogInformation("{Label} background cache refreshed for {Country}.", label, job.State.CountryCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
            {
                job.Schedule.MarkFailed(DateTimeOffset.UtcNow);
                logger.LogWarning(exception, "{Label} background refresh failed for {Country}.", label, job.State.CountryCode);
            }
        }

        return TimeSpan.Zero;
    }
}
