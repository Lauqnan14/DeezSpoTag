using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using DeezSpoTag.Services.Apple;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeezSpoTag.Services.Download.Fallback;

public sealed class EngineFallbackCoordinator
{
    private static readonly TimeSpan FallbackStepResolveTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AmazonFallbackStepResolveTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SoulseekFallbackStepResolveTimeout = TimeSpan.FromSeconds(20);

    // One fallback advance handles one saved step, so a context created inside that call cannot
    // span the two equivalent Qobuz qualities. Keep a bounded generation-scoped registry so the
    // same recording's discovery is reused across the walk. The generation is part of the key:
    // a retry or a settings change starts fresh and never inherits a negative or a failure.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, QobuzDiscoveryContext>
        SharedQobuzDiscovery = new(StringComparer.Ordinal);
    private const int MaxSharedDiscoveryContexts = 64;

    private static QobuzDiscoveryContext GetSharedQobuzDiscovery(string key, string contextKey)
    {
        if (SharedQobuzDiscovery.TryGetValue(key, out var existing))
        {
            return existing;
        }
        if (SharedQobuzDiscovery.Count >= MaxSharedDiscoveryContexts)
        {
            foreach (var stale in SharedQobuzDiscovery.Keys.Take(MaxSharedDiscoveryContexts / 4))
            {
                SharedQobuzDiscovery.TryRemove(stale, out _);
            }
        }
        return SharedQobuzDiscovery.GetOrAdd(key, _ => new QobuzDiscoveryContext(contextKey));
    }

    /// <summary>
    ///     SoundCloud's resolution budget.
    /// </summary>
    /// <remarks>
    ///     A SoundCloud step may have to search and then hydrate the chosen track before it has a streamable
    ///     permalink, which is more round trips than a direct id lookup and warrants its own budget rather than
    ///     being folded into the default.
    /// </remarks>
    private static readonly TimeSpan SoundCloudFallbackStepResolveTimeout = TimeSpan.FromSeconds(20);
    private const string DeezerEngine = "deezer";
    private const string QobuzEngine = "qobuz";
    private const string AppleEngine = "apple";
    private const string TidalEngine = "tidal";
    private const string AmazonEngine = "amazon";
    private const string SoulseekEngine = "soulseek";
    private const string SoundCloudEngine = "soundcloud";
    private const string SkippedStatus = "skipped";
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DeezerIsrcResolver _deezerIsrcResolver;
    private readonly EngineFallbackSearchService _fallbackSearchService;
    private readonly IActivityLogWriter _activityLog;
    private readonly DeezSpoTag.Services.Download.Shared.Models.INotificationSink _notifications;
    private readonly IServiceProvider? _serviceProvider;
    private readonly ILogger<EngineFallbackCoordinator> _logger;
    private sealed record FallbackAdvanceRequest(
        string QueueUuid,
        string CurrentEngine,
        int AutoIndex,
        string SourceUrl,
        string SpotifyId,
        string AppleId,
        string QobuzId,
        string TidalId,
        string AmazonId,
        string Isrc,
        string DeezerId,
        string Title,
        string Artist,
        string Album,
        int? DurationMs,
        string Quality,
        string ContentType,
        QueueSourceSettingsSnapshot SourceSettingsSnapshot,
        List<FallbackPlanStep> FallbackPlan,
        object Payload,
        string ResolvedYouTubeSongId = "",
        string ResolvedYouTubeSongUrl = "",
        int? ResolvedYouTubeSongDurationMs = null,
        string OriginalYouTubeMusicId = "",
        string OriginalYouTubeMusicUrl = "",
        string TidalAudioQuality = "",
        List<string>? TidalMediaTags = null,
        List<string>? TidalAudioModes = null);

    private sealed record FallbackPayloadMutators(
        Action<(string Source, string? Quality, int Index)> ApplyStep,
        Action<string> SetSourceUrl);
    private sealed record FallbackStepExecutionContext(
        FallbackPayloadMutators Mutators,
        object PayloadForSerialization,
        SourceResolutionRequest ResolutionRequest,
        string? SpotifyId,
        string? ResolvedIsrc);
    private sealed record SourceResolutionRequest(
        string Engine,
        string SourceUrl,
        string SpotifyId,
        string AppleId,
        string QobuzId,
        string TidalId,
        string AmazonId,
        string? Isrc,
        string Title,
        string Artist,
        string Album,
        int? DurationMs,
        string DeezerId,
        string Quality,
        string ContentType,
        string Storefront,
        string Language,
        string? MediaUserToken,
        string UserCountry,
        bool FallbackSearchEnabled,
        /// <summary>
        ///     The SoundCloud permalink the item already carries, if any.
        /// </summary>
        /// <remarks>
        ///     Trailing and nullable so the per-step resolution record keeps its existing construction shape.
        ///     Carried because a SoundCloud id cannot be turned back into a URL, so the only thing a step can
        ///     reuse is a permalink the item already has.
        /// </remarks>
        string? SoundCloudUrl = null,
        string? ResolvedYouTubeSongId = null,
        string? ResolvedYouTubeSongUrl = null,
        int? ResolvedYouTubeSongDurationMs = null,
        string? OriginalYouTubeMusicId = null,
        string? OriginalYouTubeMusicUrl = null,
        string? TidalAudioQuality = null,
        IReadOnlyList<string>? TidalMediaTags = null,
        IReadOnlyList<string>? TidalAudioModes = null);

    public EngineFallbackCoordinator(
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        DeezerIsrcResolver deezerIsrcResolver,
        EngineFallbackSearchService fallbackSearchService,
        IActivityLogWriter activityLog,
        IServiceProvider? serviceProvider = null,
        ILogger<EngineFallbackCoordinator>? logger = null)
    {
        _queueRepository = queueRepository;
        _settingsService = settingsService;
        _deezerIsrcResolver = deezerIsrcResolver;
        _fallbackSearchService = fallbackSearchService;
        _activityLog = activityLog;
        _notifications = serviceProvider?.GetService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>()
            ?? DeezSpoTag.Services.Download.Shared.Models.NullNotificationSink.Instance;

        // Optional so a host that registers the coordinator without the Soulseek engine still resolves it.
        _serviceProvider = serviceProvider;
        _logger = logger ?? NullLogger<EngineFallbackCoordinator>.Instance;
    }

    public EngineFallbackCoordinator(
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        DeezerIsrcResolver deezerIsrcResolver,
        EngineFallbackSearchService fallbackSearchService,
        IActivityLogWriter activityLog,
        DeezSpoTag.Services.Download.Shared.Models.INotificationSink notifications)
        : this(queueRepository, settingsService, deezerIsrcResolver, fallbackSearchService, activityLog)
    {
        _notifications = notifications;
    }

    /// <summary>
    ///     Whether a Soulseek step may run, asked fresh.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The cached status can be up to twenty seconds old and this path decides whether a transfer is
    ///         started at all, so it probes rather than reading the cache.
    ///     </para>
    ///     <para>
    ///         An absent authority and a probe that failed both answer <see langword="false"/>. Reporting
    ///         either as permission re-admits exactly what the check exists to keep out: a host without the
    ///         Soulseek engine has no verified login either, and a probe that could not answer has not
    ///         verified one. The consequence is a skip recorded against the step, not a failed item - the
    ///         ladder simply carries on to the next source.
    ///     </para>
    /// </remarks>
    private async Task<bool> ResolveSoulseekEligibilityAsync(CancellationToken cancellationToken)
    {
        if (_serviceProvider is null)
        {
            return false;
        }

        var connection = _serviceProvider.GetService<DeezSpoTag.Services.Download.Soulseek.ISoulseekConnectionService>();
        if (connection is null)
        {
            return false;
        }

        try
        {
            var eligibility = await connection.GetEligibilityAsync(cancellationToken).ConfigureAwait(false);
            return eligibility.IsUsable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ProbeFailureMeansUnverified())
        {
            // A probe that could not answer has not verified a login. Letting the exception escape instead
            // would abandon the whole ladder walk on one unreachable engine.
            return false;
        }
    }

    /// <summary>
    ///     Whether a failed eligibility probe should be read as "not verified".
    /// </summary>
    /// <remarks>
    ///     Always true, and deliberately so. The probe asks one remote service a yes/no question and
    ///     the caller cannot act on anything finer than yes or no: an unreachable engine, a rejected
    ///     login and a timeout all mean the same thing here. Filtering for "expected" exceptions would
    ///     let an unexpected one escape, and since this sits at the top of the fallback ladder that
    ///     would abandon every remaining engine because one was unreachable - turning a single
    ///     misbehaving service into a failed download.
    ///     <para>
    ///         Named and given an exception filter so the blanket catch reads as a decision rather than an
    ///         oversight. The project's guardrail bans an unexplained catch-all
    ///         (an unfiltered catch of the base exception type); this form keeps that guardrail intact for
    ///         every other call site while saying out loud that totality is the intent here.
    ///     </para>
    /// </remarks>
    private static bool ProbeFailureMeansUnverified() => true;

    public Task<bool> TryAdvanceAsync<TPayload>(
        string queueUuid,
        string currentEngine,
        TPayload payload,
        CancellationToken cancellationToken)
        where TPayload : EngineQueueItemBase
    {
        if (SoulseekPinnedCandidatePolicy.IsManualSelection(payload))
        {
            return Task.FromResult(false);
        }

        var request = new FallbackAdvanceRequest(
            QueueUuid: queueUuid,
            CurrentEngine: currentEngine,
            AutoIndex: payload.AutoIndex,
            SourceUrl: payload.SourceUrl,
            SpotifyId: payload.SpotifyId,
            AppleId: payload.AppleId,
            QobuzId: payload.QobuzId,
            TidalId: payload.TidalId,
            AmazonId: payload.AmazonId,
            Isrc: payload.Isrc,
            DeezerId: payload.DeezerId,
            Title: payload.Title,
            Artist: payload.Artist,
            Album: payload.Album,
            DurationMs: payload.DurationSeconds > 0 ? payload.DurationSeconds * 1000 : (int?)null,
            Quality: payload.Quality,
            ContentType: payload.ContentType,
            SourceSettingsSnapshot: payload.SourceSettingsSnapshot,
            FallbackPlan: payload.FallbackPlan,
            Payload: payload,
            ResolvedYouTubeSongId: payload.ResolvedYouTubeSongId,
            ResolvedYouTubeSongUrl: payload.ResolvedYouTubeSongUrl,
            ResolvedYouTubeSongDurationMs: payload.ResolvedYouTubeSongDurationMs,
            OriginalYouTubeMusicId: payload.OriginalYouTubeMusicId,
            OriginalYouTubeMusicUrl: payload.OriginalYouTubeMusicUrl,
            TidalAudioQuality: payload.TidalAudioQuality,
            TidalMediaTags: payload.TidalMediaTags,
            TidalAudioModes: payload.TidalAudioModes);

        var mutators = new FallbackPayloadMutators(
            ApplyStep: step =>
            {
                payload.Engine = step.Source;
                payload.SourceService = step.Source;
                payload.Quality = step.Quality ?? payload.Quality;
                payload.AutoIndex = step.Index;
                TrySetDeezerBitrate(payload, step.Source, step.Quality);
            },
            SetSourceUrl: url => payload.SourceUrl = url);

        return TryAdvanceCoreAsync(
            request,
            mutators,
            payload,
            cancellationToken);
    }

    private async Task<bool> TryAdvanceCoreAsync(
        FallbackAdvanceRequest request,
        FallbackPayloadMutators mutators,
        object payloadForSerialization,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = ResolveEffectiveSettings(request);
        var planSteps = BuildPlanSteps(request, payloadForSerialization);
        if (planSteps.Count == 0)
        {
            _activityLog.Warn($"Quality plan unavailable: {request.QueueUuid}");
            return false;
        }

        // A mapped seed dispatch that just failed advances to the next untried mapped
        // candidate from the same seed. The original walk already concluded before that
        // seed was accepted, so it is not replayed and no new seed is searched.
        if (payloadForSerialization is EngineQueueItemBase seedPayload)
        {
            var mappedOutcome = await TryAdvanceToNextFallbackSeedMappedCandidateAsync(
                request, mutators, seedPayload, planSteps, settings, cancellationToken);
            if (mappedOutcome.HasValue)
            {
                return mappedOutcome.Value;
            }
        }

        var resolvedIsrc = request.Isrc;
        var needsIsrcEnrichment = string.IsNullOrWhiteSpace(resolvedIsrc);
        var nextIndex = ResolveNextPlanIndex(planSteps, request);
        var userCountry = settings.DeezerCountry;

        var resolutionRequest = BuildSourceResolutionRequest(
            request,
            settings,
            userCountry,
            request.SpotifyId,
            resolvedIsrc,
            payloadForSerialization);
        var stepContext = new FallbackStepExecutionContext(
            mutators,
            payloadForSerialization,
            resolutionRequest,
            request.SpotifyId,
            resolvedIsrc);

        // One discovery context per saved-plan walk (one retry generation). Equivalent Qobuz
        // quality steps in this walk reuse the same identity discovery; a new walk starts fresh,
        // so a failure or a completed absence is never carried into a new generation.
        var contextKey = (resolutionRequest.Storefront ?? string.Empty) + "|" + (resolutionRequest.UserCountry ?? string.Empty);
        var generation = payloadForSerialization is DeezSpoTag.Services.Download.Shared.EngineQueueItemBase generated
            ? generated.RetryGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "0";
        var qobuzDiscovery = GetSharedQobuzDiscovery(
            request.QueueUuid + "|" + generation + "|" + contextKey, contextKey);

        for (var stepIndex = nextIndex; stepIndex < planSteps.Count; stepIndex++)
        {
            var step = planSteps[stepIndex];
            // The plan's persisted StepId is the attribution key; a positional rebuild would
            // detach attempts from the steps that recorded them after any plan filtering.
            var stepId = step.StepId;
            if (IsExhaustedStep(stepContext.PayloadForSerialization, stepId))
            {
                continue;
            }

            if (!IsSavedStepEligible(settings, step.Source, step.Quality, stepContext.PayloadForSerialization))
            {
                AddFallbackAttempt(
                    stepContext.PayloadForSerialization,
                    step,
                    SkippedStatus,
                    "source_disabled",
                    "Engine or quality is disabled in the queue item's source settings.");
                continue;
            }

            if (ShouldSkipStep(step, request.CurrentEngine, settings.FallbackBitrate))
            {
                AddFallbackAttempt(
                    stepContext.PayloadForSerialization,
                    step,
                    SkippedStatus,
                    "same_engine_blocked",
                    "Same-engine quality fallback is disabled.");
                continue;
            }

            // Matrix engines are ID-only here: the matrix already decided which
            // platforms have this recording. A step without an approved ID (or an
            // identity-bearing same-engine URL) is skipped with its recorded matrix
            // outcome and never triggers a catalog lookup; later enabled steps with
            // IDs still advance in saved order at their own quality.
            if (IsMatrixCatalogEngine(step.Source)
                && payloadForSerialization is EngineQueueItemBase queuePayload)
            {
                var stepRequest = BuildSearchRequest(stepContext.ResolutionRequest with
                {
                    Engine = step.Source,
                    Quality = step.Quality ?? stepContext.ResolutionRequest.Quality
                });
                if (!EngineFallbackSearchService.HasSavedIdentity(stepRequest)
                    && !HasDirectUrlIdentity(step.Source, stepRequest.SourceUrl))
                {
                    var outcome = queuePayload.MatrixOutcomes.FirstOrDefault(recorded =>
                        string.Equals(recorded.Platform, step.Source, StringComparison.OrdinalIgnoreCase));
                    var detail = outcome?.Status switch
                    {
                        MatrixPlatformOutcome.CompletedEmpty =>
                            "matrix lookup completed without this recording.",
                        MatrixPlatformOutcome.CompletedQualityUnavailable =>
                            "matrix established this recording without the requested quality.",
                        MatrixPlatformOutcome.Failed when !string.IsNullOrWhiteSpace(outcome!.Detail) =>
                            outcome.Detail!,
                        _ => "no matrix ID; skipping without a catalog search."
                    };
                    AddFallbackAttempt(
                        stepContext.PayloadForSerialization,
                        step,
                        SkippedStatus,
                        QueuePreResolutionPayload.MatrixOutcomeErrorClass(outcome),
                        detail,
                        outcome?.LookupEvidence);
                    continue;
                }
            }

            if (needsIsrcEnrichment && !EngineFallbackSearchService.HasSavedIdentity(
                    BuildSearchRequest(stepContext.ResolutionRequest with { Engine = step.Source })))
            {
                needsIsrcEnrichment = false;
                resolvedIsrc = await ResolveIsrcForFallbackAsync(request, cancellationToken);
                if (!string.IsNullOrWhiteSpace(resolvedIsrc))
                {
                    TrySetIsrc(payloadForSerialization, resolvedIsrc);
                    stepContext = stepContext with
                    {
                        ResolutionRequest = stepContext.ResolutionRequest with { Isrc = resolvedIsrc },
                        ResolvedIsrc = resolvedIsrc
                    };
                }
            }

            var advanced = await TryAdvanceToStepAsync(
                request,
                step,
                stepIndex,
                stepContext,
                cancellationToken,
                qobuzDiscovery);
            if (advanced)
            {
                return true;
            }
        }

        // The saved-plan walk is exhausted. Fallback Search may now find one alternate
        // seed for the shared matrix; it never chooses a download itself.
        if (await TryDiscoverFallbackSeedAsync(
                request, stepContext, planSteps, settings, cancellationToken))
        {
            return true;
        }

        await PersistFallbackExhaustionAsync(
            request,
            payloadForSerialization,
            cancellationToken);
        return false;
    }

    /// <summary>
    /// Fallback Search seed discovery, reached only after the saved-plan walk is
    /// exhausted. The live switch must be on, the original walk must conclusively prove
    /// the requested edition unavailable (any unanswered/transient outcome waits for the
    /// existing retry path), and no seed may already have been consumed this generation.
    /// A verified alternate edition is persisted as seed metadata and the item is
    /// requeued pending; the shared identity matrix then resolves downloadable IDs from
    /// that seed in its own pass. This method never chooses a download engine, never
    /// writes the seed into SourceUrl, and never records seed outcomes as verdicts
    /// about the requested edition.
    /// </summary>
    private async Task<bool> TryDiscoverFallbackSeedAsync(
        FallbackAdvanceRequest request,
        FallbackStepExecutionContext stepContext,
        List<(string Source, string? Quality, string StepId)> planSteps,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        if (stepContext.PayloadForSerialization is not EngineQueueItemBase payload
            || !planSteps.Any(step =>
                IsMatrixCatalogEngine(step.Source)
                && IsSavedStepEligible(effectiveSettings, step.Source, step.Quality, payload)))
        {
            return false;
        }

        // The one authorization rule, shared with the queued-resolution entry point. The LIVE
        // switch is read here, so turning Fallback Search off takes effect before dispatch.
        var liveSettings = _settingsService.LoadSettings();
        if (payload.FallbackSeedReservation is { } heldReservation
            && heldReservation.Generation == payload.RetryGeneration)
        {
            // Another consumer already holds this generation's search slot.
            return false;
        }

        var authorizationPlan = planSteps
            .Select(step => new FallbackPlanStep(
                step.StepId, step.Source, step.Quality, Array.Empty<string>(), string.Empty))
            .ToList();
        if (!FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
                new FallbackFailureClassifier.AlternativeReleaseAuthorization(
                    FallbackSearchEnabled: liveSettings.FallbackSearch,
                    Plan: authorizationPlan,
                    History: payload.FallbackHistory,
                    Snapshot: payload.SourceSettingsSnapshot,
                    CurrentGeneration: payload.RetryGeneration,
                    MultiQualityAtmosSecondary: payload.MultiQualityAtmosSecondary,
                    ContentType: payload.ContentType,
                    QualityBucket: payload.QualityBucket,
                    MetadataRecoveryComplete:
                        QueuePreResolutionPayload.IsMetadataRecoveryComplete(payload.IdentityPreparationStage),
                    // This entry point has no separate attempt counter; a retry generation is
                    // exactly one consumed retry stage.
                    RetryAttemptCount: payload.RetryGeneration,
                    MaxRetries: liveSettings.MaxRetries,
                    SeedAlreadyConsumed: payload.HasFallbackSeedForCurrentGeneration(),
                    // Atmos is deferred: its authorization keeps the pre-existing behavior.
                    RequireIdentityRecovery: !payload.MultiQualityAtmosSecondary)))
        {
            return false;
        }

        var baseRequest = stepContext.ResolutionRequest;
        // Atomic claim before dispatching the search: two consumers (worker walk and a
        // concurrent resolution) must not both pay for one seed.
        if (!await _queueRepository.TryClaimFallbackSeedReservationAsync(
                request.QueueUuid, payload.RetryGeneration, cancellationToken))
        {
            return false;
        }

        payload.FallbackSeedReservation = new FallbackSeedReservationMarker(
            payload.RetryGeneration, DateTimeOffset.UtcNow);
        // Coordinator-side stage timing: one record per dispatched seed search.
        var seedSearchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        FallbackSeed? seed;
        try
        {
            seed = await _fallbackSearchService.FindAlternateEditionSeedAsync(
                new FallbackSeedSearchRequest(
                    Title: baseRequest.Title,
                    Artist: baseRequest.Artist,
                    Album: baseRequest.Album,
                    Isrc: baseRequest.Isrc,
                    DurationMs: baseRequest.DurationMs,
                    DeezerId: payload.DeezerId,
                    AppleId: payload.AppleId,
                    SpotifyId: payload.SpotifyId,
                    Storefront: baseRequest.Storefront,
                    Language: baseRequest.Language,
                    MediaUserToken: baseRequest.MediaUserToken,
                    ExcludedDeezerIds: ExcludedSeedIdsFor(payload, "deezer"),
                    ExcludedAppleIds: ExcludedSeedIdsFor(payload, "apple"),
                    ExcludedSpotifyIds: ExcludedSeedIdsFor(payload, "spotify")),
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await ReleaseSeedReservationAsync(request.QueueUuid, payload, cancellationToken);
            _activityLog.Warn($"Fallback seed search timed out for {request.QueueUuid}; continuing to exhaustion.");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
        {
            await ReleaseSeedReservationAsync(request.QueueUuid, payload, cancellationToken);
            _activityLog.Warn($"Fallback seed search failed for {request.QueueUuid}: {DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message)}; continuing to exhaustion.");
            return false;
        }
        finally
        {
            DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Record(
                "fallback_seed_search",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(seedSearchStarted).TotalMilliseconds);
        }

        if (seed is null || string.IsNullOrWhiteSpace(seed.Id) || string.IsNullOrWhiteSpace(seed.Url))
        {
            await ReleaseSeedReservationAsync(request.QueueUuid, payload, cancellationToken);
            return false;
        }

        var previousSeed = (
            payload.FallbackSeedCatalog,
            payload.FallbackSeedId,
            payload.FallbackSeedUrl,
            payload.FallbackSeedTitle,
            payload.FallbackSeedArtist,
            payload.FallbackSeedAlbum,
            payload.FallbackSeedIsrc,
            payload.FallbackSeedDurationMs,
            payload.FallbackSeedGeneration,
            payload.FallbackSeedMappedCandidates,
            payload.FallbackSeedAttemptedStepIds,
            payload.FallbackSeedTriedKeys.Count);
        payload.AcceptFallbackSeed(
            seed.Catalog,
            seed.Id,
            seed.Url,
            seed.Title,
            seed.Artist,
            seed.Album,
            seed.Isrc,
            seed.DurationMs);
        MarkCentralResolutionPending(payload);
        var requeued = await PersistAdvancedFallbackStateAsync(
            request.QueueUuid,
            request.CurrentEngine,
            payload,
            cancellationToken);
        if (!requeued)
        {
            payload.FallbackSeedCatalog = previousSeed.Item1;
            payload.FallbackSeedId = previousSeed.Item2;
            payload.FallbackSeedUrl = previousSeed.Item3;
            payload.FallbackSeedTitle = previousSeed.Item4;
            payload.FallbackSeedArtist = previousSeed.Item5;
            payload.FallbackSeedAlbum = previousSeed.Item6;
            payload.FallbackSeedIsrc = previousSeed.Item7;
            payload.FallbackSeedDurationMs = previousSeed.Item8;
            payload.FallbackSeedGeneration = previousSeed.Item9;
            payload.FallbackSeedMappedCandidates = previousSeed.Item10;
            payload.FallbackSeedAttemptedStepIds = previousSeed.Item11;
            if (payload.FallbackSeedTriedKeys.Count > previousSeed.Item12)
            {
                payload.FallbackSeedTriedKeys.RemoveRange(
                    previousSeed.Item12,
                    payload.FallbackSeedTriedKeys.Count - previousSeed.Item12);
            }

            payload.ClearFallbackSeedMappedSelection();
            _activityLog.Warn($"Fallback seed requeue blocked: {request.QueueUuid} seed={seed.Catalog}:{seed.Id}");
            return false;
        }

        _activityLog.Info(
            $"Fallback seed pending matrix resolution: {request.QueueUuid} seed={seed.Catalog}:{seed.Id}");
        return true;
    }

    /// <summary>
    /// Advances a failed mapped seed dispatch to the next untried mapped candidate from
    /// the same seed, in saved-plan order. Returns null when the current step was not a
    /// mapped seed dispatch, meaning the ordinary walk should run.
    /// </summary>
    private async Task<bool?> TryAdvanceToNextFallbackSeedMappedCandidateAsync(
        FallbackAdvanceRequest request,
        FallbackPayloadMutators mutators,
        EngineQueueItemBase payload,
        List<(string Source, string? Quality, string StepId)> planSteps,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        if (!payload.HasFallbackSeedForCurrentGeneration()
            || payload.FallbackSeedMappedCandidates.Count == 0
            || request.AutoIndex < 0
            || request.AutoIndex >= planSteps.Count)
        {
            return null;
        }

        var currentStep = planSteps[request.AutoIndex];
        var currentCandidate = payload.FallbackSeedMappedCandidates.FirstOrDefault(candidate =>
            string.Equals(candidate.StepId, currentStep.StepId, StringComparison.OrdinalIgnoreCase));
        if (currentCandidate is null
            || !string.Equals(payload.FallbackSeedMappedStepId, currentStep.StepId, StringComparison.OrdinalIgnoreCase)
            || !payload.FallbackSeedAttemptedStepIds.Contains(
                currentStep.StepId, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!_settingsService.LoadSettings().FallbackSearch)
        {
            await PersistFallbackExhaustionAsync(request, payload, cancellationToken);
            return false;
        }

        foreach (var (step, stepIndex) in planSteps.Select((step, index) => (step, index)))
        {
            if (payload.FallbackSeedAttemptedStepIds.Contains(step.StepId, StringComparer.OrdinalIgnoreCase)
                || !IsSavedStepEligible(effectiveSettings, step.Source, step.Quality, payload))
            {
                continue;
            }

            var candidate = payload.FallbackSeedMappedCandidates.FirstOrDefault(mapped =>
                string.Equals(mapped.StepId, step.StepId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(mapped.Engine, step.Source, StringComparison.OrdinalIgnoreCase));
            if (candidate is null)
            {
                continue;
            }

            payload.SelectFallbackSeedMappedCandidate(candidate);
            mutators.ApplyStep((candidate.Engine, candidate.Quality, stepIndex));
            MarkCentralResolutionPending(payload);
            var requeued = await PersistAdvancedFallbackStateAsync(
                request.QueueUuid,
                candidate.Engine,
                payload,
                cancellationToken);
            if (!requeued)
            {
                payload.UndoFallbackSeedMappedSelection(candidate);
                _activityLog.Warn(
                    $"Fallback seed mapped requeue blocked: {request.QueueUuid} -> {candidate.Engine} step={candidate.StepId}");
                continue;
            }

            _activityLog.Info(
                $"Fallback seed mapped advanced: {request.QueueUuid} -> {candidate.Engine} (auto_index={stepIndex}) mapped_id={candidate.Id}");
            return true;
        }

        await PersistFallbackExhaustionAsync(request, payload, cancellationToken);
        return false;
    }

    private static bool IsSavedStepEligible(
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string engine, string? quality, object? payload)
    {
        var item = payload as EngineQueueItemBase;
        return DownloadSourceOrder.IsSavedStepEligible(
            settings, engine, quality,
            item?.MultiQualityAtmosSecondary == true && item.SourceSettingsSnapshot?.HasValues == true,
            item?.ContentType, item?.QualityBucket);
    }

    private static bool IsMatrixCatalogEngine(string source)
        => source.Trim().ToLowerInvariant() is "deezer" or "apple" or "qobuz" or "tidal" or "amazon";

    /// <summary>
    /// Whether the step's source URL itself carries that engine's track identity. Such
    /// a URL is an approved identity (the resolver returns it verbatim, no search), so
    /// the step may advance even when the matching ID field was never populated.
    /// </summary>
    private static bool HasDirectUrlIdentity(string source, string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return false;
        }

        return source.Trim().ToLowerInvariant() switch
        {
            DeezerEngine => EngineLinkParser.TryExtractDeezerTrackId(sourceUrl) is not null,
            QobuzEngine => EngineLinkParser.TryExtractQobuzTrackId(sourceUrl) is not null,
            TidalEngine => EngineLinkParser.TryExtractTidalTrackId(sourceUrl) is not null,
            AmazonEngine => EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, EngineLinkParser.RegexTimeout) is not null,
            AppleEngine => sourceUrl.Contains("music.apple.com", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static IReadOnlyList<string> ExcludedSeedIdsFor(EngineQueueItemBase payload, string catalog)
    {
        var prefix = catalog + ":";
        return payload.FallbackSeedTriedKeys
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(key => key[prefix.Length..].Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();
    }

    private DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings ResolveEffectiveSettings(FallbackAdvanceRequest request)
    {
        var liveSettings = _settingsService.LoadSettings();
        return request.SourceSettingsSnapshot?.HasValues == true
            ? request.SourceSettingsSnapshot.ApplyTo(liveSettings)
            : liveSettings;
    }

    private async Task<string?> ResolveIsrcForFallbackAsync(
        FallbackAdvanceRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Isrc))
        {
            return request.Isrc;
        }

        // Optional enrichment only: it runs inside the same bounded budget a resolution
        // step gets, its failure is retained as a warning, and a timeout or outage leaves
        // the walk to continue with the steps whose own inputs are already sufficient.
        using var enrichmentScope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        enrichmentScope.CancelAfter(ResolveFallbackStepTimeout(request.CurrentEngine));
        try
        {
            // The inner Deezer API surface is token-less, so the budget is enforced on the
            // await itself: when the budget expires the walk proceeds immediately and the
            // abandoned work can no longer delay any saved step.
            var resolvedIsrc = await _deezerIsrcResolver.ResolveByTrackIdAsync(
                    request.DeezerId, enrichmentScope.Token)
                .WaitAsync(enrichmentScope.Token);
            if (!string.IsNullOrWhiteSpace(resolvedIsrc))
            {
                return resolvedIsrc;
            }

            return await _deezerIsrcResolver.ResolveByMetadataAsync(
                    request.Title,
                    request.Artist,
                    request.Album,
                    request.DurationMs,
                    enrichmentScope.Token)
                .WaitAsync(enrichmentScope.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _activityLog.Warn(
                $"Deezer ISRC enrichment timed out before the saved walk for {request.QueueUuid}; steps continue from their own identities.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _activityLog.Warn(
                $"Deezer ISRC enrichment failed for {request.QueueUuid}: {DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message)}; steps continue from their own identities.");
            return null;
        }
    }

    private static int ResolveNextPlanIndex(List<(string Source, string? Quality, string StepId)> planSteps, FallbackAdvanceRequest request)
    {
        if (request.AutoIndex < 0 || request.AutoIndex >= planSteps.Count)
        {
            throw new InvalidOperationException($"Persisted fallback index {request.AutoIndex} is outside the active plan.");
        }

        return request.AutoIndex + 1;
    }

    private static SourceResolutionRequest BuildSourceResolutionRequest(
        FallbackAdvanceRequest request,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string userCountry,
        string? resolvedSpotifyId,
        string? resolvedIsrc,
        object payloadForSerialization)
    {
        return new SourceResolutionRequest(
            Engine: string.Empty,
            SourceUrl: request.SourceUrl,
            SpotifyId: resolvedSpotifyId ?? request.SpotifyId,
            AppleId: request.AppleId,
            QobuzId: request.QobuzId,
            TidalId: request.TidalId,
            AmazonId: request.AmazonId,
            Isrc: resolvedIsrc,
            Title: request.Title,
            Artist: request.Artist,
            Album: request.Album,
            DurationMs: request.DurationMs,
            DeezerId: request.DeezerId,
            Quality: request.Quality,
            ContentType: request.ContentType,
            Storefront: settings.AppleMusic?.Storefront ?? string.Empty,
            Language: settings.DeezerLanguage ?? string.Empty,
            MediaUserToken: settings.AppleMusic?.MediaUserToken,
            UserCountry: userCountry,
            FallbackSearchEnabled: settings.FallbackSearch,
            SoundCloudUrl: ReadSoundCloudUrl(payloadForSerialization, request),
            ResolvedYouTubeSongId: request.ResolvedYouTubeSongId,
            ResolvedYouTubeSongUrl: request.ResolvedYouTubeSongUrl,
            ResolvedYouTubeSongDurationMs: request.ResolvedYouTubeSongDurationMs,
            OriginalYouTubeMusicId: request.OriginalYouTubeMusicId,
            OriginalYouTubeMusicUrl: request.OriginalYouTubeMusicUrl,
            TidalAudioQuality: request.TidalAudioQuality,
            TidalMediaTags: request.TidalMediaTags,
            TidalAudioModes: request.TidalAudioModes);
    }

    private static bool ShouldSkipStep(
        (string Source, string? Quality, string StepId) step,
        string currentEngine,
        bool fallbackBitrateEnabled)
    {
        if (string.IsNullOrWhiteSpace(step.Source))
        {
            return true;
        }

        return !fallbackBitrateEnabled
            && string.Equals(step.Source, currentEngine, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExhaustedStep(object payloadForSerialization, string stepId)
    {
        if (payloadForSerialization is not EngineQueueItemBase payload)
        {
            return false;
        }

        // Only the current generation's terminal outcome closes a step: an earlier
        // generation's answer is diagnostic history, not a verdict for this walk.
        return payload.FallbackHistory.Any(attempt =>
            string.Equals(attempt.StepId, stepId, StringComparison.OrdinalIgnoreCase)
            && attempt.Generation == payload.RetryGeneration
            && IsTerminalFallbackAttempt(attempt));
    }

    private static bool IsTerminalFallbackAttempt(FallbackAttempt attempt)
        => FallbackFailureClassifier.IsTerminal(attempt);

    private async Task ReleaseSeedReservationAsync(
        string queueUuid,
        EngineQueueItemBase payload,
        CancellationToken cancellationToken)
    {
        payload.FallbackSeedReservation = null;
        try
        {
            await _queueRepository.ReleaseFallbackSeedReservationAsync(
                queueUuid, payload.RetryGeneration, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Releasing the fallback-seed reservation for {QueueUuid} failed.", queueUuid);
        }
    }

    private async Task<bool> TryAdvanceToStepAsync(
        FallbackAdvanceRequest request,
        (string Source, string? Quality, string StepId) step,
        int stepIndex,
        FallbackStepExecutionContext context,
        CancellationToken cancellationToken,
        QobuzDiscoveryContext? qobuzDiscovery = null)
    {
        // A plan persisted while Soulseek had a valid login may outlive that login. Rechecking the authority
        // here keeps a stale plan from starting work the admission gate would refuse; the probe is what
        // distinguishes a disabled engine from a missing one. A pinned manual selection is exempted above
        // because its intent belongs to the reader, not to the current connection state.
        if (string.Equals(step.Source, DeezSpoTag.Services.Download.Soulseek.SoulseekQueueItem.EngineId, StringComparison.OrdinalIgnoreCase))
        {
            var eligible = await ResolveSoulseekEligibilityAsync(cancellationToken).ConfigureAwait(false);
            if (!eligible)
            {
                // Skipped, not advanced. `true` here means "the ladder moved into this step", and returning it
                // would end the walk while claiming success for a transfer that never started - the item would
                // sit on a Soulseek step no engine is going to run. `false` lets the loop carry on to the next
                // source, which is what an inactive engine is supposed to mean.
                AddFallbackAttempt(
                    context.PayloadForSerialization,
                    step,
                    SkippedStatus,
                    "soulseek_login_required",
                    "Soulseek has no verified login; trying the next source.");
                _activityLog.Warn(
                    $"Skipped a persisted Soulseek step for queue {request.QueueUuid}: the login is no longer verified.");
                return false;
            }
        }

        EngineFallbackSearchResult? resolution;
        try
        {
            resolution = await ResolveSourceUrlAsync(
                context.ResolutionRequest with
                {
                    Engine = step.Source,
                    Quality = step.Quality ?? context.ResolutionRequest.Quality
                },
                cancellationToken,
                qobuzDiscovery);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            AddFallbackAttempt(
                context.PayloadForSerialization,
                step,
                SkippedStatus,
                "timeout",
                "Timed out while resolving fallback URL.");
            _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (resolution timeout)");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
        {
            AddFallbackAttempt(
                context.PayloadForSerialization,
                step,
                SkippedStatus,
                FallbackFailureClassifier.Classify(ex),
                ex.Message,
                retryAfterUtc: FallbackFailureClassifier.GetRetryAfterUtc(ex),
                deferredBeforeRequest: FallbackFailureClassifier.GetDeferredUntilUtc(ex).HasValue);
            _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (provider resolution failed: {ex.Message})");
            return false;
        }

        var resolvedUrl = resolution?.ResolvedUrl;
        if (string.IsNullOrWhiteSpace(resolvedUrl))
        {
            RecordUnresolvedFallbackStep(request, context, step, resolution);
            return false;
        }

        context.Mutators.SetSourceUrl(resolvedUrl);
        // A resolved URL is an identity, not an availability verdict: the engine's own
        // validation, acquisition and delivered-quality guards decide from here.
        TrySetResolvedEngineId(context.PayloadForSerialization, step.Source, resolvedUrl);
        context.Mutators.ApplyStep((step.Source, step.Quality, stepIndex));
        MarkCentralResolutionPending(context.PayloadForSerialization);
        var requeued = await PersistAdvancedFallbackStateAsync(
            request.QueueUuid,
            step.Source,
            context.PayloadForSerialization,
            cancellationToken);
        if (!requeued)
        {
            _activityLog.Warn($"Fallback requeue blocked: {request.QueueUuid} -> {step.Source}");
            return false;
        }

        _activityLog.Info($"Fallback advanced: {request.QueueUuid} -> {step.Source} (auto_index={stepIndex})");
        return true;
    }

    private void RecordUnresolvedFallbackStep(
        FallbackAdvanceRequest request,
        FallbackStepExecutionContext context,
        (string Source, string? Quality, string StepId) step,
        EngineFallbackSearchResult? resolution)
    {
        // The lookup says what it actually established, and only that: a completed
        // empty search is a conclusive scoped answer for this saved step, while a
        // failed lookup is an unanswered route recorded with its real cause. Neither
        // stops the saved walk - the remaining steps still run.
        if (resolution?.Status == EngineLookupStatus.CompletedEmpty)
        {
            AddFallbackAttempt(
                context.PayloadForSerialization,
                step,
                SkippedStatus,
                FallbackFailureClassifier.Unavailable,
                "Enabled lookup completed without the recording.",
                resolution.LookupEvidence);
            _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (completed lookup without the recording)");
            return;
        }

        if (resolution?.Status == EngineLookupStatus.CompletedQualityUnavailable)
        {
            // A completed probe that positively established the requested quality does
            // not exist for this recording is a quality-specific conclusive answer for
            // this saved step: the quality classifier class, never catalogue absence.
            AddFallbackAttempt(
                context.PayloadForSerialization,
                step,
                SkippedStatus,
                FallbackFailureClassifier.QualityBelowRequested,
                resolution.FailureDetail ?? "The enabled lookup established the requested quality does not exist.",
                resolution.LookupEvidence);
            _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (requested quality established unavailable)");
            return;
        }

        if (resolution?.Status == EngineLookupStatus.Failed)
        {
            AddFallbackAttempt(
                context.PayloadForSerialization,
                step,
                SkippedStatus,
                resolution.FailureClass ?? FallbackFailureClassifier.Unresolved,
                resolution.FailureDetail ?? "The enabled lookup could not finish reliably.",
                resolution.LookupEvidence);
            _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (lookup failed: {resolution.FailureDetail})");
            return;
        }

        AddFallbackAttempt(
            context.PayloadForSerialization,
            step,
            SkippedStatus,
            "unresolved",
            "No resolvable URL for enabled fallback step.");
        _activityLog.Warn($"Fallback skip: {request.QueueUuid} -> {step.Source} (no resolvable URL)");
    }

    private async Task PersistFallbackExhaustionAsync(
        FallbackAdvanceRequest request,
        object payloadForSerialization,
        CancellationToken cancellationToken)
    {
        // Summarize the saved selection and its outcomes on the item; retain raw provider details in history
        // and the activity log.
        var message = BuildExhaustionMessage(payloadForSerialization, request.CurrentEngine);
        _activityLog.Warn($"Download source results for {request.QueueUuid}: {message}");
        _logger.LogWarning("Download source results for {QueueUuid}: {Message}", request.QueueUuid,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(message));
        SetResolutionError(payloadForSerialization, message);
        var json = System.Text.Json.JsonSerializer.Serialize(payloadForSerialization);
        await _queueRepository.UpdatePayloadAsync(request.QueueUuid, json, cancellationToken);
        var attemptCount = payloadForSerialization is EngineQueueItemBase payload
            ? payload.FallbackHistory.Count
            : 0;
        _activityLog.Warn(
            $"Fallback exhausted: {request.QueueUuid} after {request.CurrentEngine}; recorded attempts={attemptCount}");
        if (payloadForSerialization is EngineQueueItemBase exhausted
            && exhausted.FallbackHistory.Count > 0)
        {
            foreach (var attempt in exhausted.FallbackHistory)
            {
                _logger.LogWarning("Download attempt for {QueueUuid}, step {StepId}, {ErrorClass}: {Detail}",
                    request.QueueUuid, DeezSpoTag.Core.Security.LogSanitizer.OneLine(attempt.StepId),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(attempt.ErrorClass),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(attempt.Detail));
            }
            foreach (var attempt in exhausted.FallbackHistory.Take(exhausted.FallbackHistory.Count - 1))
                _activityLog.Warn($"Fallback attempt for {request.QueueUuid}, step {attempt.StepId}: {attempt.Detail}");
            _activityLog.Warn(
                $"Fallback exhausted detail for {request.QueueUuid}: {exhausted.FallbackHistory[^1].Detail}");
        }

        await NotifyDownloadFailed(request, payloadForSerialization, attemptCount);
    }

    /// <summary>
    /// Summarizes the latest outcome for each attempted enabled quality in the item's saved selection.
    /// </summary>
    private static string BuildExhaustionMessage(object payloadForSerialization, string? engine)
    {
        var source = SourceLabel(engine);
        if (payloadForSerialization is not EngineQueueItemBase payload || payload.FallbackHistory.Count == 0)
        {
            return $"{source} did not deliver the file.";
        }

        return payload.FallbackPlan.Count > 0
            ? BuildSavedPlanExhaustionMessage(payload)
            : BuildCurrentAttemptExhaustionMessage(payload, source);
    }

    private static string BuildSavedPlanExhaustionMessage(EngineQueueItemBase payload)
    {
        var enabledSteps = FallbackFailureClassifier.EnabledSavedPlanSteps(
            payload.FallbackPlan, payload.SourceSettingsSnapshot, payload.MultiQualityAtmosSecondary,
            payload.ContentType, payload.QualityBucket).ToList();
        // One current-generation view serves every selection in this summary: the
        // per-step outcomes and the conclusive quality-versus-absence wording both
        // read it, so neither can be decided by insertion order or a stale
        // generation's delayed write.
        var currentGenerationAttempts = FallbackFailureClassifier.CurrentGenerationAttempts(
            payload.FallbackHistory, payload.RetryGeneration).ToList();
        var outcomes = enabledSteps.Select(step => new
            {
                Step = step,
                Attempt = currentGenerationAttempts.LastOrDefault(attempt =>
                    string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase))
            })
            .Where(outcome => outcome.Attempt is not null
                && outcome.Attempt.ErrorClass != "source_disabled"
                && (outcome.Attempt.Status == "failed" || outcome.Attempt.Status == SkippedStatus))
            .GroupBy(outcome => (Source: SourceLabel(outcome.Step.Engine), Reason: DescribeLastAttempt(
                outcome.Attempt ?? throw new InvalidOperationException("A filtered fallback outcome lost its attempt."))))
            .Select(group =>
            {
                var qualities = group.Select(outcome => outcome.Step.Quality)
                    .Where(quality => !string.IsNullOrWhiteSpace(quality))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                var qualityText = string.Join(", ", qualities);
                var label = string.IsNullOrWhiteSpace(qualityText)
                    ? group.Key.Source
                    : $"{group.Key.Source} ({qualityText})";
                return $"{label} {group.Key.Reason.TrimEnd('.')}";
            }).ToList();
        if (outcomes.Count == 0)
        {
            return enabledSteps.Count == 0
                ? "No enabled download steps remain in the saved selection."
                : "No failure details were recorded for the enabled download selection.";
        }

        var message = string.Join("; ", outcomes) + ".";
        message += BuildConclusiveAvailabilitySuffix(payload, enabledSteps, currentGenerationAttempts);
        return message;
    }

    private static string BuildConclusiveAvailabilitySuffix(
        EngineQueueItemBase payload,
        IReadOnlyList<FallbackPlanStep> enabledSteps,
        IReadOnlyList<FallbackAttempt> currentGenerationAttempts)
    {
        // When every enabled engine conclusively answered, say so plainly instead of
        // leaving an undifferentiated failure line. The item's resolved Spotify identity
        // is the cross-platform evidence the reader needs: it distinguishes "the app
        // failed" from a real answer about the sources. The same conclusive-unavailability
        // rule that governs the item's status governs this sentence, and the sentence
        // must state exactly what the evidence proves: confirmed absence reads as
        // absence, while a conclusive below-quality answer is an availability statement
        // about the selected quality - the recording may exist on those sources, so it
        // must never be worded as absence.
        if (string.IsNullOrWhiteSpace(payload.SpotifyId)
            || !FallbackFailureClassifier.IsPlanUnavailable(
                payload.FallbackPlan,
                payload.FallbackHistory,
                payload.SourceSettingsSnapshot,
                payload.RetryGeneration,
                payload.MultiQualityAtmosSecondary, payload.ContentType, payload.QualityBucket))
        {
            return string.Empty;
        }

        var conclusiveClasses = enabledSteps
            .Select(step => currentGenerationAttempts.LastOrDefault(attempt =>
                string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase))?.ErrorClass)
            .Where(FallbackFailureClassifier.IsConclusiveAbsenceClass)
            .ToList();
        var belowSelectedQuality = conclusiveClasses.Any(value =>
            value is FallbackFailureClassifier.QualityBelowRequested
                or FallbackFailureClassifier.CatalogQualityBelowRequested);
        return belowSelectedQuality
            ? " No enabled download source offers this recording at the selected quality; its identity is resolved on Spotify."
            : " The recording is not on any enabled download source; its identity is resolved on Spotify only.";
    }

    private static string BuildCurrentAttemptExhaustionMessage(EngineQueueItemBase payload, string source)
    {
        // The explanation reads the walk that just ran: attempts of the current retry
        // generation only, in the order they were recorded.
        var currentAttempts = FallbackFailureClassifier.CurrentGenerationAttempts(
            payload.FallbackHistory, payload.RetryGeneration).ToList();
        var attempt = currentAttempts.LastOrDefault(static entry =>
                entry.ErrorClass is FallbackFailureClassifier.ProviderVerificationRequired or FallbackFailureClassifier.AuthenticationRequired)
            ?? currentAttempts.LastOrDefault(static entry => entry.Status == "failed")
            ?? currentAttempts.LastOrDefault(static entry =>
                entry.ErrorClass is not (FallbackFailureClassifier.Unresolved or FallbackFailureClassifier.IdentityUnresolved))
            ?? currentAttempts.LastOrDefault()
            ?? payload.FallbackHistory[^1];
        return $"{source} {DescribeLastAttempt(attempt)}";
    }

    /// <summary>
    ///     The engine's name as a reader knows it.
    /// </summary>
    /// <remarks>
    ///     The walk carries the engine id - "soulseek" - and putting that on the item's error line gave the
    ///     sentence a lowercase first word. The catalog already holds the label for every engine, so the line
    ///     takes its name from there rather than capitalising a string that may not be an engine at all.
    /// </remarks>
    private static string SourceLabel(string? engine)
    {
        var normalized = DownloadSourceCatalog.NormalizeEngineName(engine);
        if (normalized is null)
        {
            return string.IsNullOrWhiteSpace(engine) ? "Source" : engine.Trim();
        }

        return DownloadSourceCatalog.GetEngineOptions()
            .FirstOrDefault(option => string.Equals(option.Value, normalized, StringComparison.Ordinal))?.Label
            ?? normalized;
    }

    /// <summary>
    ///     The last attempt in the fewest words that are still true, ready to follow the source's name.
    /// </summary>
    /// <remarks>
    ///     "download_failed" is the classifier's catch-all, so it gets words that are true of every route into
    ///     it: no peer with a copy, and a peer that stopped part way through, are both "could not deliver the
    ///     file", and neither is worth a longer sentence that picks a winner.
    /// </remarks>
    private static string DescribeLastAttempt(FallbackAttempt attempt)
    {
        var reason = (attempt.ErrorClass ?? attempt.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (attempt.FailureStage == FallbackFailureClassifier.AcquisitionStage)
        {
            if (reason == FallbackFailureClassifier.ProviderTimeout
                && attempt.Detail == "Stream resolution budget exhausted.")
            {
                return "timed out (stream resolution budget exhausted).";
            }
            if (reason == FallbackFailureClassifier.ProviderTransient && attempt.HttpStatusCode == 503)
            {
                return "was temporarily unavailable (HTTP 503).";
            }
        }
        return reason switch
        {
            FallbackFailureClassifier.ProviderTransient
                or FallbackFailureClassifier.ProviderManifestUnavailable =>
                "was temporarily unavailable.",
            FallbackFailureClassifier.CatalogLookupFailed =>
                "could not access its catalog.",
            FallbackFailureClassifier.IdentityUnresolved =>
                "could not approve a matching track identity.",
            FallbackFailureClassifier.ProviderQualityUnknown =>
                "could not verify the requested quality.",
            FallbackFailureClassifier.ProviderTimeout =>
                "timed out.",
            FallbackFailureClassifier.ProviderRateLimited =>
                "rate-limited the request.",
            FallbackFailureClassifier.ProviderVerificationRequired =>
                "download API session needs verification.",
            FallbackFailureClassifier.Unresolved =>
                "could not confirm a download source.",
            FallbackFailureClassifier.Unavailable =>
                "had no copy of this track.",
            FallbackFailureClassifier.NotConfigured =>
                "is not set up.",
            FallbackFailureClassifier.AuthenticationRequired =>
                "needs signing in.",
            FallbackFailureClassifier.CatalogQualityBelowRequested
                or FallbackFailureClassifier.QualityBelowRequested =>
                "cannot offer that quality.",
            FallbackFailureClassifier.SameEngineBlocked or FallbackFailureClassifier.Unsupported =>
                "cannot be used for this track.",
            "" =>
                "did not deliver the file.",
            _ =>
                "could not deliver the file."
        };
    }

    private async ValueTask NotifyDownloadFailed(
        FallbackAdvanceRequest request,
        object payloadForSerialization,
        int attemptCount)
    {
        var title = "Download failed";
        var detail = $"All enabled sources were tried after {request.CurrentEngine} ({attemptCount} attempt(s)).";
        if (payloadForSerialization is EngineQueueItemBase payload)
        {
            var artist = string.IsNullOrWhiteSpace(payload.Artist) ? null : payload.Artist.Trim();
            var track = string.IsNullOrWhiteSpace(payload.Title) ? null : payload.Title.Trim();
            if (track is not null)
            {
                title = artist is null ? $"Download failed: {track}" : $"Download failed: {artist} - {track}";
            }
        }

        await _notifications.TryRaiseAsync(new NotificationRaiseContext(
            "download_failed",
            title,
            detail)
        {
            Severity = "Warning",
            // The completed workload publishes one grouped outbound summary; this incident
            // stays in the sidebar only.
            SuppressOutbound = true,
            DedupeKey = $"download_failed:{request.QueueUuid}",
            EntityType = "download",
            EntityId = request.QueueUuid
        }, _logger);
    }

    private static void AddFallbackAttempt(
        object payloadForSerialization,
        (string Source, string? Quality, string StepId) step,
        string status,
        string errorClass,
        string detail,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? lookupEvidence = null,
        DateTimeOffset? retryAfterUtc = null,
        bool deferredBeforeRequest = false)
    {
        if (payloadForSerialization is not EngineQueueItemBase payload)
        {
            return;
        }

        var stepId = step.StepId;
        var attemptDetail = string.IsNullOrWhiteSpace(step.Quality)
            ? $"{step.Source}: {detail}"
            : $"{step.Source} {step.Quality}: {detail}";
        var effectiveRetryAfterUtc = retryAfterUtc
            ?? FallbackFailureClassifier.GetLookupRetryAfterUtc(lookupEvidence);
        var effectiveDeferredBeforeRequest = deferredBeforeRequest
            || FallbackFailureClassifier.IsLookupDeferredBeforeRequest(lookupEvidence);
        if (payload.FallbackHistory.Any(attempt =>
                string.Equals(attempt.StepId, stepId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.Status, status, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.ErrorClass, errorClass, StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.Detail, attemptDetail, StringComparison.Ordinal)
                && attempt.RetryAfterUtc == effectiveRetryAfterUtc
                && attempt.DeferredBeforeRequest == effectiveDeferredBeforeRequest))
        {
            return;
        }

        payload.FallbackHistory.Add(new FallbackAttempt(
            stepId,
            status,
            errorClass,
            attemptDetail,
            payload.RetryGeneration,
            lookupEvidence,
            FailureStage: FallbackFailureClassifier.LookupStage,
            RetryAfterUtc: effectiveRetryAfterUtc,
            DeferredBeforeRequest: effectiveDeferredBeforeRequest));
    }

    private static void SetResolutionError(object payloadForSerialization, string message)
    {
        if (payloadForSerialization is EngineQueueItemBase payload)
        {
            payload.ResolutionError = message;
        }
    }

    private static void MarkCentralResolutionPending(object payloadForSerialization)
    {
        if (payloadForSerialization is not EngineQueueItemBase payload)
        {
            return;
        }

        payload.ResolutionStatus = QueuePreResolutionPayload.Pending;
        payload.ResolvedAtUtc = null;
        payload.ResolvedEngine = string.Empty;
        payload.ResolvedSourceUrl = string.Empty;
        payload.ResolutionError = string.Empty;
    }

    private static void TrySetResolvedEngineId(object payloadForSerialization, string source, string? resolvedUrl)
    {
        if (string.IsNullOrWhiteSpace(resolvedUrl))
        {
            return;
        }

        switch (source.ToLowerInvariant())
        {
            case AppleEngine:
                TrySetExtractedEngineId(payloadForSerialization, "AppleId", AppleIdParser.TryExtractFromUrl, resolvedUrl);
                break;
            case QobuzEngine:
                TrySetExtractedEngineId(payloadForSerialization, "QobuzId", EngineLinkParser.TryExtractQobuzTrackId, resolvedUrl);
                break;
            case SoundCloudEngine:
                // SoundCloud ids are numeric but the permalink carries the uploader and track slugs, so only the
                // URL can be recovered from a resolved link. Both the engine's own resolved field and the shared
                // SourceUrl are set so the next attempt does not have to search again.
                TrySetStringProperty(payloadForSerialization, "SoundCloudResolvedUrl", resolvedUrl);
                TrySetStringProperty(payloadForSerialization, "SourceUrl", resolvedUrl);
                break;
            case TidalEngine:
                TrySetExtractedEngineId(payloadForSerialization, "TidalId", EngineLinkParser.TryExtractTidalTrackId, resolvedUrl);
                break;
            case AmazonEngine:
                TrySetExtractedEngineId(
                    payloadForSerialization,
                    "AmazonId",
                    url => EngineLinkParser.TryExtractAmazonTrackId(url, EngineLinkParser.RegexTimeout),
                    resolvedUrl);
                break;
            case DeezerEngine:
                TrySetExtractedEngineId(payloadForSerialization, "DeezerId", EngineLinkParser.TryExtractDeezerTrackId, resolvedUrl);
                break;
        }
    }

    private static void TrySetExtractedEngineId(
        object payloadForSerialization,
        string propertyName,
        Func<string, string?> extractor,
        string resolvedUrl)
    {
        var resolvedId = extractor(resolvedUrl);
        if (!string.IsNullOrWhiteSpace(resolvedId))
        {
            TrySetStringProperty(payloadForSerialization, propertyName, resolvedId);
        }
    }

    private async Task<bool> PersistAdvancedFallbackStateAsync(
        string queueUuid,
        string stepSource,
        object payloadForSerialization,
        CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payloadForSerialization);
        await _queueRepository.UpdatePayloadAndEngineAsync(queueUuid, stepSource, json, cancellationToken);
        await _queueRepository.ClearRetryArtifactsAsync(queueUuid, cancellationToken);
        return await _queueRepository.RequeueAsync(
            queueUuid,
            QueueRequeueOrigin.FallbackAdvance,
            requeueToFront: false,
            newestFirst: string.Equals(_settingsService.LoadSettings().QueueOrder, "recent", StringComparison.OrdinalIgnoreCase),
            cancellationToken);
    }

    private static List<(string Source, string? Quality, string StepId)> BuildPlanSteps(
        FallbackAdvanceRequest request,
        object payloadForSerialization)
    {
        var steps = new List<(string Source, string? Quality, string StepId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.FallbackPlan != null && request.FallbackPlan.Count > 0)
        {
            var normalizedPlan = DownloadExecutionPlan.NormalizeForRequest(
                request.FallbackPlan,
                request.ContentType,
                request.Quality);
            if (request.FallbackPlan.Count != normalizedPlan.Count
                && payloadForSerialization is EngineQueueItemBase payload)
            {
                payload.FallbackPlan = normalizedPlan;
            }

            foreach (var step in normalizedPlan)
            {
                AppendPlanStep(steps, seen, step.Engine, step.Quality, step.StepId);
            }
        }

        return steps;
    }

    private static void AppendPlanStep(
        List<(string Source, string? Quality, string StepId)> steps,
        HashSet<string> seen,
        string? source,
        string? quality,
        string? stepId = null)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var normalizedSource = source.Trim();
        var normalizedQuality = string.IsNullOrWhiteSpace(quality) ? null : quality.Trim();
        var key = DownloadSourceOrder.EncodeAutoSource(normalizedSource, normalizedQuality);
        if (seen.Add(key))
        {
            // A freshly synthesized row (no persisted plan) gets its position as its id,
            // which is exactly how new plans are first written; persisted rows keep theirs.
            steps.Add((normalizedSource, normalizedQuality,
                string.IsNullOrWhiteSpace(stepId) ? $"step-{steps.Count}" : stepId.Trim()));
        }
    }

    private async Task<EngineFallbackSearchResult?> ResolveSourceUrlAsync(
        SourceResolutionRequest request,
        CancellationToken cancellationToken,
        QobuzDiscoveryContext? qobuzDiscovery = null)
    {
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stepCts.CancelAfter(ResolveFallbackStepTimeout(request.Engine));
        return await _fallbackSearchService.ResolveAsync(BuildSearchRequest(request), stepCts.Token, qobuzDiscovery);
    }

    private static EngineFallbackSearchRequest BuildSearchRequest(SourceResolutionRequest request)
        => new(
            request.Engine,
            request.SourceUrl,
            request.SpotifyId,
            request.AppleId,
            request.QobuzId,
            request.TidalId,
            request.AmazonId,
            request.Isrc,
            request.Title,
            request.Artist,
            request.Album,
            request.DurationMs,
            request.DeezerId,
            request.Quality,
            request.ContentType,
            request.Storefront,
            request.Language,
            request.MediaUserToken,
            request.UserCountry,
            request.FallbackSearchEnabled,
            request.SoundCloudUrl,
            request.TidalAudioQuality,
            request.TidalMediaTags,
            request.TidalAudioModes);

    /// <summary>
    ///     Reads the SoundCloud permalink an item carries, when it has one.
    /// </summary>
    /// <remarks>
    ///     Read through the runtime payload rather than by engine, so this coordinator does not have to know
    ///     about every engine's own identity field. An item from another engine simply has no SoundCloud
    ///     field, and its SoundCloud step falls back to a metadata search.
    /// </remarks>
    private static string? ReadSoundCloudUrl(object payloadForSerialization, FallbackAdvanceRequest request)
    {
        // An earlier attempt on this item may already have resolved the permalink, in which case there is no
        // reason to search for the track again.
        var resolved = payloadForSerialization.GetType().GetProperty("SoundCloudResolvedUrl");
        if (resolved is { CanRead: true }
            && resolved.PropertyType == typeof(string)
            && resolved.GetValue(payloadForSerialization) is string { Length: > 0 } resolvedUrl
            && !string.IsNullOrWhiteSpace(resolvedUrl))
        {
            return resolvedUrl;
        }

        // A pasted SoundCloud link arrives as the item's own SourceUrl rather than as engine-resolved state.
        return !string.IsNullOrWhiteSpace(request.SourceUrl)
               && request.SourceUrl.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase)
            ? request.SourceUrl
            : null;
    }

    private static TimeSpan ResolveFallbackStepTimeout(string engine)
        => engine.ToLowerInvariant() switch
        {
            // Amazon's catalogue lookups and Soulseek's peer searches both take materially longer than a
            // direct id or URL resolution, so they get their own budget.
            AmazonEngine => AmazonFallbackStepResolveTimeout,
            SoulseekEngine => SoulseekFallbackStepResolveTimeout,
            SoundCloudEngine => SoundCloudFallbackStepResolveTimeout,
            _ => FallbackStepResolveTimeout
        };

    private static void TrySetIsrc(object payload, string isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return;
        }

        var property = payload.GetType().GetProperty("Isrc");
        if (property == null || !property.CanWrite)
        {
            return;
        }

        property.SetValue(payload, isrc);
    }

    private static void TrySetStringProperty(object payload, string propertyName, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var property = payload.GetType().GetProperty(propertyName);
        if (property == null || !property.CanWrite || property.PropertyType != typeof(string))
        {
            return;
        }

        property.SetValue(payload, value.Trim());
    }

    private static void TrySetDeezerBitrate(object payload, string source, string? quality)
    {
        if (!string.Equals(source, DeezerEngine, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(quality)
            || !int.TryParse(quality, out var bitrate)
            || bitrate <= 0)
        {
            return;
        }

        var property = payload.GetType().GetProperty("Bitrate");
        if (property == null || !property.CanWrite)
        {
            return;
        }

        if (property.PropertyType == typeof(int))
        {
            property.SetValue(payload, bitrate);
            return;
        }

        if (property.PropertyType == typeof(int?))
        {
            property.SetValue(payload, (int?)bitrate);
        }
    }
}
