using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeezSpoTag.Services.Download.Queue;

public sealed class DownloadRetryScheduler
{
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IActivityLogWriter _activityLog;
    private readonly IDeezSpoTagListener _listener;
    private readonly DownloadCancellationRegistry _cancellationRegistry;
    private readonly Action? _onRetryQueued;
    private volatile bool _lastKnownPending;

    public DownloadRetryScheduler(
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        IActivityLogWriter activityLog,
        IDeezSpoTagListener listener,
        ILogger<DownloadRetryScheduler> logger,
        DownloadCancellationRegistry cancellationRegistry,
        Action? onRetryQueued = null)
    {
        _queueRepository = queueRepository;
        _settingsService = settingsService;
        _activityLog = activityLog;
        _listener = listener;
        _cancellationRegistry = cancellationRegistry;
        _onRetryQueued = onRetryQueued;
        _ = logger;
    }

    public bool HasPendingRetries => _lastKnownPending;

    public async Task<bool> HasPendingRetriesAsync(CancellationToken cancellationToken = default)
    {
        _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        return _lastKnownPending;
    }

    public Task<bool> ScheduleRetryAsync(
        string queueUuid,
        string engine,
        string reason,
        CancellationToken cancellationToken = default)
        => ScheduleRetryAsync(queueUuid, engine, reason, minimumDelay: null, cancellationToken);

    public async Task<bool> ScheduleRetryAsync(
        string queueUuid,
        string engine,
        string reason,
        TimeSpan? minimumDelay,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || _cancellationRegistry.WasUserCanceled(queueUuid))
        {
            return false;
        }

        if (await IsManualSoulseekSelectionAsync(queueUuid, engine, cancellationToken))
        {
            await _queueRepository.ClearRetryScheduleAsync(queueUuid, resetAttempts: false, cancellationToken);
            _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
            return false;
        }

        var settings = _settingsService.LoadSettings();
        var maxRetries = Math.Max(0, settings.MaxRetries);
        // The requeue is the release point: refresh the saved plan from live settings so the
        // retried generation honours engines/qualities the user has since changed, exactly as
        // the removed release sweep used to.
        var row = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        var prepared = row is null
            ? new RetryPlanPreparation(null, null)
            : await PreparePersistedRetryPlanAsync(row, cancellationToken);
        if (row is not null && prepared.BlockedPayloadJson is { } blockedPayload)
        {
            var blocked = await _queueRepository.TryUpdateBlockedRetryPayloadAsync(row, blockedPayload, cancellationToken);
            _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
            _activityLog.Warn(blocked
                ? $"Retry blocked: no eligible source remains for {queueUuid}."
                : $"Retry blocked update rejected by a concurrent queue change: {queueUuid}.");
            return false;
        }
        var scheduled = await _queueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest(
                queueUuid,
                string.IsNullOrWhiteSpace(engine) ? "unknown" : engine,
                reason ?? string.Empty,
                maxRetries,
                minimumDelay,
                settings.RetryDelaySeconds,
                settings.RetryDelayIncrease,
                prepared.PayloadJson,
                prepared.Engine),
            cancellationToken);
        _lastKnownPending = scheduled || await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        if (scheduled)
        {
            _activityLog.Warn($"Retry requeued in the queued state (engine={engine}): {queueUuid} {reason}");
            await PublishQueuedAsync(queueUuid, cancellationToken);
            _onRetryQueued?.Invoke();
        }
        else
        {
            // A refusal means either the attempt budget is spent (final run over — the row
            // fails terminally) or another caller just requeued the row (race loss — leave
            // it queued). Only a genuinely spent budget terminates the row.
            _activityLog.Warn($"Retry not requeued (engine={engine} maxRetries={maxRetries}): {queueUuid} {reason}");
            var current = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
            if (current is not null
                && current.RetryAttemptCount >= maxRetries
                && (current.Status ?? string.Empty).Trim().ToLowerInvariant() is "running" or "downloading" or "retrying" or "failed")
            {
                _activityLog.Warn($"Retry attempts exhausted after the final run (engine={engine} maxRetries={maxRetries}): {queueUuid} {reason}");
                await MarkFinalFailureAsync(queueUuid, reason ?? "Retry attempts exhausted.", cancellationToken);
            }
        }

        return scheduled;
    }

    /// <summary>
    /// Defers an item that was stopped by a provider cooldown before any request was sent. The
    /// hard attempt budget is untouched; a later real failure still consumes it normally.
    /// </summary>
    public async Task<bool> DeferRetryAsync(
        string queueUuid, string reason, DateTimeOffset until, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || _cancellationRegistry.WasUserCanceled(queueUuid))
        {
            return false;
        }

        // A past instant cannot gate a row without spinning the worker; callers that reach
        // here with a due instant fall through to the normal bounded retry path instead.
        if (until <= DateTimeOffset.UtcNow)
        {
            _activityLog.Warn($"Cooldown deferral refused (instant already due): {queueUuid} {reason}");
            return false;
        }

        var maxRetries = Math.Max(0, _settingsService.LoadSettings().MaxRetries);
        // The deferral is the release point for its row: refresh the saved plan the same way
        // the removed release sweep did, so the post-cooldown attempt honours current settings.
        var row = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        var prepared = row is null
            ? new RetryPlanPreparation(null, null)
            : await PreparePersistedRetryPlanAsync(row, cancellationToken);
        if (row is not null && prepared.BlockedPayloadJson is { } blockedPayload)
        {
            var blocked = await _queueRepository.TryUpdateBlockedRetryPayloadAsync(row, blockedPayload, cancellationToken);
            _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
            _activityLog.Warn(blocked
                ? $"Cooldown deferral blocked: no eligible source remains for {queueUuid}."
                : $"Cooldown deferral blocked update rejected by a concurrent queue change: {queueUuid}.");
            return false;
        }
        var deferred = await _queueRepository.DeferRetryAsync(
            queueUuid, reason, until, maxRetries, cancellationToken, prepared.PayloadJson, prepared.Engine);
        _lastKnownPending = deferred || await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        if (deferred)
        {
            _activityLog.Warn($"Cooldown deferral held in the queued state: {queueUuid} {reason}");
            await PublishQueuedAsync(queueUuid, cancellationToken);
            _onRetryQueued?.Invoke();
            return deferred;
        }

        // The deferral was refused (typically an executed row whose budget is spent): leave the
        // row in its current state. Its next failure becomes final instead of deferring again.
        _activityLog.Warn($"Cooldown deferral refused (maxRetries={maxRetries}): {queueUuid} {reason}");
        return deferred;
    }

    /// <summary>
    /// Schedules the next catalogue/matrix recheck six hours after a lookup that could not
    /// answer. This path has its own nine-execution budget and never enters fast retry or
    /// the deferred-Failed cycle.
    /// </summary>
    public async Task<DownloadQueueRepository.MatrixLookupScheduleResult> ScheduleMatrixLookupRetryAsync(
        string queueUuid,
        string engine,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || _cancellationRegistry.WasUserCanceled(queueUuid))
        {
            return DownloadQueueRepository.MatrixLookupScheduleResult.NotEligible;
        }

        if (await IsManualSoulseekSelectionAsync(queueUuid, engine, cancellationToken))
        {
            await _queueRepository.ClearRetryScheduleAsync(queueUuid, resetAttempts: false, cancellationToken);
            return DownloadQueueRepository.MatrixLookupScheduleResult.NotEligible;
        }

        var result = await _queueRepository.ScheduleMatrixLookupRetryAsync(
            queueUuid,
            string.IsNullOrWhiteSpace(engine) ? "unknown" : engine,
            reason ?? string.Empty,
            DateTimeOffset.UtcNow.Add(FallbackFailureClassifier.MatrixLookupRetryInterval),
            cancellationToken);
        _lastKnownPending = result == DownloadQueueRepository.MatrixLookupScheduleResult.Scheduled
            || await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        if (result == DownloadQueueRepository.MatrixLookupScheduleResult.Scheduled)
        {
            _activityLog.Warn($"Matrix lookup recheck scheduled (engine={engine}): {queueUuid} {reason}");
            _onRetryQueued?.Invoke();
        }
        else if (result == DownloadQueueRepository.MatrixLookupScheduleResult.ExhaustedUnavailable)
        {
            _activityLog.Warn($"Matrix lookup exhausted after {FallbackFailureClassifier.MatrixLookupMaxExecutions} executions (engine={engine}): {queueUuid} {reason}");
        }

        return result;
    }

    /// <summary>
    /// Terminal transition when the retry budget is spent: the row becomes FAILED and is not
    /// released again by any automatic timer or verification cycle. Failed rows are retried
    /// only through an explicit user action, a fresh first-time queue entry, or a relevant
    /// verified-provider release owned by VerificationRetryService.
    /// </summary>
    private async Task MarkFinalFailureAsync(string queueUuid, string reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        if (await _queueRepository.UpdateStatusUnlessTerminalAsync(queueUuid, "failed", reason, cancellationToken))
        {
            var row = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
            _listener.Send("updateQueue", new
            {
                uuid = queueUuid,
                status = "failed",
                progress = row?.Progress ?? 0,
                progressGeneration = row?.ProgressGeneration,
                error = reason
            });
        }
    }

    /// <summary>
    /// Broadcasts the persisted attempt boundary after a requeue: the row is QUEUED (never a
    /// separate retry state), progress zeroed, and the generation the next attempt reports
    /// under. Without this event an open Activities page keeps showing the old percentage.
    /// </summary>
    private async Task PublishQueuedAsync(string queueUuid, CancellationToken cancellationToken)
    {
        var item = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        _listener.Send("updateQueue", new
        {
            uuid = queueUuid,
            status = "queued",
            progress = 0,
            progressGeneration = item?.ProgressGeneration,
            downloaded = 0,
            failed = 0,
            error = default(string)
        });
    }

    /// <summary>
    /// Compatibility sweep: rows persisted by the removed retry-waiting lifecycle return to the
    /// QUEUED state with their attempt counter and eligibility instant preserved. Ordinary
    /// retries no longer wait here at all — a failed attempt requeues immediately and the
    /// queue worker's pass ordering decides when it runs again.
    /// </summary>
    public async Task<bool> RunRetrySweepAsync(CancellationToken cancellationToken = default)
    {
        var migrated = await _queueRepository.MigrateLegacyRetryWaitingRowsAsync(cancellationToken);
        if (migrated > 0)
        {
            _activityLog.Info($"Migrated {migrated} legacy retry-waiting row(s) back to the queued state.");
            _onRetryQueued?.Invoke();
        }

        _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        return migrated > 0;
    }

    private async Task<bool> IsManualSoulseekSelectionAsync(
        string queueUuid,
        string engine,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(engine, SoulseekQueueItem.EngineId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var item = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        return item is not null
            && SoulseekPinnedCandidatePolicy.IsManualSelection(
                QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson));
    }

    private sealed record RetryPlanPreparation(string? PayloadJson, string? Engine, string? BlockedPayloadJson = null);

    /// <summary>
    /// Computes the prepared payload/engine for an accepted retry without mutating the queue.
    /// The caller applies it only through the guarded admission's conditional UPDATE.
    /// </summary>
    private Task<RetryPlanPreparation> PreparePersistedRetryPlanAsync(
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return Task.FromResult(new RetryPlanPreparation(null, null));
        }

        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(item.PayloadJson) as JsonObject;
        }
        catch (JsonException)
        {
            return Task.FromResult(new RetryPlanPreparation(null, null));
        }

        // Finalization retries must keep the engine and quality of the acquired asset.
        if (payload == null || DeezSpoTagApp.HasRecoverableAcquiredAudio(payload))
        {
            return Task.FromResult(new RetryPlanPreparation(null, null));
        }

        var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
            payload, _settingsService.LoadSettings(), preserveAcquiredAudio: false, out var refreshed);
        if (plan.Count == 0)
            return Task.FromResult(refreshed
                ? new RetryPlanPreparation(null, null, payload.ToJsonString())
                : new RetryPlanPreparation(null, null));

        // A temporary provider failure must not pin every later retry to the last
        // exhausted step. Restart the plan refreshed from current settings, so engines
        // and qualities the user has since enabled (or disabled) are honoured.
        void Set(string canonical, string legacy, JsonNode? value)
        {
            payload[canonical] = value;
            payload.Remove(legacy);
        }
        Set("Engine", "engine", JsonValue.Create(plan[0].Engine));
        Set("SourceService", "sourceService", JsonValue.Create(plan[0].Engine));
        Set("Quality", "quality", JsonValue.Create(plan[0].Quality ?? string.Empty));
        Set("AutoIndex", "autoIndex", JsonValue.Create(0));
        Set("ResolvedAutoIndex", "resolvedAutoIndex", JsonValue.Create(0));
        Set("ResolutionStatus", "resolutionStatus", JsonValue.Create("pending"));
        Set("ResolvedAtUtc", "resolvedAtUtc", null);
        foreach (var field in new[] { "ResolvedEngine", "ResolvedQuality", "ResolvedSourceUrl", "ResolutionError", "RequestedQuality", "DeliveredQuality" })
        {
            Set(field, char.ToLowerInvariant(field[0]) + field[1..], JsonValue.Create(string.Empty));
        }
        // Prior attempt diagnostics survive the retry as history: the new walk records and
        // decides from its own generation, so an old generation's terminal answer can
        // neither block a retried step nor mark the item unavailable from stale evidence.
        // A refreshed plan has already advanced the generation above.
        if (!refreshed)
        {
            var currentGeneration = payload["RetryGeneration"] ?? payload["retryGeneration"];
            var nextGeneration = currentGeneration is JsonValue generationValue
                && generationValue.TryGetValue<int>(out var persistedGeneration)
                    ? persistedGeneration + 1
                    : 1;
            Set("RetryGeneration", "retryGeneration", JsonValue.Create(nextGeneration));
        }

        return Task.FromResult(new RetryPlanPreparation(payload.ToJsonString(), plan[0].Engine));
    }

    public Task ClearAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
        => ClearAsync(queueUuid, resetAttempts: true, cancellationToken);

    public async Task ClearAsync(
        string queueUuid,
        bool resetAttempts,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await _queueRepository.ClearRetryScheduleAsync(queueUuid, resetAttempts, cancellationToken);
        _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
    }
}
