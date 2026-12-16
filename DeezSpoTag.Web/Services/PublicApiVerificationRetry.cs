using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Bridge from a completed public API session verification to verification-driven retry.
/// </summary>
/// <remarks>
/// Lives in the web layer because releasing an item needs <see cref="DeezSpoTagApp"/>, which is
/// registered in the web host. The controllers call this after a verification completes; the policy
/// itself stays in <see cref="VerificationRetryService"/>.
/// </remarks>
public static class PublicApiVerificationRetry
{
    /// <summary>
    /// Records the verification and releases any queue items that were waiting on it.
    /// Never throws: a failure to release must not turn a successful verification into an error
    /// response, because the session itself is already valid at this point.
    /// </summary>
    public static async Task<int> OnVerifiedAsync(
        string slug,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken, bool deferRetry = false, string? verifiedProviders = null)
        => (await OnVerifiedDetailedAsync(slug, serviceProvider, cancellationToken, deferRetry, verifiedProviders)).Released;

    public static async Task<VerificationRetryService.RecoveryOutcome> OnVerifiedDetailedAsync(
        string slug,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken, bool deferRetry = false, string? verifiedProviders = null)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(PublicApiVerificationRetry))
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        var outcome = new VerificationRetryService.RecoveryOutcome(0, false);
        var service = scope.ServiceProvider.GetService<VerificationRetryService>();
        if (!deferRetry && service is null)
        {
            logger.LogWarning("Verification recovery infrastructure is unavailable for {Slug}.", slug);
            outcome = new VerificationRetryService.RecoveryOutcome(0, true);
        }
        else if (service is not null && !deferRetry)
        {
            try
            {
                var sessions = scope.ServiceProvider.GetRequiredService<ZarzSignedSessionCoordinator>();
                var providers = string.IsNullOrWhiteSpace(verifiedProviders) ? new[] { slug } : verifiedProviders.Split(',');
                var verified = new List<string>();
                foreach (var provider in providers)
                    if (DeezSpoTag.Services.Download.PublicApiSessionVerificationStore.TryNormalizeSlug(provider, out var normalized)
                        && await sessions.HasGatewayConfirmedSessionAsync(normalized, cancellationToken)) verified.Add(normalized);
                IReadOnlyList<string>? usable = null;
                outcome = await service.OnSessionsVerifiedDetailedAsync(verified, async (uuid, verifiedAt, verifiedProviders, token) =>
                {
                    var readiness = scope.ServiceProvider.GetRequiredService<WatchlistPublicApiReadinessService>();
                    usable ??= await readiness.GetUsablePublicSourcesAsync(token);
                    return await ReleaseAsync(scope.ServiceProvider, uuid, verifiedAt, verifiedProviders, usable, token);
                }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Verification recovery infrastructure failed for {Slug}.", slug);
                outcome = new VerificationRetryService.RecoveryOutcome(outcome.Released, true);
            }
        }

        // Notification housekeeping runs after verification recording and recovery and is
        // not awaited here. A stalled or failed notification operation therefore cannot
        // block admission or hide the recovery outcome.
        if (scope.ServiceProvider.GetService<INotificationSink>() is { } notifications)
        {
            var label = slug switch { "amazon" => "Amazon Music", "qobuz" => "Qobuz", "tidal" => "Tidal", "deezer" => "Deezer", _ => null };
            if (label is not null)
                QueueVerificationNotification(
                    notifications,
                    logger,
                    slug,
                    label,
                    scope.ServiceProvider.GetService<IPostDownloadTaskScheduler>());
        }

        return outcome;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PendingVerificationNotifications = new(StringComparer.OrdinalIgnoreCase);

    private static void QueueVerificationNotification(
        INotificationSink notifications, ILogger logger, string slug, string label,
        IPostDownloadTaskScheduler? scheduler)
    {
        // Bounded, coalesced housekeeping: one pending resolution per provider on
        // the bounded scheduler (tracked, failure-logged, owned shutdown), with
        // observable drops when the scheduler is unavailable or full. Scheduling
        // off the caller thread matters because invoking the sink inline would
        // run its synchronous prefix here and delay admission.
        if (!PendingVerificationNotifications.TryAdd(slug, 0))
        {
            return;
        }

        Func<IServiceProvider, CancellationToken, Task> work = async (_, _) =>
        {
            try
            {
                await ResolveVerificationNotificationAsync(notifications, logger, slug, label);
            }
            finally
            {
                PendingVerificationNotifications.TryRemove(slug, out _);
            }
        };

        if (scheduler is not null && scheduler.TryEnqueue($"verification-resolved:{slug}", slug, work))
        {
            return;
        }

        // No detached fallback: drop observably and clear the coalescing entry
        // so the next verification/readiness event can schedule again.
        PendingVerificationNotifications.TryRemove(slug, out _);
        logger.LogWarning(
            "Post-download scheduler unavailable or full for verification notification {Slug}; notification housekeeping dropped until the next verification event.",
            slug);
    }

    internal static ValueTask ResolveVerificationNotificationAsync(
        INotificationSink notifications, ILogger logger, string slug, string label)
        => notifications.TryResolveAsync(logger, $"verification_required:{slug}", manuallyResolved: false,
            $"{label} public API verified", "Downloads can use it again. No action was needed.");

    public static async Task<int> RecoverPendingAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken)
        => (await RecoverPendingDetailedAsync(serviceProvider, cancellationToken).ConfigureAwait(false)).Released;

    public static async Task<VerificationRetryService.RecoveryOutcome> RecoverPendingDetailedAsync(
        IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetService<VerificationRetryService>();
        if (service is null)
            return new VerificationRetryService.RecoveryOutcome(0, true);
        IReadOnlyList<string>? usable = null;
        async Task<bool> ReleaseWithReadiness(
            string uuid, DateTimeOffset verifiedAt, IReadOnlyCollection<string> verifiedProviders, CancellationToken token)
        {
            var readiness = scope.ServiceProvider.GetRequiredService<WatchlistPublicApiReadinessService>()
                ?? throw new InvalidOperationException(
                    "Watchlist public API readiness service is unavailable; verification recovery remains pending.");
            usable ??= await readiness.GetUsablePublicSourcesAsync(token);
            return await ReleaseAsync(scope.ServiceProvider, uuid, verifiedAt, verifiedProviders, usable, token);
        }

        var released = 0;
        var failed = false;
        // Converge after a stop between saving a replacement session and processing its
        // recovery notification: the durable gateway-confirmation stamp on the saved session
        // is replayed through the same epoch recording explicit verification uses. The
        // guarded requeue transition makes a repeat sweep converge on exactly one release.
        var sessions = scope.ServiceProvider.GetService<ZarzSignedSessionCoordinator>();
        var store = scope.ServiceProvider.GetService<DeezSpoTag.Services.Download.PublicApiSessionVerificationStore>();
        if (sessions is not null && store is not null)
        {
            foreach (var slug in DeezSpoTag.Services.Download.PublicApiSessionVerificationStore.PublicApiSlugs)
            {
                var confirmedAt = await sessions.GetLastGatewayConfirmedAtUtcAsync(slug, cancellationToken);
                var epoch = store.GetLastVerifiedAtUtc(slug);
                if (confirmedAt is { } at && (epoch is null || at > epoch.Value))
                {
                    var outcome = await service.OnSessionsVerifiedDetailedAsync(new[] { slug }, ReleaseWithReadiness, cancellationToken);
                    released += outcome.Released;
                    failed |= outcome.Failed;
                }
            }
        }

        var pending = await service.RecoverPendingDetailedAsync(ReleaseWithReadiness, cancellationToken);
        return new VerificationRetryService.RecoveryOutcome(released + pending.Released, failed || pending.Failed);
    }

    private static async Task<bool> ReleaseAsync(IServiceProvider scopedProvider, string queueUuid,
        DateTimeOffset verifiedEpochUtc, IReadOnlyCollection<string> verifiedProviders,
        IReadOnlyList<string> usable, CancellationToken cancellationToken)
    {
        var repository = scopedProvider.GetRequiredService<DownloadQueueRepository>();
        var item = await repository.GetByUuidAsync(queueUuid, cancellationToken);
        if (item is null) return false;
        var isWaiting = string.Equals(item.Status, "retry_waiting", StringComparison.OrdinalIgnoreCase);
        var isFailed = string.Equals(item.Status, "failed", StringComparison.OrdinalIgnoreCase);
        // A waiting row is not skipped here: the verification service has already checked its
        // current-generation typed evidence, and the guarded app transition rechecks eligibility.
        if (!isWaiting && !isFailed) return false;
        var sources = VerificationRetryService.GetPublicApiSources(item);
        if (sources.Count > 0 && !sources.Any(source => usable.Contains(source, StringComparer.OrdinalIgnoreCase))) return false;
        if (sources.Count == 0 && usable.Count == 0) return false;
        var app = scopedProvider.GetRequiredService<DeezSpoTagApp>();
        return await app.RetryDownloadAsync(queueUuid, verifiedEpochUtc, verifiedProviders,
            verificationRecovery: true, cancellationToken: cancellationToken);
    }
}
