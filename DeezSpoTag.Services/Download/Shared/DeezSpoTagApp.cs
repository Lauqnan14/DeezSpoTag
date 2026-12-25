using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Linq;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.DependencyInjection;
using DeezSpoTag.Core.Models.Download;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Soulseek;

namespace DeezSpoTag.Services.Download.Shared;

public class DeezSpoTagApp : DeezSpoTag.Services.Download.Deezer.IDeezerQueueContext
{
    private const string DeezerEngine = "deezer";
    private const string UnknownEngine = "unknown";
    private const string SoulseekEngine = "soulseek";
    private const string SoundCloudEngine = "soundcloud";
    private const string DeezSpoTagEngineAlias = "deezspotag";
    private static readonly HashSet<string> PublicApiDownloadEngines = new(StringComparer.OrdinalIgnoreCase)
    {
        "qobuz",
        "tidal",
        "amazon"
    };
    private const string FailedStatus = "failed";
    private const string UnavailableStatus = "unavailable";
    private const string CanceledStatus = "canceled";
    private const string PausedStatus = "paused";
    private const string PendingStatus = "pending";
    private const string CompletedStatus = "completed";
    private const string DownloadedStatus = "downloaded";
    private const string UpdateQueueEvent = "updateQueue";
    /// <summary>
    /// Upper bound for one wait between dequeue cycles while queued rows are held by a
    /// provider cooldown or matrix recheck. The wake signal shortens the wait whenever new
    /// work arrives; the cap keeps a stop request observable within a minute.
    /// </summary>
    private static readonly TimeSpan QueueDeferredWaitCap = TimeSpan.FromSeconds(45);
    private readonly ILogger<DeezSpoTagApp> _logger;
    private readonly DeezSpoTag.Services.Settings.DeezSpoTagSettingsService _settingsService;
    private readonly IServiceProvider _serviceProvider;
    private readonly DownloadRetryScheduler _retryScheduler;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DownloadCancellationRegistry _cancellationRegistry;
    private readonly IDownloadQueueExecutionGate _executionGate;
    private readonly DownloadQueueWakeSignal? _wakeSignal;

    // Serializes the CancelDownloadAsync and RetryDownloadAsync critical sections so a
    // newer cancellation cannot be cleared by older retry preparation work.
    private readonly SemaphoreSlim _cancelRetryGate = new(1, 1);

    public object? CurrentJob { get; private set; }

    public DeezSpoTagSettings Settings { get; private set; }
    public IDeezSpoTagListener? Listener { get; set; }

    public sealed record Dependencies(
        DeezSpoTag.Services.Settings.DeezSpoTagSettingsService SettingsService,
        IDeezSpoTagListener Listener,
        DownloadRetryScheduler RetryScheduler,
        DownloadQueueRepository QueueRepository,
        DownloadCancellationRegistry CancellationRegistry,
        IDownloadQueueExecutionGate ExecutionGate,
        DownloadQueueWakeSignal? WakeSignal = null);

    public DeezSpoTagApp(
        ILogger<DeezSpoTagApp> logger,
        Dependencies dependencies,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _settingsService = dependencies.SettingsService;
        Listener = dependencies.Listener;
        _retryScheduler = dependencies.RetryScheduler;
        _queueRepository = dependencies.QueueRepository;
        _cancellationRegistry = dependencies.CancellationRegistry;
        _executionGate = dependencies.ExecutionGate;
        _wakeSignal = dependencies.WakeSignal;
        _serviceProvider = serviceProvider;

        Settings = LoadSettings();
    }

    private DeezSpoTagSettings LoadSettings()
    {
        try
        {
            var settings = _settingsService.LoadSettings();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Loaded deezspotag settings with DownloadLocation: {DownloadLocation}", settings.DownloadLocation);            }
            return settings;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to load settings, using defaults");
            return new DeezSpoTagSettings();
        }
    }

    private readonly object _queueLock = new object();
    private bool _isProcessingQueue = false;
    private bool _stopRequested = false;
    private bool _startRequested = false;
    private readonly HashSet<string> _activeQueueUuids = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pausedByUserUuids = new(StringComparer.OrdinalIgnoreCase);

    public static string Engine => DeezerEngine;

    public async Task StartQueueAsync()
    {
        var shouldStartProcessor = false;
        if (!await CanStartQueueItemAsync(CancellationToken.None))
        {
            _logger.LogDebug("Queue processor start deferred by download execution gate.");
            return;
        }

        // Prevent multiple queue processors from running simultaneously
        lock (_queueLock)
        {
            if (_isProcessingQueue)
            {
                _startRequested = true;
                _stopRequested = false;
                _logger.LogDebug("Queue processor already running; marked start request.");
                return;
            }
            _isProcessingQueue = true;
            _stopRequested = false;
            _startRequested = false;
            shouldStartProcessor = true;
        }

        if (!shouldStartProcessor)
        {
            return;
        }

        try
        {
            // Downloads intentionally run one file at a time. Parallel queue workers risk
            // provider API rate limits and were not part of the sequential queue model:
            // when a file fails, it returns straight to the queued state (pass ordering
            // decides when it runs again) and the worker moves to the next queued file.
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Queue processing started with 1 worker(s).");
            }

            await RunQueueWorkerAsync();

            _logger.LogInformation("Queue processing completed.");
        }
        finally
        {
            var shouldRestart = false;
            lock (_queueLock)
            {
                _isProcessingQueue = false;
                shouldRestart = _startRequested && !_stopRequested;
                _startRequested = false;
            }

            if (shouldRestart)
            {
                _logger.LogInformation("Restarting queue processor after pending start request.");
                _ = StartQueueAsync();
            }
        }
    }

    private async Task RunQueueWorkerAsync()
    {
        while (true)
        {
            if (IsStopRequested())
            {
                _logger.LogInformation("Queue processing stopped by request.");
                return;
            }

            // Reload queue settings every dequeue cycle so user preference changes apply immediately.
            Settings = _settingsService.LoadSettings();
            if (!await CanStartQueueItemAsync(CancellationToken.None))
            {
                _logger.LogDebug("Queue worker stopped before dequeue because download execution gate is closed.");
                return;
            }

            await RecoverInterruptedPreResolutionAsync(CancellationToken.None);

            var newestFirst = string.Equals(Settings.QueueOrder, "recent", StringComparison.OrdinalIgnoreCase);
            var nextItem = await _queueRepository.DequeueNextWithPublicEngineLimitAsync(
                PublicApiDownloadEngines,
                newestFirst,
                CancellationToken.None);
            if (nextItem == null || string.IsNullOrWhiteSpace(nextItem.QueueUuid))
            {
                // Nothing is dequeueable right now, but queued rows may be waiting out a
                // provider cooldown or matrix recheck. Wait (bounded) for the earliest
                // eligibility instant instead of exiting, so the retry releases itself and
                // pass ordering stays intact; a pulse from new work wakes the wait early.
                var nextDue = await _queueRepository.GetEarliestRetryDueUtcAsync(CancellationToken.None);
                if (nextDue is null)
                {
                    return;
                }

                var wait = nextDue.Value - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
                if (wait > QueueDeferredWaitCap) wait = QueueDeferredWaitCap;
                if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
                if (_wakeSignal is null)
                {
                    await Task.Delay(wait, CancellationToken.None);
                }
                else
                {
                    await _wakeSignal.WaitAsync(wait, CancellationToken.None);
                }

                continue;
            }

            try
            {
                await ProcessQueueItemAsync(nextItem, CancellationToken.None);
            }
            catch (OperationCanceledException ex)
            {
                await HandleUnhandledProcessorCancellationAsync(nextItem, ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await HandleUnhandledProcessorFailureAsync(nextItem, ex);
            }
        }
    }

    private async Task RecoverInterruptedPreResolutionAsync(CancellationToken cancellationToken)
    {
        var recovered = await _queueRepository.RecoverInterruptedPreResolutionAsync(cancellationToken);
        if (recovered > 0)
        {
            _logger.LogWarning(
                "Recovered {RecoveredCount} interrupted queue pre-resolution item(s) before dequeue.",
                recovered);
        }
    }

    private bool IsStopRequested()
    {
        lock (_queueLock)
        {
            return _stopRequested;
        }
    }

    private async Task<bool> CanStartQueueItemAsync(CancellationToken cancellationToken)
        => (await _executionGate.EvaluateDownloadExecutionAsync(cancellationToken)).Allowed;

    private async Task HandleUnhandledProcessorCancellationAsync(DownloadQueueItem item, OperationCanceledException ex)
    {
        var context = new EngineAudioPostDownloadHelper.CancellationHandlingContext(
            _queueRepository,
            _cancellationRegistry,
            // The listener is wired by the host before workers start; the escape path has no
            // notification consumers of its own, so an unset listener is the same as none.
            Listener!,
            _retryScheduler,
            item.Engine ?? UnknownEngine,
            _serviceProvider);
        var decision = await EngineAudioPostDownloadHelper.GetCancellationDecisionAsync(
            item.QueueUuid, context, CancellationToken.None);
        if (decision is EngineAudioPostDownloadHelper.CancellationDecision.UserPaused)
        {
            if (await _queueRepository.UpdateStatusUnlessTerminalAsync(item.QueueUuid, PausedStatus, "Paused by user", CancellationToken.None))
            {
                await _retryScheduler.ClearAsync(item.QueueUuid, CancellationToken.None);
            }

            return;
        }

        if (decision is EngineAudioPostDownloadHelper.CancellationDecision.UserCanceled)
        {
            if (await _queueRepository.UpdateStatusUnlessTerminalAsync(item.QueueUuid, CanceledStatus, "Canceled by user", CancellationToken.None))
            {
                await _retryScheduler.ClearAsync(item.QueueUuid, CancellationToken.None);
                _cancellationRegistry.ClearUserCanceled(item.QueueUuid);
            }

            return;
        }

        if (decision is EngineAudioPostDownloadHelper.CancellationDecision.Terminal)
        {
            return;
        }

        var timedOut = _cancellationRegistry.WasTimedOut(item.QueueUuid);
        var timeoutException = timedOut
            ? new TimeoutException(DownloadQueueRecoveryPolicy.BuildStallTimeoutMessage(item.Engine ?? string.Empty), ex)
            : new TimeoutException($"Unhandled queue processor cancellation for {item.QueueUuid}.", ex);
        _logger.LogError(
            timeoutException,
            "Queue processor cancellation escaped engine for {QueueUuid} (timedOut={TimedOut})",
            item.QueueUuid,
            timedOut);

        if (await TryAdvanceFallbackAsync(item))
        {
            return;
        }

        await MarkQueueItemAsFailedAndRetryAsync(item, timeoutException);
    }

    private async Task<bool> TryAdvanceFallbackAsync(DownloadQueueItem item)
    {
        if (string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return false;
        }

        using var scope = _serviceProvider.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<EngineFallbackCoordinator>();
        var engine = NormalizeEngineName(item.Engine);

        return engine switch
        {
            "qobuz" => await TryAdvanceFallbackAsync<QobuzQueueItem>(item, coordinator),
            "tidal" => await TryAdvanceFallbackAsync<TidalQueueItem>(item, coordinator),
            "amazon" => await TryAdvanceFallbackAsync<AmazonQueueItem>(item, coordinator),
            "apple" => await TryAdvanceFallbackAsync<AppleQueueItem>(item, coordinator),
            DeezerEngine => await TryAdvanceFallbackAsync<DeezerQueueItem>(item, coordinator),
            SoulseekEngine => await TryAdvanceFallbackAsync<SoulseekQueueItem>(item, coordinator),
            SoundCloudEngine => await TryAdvanceFallbackAsync<SoundCloudQueueItem>(item, coordinator),
            _ => false
        };
    }

    private async Task<bool> TryAdvanceFallbackAsync<TPayload>(
        DownloadQueueItem item,
        EngineFallbackCoordinator coordinator)
        where TPayload : EngineQueueItemBase
    {
        var payload = QueueHelperUtils.DeserializeQueueItem<TPayload>(item.PayloadJson);
        if (payload == null)
        {
            return false;
        }

        var advanced = await coordinator.TryAdvanceAsync(
            item.QueueUuid,
            item.Engine,
            payload,
            CancellationToken.None);
        if (advanced)
        {
            Listener?.SendAddedToQueue(BuildFallbackQueuePayload(payload));
        }

        return advanced;
    }

    private static Dictionary<string, object> BuildFallbackQueuePayload(EngineQueueItemBase payload)
        => payload switch
        {
            QobuzQueueItem qobuz => qobuz.ToQueuePayload(),
            TidalQueueItem tidal => tidal.ToQueuePayload(),
            AmazonQueueItem amazon => amazon.ToQueuePayload(),
            AppleQueueItem apple => apple.ToQueuePayload(),
            DeezerQueueItem deezer => deezer.ToQueuePayload(),
            SoulseekQueueItem soulseek => soulseek.ToQueuePayload(),
            SoundCloudQueueItem soundCloud => soundCloud.ToQueuePayload(),
            _ => throw new InvalidOperationException($"Unsupported fallback payload type '{payload.GetType().Name}'.")
        };

    private async Task HandleUnhandledProcessorFailureAsync(DownloadQueueItem item, Exception ex)
    {
        _logger.LogError(ex, "Queue processor failure escaped engine for {QueueUuid}", item.QueueUuid);
        await MarkQueueItemAsFailedAndRetryAsync(item, ex);
    }

    private static List<FallbackAttempt> ReadRecoveryHistory(JsonObject payload)
    {
        try
        {
            return (payload["FallbackHistory"] ?? payload["fallbackHistory"])?.Deserialize<List<FallbackAttempt>>() ?? [];
        }
        catch (JsonException) { return []; }
    }

    private static AggregateException ResolveRetryFailure(DownloadQueueItem item)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson ?? string.Empty);
        var generation = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        var outcomes = FallbackFailureClassifier.CurrentGenerationAttempts(ReadRecoveryHistory(payload), generation).ToList();
        var children = outcomes.Where(attempt => attempt is not null)
            .Select(attempt =>
            {
                Exception child = FallbackFailureClassifier.IsTemporaryProviderClass(attempt.ErrorClass)
                    ? new HttpRequestException($"{attempt.ErrorClass}: {attempt.Detail}")
                    : new InvalidOperationException($"{attempt.ErrorClass}: {attempt.Detail}");
                var retryAfterUtc = FallbackFailureClassifier.GetAttemptRetryAfterUtc(attempt);
                if (FallbackFailureClassifier.IsAttemptDeferredBeforeRequest(attempt))
                {
                    FallbackFailureClassifier.AttachProviderDeferral(child, retryAfterUtc);
                }
                else
                {
                    FallbackFailureClassifier.AttachProviderRetryAfterUtc(child, retryAfterUtc);
                }

                return child;
            })
            .ToList();
        var lead = new InvalidOperationException(item.Error ?? string.Empty);
        var failure = new AggregateException(item.Error ?? string.Empty,
            new[] { lead }.Concat(children));
        var retryAfter = FallbackFailureClassifier.GetLatestRetryAfterUtc(outcomes, null);
        if (retryAfter.HasValue)
        {
            failure.Data[FallbackFailureClassifier.ProviderRetryAfterUtc] = retryAfter.Value;
        }
        return failure;
    }

    /// <summary>
    /// Schedules a failed queue item retry without spending its attempt budget when the whole
    /// generation stopped at local provider cooldowns. A single deferred exception (for example
    /// a processor that never reached fallback recording) defers the same way; every other
    /// failure consumes one bounded attempt, spaced to the latest recorded provider retry time.
    /// </summary>
    private async Task ScheduleOrDeferRetryAsync(
        DownloadQueueItem item,
        string reason,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.QueueUuid))
        {
            return;
        }

        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson ?? string.Empty);
        var plan = DownloadExecutionPlan.Read(payload);
        var history = ReadRecoveryHistory(payload);
        var generation = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(payload);
        // A catalogue that could not answer at all is a matrix-update failure, not a fast
        // download retry: it rechecks every six hours up to nine executions, then becomes
        // Unavailable. Completed-empty/quality answers never enter this path.
        if (FallbackFailureClassifier.IsMatrixLookupFailure(plan, history, snapshot, generation))
        {
            var matrixResult = await _retryScheduler.ScheduleMatrixLookupRetryAsync(
                item.QueueUuid, item.Engine ?? UnknownEngine, reason, cancellationToken);
            if (matrixResult != DownloadQueueRepository.MatrixLookupScheduleResult.NotEligible)
            {
                return;
            }
        }

        if (FallbackFailureClassifier.TryGetDeferredRetryUntil(
                plan, history, snapshot, generation, DateTimeOffset.UtcNow, out var deferredUntilUtc,
                string.Equals((payload["MultiQualityAtmosSecondary"] ?? payload["multiQualityAtmosSecondary"])?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
                (payload["ContentType"] ?? payload["contentType"])?.ToString(),
                (payload["QualityBucket"] ?? payload["qualityBucket"])?.ToString()))
        {
            await _retryScheduler.DeferRetryAsync(item.QueueUuid, reason, deferredUntilUtc, cancellationToken);
            return;
        }

        var exceptionDeferredUntilUtc = FallbackFailureClassifier.GetDeferredUntilUtc(exception);
        if (exceptionDeferredUntilUtc is { } until && until > DateTimeOffset.UtcNow)
        {
            await _retryScheduler.DeferRetryAsync(item.QueueUuid, reason, until, cancellationToken);
            return;
        }

        await _retryScheduler.ScheduleRetryAsync(
            item.QueueUuid,
            item.Engine ?? UnknownEngine,
            reason,
            FallbackFailureClassifier.GetPlanMinimumRetryDelay(exception, history, generation),
            cancellationToken);
    }

    private async Task MarkQueueItemAsFailedAndRetryAsync(DownloadQueueItem item, Exception exception)
    {
        var error = exception.Message;
        if (string.IsNullOrWhiteSpace(item.QueueUuid))
        {
            return;
        }

        await _queueRepository.UpdateStatusAsync(
            item.QueueUuid,
            FailedStatus,
            string.IsNullOrWhiteSpace(error) ? "Unhandled processor failure." : error,
            cancellationToken: CancellationToken.None);
        await ScheduleOrDeferRetryAsync(item, error, exception, CancellationToken.None);
    }

    public async Task ProcessQueueItemAsync(DownloadQueueItem nextItem, CancellationToken cancellationToken = default)
    {
        MarkQueueItemStarted(nextItem.QueueUuid);
        // Stage timing: how long the row waited from enqueue until the worker picked it up.
        DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Record(
            "queue_wait",
            (long)Math.Max(0, (DateTimeOffset.UtcNow - nextItem.CreatedAt).TotalMilliseconds));

        try
        {
            var effectiveItem = await NormalizeFallbackPayloadAsync(nextItem, cancellationToken);
            if (string.Equals(effectiveItem.Status, FailedStatus, StringComparison.OrdinalIgnoreCase))
            {
                var retryFailure = ResolveRetryFailure(effectiveItem);
                await ScheduleOrDeferRetryAsync(
                    effectiveItem,
                    effectiveItem.Error ?? "Track unavailable in enabled download sources.",
                    retryFailure,
                    cancellationToken);
                return;
            }
            if (string.Equals(effectiveItem.Status, UnavailableStatus, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using var scope = _serviceProvider.CreateScope();
            var engineName = NormalizeEngineName(effectiveItem.Engine);
            if (string.Equals(engineName, DeezSpoTagEngineAlias, StringComparison.OrdinalIgnoreCase))
            {
                engineName = DeezerEngine;
            }
            var processors = scope.ServiceProvider.GetServices<IQueueEngineProcessor>();
            var processor = processors.FirstOrDefault(p =>
                string.Equals(p.Engine, engineName, StringComparison.OrdinalIgnoreCase));

            if (processor == null)
            {
                _logger.LogWarning("Unsupported engine '{Engine}' for queue item {QueueUuid}", effectiveItem.Engine, effectiveItem.QueueUuid);
                await _queueRepository.UpdateStatusAsync(effectiveItem.QueueUuid, FailedStatus, "Unsupported engine", cancellationToken: cancellationToken);
                await _retryScheduler.ScheduleRetryAsync(effectiveItem.QueueUuid, effectiveItem.Engine ?? UnknownEngine, "unsupported engine", cancellationToken);
                return;
            }

            try
            {
                await processor.ProcessQueueItemAsync(effectiveItem, this, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Engine processing failed for {QueueUuid}", effectiveItem.QueueUuid);
                await _queueRepository.UpdateStatusAsync(effectiveItem.QueueUuid, FailedStatus, ex.Message, cancellationToken: cancellationToken);
                await ScheduleOrDeferRetryAsync(effectiveItem, ex.Message, ex, cancellationToken);
            }
        }
        finally
        {
            MarkQueueItemFinished(nextItem.QueueUuid);
        }
    }

    private void MarkQueueItemStarted(string queueUuid)
    {
        lock (_queueLock)
        {
            _activeQueueUuids.Add(queueUuid);
            CurrentJob = queueUuid;
        }
    }

    private void MarkQueueItemFinished(string queueUuid)
    {
        lock (_queueLock)
        {
            _activeQueueUuids.Remove(queueUuid);
            CurrentJob = _activeQueueUuids.FirstOrDefault();
        }
    }

    private async Task<DownloadQueueItem> NormalizeFallbackPayloadAsync(DownloadQueueItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return item;
        }

        JsonObject? payloadObj;
        try
        {
            payloadObj = JsonNode.Parse(item.PayloadJson) as JsonObject;
        }
        catch (JsonException)
        {
            return item;
        }

        if (payloadObj == null)
        {
            return item;
        }

        var resolutionStatus = QueuePreResolutionPayload.ReadStatus(payloadObj);
        var normalizedItem = item;

        if (string.Equals(resolutionStatus, QueuePreResolutionPayload.Resolved, StringComparison.OrdinalIgnoreCase)
            && QueuePreResolutionPayload.HasUsableResolvedIdentity(payloadObj, item.Engine)
            && (QueuePreResolutionPayload.ReadFallbackSeedMappedEngine(payloadObj) is null
                || _settingsService.LoadSettings().FallbackSearch))
        {
            return normalizedItem;
        }

        using var scope = _serviceProvider.CreateScope();
        var resolver = scope.ServiceProvider.GetService<IQueuedDownloadPayloadResolver>();
        if (resolver == null)
        {
            return normalizedItem;
        }

        var resolution = await resolver.ResolveAsync(normalizedItem, cancellationToken);
        await _queueRepository.UpdatePayloadAndEngineAsync(
            resolution.Item.QueueUuid,
            resolution.Item.Engine,
            resolution.Item.PayloadJson ?? normalizedItem.PayloadJson ?? string.Empty,
            cancellationToken);
        // The artwork is durable before the browser is asked to repaint this row. The same event and
        // the same cover reader are used for every other queue update, so no separate polling is needed.
        PublishQueueDisplayCover(resolution.Item);
        if (!string.IsNullOrWhiteSpace(resolution.Error))
        {
            var resolvedPayload = QueuePreResolutionPayload.ParseOrEmpty(resolution.Item.PayloadJson ?? string.Empty);
            var savedPlan = DownloadExecutionPlan.Read(resolvedPayload);
            var history = ReadRecoveryHistory(resolvedPayload);
            var terminalStatus = FallbackFailureClassifier.ResolveTerminalStatus(
                savedPlan, history, QueueSourceSettingsSnapshot.ReadFromPayload(resolvedPayload),
                QueueSourceSettingsSnapshot.ReadRetryGeneration(resolvedPayload),
                matrixLookupFailureCount: normalizedItem.MatrixLookupFailureCount,
                multiQualityAtmosSecondary: string.Equals((resolvedPayload["MultiQualityAtmosSecondary"] ?? resolvedPayload["multiQualityAtmosSecondary"])?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
                contentType: (resolvedPayload["ContentType"] ?? resolvedPayload["contentType"])?.ToString(),
                qualityBucket: (resolvedPayload["QualityBucket"] ?? resolvedPayload["qualityBucket"])?.ToString());
            await _queueRepository.UpdateStatusAsync(
                resolution.Item.QueueUuid,
                terminalStatus,
                resolution.Error,
                cancellationToken: cancellationToken);
            // Return the classified status, not the one the resolver stamped on the item. The
            // caller decides whether to schedule a retry by reading Status, so returning the
            // resolver's value here would pin transient failures terminal.
            return resolution.Item with { Status = terminalStatus, Error = resolution.Error };
        }

        if (normalizedItem.MatrixLookupFailureCount > 0)
        {
            await _queueRepository.ClearMatrixLookupFailuresAsync(
                resolution.Item.QueueUuid, cancellationToken);
        }

        return resolution.Item with { Status = "running" };
    }

    private void PublishQueueDisplayCover(DownloadQueueItem item)
    {
        var payload = QueuePayloadJsonParser.Parse(item.PayloadJson);
        var cover = QueuePayloadJsonParser.ReadCoverUrl(payload, "displayCoverUrl", "DisplayCoverUrl") ?? string.Empty;
        var invalidated = payload.TryGetValue("DisplayCoverInvalidated", out var flag)
                          && flag is bool value && value;
        if (string.IsNullOrWhiteSpace(cover) && !invalidated)
        {
            return;
        }

        Listener?.Send(UpdateQueueEvent, new
        {
            uuid = item.QueueUuid,
            displayCoverUrl = cover,
            displayCoverInvalidated = invalidated
        });
    }

    public Task<DownloadQueueItem?> GetQueueItemAsync(string uuid, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(uuid)
            ? Task.FromResult<DownloadQueueItem?>(null)
            : _queueRepository.GetByUuidAsync(uuid, cancellationToken);

    public async Task CancelDownloadAsync(string uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return;
        }

        await _cancelRetryGate.WaitAsync(CancellationToken.None);
        try
        {
            var queueItem = await _queueRepository.GetByUuidAsync(uuid, CancellationToken.None);
            _cancellationRegistry.MarkUserCanceled(uuid);
            // Persist the cancellation before anything else: once this write lands, no
            // later status update can resurrect the row, and a crash here still leaves
            // the cancellation durable.
            var updated = await _queueRepository.UpdateStatusAsync(uuid, CanceledStatus);
            if (!updated)
            {
                return;
            }

            await _retryScheduler.ClearAsync(uuid, CancellationToken.None);
            var activeCancellationRequested = _cancellationRegistry.Cancel(uuid);
            if (activeCancellationRequested)
            {
                await UpdateWatchlistTrackStatusAsync(queueItem?.PayloadJson ?? string.Empty, CanceledStatus, CancellationToken.None);
                Listener?.Send(UpdateQueueEvent, new { uuid, status = CanceledStatus });
                Listener?.Send("cancellingCurrentItem", uuid);
                DeezSpoTagSpeedTracker.Clear(uuid);
                return;
            }

            await UpdateWatchlistTrackStatusAsync(queueItem?.PayloadJson ?? string.Empty, CanceledStatus, CancellationToken.None);
            // The row still exists with status "canceled", so report a status change. Emitting
            // "removedFromQueue" here only hid the card in the UI while the entry stayed in the queue
            // and reappeared on the next hydration.
            Listener?.Send(UpdateQueueEvent, new { uuid, status = CanceledStatus });
            DeezSpoTagSpeedTracker.Clear(uuid);
        }
        finally
        {
            _cancelRetryGate.Release();
        }
    }

    public async Task PauseDownloadAsync(string uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return;
        }

        _cancellationRegistry.MarkUserPaused(uuid);
        await _retryScheduler.ClearAsync(uuid, CancellationToken.None);
        if (_cancellationRegistry.Cancel(uuid))
        {
            Listener?.Send("cancellingCurrentItem", uuid);
        }

        await _queueRepository.UpdateStatusAsync(uuid, PausedStatus);
        Listener?.Send(UpdateQueueEvent, new { uuid, status = PausedStatus });
        DeezSpoTagSpeedTracker.Clear(uuid);
    }

    /// <summary>
    /// Verification-authorized recovery. The verified epoch is consumed by the same guarded
    /// queue transition that applies the prepared payload and bounded budget, so a crash cannot
    /// leave a released job with an unconsumed verification. The cancellation token stays last
    /// to preserve the repository/app mutation API contract.
    /// </summary>
    public Task<bool> RetryDownloadAsync(
        string uuid,
        DateTimeOffset verificationEpochUtc,
        bool verificationRecovery = true,
        QueueRequeueOrigin? origin = null,
        CancellationToken cancellationToken = default)
        => RetryVerifiedDownloadAsync(uuid, verificationEpochUtc, Array.Empty<string>(), verificationRecovery, origin, cancellationToken);

    /// <summary>
    /// Carries the exact verified-provider context from eligibility validation into acceptance,
    /// so a row changed to require a different provider cannot be released by this verification.
    /// </summary>
    public Task<bool> RetryDownloadAsync(
        string uuid,
        DateTimeOffset verificationEpochUtc,
        IReadOnlyCollection<string> verifiedProviders,
        bool verificationRecovery = true,
        QueueRequeueOrigin? origin = null,
        CancellationToken cancellationToken = default)
        => RetryVerifiedDownloadAsync(uuid, verificationEpochUtc, verifiedProviders, verificationRecovery, origin, cancellationToken);

    private async Task<bool> RetryVerifiedDownloadAsync(
        string uuid,
        DateTimeOffset verificationEpochUtc,
        IReadOnlyCollection<string> verifiedProviders,
        bool verificationRecovery,
        QueueRequeueOrigin? origin,
        CancellationToken cancellationToken)
    {
        if (!verificationRecovery || string.IsNullOrWhiteSpace(uuid)
            || verifiedProviders is null || verifiedProviders.Count == 0)
        {
            return false;
        }

        var committed = false;
        var committedPayload = string.Empty;
        var committedEngine = string.Empty;
        var committedQuality = string.Empty;
        await _cancelRetryGate.WaitAsync(cancellationToken);
        try
        {
            var queueItem = await _queueRepository.GetByUuidAsync(uuid, cancellationToken);
            if (queueItem is null
                || _cancellationRegistry.WasUserCanceled(uuid)
                || !string.Equals(queueItem.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Revalidate on the same snapshot the guarded mutation will use. The verification
            // service may have checked an earlier read; an intervening payload change must not
            // authorize a release merely because the uuid was selected.

            var safeUuid = DeezSpoTag.Core.Security.LogSanitizer.OneLine(uuid);
            if (string.IsNullOrWhiteSpace(queueItem.PayloadJson)) return false;
            JsonObject payloadObj;
            try
            {
                payloadObj = JsonNode.Parse(queueItem.PayloadJson) as JsonObject
                    ?? throw new JsonException("Queue payload root is not an object.");
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Verification retry blocked for {QueueUuid}: invalid payload.", safeUuid);
                return false;
            }

            var preserveAcquiredAudio = HasRecoverableAcquiredAudio(payloadObj);
            var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
                payloadObj, _settingsService.LoadSettings(), preserveAcquiredAudio, out var refreshed);
            if (plan.Count == 0)
            {
                if (refreshed
                    && !await _queueRepository.TryUpdateBlockedRetryPayloadAsync(
                        queueItem, payloadObj.ToJsonString(), cancellationToken))
                {
                    _logger.LogInformation(
                        "Verification retry block not persisted for {QueueUuid}: row changed concurrently.",
                        safeUuid);
                }
                return false;
            }
            if (!preserveAcquiredAudio)
            {
                payloadObj["AutoIndex"] = 0;
                payloadObj["autoIndex"] = 0;
                payloadObj["FallbackHistory"] = new JsonArray();
                payloadObj["fallbackHistory"] = new JsonArray();
            }
            ResetPayloadRetryState(payloadObj, preserveAcquiredAudio);

            var retryStepIndex = preserveAcquiredAudio
                ? Math.Clamp(ReadJsonInt(payloadObj, "AutoIndex", "autoIndex"), 0, plan.Count - 1)
                : 0;
            var firstStepEngine = plan[retryStepIndex].Engine;
            var firstStepQuality = plan[retryStepIndex].Quality ?? string.Empty;
            var updatedPayload = payloadObj.ToJsonString();
            var maxRetries = Math.Max(0, _settingsService.LoadSettings().MaxRetries);

            var accepted = await _queueRepository.TryRequeueVerifiedRetryAsync(
                queueItem,
                updatedPayload,
                string.IsNullOrWhiteSpace(firstStepEngine) ? null : firstStepEngine,
                maxRetries,
                verificationEpochUtc,
                cancellationToken);
            if (!accepted)
            {
                _logger.LogInformation(
                    "Verification retry rejected for {QueueUuid}: guarded transition did not accept it.",
                    safeUuid);
                return false;
            }

            // A cancellation that landed while this retry was being prepared wins.
            if (_cancellationRegistry.WasUserCanceled(uuid))
            {
                await _queueRepository.UpdateStatusAsync(uuid, CanceledStatus, cancellationToken: cancellationToken);
                DeezSpoTagSpeedTracker.Clear(uuid);
                return false;
            }

            committed = true;
            committedPayload = updatedPayload;
            committedEngine = firstStepEngine;
            committedQuality = firstStepQuality;
        }
        finally
        {
            _cancelRetryGate.Release();
        }

        return committed
            ? await CompleteCommittedRetryAsync(uuid, committedPayload, committedEngine, committedQuality)
            : false;
    }

    public async Task<bool> RetryDownloadAsync(
        string uuid,
        bool verificationRecovery = false,
        QueueRequeueOrigin? origin = null,
        CancellationToken cancellationToken = default)
    {
        // Verification recovery is authorized only by the epoch-aware overload above. This
        // legacy path must never lower a historical counter or release a verification retry
        // without consuming a verified epoch.
        if (string.IsNullOrWhiteSpace(uuid) || verificationRecovery)
        {
            return false;
        }

        var requeueOrigin = origin ?? QueueRequeueOrigin.Manual;
        var committed = false;
        var committedPayload = string.Empty;
        var committedEngine = string.Empty;
        var committedQuality = string.Empty;

        // Serialized with CancelDownloadAsync: a cancellation cannot interleave with the
        // accepted requeue transition and its registry update.
        await _cancelRetryGate.WaitAsync(cancellationToken);
        try
        {
            var queueItem = await _queueRepository.GetByUuidAsync(uuid, cancellationToken);
            if (queueItem == null || (verificationRecovery && !string.Equals(queueItem.Status, "failed", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            string firstStepEngine;
            var firstStepQuality = string.Empty;
            var updatedPayloadForWatchlist = string.Empty;
            var safeUuid = DeezSpoTag.Core.Security.LogSanitizer.OneLine(uuid);

            if (string.IsNullOrWhiteSpace(queueItem.PayloadJson))
            {
                _logger.LogWarning("Manual retry blocked for {QueueUuid}: queue payload is missing.", safeUuid);
                return false;
            }

            JsonObject payloadObj;
            try
            {
                payloadObj = JsonNode.Parse(queueItem.PayloadJson) as JsonObject
                    ?? throw new JsonException("Queue payload root is not an object.");
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Manual retry blocked for {QueueUuid}: queue payload is invalid.", safeUuid);
                return false;
            }

            var preserveAcquiredAudio = HasRecoverableAcquiredAudio(payloadObj);
            var plan = DownloadExecutionPlan.RefreshPersistedRetryPlan(
                payloadObj, _settingsService.LoadSettings(), preserveAcquiredAudio, out var refreshed);
            if (plan.Count == 0)
            {
                if (refreshed
                    && !await _queueRepository.TryUpdateBlockedRetryPayloadAsync(
                        queueItem, payloadObj.ToJsonString(), cancellationToken))
                {
                    _logger.LogInformation(
                        "Manual retry block not persisted for {QueueUuid}: row changed concurrently.",
                        safeUuid);
                }
                _logger.LogWarning("Manual retry blocked for {QueueUuid}: execution plan is missing.", safeUuid);
                return false;
            }

            if (!preserveAcquiredAudio)
            {
                payloadObj["AutoIndex"] = 0;
                payloadObj["autoIndex"] = 0;
                payloadObj["FallbackHistory"] = new JsonArray();
                payloadObj["fallbackHistory"] = new JsonArray();
            }
            ResetPayloadRetryState(payloadObj, preserveAcquiredAudio);

            var retryStepIndex = preserveAcquiredAudio
                ? Math.Clamp(ReadJsonInt(payloadObj, "AutoIndex", "autoIndex"), 0, plan.Count - 1)
                : 0;
            firstStepEngine = plan[retryStepIndex].Engine;
            firstStepQuality = plan[retryStepIndex].Quality ?? string.Empty;

            updatedPayloadForWatchlist = payloadObj.ToJsonString();
            // Cleanup happens while the row is still terminal: the artifact-clear statement
            // refuses to touch a cancelled row, so a rejected requeue leaves them intact. The
            // stale retry schedule is cleared here too, BEFORE the requeue publishes the queued
            // state: a processor woken by that signal may fail and schedule a fresh retry, and
            // a cleanup running afterwards would erase it and strand the row without a due time.
            await _queueRepository.ClearRetryArtifactsAsync(uuid, cancellationToken);
            await _retryScheduler.ClearAsync(uuid, cancellationToken);

            // Accept the transition before mutating anything: a rejected requeue (for
            // example Monitoring against a cancelled row) must leave the row untouched,
            // keeping its payload, engine, artifacts and cancellation mark intact. The
            // prepared payload and engine are applied by the requeue's own UPDATE, so the
            // queued state that wakes the processor is never visible with stale data.
            var requeued = await _queueRepository.RequeueAsync(
                uuid,
                requeueOrigin,
                updatedPayloadForWatchlist,
                string.IsNullOrWhiteSpace(firstStepEngine) ? null : firstStepEngine,
                cancellationToken);
            if (!requeued)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Retry blocked for {QueueUuid}: requeue rejected (origin={Origin}).",
                        safeUuid,
                        requeueOrigin);
                }
                return false;
            }

            _cancellationRegistry.ClearUserCanceled(uuid);

            // A cancellation that landed while this retry was being prepared wins.
            if (_cancellationRegistry.WasUserCanceled(uuid))
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Retry reverted to cancelled for {QueueUuid}: a newer user cancellation landed.",
                        safeUuid);
                }
                await _queueRepository.UpdateStatusAsync(uuid, CanceledStatus, cancellationToken: cancellationToken);
                DeezSpoTagSpeedTracker.Clear(uuid);
                return false;
            }

            committed = true;
            committedPayload = updatedPayloadForWatchlist;
            committedEngine = firstStepEngine;
            committedQuality = firstStepQuality;
        }
        finally
        {
            _cancelRetryGate.Release();
        }

        return committed
            ? await CompleteCommittedRetryAsync(uuid, committedPayload, committedEngine, committedQuality)
            : false;
    }

    private async Task<bool> CompleteCommittedRetryAsync(
        string uuid, string updatedPayload, string firstStepEngine, string firstStepQuality)
    {
        // The retry/cancel gate has already been released: watchlist housekeeping must not
        // block other retries, and a failure here cannot turn the durable requeue into a
        // rejected retry.
        if (_cancellationRegistry.WasUserCanceled(uuid))
        {
            DeezSpoTagSpeedTracker.Clear(uuid);
            return false;
        }

        // Capture the watchlist row version AT ADMISSION, bounded so a stalled
        // library read cannot delay the wake: the delayed housekeeping update
        // later applies only if the row is still at exactly this version, so a
        // newer failure/cancel/completion committed after admission wins
        // atomically, while a legitimate retry from "failed" (the captured
        // version itself) proceeds.
        (string? Status, string? UpdatedAtUtc, long Version)? expectedVersion = null;
        if (TryReadWatchlistIds(updatedPayload, out var watchSource, out var watchPlaylistId, out var watchTrackId, out _))
        {
            var versionRepository = _serviceProvider.GetService<LibraryRepository>();
            if (versionRepository is not null && versionRepository.IsConfigured)
            {
                var readTask = Task.Run(async () => await versionRepository.GetPlaylistWatchTrackVersionAsync(
                    watchSource, watchPlaylistId, watchTrackId, CancellationToken.None));
                var completed = await Task.WhenAny(readTask, Task.Delay(250)).ConfigureAwait(false);
                if (completed == readTask && readTask.Status == TaskStatus.RanToCompletion)
                {
                    expectedVersion = readTask.Result;
                }
            }
        }

        // Durable housekeeping continues off the admission path on the bounded
        // post-download scheduler (tracked, failure-logged, owned shutdown), so
        // neither a synchronously stalled watchlist database nor caller
        // cancellation can delay the processor wake below. There is no detached
        // fallback: if the scheduler is unavailable or saturated the drop is
        // logged observably and the queued row remains accepted.
        var safeUuid = DeezSpoTag.Core.Security.LogSanitizer.OneLine(uuid);
        Func<IServiceProvider, CancellationToken, Task> housekeeping = async (_, _) =>
        {
            if (_cancellationRegistry.WasUserCanceled(uuid)) return;
            // A newer terminal queue outcome committed after admission wins over
            // this delayed "queued" watchlist update; a legitimate retry (queue
            // row queued/in-flight again) proceeds even from a failed watchlist
            // state.
            var current = await _queueRepository.GetByUuidAsync(uuid, CancellationToken.None);
            var currentStatus = current?.Status?.Trim().ToLowerInvariant();
            if (currentStatus is null or "canceled" or "cancelled" or "failed" or "completed" or "complete") return;
            await UpdateWatchlistTrackStatusAsync(updatedPayload, "queued", CancellationToken.None, expectedVersion);
        };
        var scheduler = _serviceProvider.GetService<IPostDownloadTaskScheduler>();
        if (scheduler is null || !scheduler.TryEnqueue(uuid, firstStepEngine, housekeeping))
        {
            _logger.LogWarning(
                "Committed retry {QueueUuid} watchlist housekeeping was not scheduled (post-download scheduler unavailable or full); the queued row remains accepted.",
                safeUuid);
        }

        if (_cancellationRegistry.WasUserCanceled(uuid))
        {
            DeezSpoTagSpeedTracker.Clear(uuid);
            return false;
        }

        DeezSpoTagSpeedTracker.Clear(uuid);
        // Wake first: admission must not wait for notification delivery. The
        // production listener executes its progress persistence synchronously on
        // the caller thread before returning, so the completion event is
        // scheduled on the bounded scheduler after the wake instead of gating it.
        RequestQueueProcessor();
        var listener = Listener;
        if (listener is not null)
        {
            Func<IServiceProvider, CancellationToken, Task> sendCompletion = async (_, sendToken) =>
            {
                try
                {
                    var admitted = await _queueRepository.GetByUuidAsync(uuid, sendToken);
                    listener.Send(UpdateQueueEvent, new
                    {
                        uuid,
                        status = "inQueue",
                        progress = 0,
                        progressGeneration = admitted?.ProgressGeneration,
                        downloaded = 0,
                        failed = 0,
                        error = default(string),
                        engine = firstStepEngine,
                        quality = firstStepQuality
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Retry completion notification failed for {QueueUuid}.", safeUuid);
                }
            };
            if (scheduler is null || !scheduler.TryEnqueue(uuid, firstStepEngine, sendCompletion))
            {
                _logger.LogDebug(
                    "Retry completion notification for {QueueUuid} was not scheduled (post-download scheduler unavailable or full).",
                    safeUuid);
            }
        }

        return true;
    }

    private static void ResetPayloadRetryState(JsonObject payloadObj, bool preserveAcquiredAudio)
    {
        payloadObj["Progress"] = 0;
        payloadObj["progress"] = 0;
        payloadObj["Downloaded"] = 0;
        payloadObj["downloaded"] = 0;
        payloadObj["Failed"] = 0;
        payloadObj["failed"] = 0;
        payloadObj["ErrorMessage"] = string.Empty;
        payloadObj["errorMessage"] = string.Empty;
        payloadObj["error"] = string.Empty;
        // The previous failure's resolution record must not survive a retry: a stale
        // ResolutionError would be preferred over a fresh failure's message, and a stale
        // ResolutionStatus misrepresents a re-queued row.
        payloadObj["ResolutionStatus"] = string.Empty;
        payloadObj.Remove("resolutionStatus");
        payloadObj["ResolutionError"] = string.Empty;
        payloadObj.Remove("resolutionError");
        payloadObj["ResolvedAtUtc"] = null;
        payloadObj.Remove("resolvedAtUtc");
        if (!preserveAcquiredAudio)
        {
            payloadObj["Files"] = new JsonArray();
            payloadObj["files"] = new JsonArray();
            payloadObj["finalDestinations"] = new JsonObject();
            payloadObj["FilePath"] = string.Empty;
            payloadObj["filePath"] = string.Empty;
        }

        payloadObj["PrefetchArtworkStatus"] = string.Empty;
        payloadObj.Remove("prefetchArtworkStatus");
    }

    internal static bool HasRecoverableAcquiredAudio(JsonObject payload)
    {
        var acquired = payload["AudioAcquired"]?.GetValue<bool?>()
            ?? payload["audioAcquired"]?.GetValue<bool?>()
            ?? false;
        var path = payload["AcquiredAudioPath"]?.GetValue<string>()
            ?? payload["acquiredAudioPath"]?.GetValue<string>()
            ?? string.Empty;
        if (!acquired || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var file = new FileInfo(DownloadPathResolver.ResolveIoPath(path));
            return file.Exists && file.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static int ReadJsonInt(JsonObject payload, string primary, string alternate)
        => payload[primary]?.GetValue<int?>()
            ?? payload[alternate]?.GetValue<int?>()
            ?? 0;

    private async Task UpdateWatchlistTrackStatusAsync(
        string payloadJson,
        string status,
        CancellationToken cancellationToken,
        (string? Status, string? UpdatedAtUtc, long Version)? expectedVersion = null)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return;
        }

        if (!TryReadWatchlistIds(payloadJson, out var source, out var playlistId, out var trackId, out _))
        {
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        var libraryRepository = scope.ServiceProvider.GetService<LibraryRepository>();
        if (libraryRepository == null || !libraryRepository.IsConfigured)
        {
            return;
        }

        var watchlistStatus = string.Equals(status, CompletedStatus, StringComparison.OrdinalIgnoreCase)
            ? DownloadedStatus
            : status;

        // A delayed "queued" housekeeping update must never overwrite a newer
        // watchlist state committed after the retry was admitted. With an
        // admission-time expected version the compare-and-set is atomic; without
        // one (capture timed out) the conservative terminal guard applies.
        if (string.Equals(watchlistStatus, "queued", StringComparison.OrdinalIgnoreCase))
        {
            if (expectedVersion is { } expected)
            {
                await libraryRepository.UpdatePlaylistWatchTrackStatusIfUnchangedAsync(
                    source,
                    playlistId,
                    trackId,
                    watchlistStatus,
                    expected.Status,
                    expected.UpdatedAtUtc,
                    expected.Version,
                    cancellationToken);
            }
            else
            {
                await libraryRepository.UpdatePlaylistWatchTrackStatusUnlessTerminalAsync(
                    source,
                    playlistId,
                    trackId,
                    watchlistStatus,
                    cancellationToken);
            }
        }
        else
        {
            await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                source,
                playlistId,
                trackId,
                watchlistStatus,
                cancellationToken);
        }

        var queueUuid = ResolveQueueUuid(payloadJson);
        if (string.Equals(status, CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            var notification = new SharedWatchDownloadNotification(
                libraryRepository,
                queueUuid,
                source,
                playlistId,
                trackId);
            await MarkSharedWatchDownloadClaimsDownloadedAsync(
                notification,
                cancellationToken);
            return;
        }

        if (IsFailedOrCanceledWatchStatus(status))
        {
            await UpdateSharedWatchDownloadClaimsStatusAsync(
                libraryRepository,
                queueUuid,
                source,
                playlistId,
                trackId,
                status,
                cancellationToken);
            await libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                queueUuid,
                source,
                playlistId,
                trackId,
                status,
                cancellationToken);
        }
    }

    private static async Task MarkSharedWatchDownloadClaimsDownloadedAsync(
        SharedWatchDownloadNotification notification,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(notification.QueueUuid))
        {
            return;
        }

        var claims = await notification.LibraryRepository.GetPlaylistWatchDownloadClaimsAsync(
            notification.QueueUuid,
            status: PendingStatus,
            cancellationToken);
        foreach (var claim in claims)
        {
            if (string.Equals(notification.Source, claim.Source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(notification.PlaylistId, claim.SourceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(notification.TrackId, claim.TrackSourceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await notification.LibraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                DownloadedStatus,
                cancellationToken);
        }
    }

    private static async Task UpdateSharedWatchDownloadClaimsStatusAsync(
        LibraryRepository libraryRepository,
        string queueUuid,
        string source,
        string playlistId,
        string trackId,
        string status,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        var claims = await libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
            queueUuid,
            status: PendingStatus,
            cancellationToken);
        foreach (var claim in claims)
        {
            if (string.Equals(source, claim.Source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(playlistId, claim.SourceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(trackId, claim.TrackSourceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                status,
                cancellationToken);
        }
    }

    private static bool IsFailedOrCanceledWatchStatus(string status)
    {
        return string.Equals(status, FailedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, CanceledStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveQueueUuid(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (TryGetString(document.RootElement, "uuid", out var uuid)
                || TryGetString(document.RootElement, "id", out uuid)
                || TryGetString(document.RootElement, "Id", out uuid))
            {
                return uuid.Trim();
            }
        }
        catch (JsonException)
        {
            return string.Empty;
        }

        return string.Empty;
    }

    private sealed record SharedWatchDownloadNotification(
        LibraryRepository LibraryRepository,
        string QueueUuid,
        string Source,
        string PlaylistId,
        string TrackId);

    private static bool TryReadWatchlistIds(
        string payloadJson,
        out string source,
        out string playlistId,
        out string trackId,
        out long? destinationFolderId)
    {
        source = "";
        playlistId = "";
        trackId = "";
        destinationFolderId = null;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            destinationFolderId = TryReadDestinationFolderId(document.RootElement);
            if (TryReadWatchlistFromSourceIds(document.RootElement, out source, out playlistId, out trackId))
            {
                return true;
            }

            if (TryReadWatchlistFromPayload(document.RootElement, out source, out playlistId, out trackId))
            {
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static long? TryReadDestinationFolderId(JsonElement root)
    {
        if (TryGetInt64(root, "destinationFolderId", out var destinationFolderId)
            || TryGetInt64(root, "DestinationFolderId", out destinationFolderId)
            || TryGetInt64(root, "destination_folder_id", out destinationFolderId))
        {
            return destinationFolderId;
        }

        return null;
    }

    private static bool TryGetInt64(JsonElement element, string propertyName, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value))
        {
            return true;
        }

        return property.ValueKind == JsonValueKind.String
               && long.TryParse(property.GetString(), out value);
    }

    private static bool TryReadWatchlistFromSourceIds(JsonElement root, out string source, out string playlistId, out string trackId)
    {
        source = "";
        playlistId = "";
        trackId = "";

        if (!TryGetSourceIdsElement(root, out var sourceIds))
        {
            return false;
        }

        if (!TryGetString(sourceIds, "watchlist_source", out source)
            || !TryGetString(sourceIds, "watchlist_playlist", out playlistId)
            || !TryGetString(sourceIds, "watchlist_track", out trackId))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(source)
               && !string.IsNullOrWhiteSpace(playlistId)
               && !string.IsNullOrWhiteSpace(trackId);
    }

    private static bool TryReadWatchlistFromPayload(JsonElement root, out string source, out string playlistId, out string trackId)
    {
        source = "";
        playlistId = "";
        trackId = "";

        if (!TryGetString(root, "watchlistSource", out source)
            && !TryGetString(root, "watchlist_source", out source)
            && !TryGetString(root, "WatchlistSource", out source))
        {
            return false;
        }

        if (!TryGetString(root, "watchlistPlaylistId", out playlistId)
            && !TryGetString(root, "watchlist_playlist", out playlistId)
            && !TryGetString(root, "WatchlistPlaylistId", out playlistId))
        {
            return false;
        }

        if (!TryGetString(root, "watchlistTrackId", out trackId)
            && !TryGetString(root, "watchlist_track", out trackId)
            && !TryGetString(root, "WatchlistTrackId", out trackId))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(source)
               && !string.IsNullOrWhiteSpace(playlistId)
               && !string.IsNullOrWhiteSpace(trackId);
    }

    bool DeezSpoTag.Services.Download.Deezer.IDeezerQueueContext.IsUserPaused(string uuid) => IsUserPaused(uuid);

    Task DeezSpoTag.Services.Download.Deezer.IDeezerQueueContext.UpdateWatchlistTrackStatusAsync(
        string payloadJson,
        string status,
        CancellationToken cancellationToken) =>
        UpdateWatchlistTrackStatusAsync(payloadJson, status, cancellationToken);

    private static bool TryGetSourceIdsElement(JsonElement root, out JsonElement sourceIds)
    {
        if (root.TryGetProperty("source_ids", out sourceIds))
        {
            return sourceIds.ValueKind == JsonValueKind.Object;
        }

        if (root.TryGetProperty("sourceIds", out sourceIds))
        {
            return sourceIds.ValueKind == JsonValueKind.Object;
        }

        sourceIds = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = "";
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? "";
            return true;
        }

        return false;
    }

    public async Task PauseQueueAsync()
    {
        List<string> activeQueueUuids;
        lock (_queueLock)
        {
            _stopRequested = true;
            _startRequested = false;
            activeQueueUuids = _activeQueueUuids.ToList();
            foreach (var activeUuid in activeQueueUuids)
            {
                _pausedByUserUuids.Add(activeUuid);
            }
        }

        foreach (var activeQueueUuid in activeQueueUuids)
        {
            _cancellationRegistry.MarkUserPaused(activeQueueUuid);
            if (_cancellationRegistry.Cancel(activeQueueUuid))
            {
                Listener?.Send("cancellingCurrentItem", activeQueueUuid);
            }

            await _queueRepository.UpdateStatusAsync(activeQueueUuid, PausedStatus);
            Listener?.Send(UpdateQueueEvent, new { uuid = activeQueueUuid, status = PausedStatus });
            DeezSpoTagSpeedTracker.Clear(activeQueueUuid);
        }

        lock (_queueLock)
        {
            CurrentJob = _activeQueueUuids.FirstOrDefault();
        }
    }

    /// <summary>
    /// Admits queued work without waiting for the processor to start or drain. The hosted
    /// recovery loop owns the long-running StartQueueAsync call; a pulse guarantees it does
    /// not wait for the next polling interval when a retry just published a queued row.
    /// </summary>
    private void RequestQueueProcessor()
    {
        lock (_queueLock)
        {
            _stopRequested = false;
            _startRequested = true;
        }
        _wakeSignal?.Pulse();
    }

    public async Task EnsureQueueProcessorRunningAsync()
    {
        lock (_queueLock)
        {
            _stopRequested = false;
            _startRequested = true;
        }
        await StartQueueAsync();
    }

    /// <summary>
    /// Starts the queue processor (or records the start request) WITHOUT awaiting
    /// processing. HTTP resume endpoints use this: EnsureQueueProcessorRunningAsync
    /// awaits the workers' whole lifetime, which would hold the resume response
    /// open until the resumed downloads drain.
    /// </summary>
    public void EnsureQueueProcessorRunningInBackground()
    {
        _ = StartQueueInBackgroundAsync();
    }

    private async Task StartQueueInBackgroundAsync()
    {
        try
        {
            await StartQueueAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Queue processing failed.");
        }
    }

    /// <summary>
    /// Global resume used by the Activities toolbar: durably requeues paused and canceled
    /// rows, clears their user-cancellation marks (otherwise registration would pre-cancel
    /// the revived work), then starts the processor without awaiting its lifetime.
    /// </summary>
    public async Task ResumePausedAndCanceledAsync()
    {
        var resumed = await _queueRepository.ResumePausedAndCanceledAsync(CancellationToken.None);
        foreach (var queueUuid in resumed)
        {
            _cancellationRegistry.ClearUserCanceled(queueUuid);
        }

        EnsureQueueProcessorRunningInBackground();
    }

    public Task<int> GetQueuedCountAsync()
    {
        return _queueRepository.GetQueuedCountAsync();
    }

    private bool IsUserPaused(string uuid)
    {
        lock (_queueLock)
        {
            if (!_pausedByUserUuids.Contains(uuid))
            {
                return false;
            }

            _pausedByUserUuids.Remove(uuid);
            return true;
        }
    }

    private static string NormalizeEngineName(string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine))
        {
            return DeezerEngine;
        }

        var normalized = engine.Trim().ToLowerInvariant();
        return normalized == DeezSpoTagEngineAlias ? DeezerEngine : normalized;
    }

}
