using System.Collections.Concurrent;
using System.Collections.Generic;
using DeezSpoTag.Services.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeezSpoTag.Web.Services;

public enum WatchQueueStopReason
{
    None,
    WatchlistDisabled,
    DownloadGate,
    RunBudget,
    TrackDeferred,
    SystemicFailure,
    Incomplete,
    Completed,
    TrackFailures
}

public readonly record struct WatchlistQueueAdmissionDecision(
    bool Allowed,
    WatchQueueStopReason Reason,
    DateTimeOffset? RetryAtUtc,
    bool AdvanceToNextItem,
    string? Message)
{
    public static WatchlistQueueAdmissionDecision Allow()
        => new(true, WatchQueueStopReason.None, null, false, null);
}

public enum WatchlistPlaylistState
{
    Pending,
    HeadFetching,
    Unchanged,
    Expanding,
    DeltaDetected,
    Reconciling,
    Syncing,
    Queued,
    Incomplete,
    Completed,
    Unavailable,
    Failed,
    Backoff,
    CircuitOpen,
    WatchlistDisabled,
    QueueBudgetReached,
    TrackQueueDeferred,
    SourceFailure,
    Deferred,
    SyncConfigurationError,
    MetadataRefreshed,
    ConfigurationRequired
}

public sealed record WatchlistPlaylistStateTransition(
    string Source,
    string SourceId,
    WatchlistPlaylistState State,
    string? Message,
    int? TrackCount,
    string? SnapshotId,
    DateTimeOffset? NextAttemptUtc,
    int? ConsecutiveFailures,
    bool TouchLastChecked = true);

/// <summary>
/// Process-wide per-playlist serialization of the playlist watch-state read-modify-write.
/// The transition merges its fields into the row it reads, so two unsynchronized writers
/// (a run transition and the user reset endpoint) could each read the same old row and the
/// later writer would resurrect values the earlier one had just reset. Every state write,
/// including the reset endpoint's, goes through <see cref="WatchlistStateService.TransitionPlaylistAsync"/>,
/// so the gate is shared by construction.
/// </summary>
internal static class PlaylistWatchStateGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<IDisposable> AcquireAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(
            $"{source?.Trim().ToLowerInvariant()}|{sourceId?.Trim()}",
            static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}

public sealed class WatchlistStateService
{
    private static readonly ConcurrentDictionary<string, byte> LoggedUnknownStatuses = new(StringComparer.Ordinal);
    private static ILogger ParseLogger { get; set; } = NullLogger.Instance;
    private readonly LibraryRepository _repository;

    public WatchlistStateService(LibraryRepository repository, ILogger<WatchlistStateService>? logger = null)
    {
        _repository = repository;
        if (logger is not null)
        {
            ParseLogger = logger;
        }
    }

    public async Task TransitionPlaylistAsync(
        WatchlistPlaylistStateTransition transition,
        CancellationToken cancellationToken)
    {
        // The read below feeds a merge-write; holding the per-playlist gate across both
        // means a concurrent reset (which writes through this same method) is never
        // overwritten with a row snapshot taken before it.
        using var stateLease = await PlaylistWatchStateGate.AcquireAsync(
            transition.Source,
            transition.SourceId,
            cancellationToken);
        var state = await _repository.GetPlaylistWatchStateAsync(
            transition.Source,
            transition.SourceId,
            cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                transition.Source,
                transition.SourceId,
                NormalizeSnapshotId(transition.SnapshotId) ?? state?.SnapshotId,
                transition.TrackCount ?? state?.TrackCount,
                state?.BatchNextOffset,
                state?.BatchProcessingSnapshotId,
                transition.TouchLastChecked ? now : state?.LastCheckedUtc,
                ToPersistedStatus(transition.State),
                transition.Message,
                transition.NextAttemptUtc,
                transition.ConsecutiveFailures ?? state?.ConsecutiveFailures,
                CurrentPhase: ToPersistedStatus(transition.State),
                CurrentTrackIndex: state?.CurrentTrackIndex,
                CurrentTrackTotal: transition.TrackCount ?? state?.CurrentTrackTotal,
                HeartbeatUtc: now,
                DeadlineUtc: ResolveDeadlineUtc(transition.State, now, state?.DeadlineUtc)),
            cancellationToken);
    }

    public static WatchlistPlaylistState Parse(string status)
        => status.Trim().ToLowerInvariant() switch
        {
            "pending" => WatchlistPlaylistState.Pending,
            "head_fetching" => WatchlistPlaylistState.HeadFetching,
            "unchanged" => WatchlistPlaylistState.Unchanged,
            "expanding" => WatchlistPlaylistState.Expanding,
            "delta_detected" => WatchlistPlaylistState.DeltaDetected,
            "reconciling" => WatchlistPlaylistState.Reconciling,
            "syncing" => WatchlistPlaylistState.Syncing,
            "queued" => WatchlistPlaylistState.Queued,
            "incomplete" => WatchlistPlaylistState.Incomplete,
            "completed" => WatchlistPlaylistState.Completed,
            "unavailable" => WatchlistPlaylistState.Unavailable,
            "failed" => WatchlistPlaylistState.Failed,
            "backoff" => WatchlistPlaylistState.Backoff,
            "circuit_open" => WatchlistPlaylistState.CircuitOpen,
            "watchlist_disabled" => WatchlistPlaylistState.WatchlistDisabled,
            "queue_budget_reached" => WatchlistPlaylistState.QueueBudgetReached,
            "track_queue_deferred" => WatchlistPlaylistState.TrackQueueDeferred,
            "source_failure" => WatchlistPlaylistState.SourceFailure,
            "deferred" => WatchlistPlaylistState.Deferred,
            "sync_configuration_error" => WatchlistPlaylistState.SyncConfigurationError,
            "metadata_refreshed" => WatchlistPlaylistState.MetadataRefreshed,
            "configuration_required" => WatchlistPlaylistState.ConfigurationRequired,
            _ => LogUnknownAndPending(status)
        };

    private static WatchlistPlaylistState LogUnknownAndPending(string status)
    {
        var token = status.Trim();
        if (LoggedUnknownStatuses.TryAdd(token, 0))
        {
            ParseLogger.LogWarning("Unknown Watchlist playlist state '{Status}' mapped to pending.", token);
        }

        return WatchlistPlaylistState.Pending;
    }

    private static DateTimeOffset? ResolveDeadlineUtc(
        WatchlistPlaylistState state,
        DateTimeOffset now,
        DateTimeOffset? existingDeadline)
    {
        if (state is WatchlistPlaylistState.Completed
            or WatchlistPlaylistState.Incomplete
            or WatchlistPlaylistState.Failed
            or WatchlistPlaylistState.Backoff
            or WatchlistPlaylistState.SourceFailure)
        {
            return null;
        }

        if (state is WatchlistPlaylistState.Reconciling
            or WatchlistPlaylistState.DeltaDetected
            or WatchlistPlaylistState.Expanding
            or WatchlistPlaylistState.HeadFetching)
        {
            return now.AddMinutes(45);
        }

        return existingDeadline ?? now.AddMinutes(15);
    }

    public static string ToPersistedStatus(WatchlistPlaylistState state)
        => state switch
        {
            WatchlistPlaylistState.HeadFetching => "head_fetching",
            WatchlistPlaylistState.DeltaDetected => "delta_detected",
            WatchlistPlaylistState.CircuitOpen => "circuit_open",
            WatchlistPlaylistState.WatchlistDisabled => "watchlist_disabled",
            WatchlistPlaylistState.QueueBudgetReached => "queue_budget_reached",
            WatchlistPlaylistState.TrackQueueDeferred => "track_queue_deferred",
            WatchlistPlaylistState.SourceFailure => "source_failure",
            WatchlistPlaylistState.SyncConfigurationError => "sync_configuration_error",
            WatchlistPlaylistState.MetadataRefreshed => "metadata_refreshed",
            _ => ToSnakeCase(state.ToString())
        };

    private static string ToSnakeCase(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsUpper(character) && index > 0)
            {
                builder.Append('_');
            }
            builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    private static string? NormalizeSnapshotId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class WatchlistQueueAdmissionService
{
    private readonly WatchlistPublicApiReadinessService? _publicApiReadiness;
    private readonly ILogger<WatchlistQueueAdmissionService> _logger =
        NullLogger<WatchlistQueueAdmissionService>.Instance;
    private readonly object _gate = new();
    private readonly AsyncLocal<long> _executionGeneration = new();
    private readonly HashSet<string> _attemptedIdentities = new(StringComparer.OrdinalIgnoreCase);
    private long _generation;
    private long _activeGeneration;
    private int _limit;
    private int _remaining;
    private int _reservedCount;
    private int _albumContinuationCount;
    private string? _boundaryReleaseKey;
    private string? _boundaryRecordingKey;

    public WatchlistQueueAdmissionService()
    {
    }

    public WatchlistQueueAdmissionService(
        WatchlistPublicApiReadinessService publicApiReadiness,
        ILogger<WatchlistQueueAdmissionService>? logger = null)
    {
        _publicApiReadiness = publicApiReadiness;
        _logger = logger ?? NullLogger<WatchlistQueueAdmissionService>.Instance;
    }

    internal static string BuildBatchUnsettledBlockReason(int unsettledDownloadCount)
        => $"Waiting for {Math.Max(0, unsettledDownloadCount)} watchlist download claim(s) owned by live queue rows to finish downloading or move to their destination folder.";

    public async Task<WatchlistQueueAdmissionDecision> EvaluateDownloadGateAsync(
        DownloadOrchestrationService orchestrationService,
        CancellationToken cancellationToken)
    {
        var gate = await orchestrationService.EvaluateDownloadGateAsync(cancellationToken);
        return gate.Allowed
            ? WatchlistQueueAdmissionDecision.Allow()
            : new WatchlistQueueAdmissionDecision(
                false,
                WatchQueueStopReason.DownloadGate,
                null,
                true,
                gate.Message);
    }

    public async Task<WatchlistQueueAdmissionDecision> EvaluateQueueGateAsync(
        DownloadOrchestrationService orchestrationService,
        CancellationToken cancellationToken)
    {
        var repositoryGate = await EvaluateQueueGateAsync(cancellationToken);
        if (!repositoryGate.Allowed)
        {
            return repositoryGate;
        }

        return await EvaluateDownloadGateAsync(orchestrationService, cancellationToken);
    }

    public async Task<WatchlistQueueAdmissionDecision> EvaluateQueueGateAsync(
        CancellationToken cancellationToken)
    {
        if (_publicApiReadiness is not null)
        {
            var readiness = await _publicApiReadiness.EvaluateAsync(cancellationToken);
            if (!readiness.Usable)
            {
                return new WatchlistQueueAdmissionDecision(
                    false,
                    WatchQueueStopReason.DownloadGate,
                    null,
                    true,
                    readiness.Message);
            }
        }

        return WatchlistQueueAdmissionDecision.Allow();
    }

    public WatchlistQueueAdmissionDecision TryAdmitTrack(int queueItemCount = 1)
        => TryAdmitTrack(queueItemCount, releaseKey: null, recordingKey: null, out _);

    /// <summary>
    /// Compatibility overload interpreting <paramref name="albumKey"/> as a verified
    /// release key. New admission code should use the overload that also carries the
    /// recording key, so the paired sidecar of a boundary track remains admissible
    /// even when the track has no verified release identity.
    /// </summary>
    public WatchlistQueueAdmissionDecision TryAdmitTrack(
        int queueItemCount,
        string? albumKey,
        out bool albumContinuation)
        => TryAdmitTrack(queueItemCount, albumKey, recordingKey: null, out albumContinuation);

    /// <summary>
    /// Reserves one batch slot. A reservation alone never earns an exception: only a
    /// successfully queued file confirmed through <see cref="ConfirmQueuedFile"/> can
    /// become the boundary file. Once it does, later files are admitted only when
    /// they belong to that same verified release, or when they are the paired sidecar
    /// of that same recording. Callers pass the returned
    /// <paramref name="albumContinuation"/> flag back to <see cref="Release"/> so a
    /// failed continuation does not refund normal quota.
    /// </summary>
    public WatchlistQueueAdmissionDecision TryAdmitTrack(
        int queueItemCount,
        string? releaseKey,
        string? recordingKey,
        out bool albumContinuation)
    {
        albumContinuation = false;
        if (queueItemCount <= 0)
        {
            return BudgetDenied();
        }

        lock (_gate)
        {
            if (!IsActiveRunLocked())
            {
                return BudgetDenied();
            }

            if (_remaining >= queueItemCount)
            {
                _remaining -= queueItemCount;
                _reservedCount += queueItemCount;
                return WatchlistQueueAdmissionDecision.Allow();
            }

            if (queueItemCount == 1
                && ((_boundaryReleaseKey is not null
                     && !string.IsNullOrWhiteSpace(releaseKey)
                     && string.Equals(_boundaryReleaseKey, releaseKey.Trim(), StringComparison.OrdinalIgnoreCase))
                    || (_boundaryRecordingKey is not null
                        && !string.IsNullOrWhiteSpace(recordingKey)
                        && string.Equals(_boundaryRecordingKey, recordingKey.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                _albumContinuationCount++;
                albumContinuation = true;
                return WatchlistQueueAdmissionDecision.Allow();
            }

            return BudgetDenied();
        }
    }

    /// <summary>
    /// Records that a reserved file was actually queued. When an ordinary file is
    /// confirmed after the remaining quota has reached zero, that file becomes the
    /// single boundary file for the rest of the run. Continuation confirmations do
    /// not move the boundary.
    /// </summary>
    public void ConfirmQueuedFile(
        string? releaseKey,
        string? recordingKey,
        bool albumContinuation = false)
    {
        lock (_gate)
        {
            if (!IsActiveRunLocked() || albumContinuation || _remaining != 0 || _boundaryRecordingKey is not null)
            {
                return;
            }

            _boundaryReleaseKey = string.IsNullOrWhiteSpace(releaseKey) ? null : releaseKey.Trim();
            _boundaryRecordingKey = string.IsNullOrWhiteSpace(recordingKey) ? null : recordingKey.Trim();
        }
    }

    private static WatchlistQueueAdmissionDecision BudgetDenied()
        => new(
            false,
            WatchQueueStopReason.RunBudget,
            null,
            false,
            "Watchlist run queue budget reached.");

    /// <summary>
    /// Starts the single centralized watchlist batch with a hard cap: at most
    /// <paramref name="queueBudget"/> queue files may be admitted until the run ends,
    /// plus the files needed to finish the verified album containing the confirmed
    /// boundary file (see <see cref="TryAdmitTrack(int, string?, string?, out bool)"/>).
    /// The missing-table
    /// admission path refuses to dispatch while the previous batch is unsettled, so
    /// there is no top-up of a partly settled batch.
    /// </summary>
    public long BeginRun(int queueBudget)
    {
        lock (_gate)
        {
            _generation++;
            _activeGeneration = _generation;
            _executionGeneration.Value = _activeGeneration;
            _limit = Math.Max(0, queueBudget);
            _remaining = _limit;
            _reservedCount = 0;
            _albumContinuationCount = 0;
            _boundaryReleaseKey = null;
            _boundaryRecordingKey = null;
            _attemptedIdentities.Clear();
            return _activeGeneration;
        }
    }

    public void EndRun(long token)
    {
        lock (_gate)
        {
            if (_activeGeneration != token)
            {
                return;
            }

            _activeGeneration = 0;
            _executionGeneration.Value = 0;
            _limit = 0;
            _remaining = 0;
            _reservedCount = 0;
            _albumContinuationCount = 0;
            _boundaryReleaseKey = null;
            _boundaryRecordingKey = null;
            _attemptedIdentities.Clear();
        }
    }

    public bool HasAnyAttemptedIdentity(IEnumerable<string> identityKeys)
    {
        if (identityKeys == null)
        {
            return false;
        }

        lock (_gate)
        {
            if (!IsActiveRunLocked())
            {
                return false;
            }

            return identityKeys.Any(candidate => !string.IsNullOrWhiteSpace(candidate)
                && _attemptedIdentities.Contains(candidate.Trim()));
        }
    }

    public void RememberAttemptedIdentities(IEnumerable<string> identityKeys)
    {
        if (identityKeys == null)
        {
            return;
        }

        lock (_gate)
        {
            if (!IsActiveRunLocked())
            {
                return;
            }

            foreach (var key in identityKeys.Where(candidate => !string.IsNullOrWhiteSpace(candidate)))
            {
                _attemptedIdentities.Add(key.Trim());
            }
        }
    }

    public int GetRemaining()
    {
        lock (_gate)
        {
            // A run is open but this caller cannot see the ambient generation, which means execution
            // context did not flow into it. Left silent this would defer every track forever while
            // the coordinator reported a healthy cycle, so it is surfaced once per run instead.
            if (_activeGeneration != 0 && _executionGeneration.Value != _activeGeneration)
            {
                WarnExecutionContextNotFlowed(_activeGeneration);
                return 0;
            }

            return _activeGeneration == 0 ? 0 : _remaining;
        }
    }

    public int GetBatchLimit()
    {
        lock (_gate)
        {
            return IsActiveRunLocked() ? _limit : 0;
        }
    }

    public int GetBatchActiveCount()
    {
        lock (_gate)
        {
            return IsActiveRunLocked() ? _reservedCount + _albumContinuationCount : 0;
        }
    }

    private long _contextFlowWarningGeneration;

    private void WarnExecutionContextNotFlowed(long activeGeneration)
    {
        if (Interlocked.Exchange(ref _contextFlowWarningGeneration, activeGeneration) == activeGeneration)
        {
            return;
        }

        _logger.LogWarning(
            "Watchlist queue admission could not see the active run (run {RunGeneration}) because execution context did not flow into the caller. Track admission will report zero remaining budget for this call. If this recurs, the run budget's ambient context is being lost and queue admission must be changed to take an explicit scope token.",
            activeGeneration);
    }

    public bool TryReserve(int queueItemCount)
    {
        if (queueItemCount <= 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!IsActiveRunLocked() || _remaining < queueItemCount)
            {
                return false;
            }

            _remaining -= queueItemCount;
            _reservedCount += queueItemCount;
            return true;
        }
    }

    private bool IsActiveRunLocked()
        => _activeGeneration != 0 && _executionGeneration.Value == _activeGeneration;

    public void Release(int queueItemCount, bool albumContinuation = false)
    {
        if (queueItemCount <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_activeGeneration == 0 || _executionGeneration.Value != _activeGeneration)
            {
                return;
            }

            if (albumContinuation)
            {
                _albumContinuationCount = Math.Max(0, _albumContinuationCount - queueItemCount);
                return;
            }

            var releasedCount = Math.Min(queueItemCount, _reservedCount);
            _reservedCount -= releasedCount;
            _remaining = Math.Min(_limit, _remaining + releasedCount);
            if (_remaining > 0)
            {
                // A refunded ordinary reservation means no confirmed file currently
                // holds the boundary; a later successful file must establish it.
                _boundaryReleaseKey = null;
                _boundaryRecordingKey = null;
            }
        }
    }
}
