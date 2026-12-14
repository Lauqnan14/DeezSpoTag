using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Executes durable Watchlist target-sync requests independently of every other process.
///
/// Requests are recorded by exactly two automatic triggers (the Watchlist run after its
/// snapshot and library contents are determined, and target-id ingest after the ids are
/// stored) or left behind by a previous run. This worker only drains what is already
/// recorded: retrying a recorded request after a failure or a restart is recovery of
/// existing work, never a new trigger. It shares no gate, loop, or cancellation token with
/// Watchlist runs, download finalization, snapshots, or id fetching, so a slow or stalled
/// target server can only delay its own playlist-target request (bounded by the per-attempt
/// deadline in <see cref="WatchlistPostDownloadSyncService"/>), never unrelated work.
/// Manual sync does not pass through here; it calls the same
/// <see cref="PlaylistSyncService"/> endpoints directly from its controller.
/// </summary>
public sealed class WatchlistTargetSyncWorker(
    IServiceProvider serviceProvider,
    WatchlistTargetSyncSignal signal,
    DeezSpoTagSettingsService settingsService,
    ILogger<WatchlistTargetSyncWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Watchlist target sync worker started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await DrainOnceAsync(stoppingToken);
                if (processed > 0)
                {
                    continue;
                }

                await WaitForWorkAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Watchlist target sync worker pass failed; retrying shortly.");
                await signal.WaitAsync(PollInterval, stoppingToken);
            }
        }

        logger.LogInformation("Watchlist target sync worker stopped.");
    }

    private async Task<int> DrainOnceAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured || !IsWatchlistEnabled())
        {
            return 0;
        }

        var syncService = scope.ServiceProvider.GetRequiredService<WatchlistPostDownloadSyncService>();
        return await syncService.ProcessTargetSyncWorkAsync(
            TargetSyncBudget.DrainAll(
                WatchlistSyncJobKind.All,
                shouldStop: () => stoppingToken.IsCancellationRequested || !IsWatchlistEnabled()),
            stoppingToken);
    }

    private async Task WaitForWorkAsync(CancellationToken stoppingToken)
    {
        var delay = PollInterval;
        using (var scope = serviceProvider.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (repository.IsConfigured)
            {
                var nextDueUtc = await repository.GetNextWatchlistSyncJobDueUtcAsync(stoppingToken);
                if (nextDueUtc is { } due)
                {
                    var untilDue = due - DateTimeOffset.UtcNow;
                    delay = untilDue < TimeSpan.Zero
                        ? TimeSpan.Zero
                        : untilDue < PollInterval ? untilDue : PollInterval;
                }
            }
        }

        await signal.WaitAsync(delay, stoppingToken);
    }

    private bool IsWatchlistEnabled() => settingsService.LoadSettings().WatchEnabled;
}
