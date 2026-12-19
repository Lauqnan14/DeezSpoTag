using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.IO;
using DeezerClient = DeezSpoTag.Integrations.Deezer.DeezerClient;

namespace DeezSpoTag.Services.Download.Qobuz;

public sealed class QobuzEngineProcessor : IQueueEngineProcessor
{
    private const string EngineName = "qobuz";
    private const string FailedStatus = "failed";
    private const string UnavailableStatus = "unavailable";
    private const string CompletedStatus = "completed";
    private const string InvalidPayloadMessage = "Invalid payload";
    private static readonly TimeSpan PrefetchCancelDrainTimeout = TimeSpan.FromSeconds(15);
    private const string UpdateQueueEvent = "updateQueue";
    private const string TrackType = "track";
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DownloadCancellationRegistry _cancellationRegistry;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IDeezSpoTagListener _deezspotagListener;
    private readonly DownloadRetryScheduler _retryScheduler;
    private readonly IQobuzDownloadService _qobuzDownloader;
    private readonly IServiceProvider _serviceProvider;
    private readonly EngineFallbackCoordinator _fallbackCoordinator;
    private readonly IActivityLogWriter _activityLog;
    private readonly Utils.LyricsService _lyricsService;
    private readonly IPostDownloadTaskScheduler _postDownloadTaskScheduler;
    private readonly IFolderConversionSettingsOverlay _folderConversionSettingsOverlay;
    private readonly IDownloadTagSettingsResolver _tagSettingsResolver;
    private readonly ILogger<QobuzEngineProcessor> _logger;

    public QobuzEngineProcessor(
        IServiceProvider serviceProvider,
        IQobuzDownloadService qobuzDownloader,
        ILogger<QobuzEngineProcessor> logger)
    {
        _queueRepository = serviceProvider.GetRequiredService<DownloadQueueRepository>();
        _cancellationRegistry = serviceProvider.GetRequiredService<DownloadCancellationRegistry>();
        _settingsService = serviceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        _deezspotagListener = serviceProvider.GetRequiredService<IDeezSpoTagListener>();
        _retryScheduler = serviceProvider.GetRequiredService<DownloadRetryScheduler>();
        _qobuzDownloader = qobuzDownloader;
        _serviceProvider = serviceProvider;
        _fallbackCoordinator = serviceProvider.GetRequiredService<EngineFallbackCoordinator>();
        _activityLog = serviceProvider.GetRequiredService<IActivityLogWriter>();
        _lyricsService = serviceProvider.GetRequiredService<Utils.LyricsService>();
        _postDownloadTaskScheduler = serviceProvider.GetRequiredService<IPostDownloadTaskScheduler>();
        _folderConversionSettingsOverlay = serviceProvider.GetRequiredService<IFolderConversionSettingsOverlay>();
        _tagSettingsResolver = serviceProvider.GetRequiredService<IDownloadTagSettingsResolver>();
        _logger = logger;
    }

    public string Engine => EngineName;

    Task IQueueEngineProcessor.ProcessQueueItemAsync(
        DownloadQueueItem item,
        DeezSpoTag.Services.Download.Deezer.IDeezerQueueContext context,
        CancellationToken cancellationToken) =>
        ProcessQueueItemAsync(item, cancellationToken);

    public async Task ProcessQueueItemAsync(DownloadQueueItem next, CancellationToken stoppingToken)
    {
        var settings = _settingsService.LoadSettings();
        QobuzQueueItem? payload = null;

        using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _cancellationRegistry.Register(next.QueueUuid, itemCts);
        var itemToken = itemCts.Token;

        try
        {
            payload = await DeserializeAndStartAsync(next, settings, itemToken);
            if (payload == null)
            {
                return;
            }

            await ExecuteDownloadPipelineAsync(next, payload, settings, itemToken);
        }
        catch (OperationCanceledException ex) when (itemToken.IsCancellationRequested)
        {
            if (_cancellationRegistry.WasTimedOut(next.QueueUuid))
            {
                var timeoutException = new TimeoutException(
                    DownloadQueueRecoveryPolicy.BuildStallTimeoutMessage(EngineName),
                    ex);
                await HandleFailureAsync(next, payload, timeoutException, stoppingToken);
                return;
            }

            await HandleCancellationAsync(next.QueueUuid, payload, CancellationToken.None);
        }
        catch (OperationCanceledException ex) when (!itemToken.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            var timeoutException = new TimeoutException(
                $"{EngineName} operation timed out or was canceled by an external provider.",
                ex);
            await HandleFailureAsync(next, payload, timeoutException, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await HandleFailureAsync(next, payload, ex, stoppingToken);
        }
        finally
        {
            _cancellationRegistry.Remove(next.QueueUuid);
        }
    }

    private async Task ExecuteDownloadPipelineAsync(
        DownloadQueueItem next,
        QobuzQueueItem payload,
        DeezSpoTagSettings settings,
        CancellationToken itemToken)
    {
        if (DownloadLifecycleCheckpoint.TryResume(payload, out var acquiredPath))
        {
            await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, next.QueueUuid, payload, itemToken);
            var resumedContext = await BuildTrackContextAsync(payload, settings, itemToken);
            await QueuePrefetchAsync(next.QueueUuid, resumedContext, payload, settings);
            if (!await TryFinalizeAcquiredAudioAsync(next.QueueUuid, resumedContext, payload, acquiredPath, settings, itemToken))
            {
                return;
            }

            await CompleteDownloadAsync(next.QueueUuid, payload, acquiredPath, itemToken);
            return;
        }

        var explicitQobuzTrackId = ExtractQobuzTrackId(payload.SourceUrl) ?? ExtractQobuzTrackId(payload.Url);
        if (explicitQobuzTrackId.HasValue && string.IsNullOrWhiteSpace(payload.QobuzId))
        {
            payload.QobuzId = explicitQobuzTrackId.Value.ToString();
        }

        var resolvedIsrc = IsrcValidator.IsValid(payload.Isrc) ? payload.Isrc : null;
        var idStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        QobuzTrackResolution? resolvedTrack;
        try
        {
            resolvedTrack = await ResolveAndPersistPreferredTrackAsync(next.QueueUuid, payload, resolvedIsrc, itemToken);
        }
        catch
        {
            _logger.LogWarning("Qobuz acquisition id-handoff failed elapsedMs={ElapsedMs}",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(idStarted).TotalMilliseconds);
            throw;
        }
        if (resolvedTrack == null)
        {
            _logger.LogWarning("Qobuz acquisition id-handoff unresolved elapsedMs={ElapsedMs}",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(idStarted).TotalMilliseconds);
            payload.ResolutionError = "identity_unresolved: Qobuz downloader requires a centrally approved Qobuz track ID.";
            await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, next.QueueUuid, payload, cancellationToken: itemToken);
            throw new InvalidOperationException(payload.ResolutionError);
        }
        _logger.LogInformation("Qobuz acquisition id-handoff elapsedMs={ElapsedMs}",
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(idStarted).TotalMilliseconds);

        var context = await BuildTrackContextAsync(payload, settings, itemToken);
        var request = BuildRequest(payload, settings, context);
        payload.QobuzRequestedQuality = request.Quality;
        var qualityStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        QobuzQualityResolution? resolvedQuality;
        try
        {
            resolvedQuality = await _qobuzDownloader.ResolveQualityAsync(
                resolvedTrack.Track.Id, request.Quality, itemToken);
        }
        catch
        {
            _logger.LogWarning("Qobuz acquisition quality-resolution failed elapsedMs={ElapsedMs}",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(qualityStarted).TotalMilliseconds);
            throw;
        }
        _logger.LogInformation("Qobuz acquisition quality-resolution elapsedMs={ElapsedMs}",
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(qualityStarted).TotalMilliseconds);
        var qualityDecision = await ApplyResolvedQualityDecisionAsync(
            next.QueueUuid,
            payload,
            request,
            resolvedQuality,
            itemToken);
        if (qualityDecision.SkipCurrentPlanStep)
        {
            FallbackAttemptRecorder.RecordCurrent(new(
                payload,
                "skipped",
                payload.QobuzQualityDecisionReason == "provider_quality_unknown"
                    ? FallbackFailureClassifier.ProviderQualityUnknown
                    : FallbackFailureClassifier.CatalogQualityBelowRequested,
                qualityDecision.Message));
            throw new QobuzCatalogQualityBelowPlanStepException(qualityDecision.Message);
        }
        await QueueHelperUtils.PersistExpectedStagingPathAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            ResolveExpectedOutputPath(context),
            itemToken);
        var progressReporter = CreateProgressReporter(next.QueueUuid, next.ProgressGeneration, itemToken);
        progressReporter = CreateAcquisitionProgressReporter(next.QueueUuid, payload, progressReporter, itemToken);
        _activityLog.Info($"Download start: {next.QueueUuid} engine={EngineName} quality={request.Quality}");

        payload.QobuzResolvedQuality = request.Quality;
        payload.Quality = request.Quality;
        await DownloadAcquisitionStageWriter.RecordAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            DownloadAcquisitionStages.ResolvingQuality,
            EngineName,
            itemToken);
        request.SelectedQualityCallback = selectedQuality =>
            SyncResolvedQualityAsync(next.QueueUuid, payload, selectedQuality, itemToken);
        var sourceSelection = ResolveQobuzSource(payload);
        await QueuePrefetchAsync(next.QueueUuid, context, payload, settings);

        await DownloadAcquisitionStageWriter.RecordAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            DownloadAcquisitionStages.ResolvingProviderSession,
            EngineName,
            itemToken);
        var outputPath = await DownloadOnceAsync(
            payload,
            request,
            settings,
            resolvedIsrc,
            sourceSelection,
            progressReporter,
            itemToken);
        await DownloadAcquisitionStageWriter.RecordAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            DownloadAcquisitionStages.ValidatingAudio,
            EngineName,
            itemToken);
        try
        {
            await DeliveredAudioQualityGuard.EnsurePlanStepSatisfiedAsync(
                payload,
                outputPath,
                next.QueueUuid,
                _queueRepository,
                _deezspotagListener,
                itemToken);
        }
        catch (DeliveredAudioQualityBelowPlanStepException)
        {
            DownloadFileUtilities.TryDeleteFile(outputPath);
            throw;
        }
        await DownloadLifecycleCheckpoint.PersistAcquiredAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            outputPath,
            itemToken);
        await DownloadAcquisitionStageWriter.RecordAsync(
            _queueRepository,
            next.QueueUuid,
            payload,
            DownloadAcquisitionStages.Finalizing,
            EngineName,
            itemToken);
        if (!await TryFinalizeAcquiredAudioAsync(next.QueueUuid, context, payload, outputPath, settings, itemToken))
        {
            return;
        }
        ActualDownloadQualityLabel.ApplyTo(payload, outputPath);
        FallbackAttemptRecorder.RecordCurrent(new(
            payload,
            "completed",
            "none",
            !string.IsNullOrWhiteSpace(payload.DeliveredQuality)
            && !string.Equals(payload.DeliveredQuality, payload.Quality, StringComparison.OrdinalIgnoreCase)
                ? $"Source delivered {payload.DeliveredQuality}; final output is {payload.Quality}."
                : $"Delivered {payload.Quality}."));
        if (!string.Equals(payload.Quality, request.Quality, StringComparison.OrdinalIgnoreCase)
            && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Qobuz output quality for {QueueUuid}: resolved={Resolved} actual={Actual} file={FilePath}",
                next.QueueUuid,
                request.Quality,
                payload.Quality,
                outputPath);
        }

        await CompleteDownloadAsync(next.QueueUuid, payload, outputPath, itemToken);
    }

    private Func<double, double, Task> CreateAcquisitionProgressReporter(
        string queueUuid,
        QobuzQueueItem payload,
        Func<double, double, Task> innerReporter,
        CancellationToken cancellationToken)
    {
        var stageAdvancedToTransfer = false;
        return async (completed, total) =>
        {
            if (!stageAdvancedToTransfer)
            {
                stageAdvancedToTransfer = true;
                await DownloadAcquisitionStageWriter.RecordAsync(
                    _queueRepository,
                    queueUuid,
                    payload,
                    DownloadAcquisitionStages.DownloadingAudio,
                    EngineName,
                    cancellationToken);
            }

            await innerReporter(completed, total);
        };
    }

    private async Task<bool> TryFinalizeAcquiredAudioAsync(
        string queueUuid,
        EngineAudioPostDownloadHelper.EngineTrackContext context,
        QobuzQueueItem payload,
        string outputPath,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            await ApplyPostDownloadSettingsForPayloadAsync(queueUuid, context, payload, outputPath, settings, cancellationToken);
            return true;
        }
        catch (DownloadFinalizationException ex)
        {
            await DownloadLifecycleCheckpoint.PersistFinalizationFailureAsync(
                new DownloadLifecycleCheckpoint.DownloadFinalizationFailureContext(
                    _queueRepository,
                    _retryScheduler,
                    _deezspotagListener,
                    queueUuid,
                    EngineName,
                    payload,
                    ex),
                CancellationToken.None);
            return false;
        }
    }

    private async Task SyncResolvedQualityAsync(
        string queueUuid,
        QobuzQueueItem payload,
        string? selectedQuality,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selectedQuality))
        {
            return;
        }

        var resolvedQuality = selectedQuality.Trim();
        var resolvedChanged = !string.Equals(payload.QobuzResolvedQuality, resolvedQuality, StringComparison.OrdinalIgnoreCase);
        if (!resolvedChanged)
        {
            return;
        }

        payload.QobuzResolvedQuality = resolvedQuality;
        await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, queueUuid, payload, cancellationToken: cancellationToken);
        _deezspotagListener.Send(UpdateQueueEvent, new
        {
            uuid = queueUuid,
            quality = payload.Quality,
            engine = payload.Engine,
            qobuzRequestedQuality = payload.QobuzRequestedQuality,
            qobuzResolvedQuality = payload.QobuzResolvedQuality
        });
    }

    private async Task<QobuzQueueItem?> DeserializeAndStartAsync(
        DownloadQueueItem next,
        DeezSpoTagSettings settings,
        CancellationToken itemToken)
    {
        var payload = QueueHelperUtils.DeserializeQueueItem<QobuzQueueItem>(next.PayloadJson);
        if (payload == null)
        {
            await _queueRepository.UpdateStatusAsync(next.QueueUuid, FailedStatus, InvalidPayloadMessage, cancellationToken: itemToken);
            await _retryScheduler.ScheduleRetryAsync(next.QueueUuid, EngineName, "invalid payload", itemToken);
            return null;
        }

        AlignPayloadToPersistedPlanStep(payload);
        DownloadLifecycleCheckpoint.TryAdoptExistingAudio(payload);

        await DownloadEngineSettingsHelper.ResolveAndApplyProfileAsync(
            _tagSettingsResolver,
            settings,
            payload.DestinationFolderId,
            _logger,
            itemToken,
            new DownloadEngineSettingsHelper.ProfileResolutionOptions(
                CurrentEngine: EngineName,
                WrapResolutionExceptions: false));
        await _folderConversionSettingsOverlay.ApplyAsync(settings, payload.DestinationFolderId, itemToken);
        DownloadEngineSettingsHelper.ApplyQualityBucketToSettings(settings, payload.QualityBucket);

        ResetRuntimeProgress(payload);
        await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, next.QueueUuid, payload, cancellationToken: itemToken);
        await QueueHelperUtils.SendRunningStartedAsync(
            _queueRepository,
            _deezspotagListener,
            next.QueueUuid,
            payload.Downloaded,
            payload.Failed,
            next.ProgressGeneration,
            itemToken);
        return payload;
    }

    private static void AlignPayloadToPersistedPlanStep(QobuzQueueItem payload)
    {
        if (payload.FallbackPlan is not { Count: > 0 }
            || payload.AutoIndex < 0
            || payload.AutoIndex >= payload.FallbackPlan.Count)
        {
            return;
        }

        var step = payload.FallbackPlan[payload.AutoIndex];
        if (!string.Equals(step.Engine, EngineName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Qobuz queue item points to fallback step {payload.AutoIndex} for engine '{step.Engine}'.");
        }

        payload.Engine = step.Engine;
        payload.SourceService = step.Engine;
        payload.Quality = step.Quality ?? payload.Quality;
        payload.ResolvedEngine = step.Engine;
        payload.ResolvedQuality = payload.Quality;
        payload.ResolvedAutoIndex = payload.AutoIndex;
    }

    private static void ResetRuntimeProgress(QobuzQueueItem payload)
    {
        payload.Progress = 0;
        payload.Downloaded = 0;
        payload.Failed = 0;
        payload.TotalSize = 0;
        payload.Speed = 0;
        payload.StartTime = 0;
        payload.EndTime = 0;
        payload.ErrorMessage = string.Empty;
        if (!payload.AudioAcquired)
        {
            payload.FilePath = string.Empty;
            payload.Files.Clear();
        }
        payload.FinalDestinations.Clear();
    }

    private async Task<EngineAudioPostDownloadHelper.EngineTrackContext> BuildTrackContextAsync(
        QobuzQueueItem payload,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var pathProcessor = scope.ServiceProvider.GetRequiredService<EnhancedPathTemplateProcessor>();
        var context = BuildTrackContext(payload, settings, pathProcessor);
        var resolvedSource = await EngineAudioPostDownloadHelper.ResolveProfileDownloadTagSourceAsync(
            _tagSettingsResolver,
            payload.DestinationFolderId,
            settings,
            EngineName,
            _logger,
            cancellationToken);
        var applied = await EngineAudioPostDownloadHelper.ApplyProfileMetadataOverrideAsync(
            new EngineAudioPostDownloadHelper.ProfileMetadataOverrideRequest(
                context.Track,
                payload,
                settings,
                _serviceProvider,
                EngineName,
                resolvedSource,
                _logger,
                cancellationToken));
        return applied
            ? EngineAudioPostDownloadHelper.BuildTrackContextFromTrack(
                context.Track,
                payload,
                settings,
                pathProcessor)
            : context;
    }

    private static string ResolveExpectedOutputPath(EngineAudioPostDownloadHelper.EngineTrackContext context)
    {
        return !string.IsNullOrWhiteSpace(context.PathResult.WritePath)
            ? context.PathResult.WritePath
            : Path.Join(context.PathResult.FilePath, context.PathResult.Filename);
    }

    private static QobuzDownloadRequest BuildRequest(
        QobuzQueueItem payload,
        DeezSpoTagSettings settings,
        EngineAudioPostDownloadHelper.EngineTrackContext context)
    {
        var request = QobuzRequestBuilder.BuildRequest(payload, settings);
        request.OutputDir = context.OutputDir;
        request.FilenameFormat = context.FilenameFormat;
        return request;
    }

    private Func<double, double, Task> CreateProgressReporter(
        string queueUuid,
        long progressGeneration,
        CancellationToken cancellationToken)
    {
        return QueueHelperUtils.CreateProgressReporter(
            _queueRepository,
            _deezspotagListener,
            queueUuid,
            progressGeneration,
            _logger,
            "Failed to report progress for {QueueUuid}",
            cancellationToken);
    }

    private async Task<QobuzTrackResolution?> ResolveAndPersistPreferredTrackAsync(
        string queueUuid,
        QobuzQueueItem payload,
        string? resolvedIsrc,
        CancellationToken cancellationToken)
    {
        var trackId = TryParseQobuzTrackId(payload.ResolveAudioAcquisitionId(EngineName, payload.QobuzId), out var qobuzId)
            ? qobuzId
            : ExtractQobuzTrackId(payload.ResolveAudioAcquisitionUrl(EngineName, payload.SourceUrl))
              ?? ExtractQobuzTrackId(payload.Url);
        if (!trackId.HasValue || trackId.Value <= 0)
        {
            return null;
        }

        var resolvedTrack = BuildResolvedUrlTrack(payload, trackId.Value, resolvedIsrc);
        if (payload.HasFallbackSeedMappedAudioFor(EngineName))
        {
            // The mapped seed identity supplies audio only: the requested edition's
            // saved QobuzId/SourceUrl are never overwritten by acquisition bookkeeping.
            return resolvedTrack;
        }

        payload.QobuzId = resolvedTrack.Track.Id.ToString();
        payload.QobuzResolutionSource = "central_resolver";
        payload.QobuzResolutionScore = resolvedTrack.Score;
        payload.SourceUrl = $"https://play.qobuz.com/track/{resolvedTrack.Track.Id}";
        MarkResolutionComplete(payload);
        await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, queueUuid, payload, cancellationToken: cancellationToken);
        return resolvedTrack;
    }

    private static bool TryParseQobuzTrackId(string? value, out int trackId)
    {
        trackId = 0;
        return !string.IsNullOrWhiteSpace(value)
               && int.TryParse(value.Trim(), out trackId)
               && trackId > 0;
    }

    private static void MarkResolutionComplete(QobuzQueueItem payload)
    {
        payload.ResolutionStatus = QueuePreResolutionPayload.Resolved;
        payload.ResolvedAtUtc = DateTimeOffset.UtcNow;
        payload.ResolvedEngine = EngineName;
        payload.ResolvedSourceUrl = payload.SourceUrl;
        payload.ResolvedQuality = payload.Quality;
        payload.ResolvedAutoIndex = payload.AutoIndex;
        payload.ResolutionError = string.Empty;
    }

    private static QobuzTrackResolution BuildResolvedUrlTrack(
        QobuzQueueItem payload,
        int trackId,
        string? resolvedIsrc)
    {
        var track = new DeezSpoTag.Core.Models.Qobuz.QobuzTrack
        {
            Id = trackId,
            Title = payload.Title,
            ISRC = resolvedIsrc ?? payload.Isrc,
            Duration = Math.Max(0, payload.DurationSeconds),
            TrackNumber = Math.Max(0, payload.TrackNumber),
            MediaNumber = Math.Max(0, payload.DiscNumber)
        };
        return new QobuzTrackResolution(track, "resolved_url", 20);
    }

    private static QobuzSourceSelection ResolveQobuzSource(QobuzQueueItem payload)
    {
        if (payload.HasFallbackSeedMappedAudioFor(EngineName))
        {
            return new QobuzSourceSelection(payload.FallbackSeedMappedUrl, true);
        }

        if (HasQobuzTrackUrl(payload.SourceUrl))
        {
            return new QobuzSourceSelection(payload.SourceUrl ?? string.Empty, true);
        }

        if (HasQobuzTrackUrl(payload.Url))
        {
            return new QobuzSourceSelection(payload.Url ?? string.Empty, true);
        }

        return new QobuzSourceSelection(string.Empty, false);
    }

    private async Task QueuePrefetchAsync(
        string queueUuid,
        EngineAudioPostDownloadHelper.EngineTrackContext context,
        QobuzQueueItem payload,
        DeezSpoTagSettings settings)
    {
        var expectedOutputPath = !string.IsNullOrWhiteSpace(context.PathResult.WritePath)
            ? DownloadPathResolver.ResolveIoPath(context.PathResult.WritePath)
            : Path.Join(
                DownloadPathResolver.ResolveIoPath(context.PathResult.FilePath),
                context.PathResult.Filename);
        await QueueParallelPostDownloadPrefetchAsync(queueUuid, context, payload, settings, expectedOutputPath);
    }

    private Task<string> DownloadOnceAsync(
        QobuzQueueItem payload,
        QobuzDownloadRequest request,
        DeezSpoTagSettings settings,
        string? resolvedIsrc,
        QobuzSourceSelection sourceSelection,
        Func<double, double, Task> progressReporter,
        CancellationToken cancellationToken)
    {
        var context = new DownloadWithQualityContext(
            payload,
            request,
            settings,
            resolvedIsrc,
            sourceSelection,
            progressReporter,
            cancellationToken);

        return DownloadOrAdoptExistingAsync(context, request.Quality);
    }

    private async Task<string> DownloadOrAdoptExistingAsync(
        DownloadWithQualityContext context,
        string quality)
    {
        try
        {
            return await DownloadWithQualityAsync(context, quality);
        }
        catch (QobuzExistingFinalDestinationException existing)
            when (DownloadLifecycleCheckpoint.TryAdoptExistingAudioAtPath(context.Payload, existing.FilePath))
        {
            return DownloadPathResolver.ResolveIoPath(existing.FilePath);
        }
    }

    private async Task<QobuzQualityDecisionResult> ApplyResolvedQualityDecisionAsync(
        string queueUuid,
        QobuzQueueItem payload,
        QobuzDownloadRequest request,
        QobuzQualityResolution? resolution,
        CancellationToken cancellationToken)
    {
        var requestedQuality = NormalizeQobuzQualityCode(request.Quality);
        payload.QobuzRequestedQuality = string.IsNullOrWhiteSpace(payload.QobuzRequestedQuality)
            ? requestedQuality
            : NormalizeQobuzQualityCode(payload.QobuzRequestedQuality);

        var providerQuality = resolution == null
            ? string.Empty
            : QobuzQualityCodeNormalizer.Normalize(
                resolution.AvailableQualityCode,
                defaultCode: string.Empty);
        if (string.IsNullOrWhiteSpace(providerQuality)
            && resolution is { BitDepth: > 0, SamplingRate: > 0 })
        {
            providerQuality = MapCatalogQuality(resolution.BitDepth, resolution.SamplingRate);
        }

        if (resolution == null || string.IsNullOrWhiteSpace(providerQuality))
        {
            // Unknown catalogue quality is doubt, not proof of absence: attempt the
            // download at the requested quality and let the delivered-file guard judge
            // the actual bytes. A conclusively lower catalogue ceiling still skips below.
            payload.QobuzCatalogQuality = string.Empty;
            payload.QobuzQualityDecisionReason = "provider_quality_unknown_attempt_delivered_guard";
            payload.QobuzMaximumBitDepth = 0;
            payload.QobuzMaximumSamplingRate = 0;
            await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, queueUuid, payload, cancellationToken: cancellationToken);
            _logger.LogInformation(
                "Qobuz provider could not verify quality for current plan step {RequestedQuality} on {QueueUuid}; attempting download and validating delivered audio.",
                requestedQuality,
                queueUuid);
            return QobuzQualityDecisionResult.Continue();
        }

        payload.QobuzMaximumBitDepth = resolution.BitDepth > 0
            ? resolution.BitDepth
            : CanonicalBitDepth(providerQuality);
        payload.QobuzMaximumSamplingRate = resolution.SamplingRate > 0
            ? resolution.SamplingRate
            : CanonicalSamplingRate(providerQuality);
        payload.QobuzCatalogQuality = providerQuality;

        var selectedQuality = SelectQualityWithinCatalogCeiling(requestedQuality, providerQuality);
        var lowersRequestedQuality = !string.Equals(selectedQuality, requestedQuality, StringComparison.OrdinalIgnoreCase);
        if (lowersRequestedQuality)
        {
            payload.QobuzQualityDecisionReason = "provider_quality_lower_than_requested_global_plan_preserved";
            await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, queueUuid, payload, cancellationToken: cancellationToken);
            var message =
                $"Qobuz provider max quality is {selectedQuality}, below current plan step {requestedQuality}; advancing global source plan.";
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Qobuz provider quality below current global plan step for {QueueUuid}: requested={RequestedQuality} available={AvailableQuality} max={BitDepth}-bit/{SampleRate}kHz",
                    queueUuid,
                    requestedQuality,
                    selectedQuality,
                    payload.QobuzMaximumBitDepth,
                    payload.QobuzMaximumSamplingRate);
            }

            return QobuzQualityDecisionResult.Skip(message);
        }

        request.Quality = selectedQuality;
        request.ResolvedQuality = resolution;
        payload.Quality = selectedQuality;
        payload.QobuzResolvedQuality = selectedQuality;
        payload.QobuzQualityDecisionReason = "provider_quality_allows_requested";

        await QueueHelperUtils.UpdatePayloadAsync(_queueRepository, queueUuid, payload, cancellationToken: cancellationToken);

        return QobuzQualityDecisionResult.Continue();
    }

    internal static string SelectQualityWithinCatalogCeiling(string requestedQuality, string catalogQuality)
    {
        var requested = NormalizeQobuzQualityCode(requestedQuality);
        var catalog = NormalizeQobuzQualityCode(catalogQuality);
        return QualityRank(catalog) < QualityRank(requested) ? catalog : requested;
    }

    internal static string MapCatalogQuality(int bitDepth, double sampleRate)
    {
        if (bitDepth >= 24)
        {
            return sampleRate > 96 ? "27" : "7";
        }

        return "6";
    }

    private static int QualityRank(string quality)
        => NormalizeQobuzQualityCode(quality) switch
        {
            "27" => 3,
            "7" => 2,
            "6" => 1,
            "5" => 0,
            _ => 0
        };

    private static int CanonicalBitDepth(string quality)
        => NormalizeQobuzQualityCode(quality) switch
        {
            "27" or "7" => 24,
            "6" => 16,
            _ => 0
        };

    private static double CanonicalSamplingRate(string quality)
        => NormalizeQobuzQualityCode(quality) switch
        {
            "27" => 192,
            "7" => 96,
            "6" => 44.1,
            _ => 0
        };

    private static string NormalizeQobuzQualityCode(string? quality)
        => QobuzQualityCodeNormalizer.Normalize(quality, defaultCode: "6");

    private readonly record struct QobuzQualityDecisionResult(bool SkipCurrentPlanStep, string Message)
    {
        public static QobuzQualityDecisionResult Continue() => new(false, string.Empty);

        public static QobuzQualityDecisionResult Skip(string message) => new(true, message);
    }

    private sealed class QobuzCatalogQualityBelowPlanStepException : InvalidOperationException
    {
        public QobuzCatalogQualityBelowPlanStepException(string message)
            : base(message)
        {
        }
    }

    private async Task<string> DownloadWithQualityAsync(DownloadWithQualityContext context, string quality)
    {
        var requestPayload = BuildDownloadPayload(
            context.Payload,
            context.Request,
            context.Settings,
            quality,
            context.ResolvedIsrc,
            context.SourceSelection,
            context.ProgressReporter);
        if (context.SourceSelection.HasTrackUrl || !string.IsNullOrWhiteSpace(context.Payload.SourceUrl))
        {
            return await _qobuzDownloader.DownloadByUrlAsync(requestPayload, context.CancellationToken);
        }

        throw new InvalidOperationException("Qobuz download requires a verified Qobuz track ID or source URL.");
    }

    private sealed record DownloadWithQualityContext(
        QobuzQueueItem Payload,
        QobuzDownloadRequest Request,
        DeezSpoTagSettings Settings,
        string? ResolvedIsrc,
        QobuzSourceSelection SourceSelection,
        Func<double, double, Task> ProgressReporter,
        CancellationToken CancellationToken);

    private static QobuzDownloadRequest BuildDownloadPayload(
        QobuzQueueItem payload,
        QobuzDownloadRequest request,
        DeezSpoTagSettings settings,
        string quality,
        string? resolvedIsrc,
        QobuzSourceSelection sourceSelection,
        Func<double, double, Task> progressReporter)
    {
        return new QobuzDownloadRequest
        {
            Isrc = resolvedIsrc ?? string.Empty,
            TrackUrl = sourceSelection.HasTrackUrl ? sourceSelection.TrackUrl : payload.SourceUrl,
            OutputDir = request.OutputDir,
            Quality = quality,
            FilenameFormat = request.FilenameFormat,
            IncludeTrackNumber = request.IncludeTrackNumber,
            Position = request.Position,
            TrackName = request.TrackName,
            ArtistName = request.ArtistName,
            AlbumName = request.AlbumName,
            AlbumArtist = request.AlbumArtist,
            ReleaseDate = request.ReleaseDate,
            UseAlbumTrackNumber = request.UseAlbumTrackNumber,
            CoverUrl = request.CoverUrl,
            EmbedMaxQualityCover = settings.EmbedMaxQualityCover,
            DurationSeconds = request.DurationSeconds,
            SpotifyTrackNumber = request.SpotifyTrackNumber,
            SpotifyDiscNumber = request.SpotifyDiscNumber,
            SpotifyTotalTracks = request.SpotifyTotalTracks,
            SelectedQualityCallback = request.SelectedQualityCallback,
            TagSettings = settings.Tags,
            ProgressCallback = progressReporter
        };
    }

    private async Task<string> ApplyPostDownloadSettingsForPayloadAsync(
        string queueUuid,
        EngineAudioPostDownloadHelper.EngineTrackContext context,
        QobuzQueueItem payload,
        string outputPath,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        return await ApplyPostDownloadSettingsAsync(
            queueUuid,
            context,
            payload,
            outputPath,
            settings,
            scope.ServiceProvider,
            cancellationToken);
    }

    private async Task CompleteDownloadAsync(
        string queueUuid,
        QobuzQueueItem payload,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var finalSize = QueueHelperUtils.TryGetFileSizeMb(outputPath);
        if (finalSize <= 0 || !QueueHelperUtils.OutputExists(outputPath))
        {
            throw new DownloadFinalizationException(
                DownloadFinalizationStage.FinalVerification,
                "Audio downloaded; final verification will be retried.",
                new InvalidOperationException($"Downloaded file missing or empty: {outputPath}"));
        }

        await EngineAudioPostDownloadHelper.AwaitRemainingPrefetchAsync(queueUuid, cancellationToken);
        DownloadLifecycleCheckpoint.MarkCompleted(payload);
        await QueueHelperUtils.UpdateFinalDestinationPayloadAsync(
            new QueueHelperUtils.UpdateFinalDestinationPayloadRequest<QobuzQueueItem>(
                _queueRepository,
                queueUuid,
                payload,
                outputPath,
                finalSize,
                payload.Size,
                payload.Files,
                new QueueHelperUtils.FinalDestinationMutators<QobuzQueueItem>(
                    item => item.FinalDestinations,
                    (item, value) => item.FinalDestinations = value,
                    new QueueHelperUtils.PayloadUpdateMutators<QobuzQueueItem>(
                        (item, value) => item.FilePath = value,
                        (item, value) => item.TotalSize = value,
                        (item, value) => item.Progress = value,
                        (item, value) => item.Downloaded = value))),
            cancellationToken);
        await _queueRepository.UpdateStatusAsync(queueUuid, CompletedStatus, downloaded: 1, progress: 100, cancellationToken: cancellationToken);
        await EngineAudioPostDownloadHelper.UpdateWatchlistTrackStatusAsync(payload, CompletedStatus, _serviceProvider, cancellationToken, queueUuid);
        await _retryScheduler.ClearAsync(queueUuid, cancellationToken);

        var completedItem = await _queueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        _deezspotagListener.Send(UpdateQueueEvent, new
        {
            uuid = queueUuid,
            status = CompletedStatus,
            progress = 100,
            progressGeneration = completedItem?.ProgressGeneration,
            downloaded = 1,
            failed = 0,
            engine = payload.Engine,
            quality = payload.Quality,
            requestedQuality = payload.RequestedQuality,
            deliveredQuality = payload.DeliveredQuality,
            autoIndex = payload.AutoIndex,
            fallbackPlan = payload.FallbackPlan,
            fallbackHistory = payload.FallbackHistory
        });
        _deezspotagListener.SendFinishDownload(queueUuid, payload.Title);
    }

    private async Task HandleCancellationAsync(string queueUuid, QobuzQueueItem? payload, CancellationToken cancellationToken)
    {
        var context = new EngineAudioPostDownloadHelper.CancellationHandlingContext(
            _queueRepository, _cancellationRegistry, _deezspotagListener, _retryScheduler, EngineName, _serviceProvider);
        await EngineAudioPostDownloadHelper.HandleCancellationAsync(queueUuid, payload, context, cancellationToken);
    }

    private async Task HandleFailureAsync(
        DownloadQueueItem next,
        QobuzQueueItem? payload,
        Exception ex,
        CancellationToken stoppingToken)
    {
        LogFailure(next.QueueUuid, ex);

        if (payload != null && ex is DownloadFinalizationException finalizationFailure)
        {
            await DownloadLifecycleCheckpoint.PersistFinalizationFailureAsync(
                new DownloadLifecycleCheckpoint.DownloadFinalizationFailureContext(
                    _queueRepository,
                    _retryScheduler,
                    _deezspotagListener,
                    next.QueueUuid,
                    EngineName,
                    payload,
                    finalizationFailure),
                CancellationToken.None);
            return;
        }

        if (payload != null
            && !stoppingToken.IsCancellationRequested
            && await TryAdvanceFallbackAfterFailureAsync(next.QueueUuid, next.Engine, payload, ex, stoppingToken))
        {
            return;
        }

        if (IsRateLimitFailure(ex))
        {
            await MarkRateLimitFailureAsync(next.QueueUuid, payload, ex);
            return;
        }

        await MarkFinalFailureAsync(next.QueueUuid, payload, ex);
    }

    private void LogFailure(string queueUuid, Exception ex)
    {
        if (ex is QobuzCatalogQualityBelowPlanStepException)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(ex, "Qobuz plan step skipped for {QueueUuid}", queueUuid);
            }
        }
        else
        {
            _logger.LogError(ex, "Qobuz download failed for {QueueUuid}", queueUuid);
        }
    }

    private async Task<bool> TryAdvanceFallbackAfterFailureAsync(
        string queueUuid,
        string engine,
        QobuzQueueItem payload,
        Exception ex,
        CancellationToken cancellationToken)
    {
        var quality = string.IsNullOrWhiteSpace(payload.Quality) ? "unknown" : payload.Quality;
        var failureKind = IsRateLimitFailure(ex) ? "throttled" : "failed";
        if (ex is not QobuzCatalogQualityBelowPlanStepException)
        {
            if (ex is not DeliveredAudioQualityBelowPlanStepException)
            {
                FallbackAttemptRecorder.RecordCurrent(new(
                    payload,
                    "failed",
                    FallbackFailureClassifier.Classify(ex),
                    ex.Message)
                {
                    FailureStage = FallbackFailureClassifier.AcquisitionStage,
                    RetryAfterUtc = FallbackFailureClassifier.GetRetryAfterUtc(ex),
                    DeferredBeforeRequest = FallbackFailureClassifier.GetDeferredUntilUtc(ex).HasValue
                });
            }
            _activityLog.Warn($"Download {failureKind} (engine={EngineName} quality={quality}): {queueUuid} {ex.Message}");
        }

        var advanced = await _fallbackCoordinator.TryAdvanceAsync(
            queueUuid,
            engine,
            payload,
            cancellationToken);
        if (!advanced)
        {
            return false;
        }

        _activityLog.Info($"Fallback advanced: {queueUuid} -> {payload.Engine} (auto_index={payload.AutoIndex})");
        _deezspotagListener.SendAddedToQueue(payload.ToQueuePayload());

        return true;
    }

    private static bool TryGetPlanDeferredUntil(QobuzQueueItem? payload, out DateTimeOffset deferredUntilUtc)
    {
        deferredUntilUtc = default;
        return payload != null
            && FallbackFailureClassifier.TryGetDeferredRetryUntil(
                payload.FallbackPlan,
                payload.FallbackHistory,
                payload.SourceSettingsSnapshot,
                payload.RetryGeneration,
                DateTimeOffset.UtcNow,
                out deferredUntilUtc);
    }

    private async Task MarkRateLimitFailureAsync(string queueUuid, QobuzQueueItem? payload, Exception ex)
    {
        await EngineAudioPostDownloadHelper.CancelPrefetchAndWaitAsync(
            queueUuid,
            PrefetchCancelDrainTimeout,
            CancellationToken.None);
        var quality = payload == null || string.IsNullOrWhiteSpace(payload.Quality) ? "unknown" : payload.Quality;
        _activityLog.Warn($"Download throttled (engine={EngineName} quality={quality}): {queueUuid} {ex.Message}");
        await MarkQueueFailedAsync(queueUuid, payload, ex.Message);
        // A cooldown deferral means NO HTTP request was dispatched. Waiting out that cooldown
        // cannot be a failed attempt, so preserve the user's hard retry budget and only move the
        // due time. A real 429 response still goes through the normal bounded retry path.
        if (TryGetPlanDeferredUntil(payload, out var planDeferredUntil))
        {
            await _retryScheduler.DeferRetryAsync(queueUuid, ex.Message, planDeferredUntil, CancellationToken.None);
            return;
        }

        var deferredUntil = FallbackFailureClassifier.GetDeferredUntilUtc(ex);
        if (deferredUntil is { } until && until > DateTimeOffset.UtcNow)
        {
            await _retryScheduler.DeferRetryAsync(queueUuid, ex.Message, until, CancellationToken.None);
            return;
        }
        // Rate limiting is a temporary provider condition. A provider Retry-After may only
        // extend the bounded retry delay; it never bypasses the attempt cap.
        await _retryScheduler.ScheduleRetryAsync(queueUuid, EngineName, ex.Message,
            FallbackFailureClassifier.GetPlanMinimumRetryDelay(ex, payload?.FallbackHistory, payload?.RetryGeneration),
            CancellationToken.None);
    }

    private async Task MarkFinalFailureAsync(string queueUuid, QobuzQueueItem? payload, Exception ex)
    {
        await EngineAudioPostDownloadHelper.CancelPrefetchAndWaitAsync(
            queueUuid,
            PrefetchCancelDrainTimeout,
            CancellationToken.None);
        var error = !string.IsNullOrWhiteSpace(payload?.ResolutionError)
            ? payload.ResolutionError
            : ex.Message;
        var terminalStatus = await MarkQueueFailedAsync(queueUuid, payload, error);
        _activityLog.Error($"Download failed (engine={EngineName}): {queueUuid} {error}");
        if (terminalStatus != UnavailableStatus
            && !EngineAudioPostDownloadHelper.IsFinalDestinationDedupeBlock(error))
        {
            // A generation whose usable steps all stopped at local provider cooldowns dispatched
            // no failing requests: defer without consuming budget. Otherwise temporary outages
            // stay within the bounded attempt budget, spaced by the latest provider retry time.
            if (TryGetPlanDeferredUntil(payload, out var deferredUntilUtc))
            {
                await _retryScheduler.DeferRetryAsync(queueUuid, error, deferredUntilUtc, CancellationToken.None);
            }
            else
            {
                await _retryScheduler.ScheduleRetryAsync(queueUuid, EngineName, error,
                    FallbackFailureClassifier.GetPlanMinimumRetryDelay(ex, payload?.FallbackHistory, payload?.RetryGeneration),
                    CancellationToken.None);
            }
        }
    }

    private async Task<string> MarkQueueFailedAsync(string queueUuid, QobuzQueueItem? payload, string error)
    {
        var terminalStatus = EngineAudioPostDownloadHelper.ResolveTerminalDownloadStatus(
            payload, queueUuid, error, _logger);
        if (!EngineAudioPostDownloadHelper.IsFinalDestinationDedupeBlock(error))
        {
            await _queueRepository.UpdatePrefetchFilesAndArtworkAsync(
                queueUuid,
                "[]",
                terminalStatus,
                "Audio download failed before prefetched assets could be finalized.",
                CancellationToken.None);
        }
        await _queueRepository.UpdateStatusAsync(queueUuid, terminalStatus, error, cancellationToken: CancellationToken.None);
        if (payload != null)
        {
            await EngineAudioPostDownloadHelper.UpdateWatchlistTrackStatusAsync(payload, terminalStatus, _serviceProvider, CancellationToken.None);
        }

        return terminalStatus;
    }

    private static bool IsRateLimitFailure(Exception exception)
        => exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };

    private readonly record struct QobuzSourceSelection(string TrackUrl, bool HasTrackUrl);

    private static bool HasQobuzTrackUrl(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!parsed.Host.Contains("qobuz.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return parsed.AbsolutePath.Contains("/track/", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ExtractQobuzTrackId(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsed)
            || !parsed.Host.Contains("qobuz.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = parsed.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals(TrackType, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(segments[i + 1], out var trackId))
            {
                return trackId;
            }
        }

        return null;
    }

    private static EngineAudioPostDownloadHelper.EngineTrackContext BuildTrackContext(
        QobuzQueueItem payload,
        DeezSpoTagSettings settings,
        EnhancedPathTemplateProcessor pathProcessor)
    {
        return EngineAudioPostDownloadHelper.BuildTrackContext(
            payload,
            settings,
            pathProcessor,
            EngineName,
            payload.QobuzId,
            downloadTypeResolver: null,
            configureTrack: static (track, item) =>
            {
                if (item is not QobuzQueueItem qobuzPayload)
                {
                    return;
                }

                track.QobuzId = qobuzPayload.QobuzId;
                if (!string.IsNullOrWhiteSpace(qobuzPayload.Url))
                {
                    track.Urls["source_url_fallback"] = qobuzPayload.Url;
                }
            });
    }

    private async Task QueueParallelPostDownloadPrefetchAsync(
        string queueUuid,
        EngineAudioPostDownloadHelper.EngineTrackContext context,
        QobuzQueueItem payload,
        DeezSpoTagSettings settings,
        string expectedOutputPath)
    {
        var request = new EngineAudioPostDownloadHelper.PrefetchRequest(
            queueUuid,
            context,
            payload,
            settings,
            expectedOutputPath,
            _postDownloadTaskScheduler,
            _lyricsService,
            _queueRepository,
            _deezspotagListener,
            _activityLog,
            _logger,
            Engine,
            AppleCoverLookupIdOverride: null,
            AnimatedArtworkAppleIdOverride: null);
        await EngineAudioPostDownloadHelper.QueueParallelPostDownloadPrefetchAsync(
            request,
            CancellationToken.None);
    }

    private async Task<string> ApplyPostDownloadSettingsAsync(
        string queueUuid,
        EngineAudioPostDownloadHelper.EngineTrackContext context,
        QobuzQueueItem payload,
        string outputPath,
        DeezSpoTagSettings settings,
        IServiceProvider scope,
        CancellationToken cancellationToken)
    {
        var request = new EngineAudioPostDownloadHelper.PostDownloadSettingsRequest(
            queueUuid,
            context,
            payload,
            outputPath,
            settings,
            scope,
            Engine,
            _logger,
            AppleCoverLookupIdOverride: null,
            AnimatedArtworkAppleIdOverride: null);
        return await EngineAudioPostDownloadHelper.ApplyPostDownloadSettingsAsync(
            request,
            cancellationToken);
    }

}
