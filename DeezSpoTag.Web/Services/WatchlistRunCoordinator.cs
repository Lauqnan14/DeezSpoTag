using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using DeezSpoTag.Core.Diagnostics;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Services.Notifications;

namespace DeezSpoTag.Web.Services;

public enum WatchlistTriggerKind
{
    All,
    Artist,
    Playlist
}

public enum WatchlistTriggerStatus
{
    Accepted,
    Coalesced,
    Disabled
}

public sealed record WatchlistTriggerRequest(
    WatchlistTriggerKind Kind,
    string Source,
    string Identifier);

public sealed record WatchlistTriggerResult(WatchlistTriggerStatus Status)
{
    public bool Scheduled => Status is not WatchlistTriggerStatus.Disabled;
}

/// <summary>
/// Structured, platform-level snapshot progress for one cycle.
///
/// This exists so the UI can report one line per platform ("Spotify - 18/24 checked - 2 changed")
/// instead of one activity message per playlist head request. Per-playlist detail is deliberately
/// NOT summarised here: it stays available on each playlist card, in watchlist history, and in the
/// logs. Only actionable outcomes (failures, truncation) are surfaced individually.
/// </summary>
public sealed record WatchlistPlatformProgress(
    string Source,
    string Label,
    int TotalPlaylists,
    int HeadsChecked,
    int Unchanged,
    int Changed,
    int New,
    int RequiresExpansion,
    int Failed,
    int Completed = 0,
    int Incomplete = 0,
    long HeadPhaseMs = 0,
    long TotalMs = 0,
    DateTimeOffset? StartedUtc = null,
    DateTimeOffset? CompletedUtc = null,
    int Prepared = 0, int Reconciling = 0, int Settled = 0, long ReconciliationMs = 0)
{
    /// <summary>Human-readable one-line summary, e.g. "20 checked - 2 changed - 18 unchanged".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { $"{HeadsChecked}/{TotalPlaylists} checked" };
            if (Prepared > 0) parts.Add($"{Prepared} prepared");
            if (Reconciling > 0) parts.Add($"{Reconciling} reconciling");
            if (Changed > 0)
            {
                parts.Add($"{Changed} changed");
            }

            if (New > 0)
            {
                parts.Add($"{New} new");
            }

            if (RequiresExpansion > 0)
            {
                parts.Add($"{RequiresExpansion} need refresh");
            }

            if (Incomplete > 0)
            {
                parts.Add($"{Incomplete} incomplete");
            }

            if (Failed > 0)
            {
                parts.Add($"{Failed} failed");
            }

            return string.Join(" · ", parts);
        }
    }
}

public sealed record WatchlistRuntimeHealth(
    bool IsRunning,
    bool TriggerPending,
    DateTimeOffset? LastCycleStartedUtc,
    DateTimeOffset? LastCycleCompletedUtc,
    string? LastAdmissionBlockReason,
    int LastRecoveredClaimCount,
    int PendingReconciliationRequests = 0,
    IReadOnlyList<WatchlistPlatformProgress>? Platforms = null,
    /// <summary>
    /// Lifecycle state of the worker itself: starting, recovering, waiting, running,
    /// retrying, failed or stopped. Empty on a legacy record that never reported it,
    /// which the UI must treat as unknown rather than healthy.
    /// </summary>
    string WorkerState = "",
    string? WorkerFailureStage = null,
    string? WorkerLastError = null,
    DateTimeOffset? WorkerFailureUtc = null,
    DateTimeOffset? WorkerNextRetryUtc = null)
{
    /// <summary>Never null, so callers and serializers do not each need their own null handling.</summary>
    public IReadOnlyList<WatchlistPlatformProgress> PlatformProgress => Platforms ?? [];
}

public sealed record WatchlistRuntimeResetResult(
    LibraryRepository.WatchlistRuntimeCleanupResult Cleanup,
    WatchlistTriggerStatus TriggerStatus);

public enum WatchlistWaitAction
{
    Wait,
    ReleaseNextBatch,
    StartSnapshotRun
}

public readonly record struct WatchlistBatchGate(
    bool HasUnsettledDownloads,
    DateTimeOffset? LastBatchCompletedUtc,
    DateTimeOffset? NextRunUtc,
    int UnsettledDownloadCount = 0,
    int PausedWatchlistDownloadCount = 0,
    int NonPausedUnsettledDownloadCount = 0);

public sealed class WatchlistRunCoordinator : BackgroundService
{
    private const string ArtistKind = "artist";
    private const string PlaylistKind = "playlist";
    private const string PlaylistWatchType = "playlist";
    private const string ArtistWatchType = "artist";
    private const int SourceCircuitFailureThreshold = 2;
    private const int SourceCircuitCooldownSeconds = 300;
    /// <summary>
    /// Worker-level recovery backoff: 5, 10, 20, 40, then a 60-second ceiling. This
    /// bounds how often the worker retries a recoverable lifecycle failure; it is
    /// not a change to any per-track or per-provider retry policy.
    /// </summary>
    internal static readonly int[] WorkerRetryDelaySeconds = [5, 10, 20, 40];
    internal const int MaxWorkerRetryDelaySeconds = 60;
    internal const int MaxWorkerErrorLength = 500;
    private readonly IServiceProvider _serviceProvider;
    private readonly IDeezSpoTagListener _toastEvents;
    private readonly BackgroundWorkCoordinator _workCoordinator;
    private readonly WatchlistRunSignal _runSignal;
    private readonly ILogger<WatchlistRunCoordinator> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _itemLocks = new();
    private readonly ConcurrentDictionary<string, WatchlistReconciliationRequestDto> _leasedRequests = new();
    private readonly ConcurrentDictionary<string, int> _consecutiveFailures = new();
    private readonly string _reconciliationLeaseOwner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private DateTimeOffset _lastDestinationRepairUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastIdentityIndexRefreshUtc = DateTimeOffset.MinValue;
    private readonly object _runtimeHealthGate = new();
    // Advisory head classifications by watch key, recorded as heads stream in and
    // consulted when a playlist settles so a change found by reconciliation is
    // counted exactly once. Guarded by _runtimeHealthGate; cleared per cycle.
    private readonly Dictionary<string, PlaylistHeadChangeState> _headChangeStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _activeCycleGate = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly SemaphoreSlim _missingTableAdmissionGate = new(1, 1);
    private Task? _quotaReadyAdmissionTask;
    private CancellationTokenSource? _activeCycleCancellation;
    private int _runtimeResetRequested;
    private WatchlistRuntimeHealth _runtimeHealth = new(false, false, null, null, null, 0);
    private int _workerFailureStreak;
    private int _executeStarted;
    private string? _lastWatchlistSummaryId;

    internal static int WorkerRetryDelaySecondsForAttempt(int attempt)
        => attempt <= WorkerRetryDelaySeconds.Length
            ? WorkerRetryDelaySeconds[attempt - 1]
            : MaxWorkerRetryDelaySeconds;

    /// <summary>
    /// Narrow lifecycle-fault injection seam for the hosted-lifecycle regressions.
    /// Invoked with the stage name at each guarded boundary; a non-null return is
    /// thrown as if that stage failed. Null in production.
    /// </summary>
    internal Func<string, Exception?>? LifecycleFaultInjectionForTesting { get; set; }

    /// <summary>
    /// Narrow retry-delay seam so lifecycle regressions do not sleep through the
    /// real 5/10/20/40/60-second worker recovery backoff. Null in production.
    /// </summary>
    internal Func<int, CancellationToken, Task>? LifecycleRetryDelayForTesting { get; set; }

    /// <summary>
    /// Narrow lease-renewal delay seam so lifecycle regressions can observe the
    /// renewal loop's cancellation without waiting five minutes. Null in production.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task>? LeaseRenewalDelayForTesting { get; set; }

    private void ThrowInjectedLifecycleFault(string stage)
    {
        var injected = LifecycleFaultInjectionForTesting?.Invoke(stage);
        if (injected is not null)
        {
            throw injected;
        }
    }

    public WatchlistRunCoordinator(
        IServiceProvider serviceProvider,
        BackgroundWorkCoordinator workCoordinator,
        WatchlistRunSignal runSignal,
        ILogger<WatchlistRunCoordinator> logger)
    {
        _serviceProvider = serviceProvider;
        _workCoordinator = workCoordinator;
        _runSignal = runSignal;
        _logger = logger;
        _toastEvents = serviceProvider.GetRequiredService<IDeezSpoTagListener>();
    }

    public WatchlistRunCoordinator(
        IServiceProvider serviceProvider,
        ILogger<WatchlistRunCoordinator> logger)
        : this(
            serviceProvider,
            new BackgroundWorkCoordinator(),
            new WatchlistRunSignal(),
            logger)
    {
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Marks the real hosted lifecycle, so runtime health can tell an unstarted
        // test coordinator from a worker whose ExecuteTask ended unexpectedly.
        Volatile.Write(ref _executeStarted, 1);
        await base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// The whole worker lifecycle lives inside recoverable boundaries: startup
    /// recovery first, then the scheduler loop. A recoverable failure at either
    /// boundary is retried in this same ExecuteAsync invocation with a bounded
    /// 5/10/20/40/60-second backoff, so a transient throw can no longer leave an
    /// enabled, due watchlist permanently unconsumed. Unexpected (non-recoverable)
    /// exceptions keep propagating and remain terminal; they are observed by
    /// <see cref="DeferredHostedService{TService}"/> and surfaced through
    /// <see cref="GetRuntimeHealth"/>. Genuine shutdown exits promptly without a
    /// failure log and reports state <c>stopped</c>.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Playlist watch service started.");
        var pathfinder = _serviceProvider.GetService<SpotifyPathfinderMetadataClient>();
        if (pathfinder is not null)
        {
            pathfinder.AuthenticationRecovered += HandleSpotifyAuthenticationRecoveredAsync;
        }

        try
        {
            if (!await RunStartupRecoveryWithRetriesAsync(stoppingToken))
            {
                return;
            }

            UpdateRuntimeHealth(health => health with { IsRunning = false, WorkerState = "waiting" });
            await RunSchedulerLoopWithRetriesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Any shutdown-path cancellation — including one that escaped a local
            // boundary — still ends the graceful path below as stopped.
        }
        finally
        {
            if (pathfinder is not null)
            {
                pathfinder.AuthenticationRecovered -= HandleSpotifyAuthenticationRecoveredAsync;
            }
        }

        SetWorkerState("stopped");
        _logger.LogInformation("Playlist watch service stopped.");
    }

    /// <summary>Startup recovery: retried until it succeeds, before any normal admission.</summary>
    /// <returns>False only when the worker is shutting down.</returns>
    private async Task<bool> RunStartupRecoveryWithRetriesAsync(CancellationToken stoppingToken)
    {
        SetWorkerState("recovering", "startup-recovery");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ThrowInjectedLifecycleFault("startup-recovery");
                await _workCoordinator.WaitForStartupGraceAsync(stoppingToken);
                await RecoverCoordinatorStateAsync(stoppingToken);
                ClearWorkerFailure();
                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                if (!await RecordWorkerRecoverableFailureAsync("startup-recovery", ex, stoppingToken))
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Scheduler wait plus one watch cycle: recoverable failures here retry the
    /// same attempt after the bounded backoff instead of ending the worker. The
    /// stage travels with the attempt so health names the boundary that actually
    /// failed; fatal (non-recoverable) cycle exceptions keep propagating and are
    /// never swallowed back into a healthy-looking success.
    /// </summary>
    private async Task RunSchedulerLoopWithRetriesAsync(CancellationToken stoppingToken)
    {
        var stage = "scheduler-wait";
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                stage = "scheduler-wait";
                ThrowInjectedLifecycleFault(stage);
                await WaitForFullRunDeadlineAsync(stoppingToken);
                stage = "cycle-run";
                ThrowInjectedLifecycleFault(stage);
                await ExecuteRunAsync(stoppingToken);
                // One successful wait+run attempt resets the failure streak.
                ClearWorkerFailure();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _runtimeResetRequested) != 0)
            {
                // A runtime reset cancelled the active cycle on purpose; the reset
                // itself re-requests a run, so this is not a worker failure.
            }
            catch (OperationCanceledException ex)
            {
                // A non-shutdown cancellation is recoverable: never exit the loop for it.
                if (!await RecordWorkerRecoverableFailureAsync(stage, ex, stoppingToken))
                {
                    return;
                }
            }
            catch (Exception ex) when (ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                if (!await RecordWorkerRecoverableFailureAsync(stage, ex, stoppingToken))
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> RecordWorkerRecoverableFailureAsync(string stage, Exception ex, CancellationToken stoppingToken)
    {
        var attempt = Interlocked.Increment(ref _workerFailureStreak);
        var delaySeconds = WorkerRetryDelaySecondsForAttempt(attempt);
        var nextRetryUtc = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
        _logger.LogError(
            ex,
            "Watchlist worker recoverable failure at {Stage}; retrying in {RetryDelaySeconds}s (attempt {Attempt}).",
            stage,
            delaySeconds,
            attempt);
        SetWorkerState("retrying", stage, SanitizeWorkerError(ex), nextRetryUtc);
        if (stoppingToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            var delay = LifecycleRetryDelayForTesting;
            if (delay is not null)
            {
                await delay(delaySeconds, stoppingToken);
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown arriving during the backoff must end the graceful path here,
            // never escape as a cancelled worker that health would report failed.
        }

        if (stoppingToken.IsCancellationRequested)
        {
            return false;
        }

        // The backoff expired: the retry attempt is now governed by the normal
        // scheduler wait (next_cycle_utc), which can legitimately be hours out.
        // The worker is waiting again, not retrying; the failure stays visible
        // as history until the attempt succeeds and clears it.
        SetWorkerState("waiting");
        lock (_runtimeHealthGate)
        {
            _runtimeHealth = _runtimeHealth with { WorkerNextRetryUtc = null };
        }

        return true;
    }

    private void ClearWorkerFailure()
    {
        Volatile.Write(ref _workerFailureStreak, 0);
        lock (_runtimeHealthGate)
        {
            // Called only after a successful lifecycle attempt: actual recovery is
            // what clears the failure, whatever state the attempt passed through.
            _runtimeHealth = _runtimeHealth with
            {
                WorkerState = "waiting",
                WorkerFailureStage = null,
                WorkerLastError = null,
                WorkerFailureUtc = null,
                WorkerNextRetryUtc = null
            };
        }
    }

    private void SetWorkerState(string state, string? stage = null, string? error = null, DateTimeOffset? nextRetryUtc = null)
    {
        lock (_runtimeHealthGate)
        {
            // The failure stage belongs to a failure. Phase transitions
            // (recovering/waiting/running/stopped) leave the last known failure
            // stage alone so a historical failure stays identifiable.
            var failureStage = state is "failed" or "retrying" ? stage ?? _runtimeHealth.WorkerFailureStage : _runtimeHealth.WorkerFailureStage;
            _runtimeHealth = _runtimeHealth with
            {
                WorkerState = state,
                WorkerFailureStage = failureStage,
                WorkerLastError = error ?? _runtimeHealth.WorkerLastError,
                WorkerFailureUtc = error is null ? _runtimeHealth.WorkerFailureUtc : DateTimeOffset.UtcNow,
                WorkerNextRetryUtc = nextRetryUtc ?? _runtimeHealth.WorkerNextRetryUtc
            };
        }
    }

    internal static string SanitizeWorkerError(Exception? exception)
    {
        if (exception is null)
        {
            return string.Empty;
        }

        var message = exception.Message ?? string.Empty;
        var flattened = new string(message
            .Select(character => char.IsControl(character) ? ' ' : character)
            .ToArray());
        var compact = string.Join(' ', flattened.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var typeName = exception.GetType().Name;
        var text = string.IsNullOrEmpty(compact) ? typeName : $"{typeName}: {compact}";
        return text.Length <= MaxWorkerErrorLength ? text : text[..MaxWorkerErrorLength] + "…";
    }

    private async Task HandleSpotifyAuthenticationRecoveredAsync(
        SpotifyPathfinderMetadataClient.PathfinderAuthRecovery recovery,
        CancellationToken cancellationToken)
    {
        if (!IsWatchlistEnabled())
        {
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return;
        }

        var reconciler = scope.ServiceProvider.GetRequiredService<PlaylistWatchReconciler>();
        await repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                PlaylistWatchType,
                "spotify",
                IsOpen: false,
                OpenUntilUtc: null,
                Reason: null,
                Fingerprint: null,
                FailureCount: 0),
            cancellationToken);

        var recovered = 0;
        var playlists = await repository.GetPlaylistWatchlistAsync(cancellationToken);
        foreach (var playlist in playlists.Where(IsRecoverableSpotifyAuthenticationFailure))
        {
            await reconciler.UpdatePlaylistStateAsync(
                playlist.Source,
                playlist.SourceId,
                playlist.TrackCount,
                playlist.SnapshotId,
                WatchlistPlaylistState.Pending,
                lastRunMessage: null,
                nextAttemptUtc: null,
                consecutiveFailures: 0,
                cancellationToken: cancellationToken,
                touchLastChecked: false);
            ResetPlaylistRuntimeState(playlist.Source, playlist.SourceId);
            // No reconciliation request: auth recovery clears the stale failure state,
            // and the next authorized cycle rechecks these playlists. Recovery must not
            // launch a full snapshot run on its own.
            recovered++;
        }

        if (recovered > 0)
        {
            _logger.LogInformation(
                "Spotify authentication recovered; cleared {PlaylistCount} stale playlist auth states. Previous code={FailureCode}, incident={IncidentId}.",
                recovered,
                recovery.RecoveredFailureCode ?? "unknown",
                recovery.RecoveredIncidentId ?? "unknown");
        }
    }

    internal static bool IsRecoverableSpotifyAuthenticationFailure(PlaylistWatchlistDto playlist)
    {
        if (!string.Equals(NormalizeSource(playlist.Source), "spotify", StringComparison.Ordinal))
        {
            return false;
        }

        var status = (playlist.LastRunStatus ?? string.Empty).Trim().ToLowerInvariant();
        if (status is not ("source_failure" or "circuit_open" or "backoff"))
        {
            return false;
        }

        return (playlist.LastRunMessage ?? string.Empty).Contains("spotify_auth_", StringComparison.OrdinalIgnoreCase);
    }

    private TimeSpan GetWatchInterval()
    {
        using var scope = _serviceProvider.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        return GetWatchInterval(settingsService.LoadSettings());
    }

    private static TimeSpan GetWatchInterval(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings)
    {
        var seconds = Math.Max(
            settings.WatchPollIntervalSeconds,
            DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings.MinimumWatchPollIntervalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    private int GetWatchMaxItemsPerRun()
    {
        using var scope = _serviceProvider.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        return Math.Max(1, settingsService.LoadSettings().WatchMaxItemsPerRun);
    }

    /// <summary>
    /// Queues quota-ready admission in the background so snapshot reconciliation can
    /// keep populating the missing-tracks table while the batch is dispatched. The
    /// admission itself runs through the same single missing-table gate
    /// (<see cref="AdmitMissingTracksOnceAsync"/>); if one is already running, this
    /// wakeup is a no-op because that run re-reads the table when it dispatches.
    /// </summary>
    private void QueueQuotaReadyAdmission(CancellationToken stoppingToken)
    {
        if (_quotaReadyAdmissionTask is { IsCompleted: false })
        {
            return;
        }

        _quotaReadyAdmissionTask = Task.Run(async () =>
        {
            try
            {
                await AdmitMissingTracksOnceAsync(_serviceProvider, allowBelowQuota: false, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown: the next run re-reads the missing table from durable state.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Background quota-ready Watchlist admission failed; the next admission pass will retry.");
            }
        }, stoppingToken);
    }

    private async Task AwaitQuotaReadyAdmissionAsync()
    {
        var task = _quotaReadyAdmissionTask;
        if (task is not null)
        {
            await task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The one admission dispatch used by every trigger. Serialized so concurrent
    /// wakeups (quota reached during snapshots, final traversal, or a destination
    /// move releasing the gate) can never dispatch two batches at once.
    /// <paramref name="allowBelowQuota"/> is true only on final/release passes; the
    /// engine still grants the exception solely from the missing-table row count.
    /// </summary>
    private async Task AdmitMissingTracksOnceAsync(
        IServiceProvider serviceProvider,
        bool allowBelowQuota,
        CancellationToken cancellationToken)
    {
        await _missingTableAdmissionGate.WaitAsync(cancellationToken);
        try
        {
            using var scope = serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (!repository.IsConfigured)
            {
                return;
            }

            var playlists = await repository.GetPlaylistWatchlistAsync(cancellationToken);
            var reconciler = scope.ServiceProvider.GetRequiredService<PlaylistWatchReconciler>();
            await reconciler.AdmitDueMissingTracksFromLedgerAsync(playlists, cancellationToken, allowBelowQuota);
        }
        finally
        {
            _missingTableAdmissionGate.Release();
        }
    }

    /// <summary>
    /// A snapshot fetch is at least six hours after the previous one. Snapshots are
    /// read-only playlist checks that populate the missing table, so a due snapshot
    /// always starts on schedule — a closed batch gate never defers it.
    /// <paramref name="batchGateClosed"/> means the previous batch still has unsettled
    /// files (not yet at their destination folders); while it is closed no new batch
    /// is admitted, and there is no top-up of the running batch.
    /// </summary>
    internal static WatchlistWaitAction DecideWaitAction(
        DateTimeOffset nowUtc,
        DateTimeOffset? nextSnapshotUtc,
        bool batchGateClosed,
        bool missingTracksRemain,
        bool hasPendingReconciliation = false,
        bool watchEnabled = true)
    {
        // Disabled in Settings: no snapshots are taken at all. Enabling from
        // Settings starts the run (StartEnabledWatchlistAsync); until then the
        // coordinator waits without fetching, whatever is due or pending.
        if (!watchEnabled)
        {
            return WatchlistWaitAction.Wait;
        }

        // hasPendingReconciliation means a newly requested (pending, due) reconciliation
        // exists — see CountPendingDueWatchlistReconciliationRequestsAsync. Only explicit
        // user actions create those. Retry rows and expired leases are recovery state and
        // deliberately do not set it: they must never start a full snapshot cycle.
        var snapshotDue = !nextSnapshotUtc.HasValue || nextSnapshotUtc.Value <= nowUtc;
        if (snapshotDue || hasPendingReconciliation)
        {
            return WatchlistWaitAction.StartSnapshotRun;
        }

        if (batchGateClosed)
        {
            return WatchlistWaitAction.Wait;
        }

        return missingTracksRemain
            ? WatchlistWaitAction.ReleaseNextBatch
            : WatchlistWaitAction.Wait;
    }

    internal static string BuildPausedWatchlistBlockReason(int pausedCount, int activeDownloadCount)
        => pausedCount >= activeDownloadCount
            ? $"Waiting for {pausedCount} paused watchlist download(s) to resume."
            : $"Waiting for {activeDownloadCount} watchlist download(s) ({pausedCount} paused) to finish downloading or move to their destination folder.";

    private async Task WaitForFullRunDeadlineAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetService<LibraryRepository>();
            if (repository == null || !repository.IsConfigured)
            {
                await Task.Delay(GetWatchInterval(), cancellationToken);
                return;
            }

            var scheduler = await repository.GetWatchlistSchedulerStateAsync(PlaylistWatchType, cancellationToken);
            var gate = await EvaluateBatchGateAsync(repository, scheduler?.CycleStartedUtc, cancellationToken);
            // The batch gate is closed while any file from the current batch is still
            // unsettled (not yet at its destination folder, or terminally settled).
            // There is no top-up: a partially finished batch does not reopen admission.
            // Snapshots are never deferred by batch state (DecideWaitAction checks due first).
            var batchGateClosed = gate.HasUnsettledDownloads;
            var missingTracksRemain = await repository.CountDuePlaylistWatchMissingTracksAsync(cancellationToken) > 0;
            // Only a newly requested (pending, due) reconciliation starts a snapshot run
            // early: manual checks, playlist adds, enabling, and whole-runtime resets.
            // Retry rows and expired leases are recovery state for work an authorized run
            // already attempted; they stay durable and are claimed by the next authorized
            // cycle instead of launching full snapshot scans (and run summaries) on their
            // own backoff timers. Snapshots are read-only, so an authorized run is not
            // deferred by an active download batch.
            var hasPendingReconciliation =
                await repository.CountPendingDueWatchlistReconciliationRequestsAsync(cancellationToken) > 0;
            var action = DecideWaitAction(
                DateTimeOffset.UtcNow,
                scheduler?.NextCycleUtc,
                batchGateClosed,
                missingTracksRemain,
                hasPendingReconciliation,
                IsWatchlistEnabled());
            if (action == WatchlistWaitAction.StartSnapshotRun)
            {
                return;
            }

            if (action == WatchlistWaitAction.ReleaseNextBatch)
            {
                await ReleaseNextAdmissionBatchAsync(repository, cancellationToken);
                continue;
            }

            if (gate.PausedWatchlistDownloadCount > 0)
            {
                UpdateRuntimeHealth(health => health with
                {
                    LastAdmissionBlockReason = BuildPausedWatchlistBlockReason(
                        gate.PausedWatchlistDownloadCount, gate.UnsettledDownloadCount)
                });
            }
            else if (gate.HasUnsettledDownloads)
            {
                UpdateRuntimeHealth(health => health with
                {
                    LastAdmissionBlockReason = WatchlistQueueAdmissionService.BuildBatchUnsettledBlockReason(
                        gate.UnsettledDownloadCount)
                });
            }
            else
            {
                UpdateRuntimeHealth(health => health with { LastAdmissionBlockReason = null });
            }

            if (batchGateClosed
                && scheduler is not null
                && !string.Equals(scheduler.CycleStatus, "waiting_downloads", StringComparison.OrdinalIgnoreCase))
            {
                await repository.UpdateWatchlistCycleStateAsync(
                    PlaylistWatchType,
                    "waiting_downloads",
                    scheduler.CycleStartedUtc,
                    scheduler.CycleCompletedUtc,
                    scheduler.NextCycleUtc,
                    cancellationToken);
            }

            if (batchGateClosed)
            {
                await ProcessWaitSignalAsync(
                    DateTimeOffset.UtcNow.AddSeconds(15),
                    TimeSpan.FromSeconds(15),
                    cancellationToken);
                continue;
            }

            if (scheduler?.NextCycleUtc is not { } deadlineUtc)
            {
                return;
            }
            // Retry/lease due times deliberately do not shorten this wait: recovery rows
            // never start a snapshot cycle. They are claimed by the next authorized cycle
            // (scheduled deadline above, or a pending user request).
            // Target sync no longer wakes or runs on this loop at all: the independent
            // sync worker owns due-time waking for recorded requests.
            await ProcessWaitSignalAsync(
                deadlineUtc,
                Max(TimeSpan.Zero, deadlineUtc - DateTimeOffset.UtcNow),
                cancellationToken,
                WatchlistWakeReason.ScheduledRefresh);
        }
    }

    private async Task ReleaseNextAdmissionBatchAsync(
        LibraryRepository repository,
        CancellationToken cancellationToken)
    {
        var sync = _serviceProvider.GetService<WatchlistPostDownloadSyncService>();
        if (sync is not null)
        {
            // Finalization only. Target sync is drained by the independent worker, so a
            // slow target server can never delay admission batch release.
            await sync.ProcessFinalizationWorkAsync(cancellationToken);
        }

        // The gate is closed while any file from the current batch is unsettled.
        // Paused files are unsettled too, so they pause admission here (never manual
        // downloads, which have no Watchlist claim). Destination moves re-wake this
        // loop; a partially finished batch is never topped up.
        var batchGate = await EvaluateBatchGateAsync(repository, null, cancellationToken);
        if (batchGate.HasUnsettledDownloads)
        {
            UpdateRuntimeHealth(health => health with
            {
                LastAdmissionBlockReason = batchGate.PausedWatchlistDownloadCount > 0
                    ? BuildPausedWatchlistBlockReason(
                        batchGate.PausedWatchlistDownloadCount, batchGate.UnsettledDownloadCount)
                    : WatchlistQueueAdmissionService.BuildBatchUnsettledBlockReason(
                        batchGate.UnsettledDownloadCount)
            });
            await ProcessWaitSignalAsync(
                DateTimeOffset.UtcNow.AddSeconds(15),
                TimeSpan.FromSeconds(15),
                cancellationToken);
            return;
        }

        // An unverified download session stops queue admission (public-API-only
        // downloads cannot proceed), but the missing table stays populated from
        // snapshots, so admission resumes immediately once a session verifies.
        var admission = _serviceProvider.GetRequiredService<WatchlistQueueAdmissionService>();
        var orchestrationService = _serviceProvider.GetService<DownloadOrchestrationService>();
        var queueGate = orchestrationService is null
            ? await admission.EvaluateQueueGateAsync(cancellationToken)
            : await admission.EvaluateQueueGateAsync(orchestrationService, cancellationToken);
        if (!queueGate.Allowed)
        {
            UpdateRuntimeHealth(health => health with { LastAdmissionBlockReason = queueGate.Message });
            await ProcessWaitSignalAsync(
                DateTimeOffset.UtcNow.AddSeconds(15),
                TimeSpan.FromSeconds(15),
                cancellationToken);
            return;
        }

        UpdateRuntimeHealth(health => health with { LastAdmissionBlockReason = null });

        var batchLimit = GetWatchMaxItemsPerRun();
        var token = admission.BeginRun(batchLimit);
        try
        {
            await AdmitMissingTracksOnceAsync(
                _serviceProvider,
                allowBelowQuota: true,
                cancellationToken);
        }
        finally
        {
            admission.EndRun(token);
        }

        await ProcessWaitSignalAsync(
            DateTimeOffset.UtcNow.AddSeconds(15),
            TimeSpan.FromSeconds(15),
            cancellationToken);
    }

    private async Task ProcessWaitSignalAsync(
        DateTimeOffset workDeadlineUtc,
        TimeSpan delay,
        CancellationToken cancellationToken,
        WatchlistWakeReason timeoutReason = WatchlistWakeReason.Finalization)
    {
        var reason = await _runSignal.WaitAsync(delay, cancellationToken, timeoutReason);
        if (reason.HasFlag(WatchlistWakeReason.Finalization))
        {
            await ProcessCountdownFinalizationWorkAsync(workDeadlineUtc, cancellationToken);
        }
    }

    private async Task<WatchlistBatchGate> EvaluateBatchGateAsync(
        LibraryRepository repository,
        DateTimeOffset? batchStartedUtc,
        CancellationToken cancellationToken)
    {
        var claims = await repository.GetAllPlaylistWatchDownloadClaimsAsync(status: null, cancellationToken);
        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        // Only queue rows linked to a Watchlist claim can affect the gate, so the whole
        // download history is never loaded here (this runs every 15 seconds while waiting).
        var queueItems = await queueRepository.GetTasksByUuidsAsync(
            claims.Select(static claim => claim.QueueUuid).ToList(),
            cancellationToken);
        return EvaluateBatchGate(claims, queueItems, batchStartedUtc, DateTimeOffset.UtcNow, GetWatchInterval());
    }

    internal static WatchlistBatchGate EvaluateBatchGate(
        IReadOnlyList<PlaylistWatchDownloadClaimDto> claims,
        IReadOnlyList<DownloadQueueItem> queueItems,
        DateTimeOffset? batchStartedUtc,
        DateTimeOffset nowUtc,
        TimeSpan watchInterval)
    {
        var queueByUuid = queueItems.ToDictionary(static item => item.QueueUuid, StringComparer.OrdinalIgnoreCase);
        // Every queue row linked to a Watchlist claim belongs to a batch, whatever the
        // claim's own status: a retried row is unsettled again, a moved row is settled
        // even while its claim still awaits finalization matching. Claim lease expiry
        // is deliberately not used — only destination arrival (or terminal settlement)
        // opens the gate, because a lease can expire while the file is still moving.
        var unsettledQueueItems = claims
            .Select(static claim => claim.QueueUuid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(uuid => queueByUuid.TryGetValue(uuid, out var item)
                && DownloadQueueRecoveryPolicy.IsWatchlistBatchQueueItemUnsettled(item))
            .Select(uuid => queueByUuid[uuid])
            .ToList();
        var unsettledCount = unsettledQueueItems.Count;
        if (unsettledCount > 0)
        {
            // Paused watchlist downloads pause admission only: they count toward the
            // admission gate but must not block snapshot progress or missing-table
            // population, so they are reported separately from other unsettled work.
            var pausedCount = unsettledQueueItems.Count(static item =>
                string.Equals(NormalizeStatus(item.Status), "paused", StringComparison.Ordinal));
            return new WatchlistBatchGate(
                true, null, null, unsettledCount,
                PausedWatchlistDownloadCount: pausedCount,
                NonPausedUnsettledDownloadCount: unsettledCount - pausedCount);
        }

        if (!batchStartedUtc.HasValue)
        {
            return new WatchlistBatchGate(false, null, null);
        }

        var completionCandidates = new List<DateTimeOffset>();
        foreach (var claim in claims)
        {
            if (queueByUuid.TryGetValue(claim.QueueUuid, out var item)
                && item.CreatedAt >= batchStartedUtc.Value)
            {
                completionCandidates.Add(item.UpdatedAt);
            }
            else if (claim.UpdatedAt >= batchStartedUtc.Value)
            {
                completionCandidates.Add(claim.UpdatedAt);
            }
        }

        if (completionCandidates.Count == 0)
        {
            return new WatchlistBatchGate(false, null, null);
        }

        var completedUtc = completionCandidates.Max();
        return new WatchlistBatchGate(false, completedUtc, completedUtc + watchInterval);
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right)
        => left >= right ? left : right;

    private async Task ProcessCountdownFinalizationWorkAsync(
        DateTimeOffset fullRunDeadlineUtc,
        CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured || !IsWatchlistEnabled())
        {
            return;
        }

        var coordinatorWork = scope.ServiceProvider.GetService<WatchlistPostDownloadSyncService>();
        if (coordinatorWork is null)
        {
            return;
        }

        await WatchlistPerformanceMeasurement.TimeAsync("finalization_work", () => coordinatorWork.ProcessFinalizationWorkAsync(
            cancellationToken,
            shouldStop: () => DateTimeOffset.UtcNow >= fullRunDeadlineUtc));
    }

    private static async Task RunActiveCycleFinalizationWorkAsync(
        WatchlistPostDownloadSyncService coordinatorWork,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await WatchlistPerformanceMeasurement.TimeAsync("finalization_work", () => coordinatorWork.ProcessFinalizationWorkAsync(
                cancellationToken,
                shouldStop: () => cancellationToken.IsCancellationRequested));
            // Idle backoff between finalization passes: polling outbox claims every second
            // only adds SQLite chatter during long cycles. Target sync is not part of this
            // loop; the independent sync worker drains recorded requests.
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        }
    }

    public Task<WatchlistTriggerResult> TriggerRunOnceAsync(CancellationToken cancellationToken = default)
        => TriggerAsync(new WatchlistTriggerRequest(WatchlistTriggerKind.All, string.Empty, string.Empty), cancellationToken);

    public async Task<WatchlistTriggerResult> StartEnabledWatchlistAsync(CancellationToken cancellationToken = default)
    {
        if (!IsWatchlistEnabled())
        {
            return new WatchlistTriggerResult(WatchlistTriggerStatus.Disabled);
        }

        await _cycleGate.WaitAsync(cancellationToken);
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (!repository.IsConfigured)
            {
                return new WatchlistTriggerResult(WatchlistTriggerStatus.Disabled);
            }

            var requestAccepted = await repository.EnqueueWatchlistReconciliationRequestAsync(
                "all",
                string.Empty,
                string.Empty,
                cancellationToken);
            await repository.UpdateWatchlistCycleStateAsync(
                PlaylistWatchType,
                "due",
                cycleStartedUtc: null,
                cycleCompletedUtc: null,
                nextCycleUtc: DateTimeOffset.UtcNow,
                cancellationToken);
            _runSignal.Request(WatchlistWakeReason.Reset);
            return new WatchlistTriggerResult(
                requestAccepted ? WatchlistTriggerStatus.Accepted : WatchlistTriggerStatus.Coalesced);
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    public Task<WatchlistTriggerResult> TriggerArtistOnceAsync(long artistId, CancellationToken cancellationToken = default)
        => TriggerAsync(
            new WatchlistTriggerRequest(WatchlistTriggerKind.Artist, ArtistKind, artistId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            cancellationToken);

    public Task<WatchlistTriggerResult> TriggerPlaylistOnceAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken = default)
        => TriggerAsync(new WatchlistTriggerRequest(WatchlistTriggerKind.Playlist, source, sourceId), cancellationToken);

    public async Task<WatchlistTriggerResult> TriggerAsync(
        WatchlistTriggerRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsWatchlistEnabled())
        {
            return new WatchlistTriggerResult(WatchlistTriggerStatus.Disabled);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return new WatchlistTriggerResult(WatchlistTriggerStatus.Disabled);
        }
        var requestAccepted = await repository.EnqueueWatchlistReconciliationRequestAsync(
            request.Kind switch
            {
                WatchlistTriggerKind.Playlist => PlaylistKind,
                WatchlistTriggerKind.Artist => ArtistKind,
                _ => "all"
            },
            request.Source,
            request.Identifier,
            cancellationToken);
        _runSignal.Request(WatchlistWakeReason.Reconciliation);
        return new WatchlistTriggerResult(
            requestAccepted ? WatchlistTriggerStatus.Accepted : WatchlistTriggerStatus.Coalesced);
    }

    private bool IsWatchlistEnabled()
    {
        using var scope = _serviceProvider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>().LoadSettings().WatchEnabled;
    }

    public void ResetPlaylistRuntimeState(string source, string sourceId)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        var normalizedSource = NormalizeSource(source);
        var normalizedSourceId = sourceId.Trim();
        var key = $"playlist:{normalizedSource}:{normalizedSourceId}";
        _consecutiveFailures.TryRemove(key, out _);
    }

    public WatchlistRuntimeHealth GetRuntimeHealth()
    {
        lock (_runtimeHealthGate)
        {
            var health = _runtimeHealth with { TriggerPending = _runSignal.IsPending };
            return ObserveExecuteTaskOutcome(health);
        }
    }

    /// <summary>
    /// Belt-and-braces worker truth: even if a failure escaped the recoverable
    /// boundary and faulted <see cref="BackgroundService.ExecuteTask"/> before any
    /// local handler recorded it, health must report failed. The stage of a fault
    /// that escaped local handling is honestly <c>execute-task</c> — the escape
    /// point, not a stage a local handler observed. An un-started coordinator
    /// (some tests call single runs directly) reports nothing; a worker that
    /// completed or was cancelled outside the graceful shutdown path must not
    /// read as healthy idle — only the shutdown path records <c>stopped</c>.
    /// </summary>
    private WatchlistRuntimeHealth ObserveExecuteTaskOutcome(WatchlistRuntimeHealth health)
    {
        if (Volatile.Read(ref _executeStarted) == 0)
        {
            return health;
        }

        var executeTask = ExecuteTask;
        if (executeTask is null)
        {
            // A null ExecuteTask means the hosted lifecycle never ran it.
            return health;
        }

        if (executeTask.IsFaulted)
        {
            var fault = executeTask.Exception is null
                ? null
                : executeTask.Exception.Flatten().InnerException ?? (Exception)executeTask.Exception;
            return health.WorkerState == "failed" && health.WorkerLastError is not null
                ? health
                : health with
                {
                    WorkerState = "failed",
                    WorkerFailureStage = "execute-task",
                    WorkerLastError = SanitizeWorkerError(fault),
                    WorkerFailureUtc = health.WorkerFailureUtc ?? DateTimeOffset.UtcNow
                };
        }

        if (executeTask.IsCompletedSuccessfully && health.WorkerState != "stopped")
        {
            return health with
            {
                WorkerState = "failed",
                WorkerFailureStage = health.WorkerFailureStage ?? "execute-completed",
                WorkerLastError = health.WorkerLastError
                    ?? "Watchlist worker exited unexpectedly without a shutdown.",
                WorkerFailureUtc = health.WorkerFailureUtc ?? DateTimeOffset.UtcNow
            };
        }

        if (executeTask.IsCanceled && health.WorkerState != "stopped")
        {
            return health with
            {
                WorkerState = "failed",
                WorkerFailureStage = health.WorkerFailureStage ?? "execute-cancelled",
                WorkerLastError = health.WorkerLastError
                    ?? "Watchlist worker was cancelled outside the shutdown path.",
                WorkerFailureUtc = health.WorkerFailureUtc ?? DateTimeOffset.UtcNow
            };
        }

        return health;
    }

    public void ResetPlaylistRuntimeStateForAll(IReadOnlyCollection<PlaylistWatchlistDto> playlists)
    {
        if (playlists == null || playlists.Count == 0)
        {
            return;
        }

        foreach (var playlist in playlists)
        {
            if (playlist == null)
            {
                continue;
            }

            ResetPlaylistRuntimeState(playlist.Source, playlist.SourceId);
        }
    }

    public async Task ResetSourceCircuitAsync(string source, CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return;
        }

        await repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                PlaylistWatchType,
                NormalizeSource(source),
                IsOpen: false,
                OpenUntilUtc: null,
                Reason: null,
                Fingerprint: null,
                FailureCount: 0),
            cancellationToken);
    }

    public async Task<WatchlistRuntimeResetResult> ResetRuntimeAsync(CancellationToken cancellationToken)
        => await ResetRuntimeCoreAsync(
            preserveDownloadFinalization: false,
            restartWhenEnabled: true,
            cancellationToken);

    public async Task DisableWatchlistAsync(CancellationToken cancellationToken)
        => _ = await ResetRuntimeCoreAsync(
            preserveDownloadFinalization: true,
            restartWhenEnabled: false,
            cancellationToken);

    private async Task<WatchlistRuntimeResetResult> ResetRuntimeCoreAsync(
        bool preserveDownloadFinalization,
        bool restartWhenEnabled,
        CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _runtimeResetRequested, 1);
        lock (_activeCycleGate)
        {
            var activeCycle = _activeCycleCancellation;
            // Cleared before cancelling: the run's own using-disposal can win this race, and
            // a disposed source must be a no-op for the reset instead of an exception.
            _activeCycleCancellation = null;
            try
            {
                activeCycle?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The cycle already finished and disposed its token source.
            }
        }
        _runSignal.Request(WatchlistWakeReason.Reset);

        var acquired = false;
        try
        {
            await _cycleGate.WaitAsync(cancellationToken);
            acquired = true;
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            // Cleared before the bulk cleanup: a stale marker must not survive a failed
            // cleanup, and the explicit update is observable even though the cleanup also
            // deletes the scheduler row.
            await repository.ClearWatchlistSchedulerActiveItemAsync(PlaylistWatchType, cancellationToken);
            var cleanup = preserveDownloadFinalization
                ? await repository.ClearDisabledWatchlistRuntimeAsync(cancellationToken)
                : await repository.ClearWatchlistRuntimeAsync(cancellationToken);

            _consecutiveFailures.Clear();
            _lastDestinationRepairUtc = DateTimeOffset.MinValue;
            _lastIdentityIndexRefreshUtc = DateTimeOffset.MinValue;
            // The reset clears cycle bookkeeping but must not erase an unresolved
            // worker failure, and it must not invent a completed cycle: the worker
            // fields and LastCycleCompletedUtc are preserved/null respectively.
            // Only actual recovery (ClearWorkerFailure) clears the failure state.
            UpdateRuntimeHealth(health => health with
            {
                IsRunning = false,
                LastCycleStartedUtc = null,
                LastCycleCompletedUtc = null,
                LastAdmissionBlockReason = null,
                LastRecoveredClaimCount = 0,
                PendingReconciliationRequests = 0
            });

            var triggerStatus = WatchlistTriggerStatus.Disabled;
            if (restartWhenEnabled && IsWatchlistEnabled())
            {
                var accepted = await repository.EnqueueWatchlistReconciliationRequestAsync(
                    "all",
                    string.Empty,
                    string.Empty,
                    cancellationToken);
                await repository.UpdateWatchlistCycleStateAsync(
                    PlaylistWatchType,
                    "due",
                    cycleStartedUtc: null,
                    cycleCompletedUtc: null,
                    nextCycleUtc: DateTimeOffset.UtcNow,
                    cancellationToken);
                triggerStatus = accepted ? WatchlistTriggerStatus.Accepted : WatchlistTriggerStatus.Coalesced;
            }

            return new WatchlistRuntimeResetResult(cleanup, triggerStatus);
        }
        finally
        {
            Interlocked.Exchange(ref _runtimeResetRequested, 0);
            if (acquired)
            {
                _cycleGate.Release();
            }
        }
    }

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Watch cycle entrypoint intentionally centralizes lock, failure handling, and lifecycle semantics.")]
    private Task RunOnceAsync(CancellationToken stoppingToken)
        => ExecuteRunAsync(stoppingToken);

    private async Task ExecuteRunAsync(CancellationToken stoppingToken)
    {
        using var runMeasurement = WatchlistPerformanceMeasurement.Start(_logger, "run", "watchlist");
        try { await WatchlistPerformanceMeasurement.TimeAsync("cycle_gate_wait", () => _cycleGate.WaitAsync(stoppingToken)); }
        catch (OperationCanceledException) { runMeasurement.SetOutcome("cancelled"); throw; }
        try
        {
            await ExecuteRunCoreAsync(stoppingToken, runMeasurement);
        }
        finally
        {
            try
            {
                // A setup fault can escape before the cycle body's own finally runs, so the
                // active-cycle projection and health flag are also cleared here. No other
                // run can be active while this run still holds the gate.
                lock (_activeCycleGate)
                {
                    _activeCycleCancellation = null;
                }
                UpdateRuntimeHealth(health => health with { IsRunning = false });
            }
            finally
            {
                // Unconditional release: CTS creation, runtime-health updates and the cycle
                // itself (including OOM-class failures) must never leak the gate.
                _cycleGate.Release();
            }
        }
    }

    private async Task ExecuteRunCoreAsync(
        CancellationToken stoppingToken,
        WatchlistPerformanceMeasurement runMeasurement)
    {
        using var cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (_activeCycleGate)
        {
            _activeCycleCancellation = cycleCancellation;
        }
        if (Volatile.Read(ref _runtimeResetRequested) != 0)
        {
            cycleCancellation.Cancel();
        }
        ThrowInjectedLifecycleFault("cycle-setup");
        UpdateRuntimeHealth(health => health with
        {
            IsRunning = true,
            WorkerState = "running",
            LastCycleStartedUtc = DateTimeOffset.UtcNow,
            LastAdmissionBlockReason = null,
            LastRecoveredClaimCount = 0
        });
        var cycleStartedUtc = DateTimeOffset.UtcNow;
        var cycleCompleted = false;
        try
        {
            using (var scope = _serviceProvider.CreateScope())
            {
                var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
                if (repository.IsConfigured)
                {
                    await repository.UpdateWatchlistCycleStateAsync(
                        PlaylistWatchType,
                        "running",
                        cycleStartedUtc,
                        cycleCompletedUtc: null,
                        nextCycleUtc: null,
                        cycleCancellation.Token);
                }
            }
            await WatchlistPerformanceMeasurement.TimeAsync("watch_cycle", () => RunOneWatchCycleAsync(cycleCancellation.Token));
            cycleCompleted = true;
            runMeasurement.SetOutcome("completed");
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Watchlist cycle canceled for runtime reset.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Deliberately no broad exception catch above. Every cycle failure —
        // recoverable or fatal — flows to the scheduler-loop boundary, which
        // applies ExpectedExceptionPolicy.IsRecoverable: recoverable failures
        // are retried with the worker backoff and visible in runtime health;
        // fatal ones stay terminal. Swallowing them here would let the outer
        // loop clear the failure as though the attempt had succeeded.
        finally
        {
            var cycleCompletedUtc = DateTimeOffset.UtcNow;
            if (!cycleCompleted) runMeasurement.SetOutcome(cycleCancellation.IsCancellationRequested ? "cancelled" : "failed");
            if (!stoppingToken.IsCancellationRequested
                && Volatile.Read(ref _runtimeResetRequested) == 0
                && IsWatchlistEnabled())
            {
                try
                {
                    using var scope = _serviceProvider.CreateScope();
                    var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
                    if (repository.IsConfigured)
                    {
                        var batchGate = await EvaluateBatchGateAsync(repository, cycleStartedUtc, stoppingToken);
                        var completionAnchorUtc = batchGate.LastBatchCompletedUtc ?? cycleCompletedUtc;
                        var nextCycleUtc = completionAnchorUtc + GetWatchInterval();
                        string? lastCyclePlatformsJson = null;
                        lock (_runtimeHealthGate)
                        {
                            var platforms = _runtimeHealth.PlatformProgress;
                            if (platforms.Count > 0)
                            {
                                lastCyclePlatformsJson = JsonSerializer.Serialize(platforms);
                            }
                        }

                        await repository.UpdateWatchlistCycleStateAsync(
                            PlaylistWatchType,
                            batchGate.HasUnsettledDownloads
                                ? "waiting_downloads"
                                : cycleCompleted ? "completed" : "failed",
                            cycleStartedUtc,
                            completionAnchorUtc,
                            nextCycleUtc,
                            stoppingToken,
                            lastCycleTrackChanges: (int)((runMeasurement.Values.TryGetValue("heads_changed", out var headsChanged) ? headsChanged : 0)
                                + (runMeasurement.Values.TryGetValue("heads_new", out var headsNew) ? headsNew : 0)),
                            lastCycleArtworkChanges: (int)(runMeasurement.Values.TryGetValue("artwork_changes", out var artworkChanges) ? artworkChanges : 0),
                            lastCyclePlatformsJson: lastCyclePlatformsJson);
                    }
                }
                catch (Exception schedulingError) when (schedulingError is not OutOfMemoryException)
                {
                    // A failure writing the end-of-cycle schedule must not leak the
                    // cycle gate or replace the cycle's own failure. The next
                    // successful attempt reschedules; the failure is recorded here.
                    // Shutdown cancellation is included: the release below is unconditional.
                    _logger.LogError(schedulingError, "Failed to persist the watchlist end-of-cycle schedule.");
                }
            }

            lock (_activeCycleGate)
            {
                if (ReferenceEquals(_activeCycleCancellation, cycleCancellation))
                {
                    _activeCycleCancellation = null;
                }
            }
            UpdateRuntimeHealth(health => health with
            {
                IsRunning = false,
                LastCycleCompletedUtc = cycleCompletedUtc
            });
            await PublishRunSummaryAsync(runMeasurement, cycleStartedUtc, cycleCompletedUtc, cycleCompleted,
                cycleCancellation.IsCancellationRequested).ConfigureAwait(false);
        }
    }

    private async Task PublishRunSummaryAsync(
        WatchlistPerformanceMeasurement measurement,
        DateTimeOffset startedUtc,
        DateTimeOffset completedUtc,
        bool completed,
        bool cancelled)
    {
        try
        {
            var outcome = !completed ? (cancelled ? "cancelled" : "failed") : "completed";
            IReadOnlyList<WatchlistPlatformProgress> platforms;
            lock (_runtimeHealthGate)
            {
                platforms = _runtimeHealth.PlatformProgress.ToArray();
            }
            long Value(string key) => measurement.Values.TryGetValue(key, out var value) ? value : 0;
            var summary = WatchlistRunSummaryBuilder.Build(
                outcome,
                platforms,
                Value("queued_tracks"),
                Value("artists_processed"),
                Value("artists_succeeded"),
                Value("artists_failed"),
                measurement.SummaryItems.Select(item => new GroupedToastSummaryBuilder.Item(item.Label, item.Detail)));
            if (summary is null || _lastWatchlistSummaryId == summary.Id) return;
            _lastWatchlistSummaryId = summary.Id;
            _toastEvents.Send("summaryToast", GroupedToastSummaryBuilder.ToSignalR(summary));

            using var scope = _serviceProvider.CreateScope();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            var incidentKeys = await notifications.GetRaisedKeysAsync(
                ["playlist_updated", "artist_new_release"], startedUtc, completedUtc, CancellationToken.None)
                .ConfigureAwait(false);
            var lines = summary.Items
                .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"• {item.Label} — {item.Detail}");
            await notifications.RaiseGroupedAsync(new NotificationRequest(
                NotificationKinds.RunCompleted,
                summary.Message,
                string.Join("\n", lines),
                NotificationSeverity.Info,
                $"run_completed:{summary.Id}",
                "watchlist-run",
                summary.Id,
                "/Activities?tab=watchlists"),
                incidentKeys, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Summary publishing is observability only: its failure must never replace the
            // cycle's own outcome or leak the cycle gate held by the caller's finally.
            _logger.LogDebug(ex, "Failed publishing watchlist run summary toast.");
        }
    }

    private async Task RunOneWatchCycleAsync(CancellationToken stoppingToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        var settings = settingsService.LoadSettings();
        if (!settings.WatchEnabled)
        {
            var disabledRepository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (disabledRepository.IsConfigured)
            {
                var finalizationWork = scope.ServiceProvider.GetService<WatchlistPostDownloadSyncService>();
                if (finalizationWork is not null)
                {
                    await finalizationWork.ProcessFinalizationWorkAsync(stoppingToken);
                }
                var cleanup = await disabledRepository.ClearDisabledWatchlistRuntimeAsync(stoppingToken);
                _consecutiveFailures.Clear();
                // Schedule the next cycle even while disabled: the end-of-cycle scheduling in
                // ExecuteRunAsync is gated on the watchlist being enabled, and without a
                // next_cycle_utc the wait phase returns immediately — the coordinator would
                // otherwise busy-loop cleanup every few milliseconds for as long as the
                // watchlist stays disabled.
                await disabledRepository.UpdateWatchlistCycleStateAsync(
                    PlaylistWatchType,
                    "completed",
                    cycleStartedUtc: null,
                    cycleCompletedUtc: DateTimeOffset.UtcNow,
                    nextCycleUtc: DateTimeOffset.UtcNow + GetWatchInterval(settings),
                    stoppingToken);
                if (_logger.IsEnabled(LogLevel.Information)
                    && (cleanup.ReconciliationRequestsDeleted > 0
                        || cleanup.SyncJobsDeleted > 0
                        || cleanup.FinalizationOutboxDeleted > 0
                        || cleanup.ClaimsDeleted > 0
                        || cleanup.SchedulerRowsDeleted > 0
                        || cleanup.SourceCircuitsDeleted > 0
                        || cleanup.TargetCircuitsDeleted > 0
                        || cleanup.PlaylistStatesDeleted > 0
                        || cleanup.ArtistStatesDeleted > 0))
                {
                    _logger.LogInformation(
                        "Watchlist disabled cleanup applied: reconciliationRequests={ReconciliationRequests}, syncJobs={SyncJobs}, finalizationOutbox={FinalizationOutbox}, claims={Claims}, schedulerRows={SchedulerRows}, sourceCircuits={SourceCircuits}, targetCircuits={TargetCircuits}, playlistStates={PlaylistStates}, artistStates={ArtistStates}.",
                        cleanup.ReconciliationRequestsDeleted,
                        cleanup.SyncJobsDeleted,
                        cleanup.FinalizationOutboxDeleted,
                        cleanup.ClaimsDeleted,
                        cleanup.SchedulerRowsDeleted,
                        cleanup.SourceCircuitsDeleted,
                        cleanup.TargetCircuitsDeleted,
                        cleanup.PlaylistStatesDeleted,
                        cleanup.ArtistStatesDeleted);
                }
            }
            _logger.LogDebug("Watchlist disabled in settings.");
            return;
        }

        var queueAdmission = scope.ServiceProvider.GetRequiredService<WatchlistQueueAdmissionService>();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            _logger.LogDebug("Watchlist skipped - library DB not configured.");
            return;
        }
        await RecoverCoordinatorStateAsync(stoppingToken);

        var pendingRequestCount = await repository.GetWatchlistReconciliationRequestCountAsync(stoppingToken);
        UpdateRuntimeHealth(health => health with { PendingReconciliationRequests = pendingRequestCount });

        var reconciliationRequests = await repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1000,
            TimeSpan.FromMinutes(15),
            _reconciliationLeaseOwner,
            stoppingToken, includePreparedSnapshotJson: false);
        foreach (var request in reconciliationRequests) _leasedRequests[request.Generation] = request;
        using var leaseRenewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var leaseRenewal = RenewReconciliationLeasesAsync(repository, leaseRenewalCancellation.Token);
        Exception? runFailure = null;
        try
        {
            ThrowInjectedLifecycleFault("cycle-admission");
            var orchestrationService = scope.ServiceProvider.GetService<DownloadOrchestrationService>();            var queueGate = orchestrationService is null
                ? await WatchlistPerformanceMeasurement.TimeAsync("queue_gate", () => queueAdmission.EvaluateQueueGateAsync(stoppingToken))
                : await WatchlistPerformanceMeasurement.TimeAsync("queue_gate", () => queueAdmission.EvaluateQueueGateAsync(orchestrationService, stoppingToken));
            var queueAdmissionToken = 0L;
            WatchlistBatchGate? admissionGate = queueGate.Allowed
                ? await EvaluateBatchGateAsync(repository, null, stoppingToken)
                : null;
            var batchLimit = Math.Max(1, settings.WatchMaxItemsPerRun);
            if (queueGate.Allowed)
            {
                // One centralized batch budget for this run. The missing-table admission
                // path itself refuses to dispatch while the previous batch is unsettled,
                // so beginning the run here never tops anything up: if the gate opens
                // mid-cycle (files reaching their destination folders), later passes in
                // this same run may admit the next batch.
                queueAdmissionToken = queueAdmission.BeginRun(batchLimit);
                UpdateRuntimeHealth(health => health with
                {
                    LastAdmissionBlockReason = admissionGate!.Value.HasUnsettledDownloads
                        ? admissionGate.Value.PausedWatchlistDownloadCount > 0
                            ? BuildPausedWatchlistBlockReason(
                                admissionGate.Value.PausedWatchlistDownloadCount,
                                admissionGate.Value.UnsettledDownloadCount)
                            : WatchlistQueueAdmissionService.BuildBatchUnsettledBlockReason(
                                admissionGate.Value.UnsettledDownloadCount)
                        : null
                });
            }
            else
            {
                UpdateRuntimeHealth(health => health with { LastAdmissionBlockReason = queueGate.Message });
            }

            using var activeFinalizationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var coordinatorFinalizationWork = scope.ServiceProvider.GetService<WatchlistPostDownloadSyncService>();
            var activeFinalizationWork = coordinatorFinalizationWork is null
                ? Task.CompletedTask
                : RunActiveCycleFinalizationWorkAsync(coordinatorFinalizationWork, activeFinalizationCancellation.Token);
            try
            {
                await RunWatchCycleCoreAsync(
                    scope.ServiceProvider,
                    settings,
                    reconciliationRequests,
                    queueGate.Allowed,
                    stoppingToken);
            }
            finally
            {
                _leasedRequests.Clear();
                activeFinalizationCancellation.Cancel();
                try
                {
                    await activeFinalizationWork;
                }
                catch (OperationCanceledException) when (activeFinalizationCancellation.IsCancellationRequested)
                {
                    // Expected: this run's own token cancelled the finalization work, so there is nothing to report.
                }
                finally
                {
                    if (queueAdmissionToken != 0)
                    {
                        queueAdmission.EndRun(queueAdmissionToken);
                    }
                }
            }
        }
        catch (Exception failure) when (failure is not null)
        {
            // Preserved for the finally below: a renewal fault must not replace the run's
            // own failure. The filter keeps this catch-all explicit (a caught exception is
            // never null) so the run failure is preserved for every exception type.
            runFailure = failure;
            throw;
        }
        finally
        {
            // The renewal loop was started before gate evaluation and admission: whatever
            // failed in that window (or in the cycle itself), it must be cancelled and awaited
            // before its linked CTS is disposed.
            leaseRenewalCancellation.Cancel();
            try
            {
                await leaseRenewal;
            }
            catch (OperationCanceledException) when (leaseRenewalCancellation.IsCancellationRequested)
            {
                // Expected: the lease renewal was cancelled on purpose while winding the run down.
            }
            catch (Exception renewalError) when (runFailure is not null)
            {
                // A renewal fault from a finally would otherwise replace the run's failure.
                _logger.LogWarning(
                    renewalError,
                    "Watchlist lease renewal failed while the run was already failing; preserving the run failure.");
            }
        }
    }

    private async Task RecoverCoordinatorStateAsync(CancellationToken cancellationToken)
    {
        ThrowInjectedLifecycleFault("startup-recovery");
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return;
        }

        var smoothSyncRecoveryApplied = await repository.ApplyWatchlistSmoothSyncRecoveryAsync(cancellationToken);
        if (smoothSyncRecoveryApplied)
        {
            ResetPlaylistRuntimeStateForAll(await repository.GetPlaylistWatchlistAsync(cancellationToken));
            // No reconciliation request: the repair takes effect from the next authorized
            // cycle instead of launching a full snapshot run during recovery.
            _logger.LogWarning("Applied Watchlist smooth-sync recovery to clear stale backoff, identity jobs, and identity circuits.");
        }

        // A hard kill leaves the scheduler's active-item projection behind. It is only a
        // hint that the previous process was mid-playlist, and no run is active now, so
        // clearing it at recovery keeps the per-playlist reset guard from returning 409 for
        // a playlist nothing is processing.
        await repository.ClearWatchlistSchedulerActiveItemAsync(PlaylistWatchType, cancellationToken);

        // Startup recovery resumes already-recorded sync requests (below); it never scans
        // for unsynced library tracks to invent new ones. New automatic requests come only
        // from a Watchlist run or from stored target ids.
        var staleWorkRecovered = await repository.RecoverStaleWatchlistWorkAsync(cancellationToken);
        var expiredTargetCircuitsClosed = await repository.CloseExpiredWatchlistTargetCircuitsAsync(cancellationToken);
        var expiredTargetJobsRecovered = await repository.RepairWatchlistSyncBacklogAsync(
            WatchlistPostDownloadSyncService.MaxSyncAttempts,
            cancellationToken);
        var drift = await repository.DetectWatchlistStateDriftAsync(
            WatchlistPostDownloadSyncService.MaxSyncAttempts,
            cancellationToken);
        if (drift.HasDrift && _logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "Watchlist state drift detected: appliedWithoutMembership={AppliedWithoutMembership}, membershipWithoutApplied={MembershipWithoutApplied}, orphanedMembership={OrphanedMembership}, membershipForUnconfiguredTarget={MembershipForUnconfiguredTarget}, blockedBelowAttemptCap={BlockedBelowAttemptCap}",
                drift.AppliedWithoutMembership,
                drift.MembershipWithoutApplied,
                drift.OrphanedMembership,
                drift.MembershipForUnconfiguredTarget,
                drift.BlockedBelowAttemptCap);
        }
        var recoveredClaims = await scope.ServiceProvider
            .GetRequiredService<PlaylistWatchReconciler>()
            .RecoverInvalidPendingWatchClaimsAsync(cancellationToken);
        UpdateRuntimeHealth(health => health with
        {
            LastRecoveredClaimCount = recoveredClaims
        });

        if (staleWorkRecovered > 0)
        {
            _logger.LogWarning(
                "Recovered {Count} Watchlist items whose persisted execution deadlines expired.",
                staleWorkRecovered);
        }
        if (expiredTargetJobsRecovered > 0)
        {
            _logger.LogInformation(
                "Recovered {Count} expired or obsolete Watchlist target synchronization job(s).",
                expiredTargetJobsRecovered);
        }
        if (expiredTargetCircuitsClosed > 0)
        {
            _logger.LogInformation(
                "Closed {Count} expired Watchlist target synchronization circuit(s).",
                expiredTargetCircuitsClosed);
        }

    }

    private async Task RepairLegacyApplePlaylistStorefrontsAsync(
        LibraryRepository repository,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var storefront = NormalizeAppleStorefront(settings.AppleMusic?.Storefront);
        if (storefront is null)
        {
            return;
        }

        var repairedSourceIds = await repository.BackfillLegacyApplePlaylistStorefrontAsync(
            storefront,
            cancellationToken);
        if (repairedSourceIds.Count == 0)
        {
            return;
        }

        await repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                PlaylistWatchType,
                "apple",
                IsOpen: false,
                OpenUntilUtc: null,
                Reason: null,
                Fingerprint: null,
                FailureCount: 0),
            cancellationToken);

        foreach (var sourceId in repairedSourceIds)
        {
            var key = $"playlist:apple:{sourceId}";
            _consecutiveFailures.TryRemove(key, out _);
            // No reconciliation request: the backfilled storefront applies from the next
            // authorized cycle; this repair runs inside a cycle and must not queue
            // another one.
        }

        _logger.LogInformation(
            "Repaired persisted Apple storefront for {PlaylistCount} legacy monitored playlist(s).",
            repairedSourceIds.Count);
    }

    private static string? NormalizeAppleStorefront(string? storefront)
    {
        var normalized = (storefront ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.Length is >= 2 and <= 5
               && normalized.All(character => char.IsAsciiLetter(character) || character == '-')
            ? normalized
            : null;
    }

    private async Task RenewReconciliationLeasesAsync(
        LibraryRepository repository,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ThrowInjectedLifecycleFault("lease-renewal");
            if (LeaseRenewalDelayForTesting is { } renewalDelay)
            {
                await renewalDelay(TimeSpan.FromMinutes(5), cancellationToken);
            }
            else
            {
                await Task.Delay(TimeSpan.FromMinutes(5), cancellationToken);
            }
            await repository.RenewClaimedWatchlistReconciliationRequestsAsync(
                _reconciliationLeaseOwner, TimeSpan.FromMinutes(15), cancellationToken, _leasedRequests.Values.ToArray());
        }
    }

    private void UpdateRuntimeHealth(Func<WatchlistRuntimeHealth, WatchlistRuntimeHealth> update)
    {
        lock (_runtimeHealthGate)
        {
            _runtimeHealth = update(_runtimeHealth);
        }
    }

    private async Task<PlaylistRunResult> RunWatchCycleCoreAsync(
        IServiceProvider serviceProvider,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IReadOnlyList<WatchlistReconciliationRequestDto> reconciliationRequests,
        bool queueAdmissionAllowed,
        CancellationToken stoppingToken)
    {
        ThrowIfWatchlistStopped(stoppingToken);
        var repository = serviceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            _logger.LogDebug("Watchlist skipped - library DB not configured.");
            return PlaylistRunResult.Empty;
        }

        ThrowInjectedLifecycleFault("cycle-core");

        var profileResolutionService = serviceProvider.GetRequiredService<AutoTagProfileResolutionService>();
        await TryRepairWatchlistDestinationIntegrityAsync(repository, profileResolutionService, stoppingToken);
        ThrowIfWatchlistStopped(stoppingToken);
        await RepairLegacyApplePlaylistStorefrontsAsync(repository, settings, stoppingToken);
        await RefreshWatchlistIdentityIndexAsync(
            serviceProvider,
            profileResolutionService,
            stoppingToken);
        ThrowIfWatchlistStopped(stoppingToken);
        var playlistItems = await FilterEligibleWatchItemsAsync(
            BuildPlaylistWatchItems(await repository.GetPlaylistWatchlistAsync(stoppingToken)),
            repository,
            stoppingToken,
            serviceProvider.GetService<PlaylistWatchReconciler>());
        var artistItems = await FilterEligibleWatchItemsAsync(
            BuildArtistWatchItems(await repository.GetWatchlistAsync(stoppingToken)),
            repository,
            stoppingToken,
            serviceProvider.GetService<PlaylistWatchReconciler>());
        var allItems = BuildCombinedWatchItems(playlistItems, artistItems);
        if (allItems.Count == 0)
        {
            CleanupStaleState(Array.Empty<WatchItem>());
            await repository.CompleteClaimedWatchlistReconciliationRequestsAsync(
                reconciliationRequests,
                _reconciliationLeaseOwner,
                stoppingToken);
            var remainingWhenEmpty = await repository.GetWatchlistReconciliationRequestCountAsync(stoppingToken);
            UpdateRuntimeHealth(health => health with { PendingReconciliationRequests = remainingWhenEmpty });
            return PlaylistRunResult.Empty;
        }

        CleanupStaleState(allItems);
        var playlistRunResult = await ProcessPlaylistWatchItemsAsync(
            playlistItems,
            settings,
            repository,
            serviceProvider,
            stoppingToken);
        ThrowIfWatchlistStopped(stoppingToken);
        if (playlistRunResult.AbortedRun)
        {
            return playlistRunResult;
        }

        ThrowIfWatchlistStopped(stoppingToken);
        var (processedArtistIds, _) = await ProcessArtistWatchItemsAsync(
            artistItems,
            playlistItems,
            settings,
            serviceProvider,
            stoppingToken);
        // Library linking and target sync are independent of download admission. A song already
        // in the library must be linked even when no public download session is verified; only
        // admission of genuinely missing downloads waits for that gate.
        ThrowIfWatchlistStopped(stoppingToken);
        await repository.ReconcilePlaylistWatchMissingTracksWithLibraryAsync(stoppingToken);

        // Automatic-sync trigger 1: this run has now saved its snapshots and determined
        // what is in the library. Record one durable sync request per watched playlist
        // target (the repository skips fully-applied snapshots and targets without a
        // stored id or destination) and wake the independent worker; remote sync never
        // runs on this loop.
        await RequestTargetSyncAfterLibraryReconciliationAsync(repository, stoppingToken);

        if (queueAdmissionAllowed)
        {
            // Final pass after traversal: the below-quota exception is decided by
            // the eligible due rows in the engine. Parked unmapped rows do not
            // count. Early quota-ready passes pass allowBelowQuota: false.
            await AdmitMissingTracksOnceAsync(
                serviceProvider,
                allowBelowQuota: true,
                stoppingToken);
            await AwaitQuotaReadyAdmissionAsync();
        }
        var completedRequests = reconciliationRequests.Where(request =>
                request.Kind == "all"
                    ? playlistRunResult.ProcessedKeys.Count == playlistItems.Count
                      && processedArtistIds.Count == artistItems.Count
                    : request.Kind == PlaylistKind
                    ? !playlistItems.Any(item => string.Equals(
                          item.Key,
                          $"playlist:{NormalizeSource(request.Source)}:{request.Identifier}",
                          StringComparison.Ordinal))
                      || playlistRunResult.ProcessedKeys.Contains($"playlist:{NormalizeSource(request.Source)}:{request.Identifier}")
                    : request.Kind != ArtistKind
                      || !long.TryParse(request.Identifier, out var artistId)
                      || !artistItems.Any(item => item.Artist?.ArtistId == artistId)
                      || processedArtistIds.Contains(artistId)).ToList();
        await repository.CompleteClaimedWatchlistReconciliationRequestsAsync(
            completedRequests,
            _reconciliationLeaseOwner,
            stoppingToken);
        var retryRequests = reconciliationRequests.Except(completedRequests).ToList();
        await repository.RetryClaimedWatchlistReconciliationRequestsAsync(
            retryRequests,
            _reconciliationLeaseOwner,
            "Reconciliation did not reach a successful terminal outcome.",
            stoppingToken);
        var remainingRequests = await repository.GetWatchlistReconciliationRequestCountAsync(stoppingToken);
        UpdateRuntimeHealth(health => health with { PendingReconciliationRequests = remainingRequests });
        return playlistRunResult;
    }

    /// <summary>
    /// Records automatic-sync trigger 1 after the run's snapshots are saved and the library
    /// contents are reconciled, using the freshly loaded playlist rows (their SnapshotId
    /// reflects this run's saved snapshot). Every watched playlist is considered: a playlist
    /// whose source fetch failed this run still has a determined library state after
    /// reconciliation, and a partially synced target must be re-requestable without waiting
    /// for a successful source round-trip. The repository coalesces repeat requests and
    /// skips fully-applied snapshots, deselected targets, missing destinations, and targets
    /// with no stored id (those are picked up by trigger 2). Recording is a short durable
    /// write; the independent worker performs the remote calls. A recording failure is
    /// logged and left for the next run rather than aborting this run's remaining work.
    /// </summary>
    private async Task RequestTargetSyncAfterLibraryReconciliationAsync(
        LibraryRepository repository,
        CancellationToken stoppingToken)
    {
        try
        {
            var playlists = await repository.GetPlaylistWatchlistAsync(stoppingToken);
            var signal = _serviceProvider.GetService<WatchlistTargetSyncSignal>();
            foreach (var playlist in playlists)
            {
                var jobs = await repository.RequestWatchlistTargetSyncAsync(
                    playlist.Source,
                    playlist.SourceId,
                    playlist.SnapshotId ?? string.Empty,
                    stoppingToken);
                if (jobs.Count > 0)
                {
                    signal?.Request();
                }

                if (await EnqueueMissingArtworkJobsAsync(repository, playlist, stoppingToken))
                {
                    signal?.Request();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Watchlist target sync requests could not be recorded for this run; the next run will request them again.");
        }
    }

    /// <summary>
    /// Restores the artwork-job producer removed with the old inline engine path:
    /// membership sync never applies playlist artwork for library targets, so after
    /// this playlist's library check selects its active app artwork (and again as a
    /// recovery pass after all playlists) each configured target whose applied
    /// artwork revision differs gets one durable artwork job. The
    /// enqueue itself rechecks the applied state and the preference's artwork flag,
    /// targets without a stored server id are skipped (the artwork attempt would
    /// only defer as an identity miss), and already-applied playlists record
    /// nothing. The independent worker executes the jobs unchanged.
    /// </summary>
    private async Task<bool> EnqueueMissingArtworkJobsAsync(
        LibraryRepository repository,
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken)
    {
        var visualService = _serviceProvider.GetService<PlaylistVisualService>();
        if (visualService is null)
        {
            return false;
        }

        var preference = await repository.GetPlaylistWatchPreferenceAsync(
            playlist.Source,
            playlist.SourceId,
            cancellationToken);
        if (preference is null || !preference.UpdateArtwork)
        {
            return false;
        }

        var targets = (preference.SyncTargets is { Count: > 0 }
                ? preference.SyncTargets
                : preference.Service is null ? [] : [preference.Service])
            .Select(static target => target?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(static target => target is "plex" or "jellyfin" or "navidrome")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var enqueued = false;
        foreach (var target in targets)
        {
            if (!await repository.PlaylistHasStoredTargetIdentityAsync(
                    playlist.Source,
                    playlist.SourceId,
                    target,
                    cancellationToken))
            {
                continue;
            }

            var revision = visualService.GetTargetArtworkRevision(playlist.Source, playlist.SourceId, target);
            if (string.IsNullOrWhiteSpace(revision))
            {
                continue;
            }

            if (await repository.IsPlaylistWatchArtworkRevisionAppliedAsync(
                    playlist.Source,
                    playlist.SourceId,
                    target,
                    revision,
                    cancellationToken))
            {
                continue;
            }

            enqueued |= await repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
                playlist.Source,
                playlist.SourceId,
                target,
                revision,
                cancellationToken) is not null;
        }

        return enqueued;
    }

    private void ThrowIfWatchlistStopped(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsWatchlistEnabled())
        {
            throw new OperationCanceledException("Watchlist was disabled.", cancellationToken);
        }
    }

    private async Task RefreshWatchlistIdentityIndexAsync(
        IServiceProvider serviceProvider,
        AutoTagProfileResolutionService profileResolutionService,
        CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _lastIdentityIndexRefreshUtc < TimeSpan.FromMinutes(10))
        {
            return;
        }

        var ingestionService = serviceProvider.GetService<KnownLibraryFileIngestionService>();
        var folderIds = await ResolveWatchlistDestinationFolderIdsAsync(
            profileResolutionService,
            cancellationToken);
        if (ingestionService is not null && folderIds.Count > 0)
        {
            var repository = serviceProvider.GetRequiredService<LibraryRepository>();
            var folders = (await repository.GetFoldersAsync(cancellationToken))
                .Where(folder => folder.Enabled && folderIds.Contains(folder.Id) && Directory.Exists(folder.RootPath))
                .ToList();
            var missingFilesByFolder = new Dictionary<long, List<string>>();
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var indexedFiles = await repository.GetLocalScanFileStatesAsync(folder.Id, cancellationToken);
                try
                {
                    var missingFiles = Directory
                        .EnumerateFiles(folder.RootPath, "*", SearchOption.AllDirectories)
                        .Where(KnownLibraryFilePathSet.IsExistingAudioFile)
                        .Select(Path.GetFullPath)
                        .Where(path => !indexedFiles.ContainsKey(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (missingFiles.Count > 0)
                    {
                        missingFilesByFolder[folder.Id] = missingFiles;
                    }
                }
                catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                {
                    _logger.LogWarning(ex, "Watchlist identity index inspection failed for folder {FolderId}.", folder.Id);
                }
            }

            if (missingFilesByFolder.Count > 0)
            {
                var ingestion = await ingestionService.IngestAndVerifyAsync(missingFilesByFolder, cancellationToken);
                if (!ingestion.IsComplete)
                {
                    // The next watchlist cycle re-refreshes the identity index, which
                    // retains this work; log the distinction instead of dropping it.
                    _logger.LogWarning(
                        "Watchlist identity index ingestion incomplete (missing={MissingCount}, housekeepingIncomplete={HousekeepingIncomplete}); a later cycle will retry.",
                        ingestion.MissingFilePaths.Count,
                        ingestion.HousekeepingIncomplete);
                }
            }
        }

        _lastIdentityIndexRefreshUtc = DateTimeOffset.UtcNow;
    }

    private async Task TryRepairWatchlistDestinationIntegrityAsync(
        LibraryRepository repository,
        AutoTagProfileResolutionService profileResolutionService,
        CancellationToken stoppingToken)
    {
        if ((DateTimeOffset.UtcNow - _lastDestinationRepairUtc) < TimeSpan.FromSeconds(1))
        {
            return;
        }

        var validFolderIds = await ResolveWatchlistDestinationFolderIdsAsync(profileResolutionService, stoppingToken);
        var repairResult = await repository.RepairWatchlistDestinationEligibilityAsync(validFolderIds, stoppingToken);
        _lastDestinationRepairUtc = DateTimeOffset.UtcNow;
        if ((repairResult.PlaylistPreferencesUpdated <= 0 && repairResult.ArtistPreferencesUpdated <= 0)
            || !_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "Watchlist destination integrity repair applied: playlistPreferencesUpdated={PlaylistUpdated}, artistPreferencesUpdated={ArtistUpdated}",
            repairResult.PlaylistPreferencesUpdated,
            repairResult.ArtistPreferencesUpdated);
    }

    private static async Task<HashSet<long>> ResolveWatchlistDestinationFolderIdsAsync(
        AutoTagProfileResolutionService profileResolutionService,
        CancellationToken cancellationToken)
        => await WatchlistDestinationFolderResolver.GetValidFolderIdsAsync(profileResolutionService, cancellationToken);

    private static List<WatchItem> BuildCombinedWatchItems(
        IReadOnlyList<WatchItem> playlistItems,
        IReadOnlyList<WatchItem> artistItems)
    {
        var items = new List<WatchItem>(playlistItems.Count + artistItems.Count);
        items.AddRange(playlistItems);
        items.AddRange(artistItems);
        return items;
    }

    /// <summary>
    /// Collapses per-playlist discovery results into one progress entry per platform so the UI can
    /// report platform-level status instead of a message per playlist.
    /// </summary>
    private static IReadOnlyList<WatchlistPlatformProgress> BuildPlatformProgress(
        IReadOnlyList<PlaylistHeadDiscovery> discoveries)
        => discoveries
            .GroupBy(static discovery => discovery.Source, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WatchlistPlatformProgress(
                group.Key,
                PlatformLabel(group.Key),
                group.Count(),
                group.Count(),
                group.Count(static d => d.ChangeState == PlaylistHeadChangeState.Unchanged),
                group.Count(static d => d.ChangeState == PlaylistHeadChangeState.Changed),
                group.Count(static d => d.ChangeState == PlaylistHeadChangeState.New),
                group.Count(static d => d.ChangeState == PlaylistHeadChangeState.RequiresExpansion),
                group.Count(static d => d.ChangeState == PlaylistHeadChangeState.Failed),
                Completed: 0,
                Incomplete: 0,
                HeadPhaseMs: group.Sum(static d => d.DurationMs),
                TotalMs: group.Max(static d => d.PlatformHeadElapsedMs ?? 0),
                StartedUtc: DateTimeOffset.UtcNow,
                CompletedUtc: null))
            .OrderBy(static progress => progress.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static string PlatformLabel(string source)
        => (source ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "spotify" => "Spotify",
            "deezer" => "Deezer",
            "apple" => "Apple Music",
            "tidal" => "Tidal",
            "qobuz" => "Qobuz",
            "boomplay" => "Boomplay",
            "audiomack" => "Audiomack",
            "ytmusic" => "YouTube Music",
            "smarttracklist" => "Smart Tracklists",
            "recommendations" => "Recommendations",
            _ => string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim()
        };

    private void PublishPlatformProgress(IReadOnlyList<WatchlistPlatformProgress> platforms)
    {
        lock (_runtimeHealthGate)
        {
            _headChangeStates.Clear();
        }

        UpdateRuntimeHealth(health => health with { Platforms = platforms });

        // One realtime event per platform, never one per playlist. Clients that only need the
        // latest state can ignore intermediate updates entirely.
        try
        {
            _serviceProvider.GetService<ActivitiesRealtimeService>()
                ?.PublishWatchlistPlatformProgressChanged(platforms);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Progress reporting must never be able to fail a watch run.
            _logger.LogDebug(ex, "Publishing Watchlist platform progress failed.");
        }
    }

    /// <summary>
    /// Advances one platform's completed/incomplete counters as its playlists finish reconciling,
    /// keeping the reported progress in step with the serial loop. A playlist whose head
    /// classification needed expansion but whose reconciliation found missing tracks is folded
    /// into Changed here (see <see cref="IsReconciledChangeDiscovered"/>), so the reported
    /// change count reflects what reconciliation actually discovered, not only what the
    /// advisory head classification could prove.
    /// </summary>
    private void RecordPlatformOutcome(string source, string? watchKey, bool succeeded, bool incomplete, long reconciliationElapsedMs, bool changedDiscovered)
    {
        lock (_runtimeHealthGate)
        {
            var wasRequiresExpansion = watchKey is not null
                && _headChangeStates.TryGetValue(watchKey, out var headState)
                && headState == PlaylistHeadChangeState.RequiresExpansion;
            if (watchKey is not null)
            {
                _headChangeStates.Remove(watchKey);
            }
            var current = _runtimeHealth.Platforms;
            if (current is null || current.Count == 0)
            {
                return;
            }

            var updated = new List<WatchlistPlatformProgress>(current.Count);
            var matched = false;
            foreach (var platform in current)
            {
                if (!string.Equals(platform.Source, source, StringComparison.OrdinalIgnoreCase))
                {
                    updated.Add(platform);
                    continue;
                }

                matched = true;
                updated.Add(platform with
                {
                    Changed = platform.Changed + (changedDiscovered ? 1 : 0),
                    RequiresExpansion = Math.Max(0, platform.RequiresExpansion - (changedDiscovered && wasRequiresExpansion ? 1 : 0)),
                    Completed = platform.Completed + (succeeded ? 1 : 0),
                    Failed = Math.Max(platform.Failed, platform.Settled + 1 - platform.Completed - (succeeded ? 1 : 0)),
                    Incomplete = platform.Incomplete + (incomplete ? 1 : 0),
                    Settled = platform.Settled + 1,
                    Reconciling = 0,
                    CompletedUtc = platform.Settled + 1 >= platform.TotalPlaylists ? DateTimeOffset.UtcNow : null,
                    ReconciliationMs = platform.ReconciliationMs + reconciliationElapsedMs,
                    TotalMs = platform.StartedUtc.HasValue ? (long)(DateTimeOffset.UtcNow - platform.StartedUtc.Value).TotalMilliseconds : reconciliationElapsedMs
                });
            }

            if (matched)
            {
                _runtimeHealth = _runtimeHealth with { Platforms = updated };
            }
        }
    }

    private PlaylistHeadChangeState? GetHeadChangeState(WatchItem item)
    {
        lock (_runtimeHealthGate)
        {
            return _headChangeStates.TryGetValue(
                BuildWatchKey(item.Source, item.Playlist?.SourceId), out var state)
                ? state
                : null;
        }
    }

    /// <summary>
    /// Whether reconciliation itself discovered a change the head classification had not
    /// already counted. Head classification is advisory (see PlaylistPlatformSnapshotCoordinator):
    /// most heads can only be classified RequiresExpansion, so a playlist whose expanded
    /// snapshot turns out to contain missing tracks is a detected change even though its head
    /// was never counted as Changed/New. Playlists already counted at head time are excluded
    /// so each changed playlist is reported exactly once. Later passes report the tracks still
    /// selected for admission in the ledger, because the delta-only MissingTracks count falls
    /// back to zero once the unchanged selection is reused.
    /// </summary>
    internal static bool IsReconciledChangeDiscovered(PlaylistReconciliationResult? result, PlaylistHeadChangeState? headState)
        => result is { Success: true, Deferred: false }
            && (result.MissingTracks > 0 || result.SelectedForAdmissionTracks > 0)
            && headState != PlaylistHeadChangeState.Changed
            && headState != PlaylistHeadChangeState.New;

    private static string BuildWatchKey(string source, string? sourceId)
        => $"{(source ?? string.Empty).Trim()}:{(sourceId ?? string.Empty).Trim()}";

    private async Task<PlaylistRunResult> ProcessPlaylistWatchItemsAsync(
        IReadOnlyList<WatchItem> playlistItems,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        LibraryRepository repository,
        IServiceProvider serviceProvider,
        CancellationToken stoppingToken)
    {
        using var stageMeasurement = WatchlistPerformanceMeasurement.Current?.Measure("playlist_processing");
        WatchlistPerformanceMeasurement.Current?.Increment("playlists_total", playlistItems.Count);
        var runTimer = Stopwatch.StartNew();
        if (playlistItems.Count == 0)
        {
            return new PlaylistRunResult(
                AbortedRun: false,
                new HashSet<string>(StringComparer.Ordinal));
        }

        var processedKeys = new HashSet<string>(StringComparer.Ordinal);
        var processed = 0;
        var succeeded = 0;
        var failed = 0;
        var skippedByLockBusy = 0;
        var playlists = playlistItems
            .Select(static item => item.Playlist)
            .Where(static playlist => playlist is not null)
            .Select(static playlist => playlist!)
            .ToList();

        using var pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var pipelineToken = pipelineCancellation.Token;
        var ready = playlistItems.ToDictionary(static item => item.Key,
            static _ => new TaskCompletionSource<(WatchlistReconciliationRequestDto? Request, Exception? Failure)>(
                TaskCreationOptions.RunContinuationsAsynchronously));
        PublishPlatformProgress(playlists.GroupBy(static playlist => playlist.Source, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WatchlistPlatformProgress(group.Key, PlatformLabel(group.Key), group.Count(),
                0, 0, 0, 0, 0, 0, StartedUtc: DateTimeOffset.UtcNow)).ToList());
        var preparation = ProducePreparedPlaylistsAsync(serviceProvider, repository, playlists, ready, pipelineCancellation);
        var consumption = ConsumeAsync();
        await Task.WhenAll(preparation, consumption);
        return await consumption;

        async Task<PlaylistRunResult> ConsumeAsync()
        {
            try
            {
                foreach (var activeItem in playlistItems)
                {
                    pipelineToken.ThrowIfCancellationRequested();
                    var preparedWork = await ready[activeItem.Key].Task.WaitAsync(pipelineToken);
                    var request = preparedWork.Request;
                    PreparedPlaylistSnapshot? preparedSnapshot = null;
                    if (request is not null)
                    {
                        if (request.Status != "processing" || request.LeaseOwner != _reconciliationLeaseOwner)
                        {
                            var claims = await repository.ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(15),
                                _reconciliationLeaseOwner, pipelineToken, request.Stage, BuildWatchKey(activeItem.Source, activeItem.Playlist?.SourceId), includePreparedSnapshotJson: false);
                            request = claims.FirstOrDefault();
                        }
                        if (request is null) continue;
                        _leasedRequests[request.Generation] = request;
                        if (preparedWork.Failure is null)
                        {
                            var payload = await repository.GetOwnedPreparedWatchlistSnapshotAsync(request.Source, request.Identifier,
                                request.Generation, _reconciliationLeaseOwner, pipelineToken);
                            try { preparedSnapshot = JsonSerializer.Deserialize<PreparedPlaylistSnapshot>(payload ?? "null"); }
                            catch (JsonException ex)
                            {
                                _logger.LogDebug(ex,
                                    "Prepared watchlist snapshot could not be read for {Source}/{Identifier}; returning it for preparation.",
                                    request.Source, request.Identifier);
                            }
                            if (preparedSnapshot is null)
                            {
                                await repository.ReturnPreparedWatchlistRequestToFetchAsync(request, _reconciliationLeaseOwner,
                                    "Prepared payload is invalid; source preparation must retry.", pipelineToken);
                                continue;
                            }
                        }
                    }
                    else if (preparedWork.Failure is null) continue;
                    ThrowIfWatchlistStopped(pipelineToken);
                    if (activeItem.Playlist is null || !await repository.IsPlaylistWatchlistedAsync(activeItem.Source, activeItem.Playlist.SourceId, pipelineToken))
                    {
                        if (request is not null) await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner, pipelineToken);
                        continue;
                    }
                    var currentPreference = await repository.GetPlaylistWatchPreferenceAsync(activeItem.Source, activeItem.Playlist.SourceId, pipelineToken);
                    if (currentPreference?.DestinationFolderId is not > 0)
                    {
                        if (request is not null) await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner, pipelineToken);
                        continue;
                    }
                    var sourceCircuit = await repository.GetWatchlistSourceCircuitStateAsync(
                        PlaylistWatchType,
                        activeItem.Source,
                        pipelineToken);
                    if (sourceCircuit is { } openCircuit && IsCircuitOpen(openCircuit))
                    {
                        WatchlistPerformanceMeasurement.Current?.Increment("playlists_skipped_circuit");
                        var openUntilUtc = openCircuit.OpenUntilUtc;
                        await PersistPlaylistSchedulerStateAsync(
                            activeItem,
                            serviceProvider,
                            WatchlistPlaylistState.CircuitOpen,
                            string.IsNullOrWhiteSpace(openCircuit.Reason) ? "Source circuit breaker open." : openCircuit.Reason,
                            openUntilUtc,
                            _consecutiveFailures.TryGetValue(activeItem.Key, out var circuitFailures) ? circuitFailures : 0,
                            pipelineToken);
                        await PersistPlaylistProgressAsync(repository, activeItem, pipelineToken);
                        processedKeys.Add(activeItem.Key);
                        processed++;
                        failed++;
                        if (request is not null) await repository.RetryClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner,
                            "Source circuit breaker open.", pipelineToken);
                        RecordPlatformOutcome(activeItem.Source, BuildWatchKey(activeItem.Source, activeItem.Playlist?.SourceId), false, false, 0, false);
                        continue;
                    }

                    RecordReconciliationStarted(activeItem.Source);
                    await TouchPlaylistHeartbeatAsync(repository, activeItem, pipelineToken);
                    // The per-playlist reset endpoint reads this row as its "the coordinator is
                    // processing this playlist" gate, so the current item is written before the
                    // long reconcile. The consume loop's finally clears it on cancellation or
                    // failure, and the per-item progress write clears it on the normal path.
                    // Residual TOCTOU: a reset that reads the row just before this write or just
                    // after the clear can still interleave with the run's own state writes; the
                    // guard narrows that window, it does not make reset and run atomic.
                    await SaveSchedulerStateAsync(
                        repository,
                        activeItem.Source,
                        activeItem.Playlist!.SourceId,
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow,
                        pipelineToken);
                    try
                    {
                        var execution = await TryProcessItemAsync(
                            activeItem,
                            settings,
                            serviceProvider,
                            pipelineToken,
                            preparedSnapshot: preparedSnapshot,
                            preparedRequest: request,
                            preparationFailure: preparedWork.Failure);
                        if (request is not null)
                        {
                            if (execution.PlaylistResult is { Success: true })
                                await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner, pipelineToken);
                            else if (execution.Outcome == WatchItemRunOutcome.LockBusy)
                                await repository.RetryClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner, "Playlist is busy.", pipelineToken);
                            else if (!await repository.ReturnPreparedWatchlistRequestToFetchAsync(request, _reconciliationLeaseOwner,
                                    execution.PlaylistResult?.Message ?? execution.FailureMessage ?? "Reconciliation failed.", pipelineToken))
                                await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([request], _reconciliationLeaseOwner, pipelineToken);
                        }
                        if (execution.Outcome == WatchItemRunOutcome.Success && activeItem.Playlist is { } checkedPlaylist)
                        {
                            try
                            {
                                if (await EnqueueMissingArtworkJobsAsync(repository, checkedPlaylist, pipelineToken))
                                {
                                    _serviceProvider.GetService<WatchlistTargetSyncSignal>()?.Request();
                                }
                            }
                            catch (OperationCanceledException) when (pipelineToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger.LogWarning(
                                    ex,
                                    "Watchlist artwork target sync could not be requested immediately for {Source}:{SourceId}; the post-reconciliation recovery pass will retry.",
                                    checkedPlaylist.Source,
                                    checkedPlaylist.SourceId);
                            }
                        }
                        await TouchPlaylistHeartbeatAsync(repository, activeItem, pipelineToken);
                        await PersistPlaylistProgressAsync(repository, activeItem, pipelineToken);
                        using (WatchlistPerformanceMeasurement.Current?.Measure("queue_admission"))
                        {
                            // Background dispatch: snapshot reconciliation keeps writing the
                            // missing table while the quota-ready batch is admitted.
                            QueueQuotaReadyAdmission(stoppingToken);
                        }
                        if (execution.Outcome == WatchItemRunOutcome.LockBusy)
                        {
                            await PersistPlaylistSchedulerStateAsync(
                                activeItem,
                                serviceProvider,
                                WatchlistPlaylistState.Pending,
                                "Playlist reconciliation is already running.",
                                null,
                                0,
                                pipelineToken);
                            WatchlistPerformanceMeasurement.Current?.Increment("playlists_skipped_locked");
                            skippedByLockBusy++;
                            processedKeys.Add(activeItem.Key);
                            processed++;
                            failed++;
                            continue;
                        }

                        processed++;
                        WatchlistPerformanceMeasurement.Current?.Increment("playlists_processed");
                        // The snapshot attempt reached a terminal outcome (success or a recorded
                        // failure): this item has been visited for this cycle, so no further
                        // missing rows will appear from it until the next cycle.
                        processedKeys.Add(activeItem.Key);
                        if (execution.Outcome == WatchItemRunOutcome.Success)
                        {
                            succeeded++;
                            WatchlistPerformanceMeasurement.Current?.Increment(
                                execution.PlaylistResult?.Success == false ? "playlists_failed" : "playlists_succeeded");
                        }
                        else
                        {
                            failed++;
                            WatchlistPerformanceMeasurement.Current?.Increment("playlists_failed");
                        }

                        WatchlistPerformanceMeasurement.Current?.RecordSummaryItem(
                            activeItem.Playlist is { } playlist ? playlist.Name : activeItem.Source,
                            $"Playlist {execution.Outcome.ToString().ToLowerInvariant()}"
                            + (execution.PlaylistResult is { } queuedResult ? $" · {queuedResult.QueuedTracks} queued" : string.Empty)
                            + (execution.PlaylistResult?.Success == false ? " · incomplete" : string.Empty));

                        // Fold this playlist's outcome into its platform's progress line. Truncation and
                        // failure stay visible here; everything else stays in per-playlist state and history.
                        // A change reconciliation discovered behind a RequiresExpansion head (the common
                        // case: the head alone cannot prove change) is counted here, once, in both the
                        // platform progress and the cycle measurement the persisted change total reads.
                        var changedDiscovered = IsReconciledChangeDiscovered(execution.PlaylistResult, GetHeadChangeState(activeItem));
                        if (changedDiscovered)
                        {
                            WatchlistPerformanceMeasurement.Current?.Increment("heads_changed");
                        }

                        RecordPlatformOutcome(
                            activeItem.Source,
                            BuildWatchKey(activeItem.Source, activeItem.Playlist?.SourceId),
                            execution.Outcome == WatchItemRunOutcome.Success && execution.PlaylistResult?.Success != false,
                            execution.PlaylistResult?.QueueStopReason is { } stopReason
                            && stopReason.Equals(WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase),
                            execution.ReconciliationElapsedMs,
                            changedDiscovered);

                        var playlistResult = execution.PlaylistResult;
                        if (playlistResult is { } systemicFailureResult && ShouldRecordSystemicFailure(systemicFailureResult))
                        {
                            await OpenSourceCircuitAsync(
                                repository,
                                activeItem.Source,
                                systemicFailureResult.FailureFingerprint,
                                systemicFailureResult.FailureMessage,
                                pipelineToken);
                            continue;
                        }

                        if (execution.Outcome == WatchItemRunOutcome.Failure && execution.SystemicFailure)
                        {
                            await OpenSourceCircuitAsync(
                                repository,
                                activeItem.Source,
                                fingerprint: "hosted_service_exception",
                                reason: execution.FailureMessage,
                                pipelineToken);
                            continue;
                        }

                        var latestCircuit = await repository.GetWatchlistSourceCircuitStateAsync(PlaylistWatchType, activeItem.Source, pipelineToken);
                        if (latestCircuit?.Fingerprint == "http_429" && IsCircuitOpen(latestCircuit)) continue;

                        await repository.UpsertWatchlistSourceCircuitStateAsync(
                            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                                PlaylistWatchType,
                                activeItem.Source,
                                IsOpen: false,
                                OpenUntilUtc: null,
                                Reason: null,
                                Fingerprint: null,
                                FailureCount: 0),
                            pipelineToken);


                    }
                    finally
                    {
                        // Any exit from this item - including the systemic-failure,
                        // circuit-open and 429 continues - clears its marker so the reset
                        // guard never points at a playlist this loop has left behind.
                        await ClearSchedulerActiveItemAsync(repository);
                    }
                }

                var elapsedMs = runTimer.Elapsed.TotalMilliseconds;
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Watchlist playlist run summary: total={TotalItems}, processed={Processed}, ok={Succeeded}, failed={Failed}, skipLock={SkippedLock}, elapsedMs={ElapsedMs:0}",
                        playlistItems.Count,
                        processed,
                        succeeded,
                        failed,
                        skippedByLockBusy,
                        elapsedMs);
                }

                return new PlaylistRunResult(
                    AbortedRun: false,
                    processedKeys);
            }
            catch { pipelineCancellation.Cancel(); throw; }
            finally
            {
                // A cancelled or failed run must not leave the reset guard stuck on the last
                // playlist, so this clear ignores the run's cancellation token and only touches
                // the active columns (last progress is owned by the per-item write).
                await ClearSchedulerActiveItemAsync(repository);
            }
        }
    }

    private async Task ProducePreparedPlaylistsAsync(
        IServiceProvider serviceProvider, LibraryRepository repository, IReadOnlyList<PlaylistWatchlistDto> playlists,
        IReadOnlyDictionary<string, TaskCompletionSource<(WatchlistReconciliationRequestDto? Request, Exception? Failure)>> ready,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var reconciler = serviceProvider.GetRequiredService<PlaylistWatchReconciler>();
        var fallbackPublications = new List<Task>();
        try
        {
            var fetch = new List<PlaylistWatchlistDto>();
            var fetchRequests = new Dictionary<string, WatchlistReconciliationRequestDto>(StringComparer.OrdinalIgnoreCase);
            var pending = await repository.GetWatchlistReconciliationRequestsAsync(token, includePreparedSnapshotJson: false);
            foreach (var playlist in playlists)
            {
                var key = BuildWatchKey(playlist.Source, playlist.SourceId);
                var request = pending.FirstOrDefault(item => item.Kind == PlaylistKind && BuildWatchKey(item.Source, item.Identifier) == key);
                if (request?.Stage == "reconcile" && request.Status == "retry" && request.NextAttemptUtc > DateTimeOffset.UtcNow)
                {
                    ready["playlist:" + key].TrySetResult((null, null));
                    continue;
                }
                if (request?.Stage == "reconcile")
                {
                    ready["playlist:" + key].TrySetResult((request, null));
                    RecordPreparationProgress(playlist.Source);
                    continue;
                }
                if (request is null)
                {
                    await repository.EnqueueWatchlistReconciliationRequestAsync(PlaylistKind, playlist.Source, playlist.SourceId, token);
                    request = (await repository.GetWatchlistReconciliationRequestsAsync(token, key, includePreparedSnapshotJson: false)).FirstOrDefault();
                }
                if (request is { Stage: "fetch", Status: "retry" })
                {
                    // An authorized full cycle revisits every playlist, as before. Job backoff
                    // controls waiting work between cycles, not a fresh full source check.
                    await repository.EnqueueWatchlistReconciliationRequestAsync(PlaylistKind, playlist.Source, playlist.SourceId, token);
                    request = (await repository.GetWatchlistReconciliationRequestsAsync(token, key, includePreparedSnapshotJson: false)).FirstOrDefault();
                }
                if (request is null)
                {
                    ready["playlist:" + key].TrySetResult((null, null));
                    continue;
                }
                fetchRequests[key] = request;
                fetch.Add(playlist);
            }

            async Task Publish(PlaylistWatchlistDto playlist, PreparedPlaylistSnapshot? snapshot, Exception? failure, CancellationToken ct)
            {
                var key = BuildWatchKey(playlist.Source, playlist.SourceId);
                if (failure is not null)
                {
                    var failedRequest = (await repository.GetWatchlistReconciliationRequestsAsync(ct, key, includePreparedSnapshotJson: false)).FirstOrDefault();
                    if (failedRequest?.Generation != fetchRequests[key].Generation || failedRequest.Stage != "fetch")
                    {
                        await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([fetchRequests[key]], _reconciliationLeaseOwner, ct);
                        ready["playlist:" + key].TrySetResult((null, null));
                    }
                    else ready["playlist:" + key].TrySetResult((failedRequest, failure));
                    return;
                }
                var published = await reconciler.WithPlaylistExecutionAsync(playlist.Source, playlist.SourceId, async () =>
                {
                    ThrowIfWatchlistStopped(ct);
                    if (!await repository.IsPlaylistWatchlistedAsync(playlist.Source, playlist.SourceId, ct)) return false;
                    return await repository.PublishPreparedWatchlistPlaylistAsync(playlist.Source, playlist.SourceId,
                        fetchRequests[key].Generation, JsonSerializer.Serialize(snapshot), ct);
                }, ct);
                var request = published ? (await repository.GetWatchlistReconciliationRequestsAsync(ct, key, includePreparedSnapshotJson: false)).FirstOrDefault() : null;
                if (!published)
                    await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([fetchRequests[key]], _reconciliationLeaseOwner, ct);
                if (request?.Stage != "reconcile") request = null;
                if (request is not null)
                {
                    WatchlistPerformanceMeasurement.Current?.RecordFirst("first_prepared_persisted");
                    RecordPreparationProgress(playlist.Source);
                }
                ready["playlist:" + key].TrySetResult((request, null));
            }

            async Task PublishOwnedAsync(PlaylistWatchlistDto playlist, PreparedPlaylistSnapshot? snapshot, Exception? failure)
            {
                try { await Publish(playlist, snapshot, failure, token); }
                catch { cancellation.Cancel(); throw; }
            }

            async Task<bool> IsCircuitOpenAsync(string source, string watchType, string ignored)
                => IsCircuitOpen(await repository.GetWatchlistSourceCircuitStateAsync(watchType, source, token));
            var platformCoordinator = serviceProvider.GetService<PlaylistPlatformSnapshotCoordinator>();
            if (platformCoordinator is not null)
                await platformCoordinator.PrepareSnapshotsAsync(fetch, IsCircuitOpenAsync, RecordDiscoveredHeads, Publish, token);
            else
            {
                // Preserve the existing missing-discovery-service path: fetch heads inline per playlist.
                foreach (var playlist in fetch)
                {
                    PreparedPlaylistSnapshot? snapshot = null;
                    Exception? failure = null;
                    try
                    {
                        if (await IsCircuitOpenAsync(playlist.Source, PlaylistWatchType, playlist.SourceId))
                            throw new HttpRequestException("Source circuit breaker open.");
                        snapshot = await reconciler.PreparePlaylistSnapshotAsync(playlist, null, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    // Match the existing reconciliation boundary: a broken provider is isolated to its
                    // playlist and reported by the consumer. Host cancellation and fatal memory failure propagate.
                    catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex; }
                    foreach (var settled in fallbackPublications.Where(task => task.IsCompleted).ToArray())
                    { fallbackPublications.Remove(settled); await settled; }
                    while (fallbackPublications.Count >= PlaylistPlatformSnapshotPolicy.GlobalSourceConcurrency)
                    {
                        var settled = await Task.WhenAny(fallbackPublications).WaitAsync(token);
                        fallbackPublications.Remove(settled);
                        await settled;
                    }
                    fallbackPublications.Add(PublishOwnedAsync(playlist, snapshot, failure));
                    var delay = serviceProvider.GetRequiredService<DeezSpoTagSettingsService>().LoadSettings().WatchDelayBetweenPlaylistsSeconds;
                    if (snapshot is { WasExpanded: true, Candidates.Count: > 0 } && delay > 0)
                        await WatchlistPerformanceMeasurement.TimeAsync("intentional_delay", () => Task.Delay(TimeSpan.FromSeconds(delay), token));
                }
            }
        }
        catch { cancellation.Cancel(); throw; }
        finally { await Task.WhenAll(fallbackPublications); }
    }

    private void RecordDiscoveredHeads(IReadOnlyList<PlaylistHeadDiscovery> discoveries)
    {
        var discovered = BuildPlatformProgress(discoveries);
        lock (_runtimeHealthGate)
        {
            foreach (var discovery in discoveries)
            {
                _headChangeStates[BuildWatchKey(discovery.Source, discovery.SourceId)] = discovery.ChangeState;
            }
            var current = _runtimeHealth.Platforms ?? [];
            _runtimeHealth = _runtimeHealth with { Platforms = current.Select(platform =>
            {
                var heads = discovered.FirstOrDefault(value => string.Equals(value.Source, platform.Source, StringComparison.OrdinalIgnoreCase));
                return heads is null ? platform : platform with { HeadsChecked = Math.Min(platform.TotalPlaylists, platform.HeadsChecked + heads.HeadsChecked),
                    Changed = platform.Changed + heads.Changed, Unchanged = platform.Unchanged + heads.Unchanged, New = platform.New + heads.New,
                    RequiresExpansion = platform.RequiresExpansion + heads.RequiresExpansion, Failed = platform.Failed + heads.Failed, HeadPhaseMs = platform.HeadPhaseMs + heads.HeadPhaseMs };
            }).ToList() };
        }
    }

    private void RecordReconciliationStarted(string source)
    {
        lock (_runtimeHealthGate)
        {
            _runtimeHealth = _runtimeHealth with { Platforms = (_runtimeHealth.Platforms ?? []).Select(platform =>
                string.Equals(platform.Source, source, StringComparison.OrdinalIgnoreCase)
                    ? platform with { Reconciling = 1 } : platform).ToList() };
        }
    }

    private void RecordPreparationProgress(string source)
    {
        lock (_runtimeHealthGate)
        {
            _runtimeHealth = _runtimeHealth with { Platforms = (_runtimeHealth.Platforms ?? []).Select(platform =>
                string.Equals(platform.Source, source, StringComparison.OrdinalIgnoreCase)
                    ? RecordPreparation(platform)
                    : platform).ToList() };
        }
    }

    private static WatchlistPlatformProgress RecordPreparation(WatchlistPlatformProgress platform)
    {
        // A prepared playlist counts as checked even when head discovery did not count it
        // (restored snapshot), but never twice and never past the playlist total: the count
        // is the larger of the two observations, bounded by what actually exists.
        var prepared = Math.Min(platform.TotalPlaylists, platform.Prepared + 1);
        return platform with
        {
            Prepared = prepared,
            HeadsChecked = Math.Min(platform.TotalPlaylists, Math.Max(platform.HeadsChecked, prepared))
        };
    }

    private static async Task PersistPlaylistProgressAsync(
        LibraryRepository repository,
        WatchItem item,
        CancellationToken cancellationToken)
    {
        await SaveSchedulerStateAsync(
            repository,
            activeSource: null,
            activeSourceId: null,
            activeStartedUtc: null,
            lastProgressUtc: DateTimeOffset.UtcNow,
            cancellationToken);
    }

    private static async Task TouchPlaylistHeartbeatAsync(
        LibraryRepository repository,
        WatchItem item,
        CancellationToken cancellationToken)
    {
        if (item.Playlist == null)
        {
            return;
        }

        await repository.TouchPlaylistWatchHeartbeatAsync(
            item.Playlist.Source,
            item.Playlist.SourceId,
            TimeSpan.FromMinutes(45),
            cancellationToken);
    }

    private async Task<(IReadOnlySet<long> ProcessedArtistIds, bool SnapshotComplete)> ProcessArtistWatchItemsAsync(
        IReadOnlyList<WatchItem> artistItems,
        IReadOnlyList<WatchItem> playlistItems,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IServiceProvider serviceProvider,
        CancellationToken stoppingToken)
    {
        using var stageMeasurement = WatchlistPerformanceMeasurement.Current?.Measure("artist_processing");
        WatchlistPerformanceMeasurement.Current?.Increment("artists_total", artistItems.Count);
        if (artistItems.Count == 0)
        {
            return (new HashSet<long>(), true);
        }

        var processedArtistIds = new HashSet<long>();
        var visitedArtistIds = new HashSet<long>();
        foreach (var item in artistItems)
        {
            stoppingToken.ThrowIfCancellationRequested();
            var artistRepository = serviceProvider.GetService<LibraryRepository>();
            if (artistRepository?.IsConfigured == true)
            {
                var artistCircuit = await artistRepository.GetWatchlistSourceCircuitStateAsync(
                    ArtistWatchType,
                    item.Source,
                    stoppingToken);
                if (artistCircuit is { } openArtistCircuit && IsCircuitOpen(openArtistCircuit))
                {
                    WatchlistPerformanceMeasurement.Current?.Increment("artists_skipped_circuit");
                    await PersistArtistRunStateAsync(
                        item,
                        serviceProvider,
                        "circuit_open",
                        string.IsNullOrWhiteSpace(openArtistCircuit.Reason)
                            ? "Source circuit breaker open."
                            : openArtistCircuit.Reason,
                        openArtistCircuit.OpenUntilUtc,
                        openArtistCircuit.FailureCount,
                        "circuit_open",
                        null,
                        stoppingToken);
                    if (item.Artist is not null)
                    {
                        processedArtistIds.Add(item.Artist.ArtistId);
                    }
                    continue;
                }
            }

            var execution = await TryProcessItemAsync(item, settings, serviceProvider, stoppingToken);
            WatchlistPerformanceMeasurement.Current?.RecordSummaryItem(
                item.Artist?.ArtistName ?? "Monitored artist",
                $"Artist {execution.Outcome.ToString().ToLowerInvariant()}");
            WatchlistPerformanceMeasurement.Current?.Increment("artists_processed");
            WatchlistPerformanceMeasurement.Current?.Increment(execution.Outcome switch
            {
                WatchItemRunOutcome.Success => "artists_succeeded",
                WatchItemRunOutcome.LockBusy => "artists_skipped_locked",
                _ => "artists_failed"
            });
            if (item.Artist != null)
            {
                processedArtistIds.Add(item.Artist.ArtistId);
                if (execution.Outcome != WatchItemRunOutcome.LockBusy)
                {
                    visitedArtistIds.Add(item.Artist.ArtistId);
                }
            }
            using (WatchlistPerformanceMeasurement.Current?.Measure("queue_admission"))
            {
                QueueQuotaReadyAdmission(stoppingToken);
            }

            if (execution.Outcome == WatchItemRunOutcome.Failure
                && execution.SystemicFailure
                && artistRepository?.IsConfigured == true)
            {
                await OpenSourceCircuitAsync(
                    artistRepository,
                    item.Source,
                    fingerprint: "artist_watch_systemic_failure",
                    reason: execution.FailureMessage,
                    stoppingToken,
                    ArtistWatchType);
            }
        }

        return (processedArtistIds, visitedArtistIds.Count == artistItems.Count);
    }

    private async Task<WatchItemExecutionOutcome> TryProcessItemAsync(
        WatchItem item,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IServiceProvider serviceProvider,
        CancellationToken stoppingToken,
        PlaylistHeadSnapshot? prefetchedHead = null,
        PreparedPlaylistSnapshot? preparedSnapshot = null,
        WatchlistReconciliationRequestDto? preparedRequest = null,
        Exception? preparationFailure = null)
    {
        var itemLock = _itemLocks.GetOrAdd(item.Key, _ => new SemaphoreSlim(1, 1));
        if (!await itemLock.WaitAsync(0, stoppingToken))
        {
            return new WatchItemExecutionOutcome(WatchItemRunOutcome.LockBusy, null, false, null, false);
        }

        var startedUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var reconciliationTimer = new Stopwatch();
        try
        {
            await PersistArtistRunStateAsync(
                item,
                serviceProvider,
                "processing",
                null,
                null,
                _consecutiveFailures.GetValueOrDefault(item.Key),
                "reconciling",
                null,
                stoppingToken);
            reconciliationTimer.Start();
            if (preparationFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(preparationFailure).Throw();
            var playlistResult = preparedSnapshot is not null && item.Playlist is not null
                ? await serviceProvider.GetRequiredService<PlaylistWatchReconciler>().ReconcilePlaylistAsync(
                    item.Playlist, stoppingToken, preparedSnapshot: preparedSnapshot,
                    validateClaim: async () =>
                    {
                        ThrowIfWatchlistStopped(stoppingToken);
                        var repository = serviceProvider.GetRequiredService<LibraryRepository>();
                        return preparedRequest is not null
                            && await repository.IsPlaylistWatchlistedAsync(item.Source, item.Playlist.SourceId, stoppingToken)
                            && await repository.IsCurrentPreparedWatchlistClaimAsync(preparedRequest, _reconciliationLeaseOwner, stoppingToken);
                    })
                : await RunItemAsync(item, serviceProvider, stoppingToken, prefetchedHead);
            reconciliationTimer.Stop();
            _consecutiveFailures.TryRemove(item.Key, out _);
            await PersistArtistRunStateAsync(
                item,
                serviceProvider,
                "completed",
                null,
                null,
                0,
                "completed",
                null,
                stoppingToken);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Watchlist item succeeded: key={WatchItemKey}, kind={Kind}, source={Source}, elapsedMs={ElapsedMs:0}",
                    item.Key,
                    item.Kind,
                    item.Source,
                    stopwatch.Elapsed.TotalMilliseconds);
            }
            return new WatchItemExecutionOutcome(
                WatchItemRunOutcome.Success,
                playlistResult,
                false,
                null,
                playlistResult?.SnapshotExpanded == true,
                reconciliationTimer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException ex) when (!stoppingToken.IsCancellationRequested)
        {
            reconciliationTimer.Stop();
            return (await RecordItemFailureAsync(item, settings, serviceProvider, startedUtc, stopwatch, ex, stoppingToken))
                with { ReconciliationElapsedMs = reconciliationTimer.ElapsedMilliseconds };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reconciliationTimer.Stop();
            return (await RecordItemFailureAsync(item, settings, serviceProvider, startedUtc, stopwatch, ex, stoppingToken))
                with { ReconciliationElapsedMs = reconciliationTimer.ElapsedMilliseconds };
        }
        finally
        {
            itemLock.Release();
        }
    }

    private async Task<WatchItemExecutionOutcome> RecordItemFailureAsync(
        WatchItem item,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IServiceProvider serviceProvider,
        DateTimeOffset startedUtc,
        Stopwatch stopwatch,
        Exception ex,
        CancellationToken cancellationToken)
    {
        var failures = _consecutiveFailures.AddOrUpdate(item.Key, 1, static (_, current) => Math.Min(current + 1, 12));
        var baseDelaySeconds = item.Kind == ArtistKind
            ? Math.Max(1, settings.WatchDelayBetweenArtistsSeconds)
            : Math.Max(1, settings.WatchDelayBetweenPlaylistsSeconds);
        var backoffSeconds = Math.Min(
            600,
            baseDelaySeconds * (int)Math.Pow(2, Math.Min(failures - 1, 6)));
        var nextRunUtc = startedUtc.AddSeconds(backoffSeconds);
        await PersistPlaylistSchedulerStateAsync(item, serviceProvider, WatchlistPlaylistState.Backoff, ex.Message, nextRunUtc, failures, cancellationToken);
        await PersistArtistRunStateAsync(
            item,
            serviceProvider,
            "backoff",
            ex.Message,
            nextRunUtc,
            failures,
            "backoff",
            null,
            cancellationToken);
        if (ShouldEmitBackoffWarning(failures))
        {
            _logger.LogWarning(
                ex,
                "Watchlist item failed: key={WatchItemKey}, kind={Kind}, source={Source}, failures={Failures}, backoffSeconds={BackoffSeconds}, nextRunUtc={NextRunUtc}, elapsedMs={ElapsedMs:0}",
                item.Key,
                item.Kind,
                item.Source,
                failures,
                backoffSeconds,
                nextRunUtc,
                stopwatch.Elapsed.TotalMilliseconds);
        }
        else
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Watchlist item still failing under backoff threshold: key={WatchItemKey}, kind={Kind}, source={Source}, failures={Failures}, backoffSeconds={BackoffSeconds}, nextRunUtc={NextRunUtc}, elapsedMs={ElapsedMs:0}",
                    item.Key,
                    item.Kind,
                    item.Source,
                    failures,
                    backoffSeconds,
                    nextRunUtc,
                    stopwatch.Elapsed.TotalMilliseconds);
            }
        }
        return new WatchItemExecutionOutcome(
            WatchItemRunOutcome.Failure,
            null,
            IsLikelySystemicFailure(ex.Message),
            ex.Message,
            SnapshotExpanded: false);
    }

    private static async Task PersistPlaylistSchedulerStateAsync(
        WatchItem item,
        IServiceProvider serviceProvider,
        WatchlistPlaylistState status,
        string? message,
        DateTimeOffset? nextAttemptUtc,
        int? consecutiveFailures,
        CancellationToken cancellationToken)
    {
        if (item.Kind != PlaylistKind || item.Playlist is null)
        {
            return;
        }

        var repository = serviceProvider.GetService<LibraryRepository>();
        var playlistReconciler = serviceProvider.GetService<PlaylistWatchReconciler>();
        if (repository == null || playlistReconciler == null || !repository.IsConfigured)
        {
            return;
        }

        var state = await repository.GetPlaylistWatchStateAsync(item.Playlist.Source, item.Playlist.SourceId, cancellationToken);
        if (state != null
            && string.Equals(state.LastRunStatus, WatchlistStateService.ToPersistedStatus(status), StringComparison.Ordinal)
            && string.Equals(state.LastRunMessage, message, StringComparison.Ordinal)
            && state.ConsecutiveFailures == consecutiveFailures
            && Nullable.Equals(state.NextAttemptUtc, nextAttemptUtc))
        {
            return;
        }

        await playlistReconciler.UpdatePlaylistStateAsync(
            item.Playlist.Source,
            item.Playlist.SourceId,
            state?.TrackCount ?? item.Playlist.TrackCount,
            state?.SnapshotId ?? item.Playlist.SnapshotId,
            status,
            message,
            nextAttemptUtc,
            consecutiveFailures,
            cancellationToken,
            touchLastChecked: true);
    }

    private static async Task PersistArtistRunStateAsync(
        WatchItem item,
        IServiceProvider serviceProvider,
        string status,
        string? message,
        DateTimeOffset? nextAttemptUtc,
        int consecutiveFailures,
        string phase,
        DateTimeOffset? deadlineUtc,
        CancellationToken cancellationToken)
    {
        if (item.Kind != ArtistKind || item.Artist is null)
        {
            return;
        }

        var repository = serviceProvider.GetService<LibraryRepository>();
        if (repository?.IsConfigured != true)
        {
            return;
        }

        await repository.UpdateArtistWatchRunStateAsync(
            item.Artist.ArtistId,
            status,
            message,
            nextAttemptUtc,
            consecutiveFailures,
            phase,
            deadlineUtc,
            cancellationToken);
    }

    private static List<WatchItem> BuildPlaylistWatchItems(IReadOnlyList<PlaylistWatchlistDto> playlists)
    {
        var items = new List<WatchItem>(playlists.Count);
        foreach (var playlist in playlists)
        {
            if (playlist == null || string.IsNullOrWhiteSpace(playlist.SourceId))
            {
                continue;
            }
            var key = $"playlist:{playlist.Source}:{playlist.SourceId}";
            items.Add(new WatchItem(PlaylistKind, key, NormalizeSource(playlist.Source), playlist, null));
        }

        return items;
    }

    private static List<WatchItem> BuildArtistWatchItems(IReadOnlyList<WatchlistArtistDto> artists)
    {
        var items = new List<WatchItem>(artists.Count);
        foreach (var artist in artists)
        {
            var key = $"artist:{artist.ArtistId}";
            items.Add(new WatchItem(ArtistKind, key, ArtistKind, null, artist));
        }

        return items;
    }

    private static async Task<List<WatchItem>> FilterEligibleWatchItemsAsync(
        IReadOnlyList<WatchItem> items,
        LibraryRepository repository,
        CancellationToken cancellationToken,
        PlaylistWatchReconciler? reconciler = null)
    {
        var eligible = new List<WatchItem>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlaylistWatchPreferenceDto? playlistPreference = null;
            if (item.Playlist is not null)
            {
                playlistPreference = await repository.GetPlaylistWatchPreferenceAsync(
                    NormalizeSource(item.Playlist.Source),
                    item.Playlist.SourceId,
                    cancellationToken);
            }

            if (HasExplicitDestination(item, playlistPreference))
            {
                eligible.Add(item);
            }
            else if (item.Playlist is not null)
            {
                // No destination folder selected: the playlist is disabled. Its
                // missing rows are preserved (a row leaves the missing set only
                // when a complete snapshot shows the track is gone or the file is
                // verified in the library) and stay frozen out of due counts,
                // identity work, and admission until a destination is selected
                // and an authorized run snapshots the playlist again.

                if (reconciler is not null
                    && !string.Equals(NormalizeStatus(item.Playlist.LastRunStatus), "watchlist_disabled", StringComparison.Ordinal))
                {
                    // Record the disabled state once instead of leaving a stale
                    // backoff state on the card forever.
                    await reconciler.UpdatePlaylistStateAsync(
                        NormalizeSource(item.Playlist.Source),
                        item.Playlist.SourceId,
                        item.Playlist.TrackCount,
                        item.Playlist.SnapshotId,
                        WatchlistPlaylistState.WatchlistDisabled,
                        "No destination folder selected.",
                        nextAttemptUtc: null,
                        consecutiveFailures: 0,
                        cancellationToken,
                        touchLastChecked: false);
                }
            }
        }

        return eligible;
    }

    private static bool HasExplicitDestination(
        WatchItem item,
        PlaylistWatchPreferenceDto? playlistPreference)
        => item.Playlist is not null
            ? playlistPreference?.DestinationFolderId is > 0
            : item.Artist?.DestinationFolderId is > 0;

    private static string NormalizeStatus(string? status)
        => string.IsNullOrWhiteSpace(status) ? string.Empty : status.Trim().ToLowerInvariant();

    private static async Task SaveSchedulerStateAsync(
        LibraryRepository repository,
        string? activeSource,
        string? activeSourceId,
        DateTimeOffset? activeStartedUtc,
        DateTimeOffset? lastProgressUtc,
        CancellationToken cancellationToken)
    {
        await repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                PlaylistWatchType,
                activeSource,
                activeSourceId,
                activeStartedUtc,
                lastProgressUtc),
            cancellationToken);
    }

    private async Task ClearSchedulerActiveItemAsync(LibraryRepository repository)
    {
        try
        {
            await repository.ClearWatchlistSchedulerActiveItemAsync(
                PlaylistWatchType,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(
                ex,
                "Watchlist scheduler active item could not be cleared; the next write overwrites it.");
        }
    }

    private static bool IsCircuitOpen(WatchlistSourceCircuitStateDto? circuitState)
    {
        if (circuitState is not { IsOpen: true })
        {
            return false;
        }

        if (!circuitState.OpenUntilUtc.HasValue)
        {
            return true;
        }

        return DateTimeOffset.UtcNow < circuitState.OpenUntilUtc.Value;
    }

    // Source dispatcher calls this before offering another read for a throttled provider.
    internal static async Task PersistSourceThrottleAsync(LibraryRepository repository, string source,
        DateTimeOffset? retryAfterUtc, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var existing = await repository.GetWatchlistSourceCircuitStateAsync(PlaylistWatchType, source, cancellationToken);
        var deadline = retryAfterUtc ?? nowUtc.AddSeconds(SourceCircuitCooldownSeconds);
        if (existing?.OpenUntilUtc > deadline) deadline = existing.OpenUntilUtc.Value;
        await repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            PlaylistWatchType, source, true, deadline, "Provider throttled requests (HTTP 429).", "http_429",
            Math.Max(1, existing?.FailureCount ?? 0)), cancellationToken);
    }

    private static async Task OpenSourceCircuitAsync(
        LibraryRepository repository,
        string source,
        string? fingerprint,
        string? reason,
        CancellationToken cancellationToken,
        string watchType = PlaylistWatchType)
    {
        var existing = await repository.GetWatchlistSourceCircuitStateAsync(watchType, source, cancellationToken);
        if (IsSpotifyAuthenticationIncidentFingerprint(fingerprint)
            && string.Equals(existing?.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        if (existing?.Fingerprint == "http_429" && IsCircuitOpen(existing)) return;
        var failureCount = Math.Max(0, existing?.FailureCount ?? 0) + 1;
        var isOpen = failureCount >= SourceCircuitFailureThreshold;
        var openUntilUtc = isOpen
            ? DateTimeOffset.UtcNow.AddSeconds(SourceCircuitCooldownSeconds)
            : existing?.OpenUntilUtc;

        await repository.UpsertWatchlistSourceCircuitStateAsync(
            new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
                watchType,
                source,
                isOpen,
                openUntilUtc,
                string.IsNullOrWhiteSpace(reason) ? "Systemic source failure." : reason,
                fingerprint,
                failureCount),
            cancellationToken);
    }

    private static bool IsLikelySystemicFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var normalized = message.Trim().ToLowerInvariant();
        return normalized.Contains("captcha", StringComparison.Ordinal)
               || normalized.Contains("forbidden", StringComparison.Ordinal)
               || normalized.Contains("unauthorized", StringComparison.Ordinal)
               || normalized.Contains("login required", StringComparison.Ordinal)
               || normalized.Contains("http 401", StringComparison.Ordinal)
               || normalized.Contains("http 403", StringComparison.Ordinal)
               || normalized.Contains("http 429", StringComparison.Ordinal)
               || normalized.Contains("rate limit", StringComparison.Ordinal)
               || normalized.Contains("too many requests", StringComparison.Ordinal)
               || normalized.Contains("timeout", StringComparison.Ordinal)
               || normalized.Contains("timed out", StringComparison.Ordinal)
               || normalized.Contains("service unavailable", StringComparison.Ordinal)
               || normalized.Contains("gateway timeout", StringComparison.Ordinal)
               || normalized.Contains("http 500", StringComparison.Ordinal)
               || normalized.Contains("http 502", StringComparison.Ordinal)
               || normalized.Contains("http 503", StringComparison.Ordinal)
               || normalized.Contains("http 504", StringComparison.Ordinal);
    }

    internal static bool ShouldRecordSystemicFailure(PlaylistReconciliationResult result)
        => result.SystemicFailures > 0 && result.FailureIsIncidentOrigin;

    private static bool IsSpotifyAuthenticationIncidentFingerprint(string? fingerprint)
        => !string.IsNullOrWhiteSpace(fingerprint)
           && fingerprint.StartsWith("spotify_auth_", StringComparison.OrdinalIgnoreCase)
           && fingerprint.Contains(':', StringComparison.Ordinal);

    private void CleanupStaleState(IReadOnlyList<WatchItem> items)
    {
        var activeKeys = new HashSet<string>(items.Select(static item => item.Key), StringComparer.Ordinal);
        CleanupDictionary(_itemLocks, activeKeys, static semaphore =>
        {
            semaphore.Dispose();
            return true;
        });
        CleanupDictionary(_consecutiveFailures, activeKeys, static _ => true);
    }

    private static void CleanupDictionary<TValue>(
        ConcurrentDictionary<string, TValue> dictionary,
        HashSet<string> activeKeys,
        Func<TValue, bool> onRemoved)
    {
        foreach (var key in dictionary.Keys)
        {
            if (activeKeys.Contains(key))
            {
                continue;
            }

            if (dictionary.TryRemove(key, out var removedValue))
            {
                _ = onRemoved(removedValue);
            }
        }
    }

    private static async Task<PlaylistReconciliationResult?> RunItemAsync(
        WatchItem item,
        IServiceProvider serviceProvider,
        CancellationToken stoppingToken,
        PlaylistHeadSnapshot? prefetchedHead = null)
    {
        if (item.Kind == PlaylistKind && item.Playlist != null)
        {
            var watcher = serviceProvider.GetRequiredService<PlaylistWatchReconciler>();
            return await watcher.ReconcilePlaylistAsync(item.Playlist, stoppingToken, false, prefetchedHead);
        }

        if (item.Kind == ArtistKind && item.Artist != null)
        {
            var watcher = serviceProvider.GetRequiredService<ArtistWatchService>();
            await watcher.CheckArtistWatchItemAsync(item.Artist, stoppingToken);
        }

        return null;
    }

    private sealed record WatchItem(
        string Kind,
        string Key,
        string Source,
        PlaylistWatchlistDto? Playlist,
        WatchlistArtistDto? Artist);
    private sealed record PlaylistRunResult(
        bool AbortedRun,
        IReadOnlySet<string> ProcessedKeys)
    {
        public static PlaylistRunResult Empty { get; } = new(
            false,
            new HashSet<string>(StringComparer.Ordinal));
    }

    private sealed record WatchItemExecutionOutcome(
        WatchItemRunOutcome Outcome,
        PlaylistReconciliationResult? PlaylistResult,
        bool SystemicFailure,
        string? FailureMessage,
        bool SnapshotExpanded = false,
        long ReconciliationElapsedMs = 0);

    private enum WatchItemRunOutcome
    {
        Success,
        Failure,
        LockBusy
    }

    private static string NormalizeSource(string? source)
        => string.IsNullOrWhiteSpace(source) ? "unknown" : source.Trim().ToLowerInvariant();

    internal static bool ShouldEmitBackoffWarning(int failures)
    {
        if (failures <= 2)
        {
            return true;
        }

        // Keep warnings on exponential milestones while reducing repetitive noise.
        return (failures & (failures - 1)) == 0;
    }
}
