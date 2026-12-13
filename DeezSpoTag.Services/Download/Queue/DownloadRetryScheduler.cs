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
        var scheduled = await _queueRepository.ScheduleRetryAsync(
            new DownloadQueueRetryRequest(
                queueUuid,
                string.IsNullOrWhiteSpace(engine) ? "unknown" : engine,
                reason ?? string.Empty,
                maxRetries,
                minimumDelay,
                settings.RetryDelaySeconds,
                settings.RetryDelayIncrease),
            cancellationToken);
        _lastKnownPending = scheduled || await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        if (scheduled)
        {
            _activityLog.Warn($"Durable retry scheduled (engine={engine}): {queueUuid} {reason}");
            _onRetryQueued?.Invoke();
        }
        else
        {
            _activityLog.Warn($"Retry attempts exhausted (engine={engine} maxRetries={maxRetries}): {queueUuid} {reason}");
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

        var deferred = await _queueRepository.DeferRetryAsync(queueUuid, reason, until, cancellationToken);
        _lastKnownPending = deferred || await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        if (deferred)
        {
            _activityLog.Warn($"Durable retry deferred to provider cooldown: {queueUuid} {reason}");
            _onRetryQueued?.Invoke();
        }
        return deferred;
    }

    public async Task<bool> RunRetrySweepAsync(CancellationToken cancellationToken = default)
    {
        var due = await _queueRepository.GetDueRetryQueueUuidsAsync(cancellationToken);
        var requeuedAny = false;
        var settings = _settingsService.LoadSettings();
        var maxRetries = Math.Max(0, settings.MaxRetries);
        foreach (var queueUuid in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsManualSoulseekSelectionAsync(queueUuid, "soulseek", cancellationToken))
            {
                var item = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
                await _queueRepository.ClearRetryScheduleAsync(queueUuid, resetAttempts: false, cancellationToken);
                await _queueRepository.UpdateStatusAsync(
                    queueUuid,
                    "failed",
                    item?.Error ?? "The selected Soulseek file failed.",
                    cancellationToken: cancellationToken);
                continue;
            }
            if (_cancellationRegistry.WasUserCanceled(queueUuid))
            {
                await _queueRepository.ClearRetryScheduleAsync(queueUuid, resetAttempts: true, cancellationToken);
                continue;
            }

            var observed = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
            if (observed is null) continue;

            // Preparation is pure: a rejected sweep must not give a paused/cancelled row a new
            // execution generation or overwrite its saved payload and engine.
            var prepared = await PreparePersistedRetryPlanAsync(observed, cancellationToken);
            var admission = await _queueRepository.TryRequeueScheduledRetryAsync(
                observed, prepared.PayloadJson, prepared.Engine, maxRetries, cancellationToken);
            if (admission == DownloadQueueRepository.RetryAdmissionResult.NotEligible)
            {
                continue;
            }

            if (admission == DownloadQueueRepository.RetryAdmissionResult.Exhausted)
            {
                _activityLog.Warn($"Durable retry budget exhausted (maxRetries={maxRetries}): {queueUuid}");
                continue;
            }

            _activityLog.Info($"Durable retry queued after queue-drain gate: {queueUuid}");
            _listener.Send("updateQueue", new
            {
                uuid = queueUuid,
                status = "inQueue",
                progress = 0,
                downloaded = 0,
                failed = 0,
                error = default(string)
            });
            requeuedAny = true;
        }

        _lastKnownPending = await _queueRepository.HasScheduledRetriesAsync(cancellationToken);
        return requeuedAny;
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

    private sealed record RetryPlanPreparation(string? PayloadJson, string? Engine);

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
        if (plan.Count == 0) return Task.FromResult(new RetryPlanPreparation(null, null));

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
