using System.Text.Json;
using System.Text.Json.Nodes;
using System.Linq;
using System.Buffers;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Core.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Deezer;

namespace DeezSpoTag.Web.Services;

public sealed class DownloadIntentService
{
    private sealed record EnqueuePreparation(
        DeezSpoTagSettings Settings,
        bool IsPodcastIntent,
        long? MetadataDestinationFolderId);

    private sealed record EnqueueRoutingState(
        string NormalizedPreferredEngine,
        bool IntentRequestsAuto,
        bool AppleOnlyRequired,
        List<string> AutoSources,
        string PreferredEngine,
        string? TargetQuality,
        PlatformLinkResult? Availability,
        bool UseAtmosStereoDual);

    private sealed record InitialContentRoutingState(
        bool ExplicitAtmosRequest,
        bool ExplicitStereoRequest,
        string? TargetQuality);

    private sealed record ResolvedEnqueueTarget(
        string Engine,
        string? SelectedQuality,
        int SelectedAutoIndex,
        bool AllowCrossEngineFallback,
        string AvailabilityWarning,
        (string Engine, string? SourceUrl, string Message, string MappingSource) Resolution,
        List<string> AutoSources);

    private sealed record PayloadIdentity(
        string? Isrc,
        string? DeezerTrackId,
        string? DeezerAlbumId,
        string? DeezerArtistId,
        string? SpotifyTrackId,
        string? SpotifyAlbumId,
        string? SpotifyArtistId,
        string? AppleTrackId,
        string? AppleAlbumId,
        string? AppleArtistId,
        string? QobuzTrackId,
        string? TidalTrackId,
        string? AmazonTrackId,
        string Engine,
        string? ContentType,
        int? DurationMs,
        string TrackTitle,
        string TrackArtist,
        string? TrackPrimaryArtist,
        string? Album,
        IReadOnlyList<string>? Genres,
        bool? Explicit,
        string? ReleaseDate,
        string? PayloadQuality,
        string? PayloadQualityBucket,
        string? RequestedAudioVariant,
        long? DestinationFolderId);

    private sealed record StandardPayloadContext(
        string SourceUrl,
        string CollectionType,
        string ContentType,
        List<string> AutoSources,
        int SelectedAutoIndex,
        List<FallbackPlanStep> FallbackPlan,
        string ReleaseDate,
        int DurationSeconds,
        long? DestinationFolderId,
        string QualityBucket);

    private sealed record AtmosEnqueueRequest(
        DownloadIntent Intent,
        DeezSpoTagSettings Settings,
        long? PrimaryDestinationFolderId,
        long? SecondaryDestinationFolderId,
        bool AllowQualityUpgrade,
        List<string> Queued,
        PlatformLinkResult? Availability,
        bool PreferIsrcOnly,
        IReadOnlyList<PlaylistTrackBlockRule>? BlockRules,
        string InitialStatus,
        CancellationToken CancellationToken,
        bool IsMultiQualitySecondary = false);

    private sealed record EnqueueItemContext(
        PayloadIdentity Identity,
        DeezSpoTagSettings Settings,
        IReadOnlyList<PlaylistTrackBlockRule>? BlockRules,
        bool AllowQualityUpgrade,
        int? RequestedQualityRank,
        bool QueueQualityUpgradeRequested,
        int RequestedRank,
        int? RequestedLocalQualityRank,
        bool LocalQualityUpgradeRequested);

    private sealed record EnqueueResolutionState(
        DeezSpoTagSettings Settings,
        EnqueueRoutingState Routing,
        ResolvedEnqueueTarget ResolvedTarget);

    private sealed record EnqueueFallbackRequest(
        DownloadIntent Intent,
        DeezSpoTagSettings Settings,
        string TargetEngine,
        string? Quality,
        bool MusicIntent,
        bool AllowCrossEngineFallback,
        bool UseAtmosStereoDual,
        List<string> AutoSources,
        PlatformLinkResult? Availability,
        bool SoulseekEligible);
    private sealed record DestinationRoutingResult(
        long? PrimaryDestinationFolderId,
        long? SecondaryDestinationFolderId,
        DownloadIntentResult? Failure);

    private sealed record IntentResolutionBootstrap(
        string SourceUrl,
        bool IsPodcastIntent,
        string? NormalizedDeezerId);

    private const string SpotifyPlatform = "spotify";
    private const string AutoService = "auto";
    private const string AtmosQuality = "atmos";
    private const string AtmosQualityUpper = "ATMOS";
    private const string TidalAtmosQuality = "DOLBY_ATMOS";
    private const string ApplePlatform = "apple";
    private const string DeezerPlatform = "deezer";
    private const string TidalPlatform = "tidal";
    private const string AmazonPlatform = "amazon";
    private const string QobuzPlatform = "qobuz";
    private const string SoulseekPlatform = "soulseek";
    private const string SoundCloudPlatform = "soundcloud";
    private const string TrackType = "track";
    private const string EpisodeType = "episode";
    private const string AlbumType = "album";
    private const string StereoType = "stereo";
    private const string EnglishUsLocale = "en-US";
    private const string SongsField = "songs";
    private const string PlatformLinkSpotifyKey = "platform-link-spotify";
    private const string AppleMusicDomain = "music.apple.com";
    private const string DeezerDomain = "deezer.com";
    private const string QobuzDomain = "qobuz.com";
    private const string AttributesField = "attributes";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly SearchValues<char> QueryFragmentSeparators = SearchValues.Create("?#");
    // Engines that carry a catalogue track identity. Soulseek is intentionally absent: a Soulseek result is
    // a peer filename, not a catalogue id, so there is no identity to resolve and nothing to persist here.
    // HasRequiredEngineIdentity falls through to true for it, and ResolvePayloadSourceIdForEngine returns
    // null, because the Soulseek engine resolves its own candidate at download time.
    private static readonly string[] AllIdentityEngines =
    {
        DeezerPlatform,
        SpotifyPlatform,
        ApplePlatform,
        QobuzPlatform,
        TidalPlatform,
        AmazonPlatform
    };
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DownloadOrchestrationService _orchestrationService;
    private readonly IDeezSpoTagListener _deezspotagListener;
    private readonly IServiceProvider _serviceProvider;
    private readonly ITrackIdentityResolver _trackIdentityResolver;
    private readonly QobuzTrackResolver _qobuzTrackResolver;
    private readonly ISpotifyIdResolver _spotifyIdResolver;
    private readonly IActivityLogWriter _activityLog;
    private readonly DeezerClient _deezerClient;
    private readonly AuthenticatedDeezerService _authenticatedDeezerService;
    private readonly TidalDownloadService _tidalDownloadService;
    private readonly AppleMusicCatalogService _appleCatalogService;
    private readonly AutoTag.ItunesMatcher _itunesMatcher;
    private readonly DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService _fallbackSearchService;
    private readonly LibraryRepository _libraryRepository;
    private readonly SpotifyMetadataService _spotifyMetadataService;
    private readonly SpotifyPathfinderMetadataClient _spotifyPathfinderClient;
    private readonly ArtistPageCacheRepository _artistPageCacheRepository;
    private readonly IDownloadTagSettingsResolver _downloadTagSettingsResolver;
    private readonly BoomplayMetadataService _boomplayMetadataService;
    private readonly AmazonMusicMetadataService _amazonMusicMetadataService;
    private readonly IDownloadApiHealthTracker _apiHealthTracker;
    private readonly DownloadDedupeService _dedupeService;
    private readonly IQueueIdentityPreparationCoordinator? _preparationCoordinator;
    private readonly ILogger<DownloadIntentService> _logger;
    private IReadOnlyDictionary<string, string>? _genreAliasMap;
    private IReadOnlyList<string>? _genreBlockList;
    private Func<string, bool>? _genreIsAtomic;
    private IReadOnlyList<GenreSpellingConventionOption> _genreSpellingConventions = [];
    private bool _genreTagNormalizationEnabled;

    public DownloadIntentService(
        ILogger<DownloadIntentService> logger,
        IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _queueRepository = serviceProvider.GetRequiredService<DownloadQueueRepository>();
        _settingsService = serviceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        _orchestrationService = serviceProvider.GetRequiredService<DownloadOrchestrationService>();
        _deezspotagListener = serviceProvider.GetRequiredService<IDeezSpoTagListener>();
        _trackIdentityResolver = serviceProvider.GetRequiredService<ITrackIdentityResolver>();
        _qobuzTrackResolver = serviceProvider.GetRequiredService<QobuzTrackResolver>();
        _spotifyIdResolver = serviceProvider.GetRequiredService<ISpotifyIdResolver>();
        _activityLog = serviceProvider.GetRequiredService<IActivityLogWriter>();
        _deezerClient = serviceProvider.GetRequiredService<DeezerClient>();
        _authenticatedDeezerService = serviceProvider.GetRequiredService<AuthenticatedDeezerService>();
        _tidalDownloadService = serviceProvider.GetRequiredService<TidalDownloadService>();
        _appleCatalogService = serviceProvider.GetRequiredService<AppleMusicCatalogService>();
        _fallbackSearchService = serviceProvider.GetRequiredService<DeezSpoTag.Services.Download.Fallback.EngineFallbackSearchService>();
        _itunesMatcher = serviceProvider.GetRequiredService<AutoTag.ItunesMatcher>();
        _libraryRepository = serviceProvider.GetRequiredService<LibraryRepository>();
        _spotifyMetadataService = serviceProvider.GetRequiredService<SpotifyMetadataService>();
        _spotifyPathfinderClient = serviceProvider.GetRequiredService<SpotifyPathfinderMetadataClient>();
        _artistPageCacheRepository = serviceProvider.GetRequiredService<ArtistPageCacheRepository>();
        _downloadTagSettingsResolver = serviceProvider.GetRequiredService<IDownloadTagSettingsResolver>();
        _boomplayMetadataService = serviceProvider.GetRequiredService<BoomplayMetadataService>();
        _amazonMusicMetadataService = serviceProvider.GetRequiredService<AmazonMusicMetadataService>();
        _apiHealthTracker = serviceProvider.GetRequiredService<IDownloadApiHealthTracker>();
        _dedupeService = serviceProvider.GetRequiredService<DownloadDedupeService>();
        // Optional: tests and lightweight hosts construct this service without the preparation
        // coordinator, in which case dispatch keeps its complete-matrix behavior.
        _preparationCoordinator = serviceProvider.GetService<IQueueIdentityPreparationCoordinator>();
        _logger = logger;
    }

    public async Task<string?> ResolveAmazonDeezerIdAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);

        await TryHydrateIntentFromAmazonAsync(intent, cancellationToken);
        return NormalizeDeezerTrackId(intent.DeezerId);
    }

    public Task<DownloadIntentResult> EnqueueAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken,
        bool preferIsrcOnly = false,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules = null,
        bool allowAutomaticSecondaryQuality = true,
        bool skipDownloadGate = false)
        => EnqueueCoreAsync(
            intent,
            preferIsrcOnly,
            allowManualQueueDuringEnrichment: false,
            blockRules,
            allowAutomaticSecondaryQuality,
            "queued",
            cancellationToken,
            skipDownloadGate);

    public Task<DownloadIntentResult> EnqueueManualAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken,
        bool preferIsrcOnly = false,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules = null)
        => EnqueueManualVisibleAsync(intent, cancellationToken, preferIsrcOnly, blockRules);

    public Task<DownloadIntentResult> EnqueueEnhancementBatchAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules = null)
        => EnqueueCoreAsync(
            intent,
            preferIsrcOnly: false,
            allowManualQueueDuringEnrichment: false,
            blockRules,
            allowAutomaticSecondaryQuality: false,
            "enhancement_held",
            cancellationToken);

    public async Task<DownloadIntentResult> EnqueueManualVisibleAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken,
        bool preferIsrcOnly = false,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules = null)
    {
        var gateFailure = await TryBlockByDownloadGateAsync(allowManualQueueDuringEnrichment: true, cancellationToken);
        if (gateFailure != null)
        {
            return gateFailure;
        }

        EnqueuePreparation preparation;
        try { preparation = await PrepareEnqueueAsync(intent, applyManualDownloadPreference: true, cancellationToken, deferRecordingMatch: true); }
        catch (InvalidOperationException ex) when (intent.SourceService is "ytmusic" or "youtube")
        {
            return new DownloadIntentResult { Success = false, Message = ex.Message, Engine = string.Empty,
                SkipReasonCodes = ["unresolved_engine_identity"], SkipReasons = [ex.Message] };
        }

        var profileValidation = await TryValidateEnqueueProfileAsync(intent, preparation, cancellationToken);
        if (profileValidation.Failure != null)
        {
            return profileValidation.Failure;
        }

        var routingFailure = TryValidateExplicitEngineRouting(intent, preparation);
        if (routingFailure != null)
        {
            return routingFailure;
        }

        var settings = preparation.Settings;
        var engine = ResolveVisibleQueueEngine(intent, settings, preparation.IsPodcastIntent);
        if (string.IsNullOrWhiteSpace(engine))
        {
            return new DownloadIntentResult
            {
                Success = false,
                Message = "No supported download engine is available for this item.",
                Engine = string.Empty,
                SkipReasonCodes = new List<string> { "engine_unavailable" },
                SkipReasons = new List<string> { "No supported download engine is available for this item." }
            };
        }

        var selectedQuality = ApplyResolvedQuality(
            intent,
            settings,
            engine,
            string.IsNullOrWhiteSpace(intent.Quality) ? ResolvePreferredQuality(settings, engine) : intent.Quality);
        selectedQuality = ResolveEnabledDownloadQuality(settings, engine, selectedQuality);
        var useMultiQuality = IsMultiQualityDualEnabled(settings.MultiQuality);
        var destinationRouting = await ResolveDestinationRoutingAsync(
            intent,
            settings,
            useMultiQuality,
            useAtmosStereoDual: useMultiQuality && IsMusicIntent(intent) && !IsVideoIntent(intent),
            engine,
            cancellationToken);
        if (destinationRouting.Failure != null)
        {
            return destinationRouting.Failure;
        }

        intent.DestinationFolderId = destinationRouting.PrimaryDestinationFolderId;
        intent.SecondaryDestinationFolderId = destinationRouting.SecondaryDestinationFolderId;
        intent.AlbumArtist = ResolveEffectiveAlbumArtist(
            intent.AlbumArtist,
            intent.Artist,
            settings.Tags?.SingleAlbumArtist != false);

        var payload = BuildVisiblePreResolutionPayload(intent, settings, engine, selectedQuality);
        var requestedQualityRank = ParseRequestedQualityRank(selectedQuality ?? intent.Quality);
        var queued = new List<string>();
        var enqueueDecision = await EnqueueItemAsync(
            payload,
            blockRules,
            intent.AllowQualityUpgrade,
            requestedQualityRank,
            initialStatus: "queued",
            cancellationToken,
            effectiveSettings: settings);
        if (!enqueueDecision.Success)
        {
            return new DownloadIntentResult
            {
                Success = false,
                Engine = engine,
                Skipped = 1,
                Message = enqueueDecision.Message,
                SkipReasonCodes = new List<string> { enqueueDecision.ReasonCode },
                SkipReasons = new List<string> { enqueueDecision.Message }
            };
        }

        var queueUuid = enqueueDecision.QueueUuid ?? payload.Id;
        queued.Add(queueUuid);
        NotifyQueueAdded(payload);
        await TryEnqueueVisibleAtmosSecondaryAsync(
            intent,
            settings,
            destinationRouting,
            blockRules,
            queued,
            cancellationToken);
        if (IsMusicIntent(intent))
        {
            _orchestrationService.MarkDownloadQueued();
        }

        return new DownloadIntentResult
        {
            Success = true,
            Engine = engine,
            Queued = queued,
            Message = $"Queued {queued.Count} item(s)."
        };
    }

    private async Task<DownloadIntentResult> EnqueueCoreAsync(
        DownloadIntent intent,
        bool preferIsrcOnly,
        bool allowManualQueueDuringEnrichment,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        bool allowAutomaticSecondaryQuality,
        string initialStatus,
        CancellationToken cancellationToken,
        bool skipDownloadGate = false)
    {
        var resolution = await TryPrepareEnqueueResolutionAsync(
            intent,
            preferIsrcOnly,
            allowManualQueueDuringEnrichment,
            allowAutomaticSecondaryQuality,
            sourceSettingsSnapshot: null,
            cancellationToken,
            skipDownloadGate);
        if (resolution.Failure != null)
        {
            return resolution.Failure;
        }

        var state = resolution.State!;
        var settings = state.Settings;
        var routing = state.Routing;
        var resolvedTarget = state.ResolvedTarget;
        var multiQuality = settings.MultiQuality;
        var useMultiQuality = IsMultiQualityDualEnabled(multiQuality);
        var engine = resolvedTarget.Engine;
        var selectedQuality = ApplyResolvedQuality(intent, settings, engine, resolvedTarget.SelectedQuality);
        selectedQuality = ResolveEnabledDownloadQuality(settings, engine, selectedQuality);
        var autoSources = resolvedTarget.AutoSources;
        var useAtmosStereoDual = routing.UseAtmosStereoDual;
        var allowCrossEngineFallback = resolvedTarget.AllowCrossEngineFallback;
        var isMusicIntent = IsMusicIntent(intent);
        var queued = new List<string>();
        var relatedQueueUuids = new List<string>();
        var skipReasonCodes = new List<string>();
        var skipReasons = new List<string>();
        if (IsAtmosSourceRequest(intent.ContentType, intent.Quality)
            && !IsVideoIntent(intent))
        {
            var queuedAtmosEngine = await TryEnqueueAtmosAsync(
                new AtmosEnqueueRequest(
                    intent,
                    settings,
                    PrimaryDestinationFolderId: null,
                    SecondaryDestinationFolderId: intent.DestinationFolderId,
                    intent.AllowQualityUpgrade,
                    queued,
                    routing.Availability,
                    preferIsrcOnly,
                    blockRules,
                    initialStatus,
                    cancellationToken));
            if (!string.IsNullOrWhiteSpace(queuedAtmosEngine))
            {
                _orchestrationService.MarkDownloadQueued();
                return new DownloadIntentResult
                {
                    Success = true,
                    Engine = queuedAtmosEngine,
                    Queued = queued,
                    Message = "Queued 1 item."
                };
            }

            return new DownloadIntentResult
            {
                Success = false,
                Engine = string.Empty,
                Message = "No enabled Atmos provider could resolve this track.",
                SkipReasonCodes = new List<string> { "atmos_unresolved" },
                SkipReasons = new List<string> { "No enabled Atmos provider could resolve this track." }
            };
        }

        var primaryFallback = BuildEnqueueFallbackInfo(new EnqueueFallbackRequest(
            intent,
            settings,
            engine,
            selectedQuality,
            isMusicIntent,
            allowCrossEngineFallback,
            useAtmosStereoDual,
            autoSources,
            routing.Availability,
            await ResolveSoulseekEligibilityAsync(cancellationToken).ConfigureAwait(false)));
        var fallbackPlan = primaryFallback.FallbackPlan;
        var selectedAutoIndex = primaryFallback.AutoIndex;

        if (fallbackPlan.Count > 0)
        {
            var planSummary = string.Join(" → ", fallbackPlan.Select(step =>
                string.IsNullOrWhiteSpace(step.Quality) ? step.Engine : $"{step.Engine}|{step.Quality}"));
            _activityLog.Info($"Fallback plan: start_index={selectedAutoIndex} steps=[{planSummary}]");
        }
        var requestedQualityRank = ParseRequestedQualityRank(selectedQuality ?? intent.Quality);
        var destinationRouting = await ResolveDestinationRoutingAsync(
            intent,
            settings,
            useMultiQuality,
            useAtmosStereoDual,
            engine,
            cancellationToken);
        if (destinationRouting.Failure != null)
        {
            return destinationRouting.Failure;
        }
        var primaryDestinationFolderId = destinationRouting.PrimaryDestinationFolderId;
        var secondaryDestinationFolderId = destinationRouting.SecondaryDestinationFolderId;
        intent.DestinationFolderId = primaryDestinationFolderId;
        intent.SecondaryDestinationFolderId = secondaryDestinationFolderId;

        intent.AlbumArtist = ResolveEffectiveAlbumArtist(
            intent.AlbumArtist,
            intent.Artist,
            settings.Tags?.SingleAlbumArtist != false);
        var payload = BuildVisiblePreResolutionPayload(intent, settings, engine, selectedQuality);
        payload.AutoIndex = primaryFallback.AutoIndex;
        payload.FallbackPlan = primaryFallback.FallbackPlan;
        payload.DestinationFolderId = primaryDestinationFolderId;
        payload.QualityBucket = useAtmosStereoDual ? StereoType : payload.QualityBucket;

        var enqueueDecision = await EnqueueItemAsync(
            payload,
            blockRules,
            intent.AllowQualityUpgrade,
            requestedQualityRank,
            initialStatus,
            cancellationToken,
            effectiveSettings: settings);
        var skipped = 0;
        if (enqueueDecision.Success)
        {
            var queueUuid = enqueueDecision.QueueUuid ?? payload.Id;
            queued.Add(queueUuid);
            NotifyQueueAdded(payload);
        }
        else
        {
            skipped = 1;
            RecordSkipReason(skipReasonCodes, skipReasons, relatedQueueUuids, enqueueDecision);
        }

        if (useAtmosStereoDual
            && !IsAtmosQuality(selectedQuality)
            && (enqueueDecision.Success || ShouldContinueWithSecondaryAfterPrimarySkip(enqueueDecision)))
        {
            await TryEnqueueVisibleAtmosSecondaryAsync(
                intent,
                settings,
                destinationRouting,
                blockRules,
                queued,
                cancellationToken);
        }

        if (queued.Count > 0)
        {
            _activityLog.Info($"Intent queued: engine={engine} count={queued.Count}");
            if (IsMusicIntent(intent))
            {
                _orchestrationService.MarkDownloadQueued();
            }
        }

        var message = queued.Count > 0 ? $"Queued {queued.Count} item(s)." : (skipReasons.FirstOrDefault() ?? "Nothing queued.");
        return new DownloadIntentResult
        {
            Success = queued.Count > 0,
            Engine = engine,
            Queued = queued,
            RelatedQueueUuids = relatedQueueUuids,
            Skipped = skipped,
            Message = message,
            SkipReasonCodes = skipReasonCodes,
            SkipReasons = skipReasons
        };
    }

    [ExcludeFromCodeCoverage]
    public async Task<QueuePreResolutionPayload.ResolutionResult> ResolveQueuedPayloadAsync(
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        var intent = BuildIntentForQueuedResolution(item);
        if (string.Equals(item.Engine, TidalPlatform, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.ContentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveQueuedTidalAtmosPayloadAsync(item, intent, cancellationToken);
        }

        var savedPlan = DownloadExecutionPlan.Read(payload);
        if (savedPlan.Count > 0)
        {
            return await ResolveQueuedPayloadFromSavedPlanAsync(
                item,
                intent,
                payload,
                savedPlan,
                cancellationToken);
        }

        var resolution = await TryPrepareEnqueueResolutionAsync(
            intent,
            preferIsrcOnly: false,
            allowManualQueueDuringEnrichment: false,
            allowAutomaticSecondaryQuality: false,
            QueueSourceSettingsSnapshot.ReadFromPayload(payload),
            cancellationToken);
        if (resolution.Failure != null)
        {
            return new QueuePreResolutionPayload.ResolutionResult(
                item.Engine,
                null,
                null,
                null,
                null,
                resolution.Failure.Message);
        }

        var state = resolution.State!;
        var target = state.ResolvedTarget;
        var selectedQuality = ApplyResolvedQuality(intent, state.Settings, target.Engine, target.SelectedQuality);
        selectedQuality = ResolveEnabledDownloadQuality(state.Settings, target.Engine, selectedQuality);
        var fallbackInfo = BuildEnqueueFallbackInfo(new EnqueueFallbackRequest(
            intent,
            state.Settings,
            target.Engine,
            selectedQuality,
            IsMusicIntent(intent),
            target.AllowCrossEngineFallback,
            state.Routing.UseAtmosStereoDual,
            target.AutoSources,
            state.Routing.Availability,
            await ResolveSoulseekEligibilityAsync(cancellationToken).ConfigureAwait(false)));

        // The matrix call applies its accepted candidates to the intent. If saved identities were
        // reused without candidate artwork, the existing catalogue-artwork lookup recovers the image
        // from a matched ID before the payload is built.
        var matrixResolution = await ResolveTrackIdentityMatrixAsync(
            intent,
            state.Settings,
            BuildIdentityTargetsForDownload(
                state.Settings,
                fallbackInfo.FallbackPlan
                    .Select(step => step.Engine)
                    .Append(target.Engine)),
            cancellationToken);
        var matrixOutcomes = BuildMatrixPlatformOutcomes(matrixResolution);
        await RecoverSavedIdentityDisplayArtworkAsync(intent, state.Settings, cancellationToken);

        var sourceUrl = ResolveSourceUrlFromIntentIdentity(intent, target.Engine)
            ?? target.Resolution.SourceUrl
            ?? intent.SourceUrl;
        ApplyResolvedSourceUrl(intent, sourceUrl);
        await PopulateIntentMetadataAsync(intent, state.Settings, resolvedDownloadTagSource: null, cancellationToken);

        var qobuzId = FirstNonEmpty(
            intent.QobuzId,
            TryExtractQobuzTrackId(sourceUrl)?.ToString(CultureInfo.InvariantCulture));
        var tidalId = FirstNonEmpty(
            intent.TidalId,
            TryExtractTidalTrackId(sourceUrl));
        var amazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, RegexTimeout);
        var resolvedEngine = string.IsNullOrWhiteSpace(target.Engine) ? item.Engine : target.Engine;
        var identityError = ValidateQueuedResolvedIdentity(
            resolvedEngine,
            sourceUrl,
            intent.DeezerId,
            intent.AppleId,
            qobuzId,
            tidalId,
            amazonId);
        if (!string.IsNullOrWhiteSpace(identityError))
        {
            return CreateResolutionResult(
                       item, intent, resolvedEngine, null, selectedQuality, fallbackInfo.AutoIndex, fallbackInfo.FallbackPlan, identityError,
                       qobuzId, tidalId, amazonId,
                       BuildResolvedQueueMetadata(intent),
                       null,
                       matrixOutcomes);
        }

        return CreateResolutionResult(
                   item, intent, resolvedEngine, sourceUrl, selectedQuality, fallbackInfo.AutoIndex, fallbackInfo.FallbackPlan, target.Resolution.Message,
                   qobuzId, tidalId, amazonId,
                   BuildResolvedQueueMetadata(intent),
                   null,
                   matrixOutcomes);
    }

    /// <summary>
    /// True when a saved-plan candidate came from a persisted direct id and the reconstructed
    /// intent already carries the full non-Qobuz identity matrix. In that state the only lookup
    /// the cross-platform matrix could still run is the optional Qobuz search; when the selected
    /// step is not Qobuz (or Qobuz is already mapped) that search must not gate acquisition.
    /// A step whose own saved (matrix) ID resolved the candidate likewise never waits for
    /// completion of unrelated missing platforms before audio dispatch.
    /// </summary>
    private static bool ShouldSkipCrossPlatformMatrixForDirectCandidate(
        DownloadIntent intent,
        FallbackPlanStep step,
        (string Engine, string? SourceUrl, string Message, string MappingSource) candidate)
    {
        if (!IsDirectMappedCandidate(candidate))
        {
            return false;
        }

        // YouTube-origin preparation establishes the recording identity itself, so its
        // one shared matrix attempt is admission work, not later dispatch completion.
        if (HasSavedIntentId(intent, step.Engine)
            && DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null)
        {
            return true;
        }

        var hasCompleteNonQobuzMatrix =
            !string.IsNullOrWhiteSpace(intent.SpotifyId)
            && !string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId))
            && !string.IsNullOrWhiteSpace(intent.AppleId)
            && !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(intent.TidalId))
            && !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId));
        if (!hasCompleteNonQobuzMatrix)
        {
            return false;
        }

        return !string.Equals(step.Engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(intent.QobuzId));
    }

    private static bool IsDirectMappedCandidate(
        (string Engine, string? SourceUrl, string Message, string MappingSource) candidate)
        => string.Equals(candidate.MappingSource, "direct", StringComparison.OrdinalIgnoreCase)
            || candidate.MappingSource.EndsWith("-id", StringComparison.OrdinalIgnoreCase);

    private static bool IsSavedStepEligible(
        DeezSpoTagSettings settings, string engine, string? quality, JsonObject payload)
    {
        return DownloadSourceOrder.IsSavedStepEligible(
            settings, engine, quality,
            IsAtmosSecondaryPayload(payload),
            ReadPayloadString(payload, "ContentType", "contentType"),
            ReadPayloadString(payload, "QualityBucket", "qualityBucket"));
    }

    private static bool IsAtmosSecondaryPayload(JsonObject payload)
    {
        var marker = payload["multiQualityAtmosSecondary"] ?? payload["MultiQualityAtmosSecondary"];
        return marker is JsonValue value && value.TryGetValue<bool>(out var secondary) && secondary
            && QueueSourceSettingsSnapshot.ReadFromPayload(payload)?.HasValues == true;
    }

    /// <summary>
    /// Whether this row belongs to the deferred Atmos path. Shared identity preparation and its
    /// dispatch changes serve the primary (stereo) path only; Atmos keeps its current behavior
    /// until it is designed to join.
    /// </summary>
    private static bool IsAtmosIntent(JsonObject payload)
        => IsAtmosSecondaryPayload(payload)
           || DeezSpoTag.Services.Download.Fallback.DownloadExecutionPlan.IsAtmosRequest(
               ReadPayloadString(payload, "ContentType", "contentType"),
               ReadPayloadString(payload, "Quality", "quality"));

    private async Task<QueuePreResolutionPayload.ResolutionResult> ResolveQueuedPayloadFromSavedPlanAsync(
        DownloadQueueItem item,
        DownloadIntent intent,
        JsonObject payload,
        List<FallbackPlanStep> savedPlan,
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(payload);
        if (snapshot?.HasValues == true)
        {
            settings = snapshot.ApplyTo(settings);
        }

        NormalizeEnqueueSettings(settings);
        var fallbackPlan = savedPlan;
        var startIndex = ResolveSavedPlanStartIndex(item, payload, fallbackPlan);

        var resolutionHistory = new List<FallbackAttempt>();
        // Catalog identity is recording-level work, independent of the quality step.
        // The matrix runs at most once per payload (see the recorded outcomes below);
        // this memo only shares that single pass inside one queue attempt.
        Task<TrackIdentityResolution?>? identityLookup = null;
        // A new attempt belongs to the CURRENT retry generation. Stamping 0 here made fresh
        // conclusive evidence invisible to the existing current-generation availability reducer.
        var currentGeneration = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        // A previously matrix-mapped seed selection resumes here without searching
        // again. A seed with no mapped candidates yet falls through to the ordinary
        // walk below, so the original matrix always keeps priority in this invocation.
        if (_settingsService.LoadSettings().FallbackSearch)
        {
            var resumedSeedSelection = TryResumeFallbackSeedMappedSelection(
                item, intent, payload, fallbackPlan, settings, startIndex, currentGeneration);
            if (resumedSeedSelection is not null)
            {
                return resumedSeedSelection;
            }
        }

        void RecordResolutionFailure(FallbackPlanStep step, string reason, string errorClass, Exception? failure = null)
        {
            var completedIdentity = identityLookup?.IsCompletedSuccessfully == true
                ? identityLookup.Result
                : null;
            PlatformIdentityCandidate? failedCandidate = null;
            if (completedIdentity is not null)
            {
                failedCandidate = completedIdentity.Candidates.LastOrDefault(candidate =>
                    !candidate.Accepted
                    && string.Equals(candidate.Platform, step.Engine, StringComparison.OrdinalIgnoreCase));
            }
            var evidence = failedCandidate?.LookupEvidence;
            var selected = FallbackFailureClassifier.SelectLookupFailure(evidence);
            if (errorClass == FallbackFailureClassifier.IdentityUnresolved
                && selected?.FailureClass is { } failureClass
                && !string.IsNullOrWhiteSpace(failureClass))
            {
                errorClass = failureClass;
            }
            // Only a typed, completed-negative answer from the matrix may become conclusive
            // absence for this engine's step. Unknown/unanswered results stay non-conclusive.
            if (errorClass == FallbackFailureClassifier.IdentityUnresolved
                && failedCandidate?.LookupStatus == DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty)
            {
                errorClass = FallbackFailureClassifier.Unavailable;
            }
            // Failed is a KNOWN recording whose acquisition failed. A 500/parser error while
            // resolving the identity is not an acquisition failure; without an accepted identity
            // for this engine it is an unanswered lookup, never the Failed product outcome.
            var hasAcceptedIdentity = completedIdentity is not null
                && completedIdentity.Candidates.Any(candidate =>
                    candidate.Accepted
                    && string.Equals(candidate.Platform, step.Engine, StringComparison.OrdinalIgnoreCase));
            if (errorClass == FallbackFailureClassifier.DownloadFailed && !hasAcceptedIdentity)
            {
                errorClass = FallbackFailureClassifier.CatalogLookupFailed;
            }
            var detail = selected is null
                ? $"{step.Engine} quality={step.Quality}: {reason}"
                : FallbackFailureClassifier.BuildLookupFailureDetail(step.Engine, step.Quality, evidence);
            var retryAfterUtc = FallbackFailureClassifier.GetLookupRetryAfterUtc(evidence);
            var deferredBeforeRequest = FallbackFailureClassifier.IsLookupDeferredBeforeRequest(evidence);
            if (failure is not null)
            {
                retryAfterUtc ??= FallbackFailureClassifier.GetRetryAfterUtc(failure);
                deferredBeforeRequest = deferredBeforeRequest
                    || FallbackFailureClassifier.GetDeferredUntilUtc(failure).HasValue;
            }

            resolutionHistory.Add(new FallbackAttempt(step.StepId, "skipped", errorClass,
                detail, Generation: currentGeneration, LookupEvidence: evidence,
                FailureStage: FallbackFailureClassifier.LookupStage,
                RetryAfterUtc: retryAfterUtc,
                DeferredBeforeRequest: deferredBeforeRequest));
        }

        Task<TrackIdentityResolution?> ResolveIdentityOnceAsync()
            => identityLookup ??= ResolveTrackIdentityMatrixAsync(intent, settings,
                BuildIdentityTargetsForDownload(settings, fallbackPlan.Select(step => step.Engine)), cancellationToken);

        // The original matrix runs at most once for this payload: only when no matrix
        // answer is recorded yet. IDs already on the intent are seeds for that pass,
        // never a substitute for it - a known Deezer (or source-platform) ID must not
        // suppress resolution of the other enabled platforms it can help identify.
        // The pass is needed only while at least one remaining enabled music step has
        // no identity URL of its own. Its typed outcomes travel on the result and are
        // persisted, so retries and restarts walk the saved IDs only and never re-ask
        // a catalog.
        var persistedMatrixOutcomes = QueuePreResolutionPayload.ReadMatrixOutcomes(payload);
        IReadOnlyList<MatrixPlatformOutcome>? capturedMatrixOutcomes = null;
        Exception? matrixFailure = null;
        MatrixPlatformOutcome? OutcomeFor(string engine)
            => (capturedMatrixOutcomes ?? persistedMatrixOutcomes)
                .FirstOrDefault(outcome => string.Equals(outcome.Platform, engine, StringComparison.OrdinalIgnoreCase));

        var currentStepHasIdentity = false;
        if (IsMusicIntent(intent))
        {
            var remainingEnabled = fallbackPlan
                .Skip(startIndex)
                .Where(step => IsMatrixCatalogEngine(step.Engine)
                               && IsSavedStepEligible(settings, step.Engine, step.Quality, payload))
                .ToList();
            var currentStep = startIndex >= 0 && startIndex < fallbackPlan.Count
                ? fallbackPlan[startIndex]
                : null;
            var currentStepEligible = currentStep is not null
                && IsSavedStepEligible(settings, currentStep.Engine, currentStep.Quality, payload);
            // A ready current step dispatches immediately: later platforms keep preparing in
            // the shared background flight instead of gating this acquisition.
            var currentHasIdentity = currentStepEligible
                && ResolveSourceUrlFromIntentIdentity(intent, currentStep!.Engine) is not null;
            currentStepHasIdentity = currentHasIdentity;
            var hasMissingEnabledIdentity = remainingEnabled.Any(step =>
                ResolveSourceUrlFromIntentIdentity(intent, step.Engine) is null);
            var currentEngineName = currentStep is null ? null : NormalizeEngineName(currentStep.Engine);
            var currentOutcome = currentEngineName is null
                ? null
                : QueuePreResolutionPayload.ReadMatrixOutcome(payload, currentEngineName);
            // A conclusive answer (found, completed negative, quality unavailable) is durable
            // evidence and is never searched again. Only absent/failed/unknown answers join
            // preparation.
            var currentConclusive = currentOutcome is not null
                && !string.Equals(currentOutcome.Status, MatrixPlatformOutcome.Failed, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(currentOutcome.Status, MatrixPlatformOutcome.Unknown, StringComparison.OrdinalIgnoreCase);
            var currentIsMissing = currentStepEligible
                && IsMatrixCatalogEngine(currentStep!.Engine)
                && !currentHasIdentity
                && !currentConclusive
                && !IsAtmosIntent(payload);
            if (currentIsMissing && _preparationCoordinator is not null)
            {
                // The current step has no identity: join the shared preparation for it and
                // wait only for that platform's answer (validated identity or classified
                // failure). A lower-priority saved ID never overtakes it, and a saved ID
                // for a later step never starts a competing full-matrix pass. Partial
                // evidence for another platform must not block this join.
                var identityLookupStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var revision = QueuePreResolutionPayload.EnsureRecordingRevision(payload);
                    var currentEngine = NormalizeEngineName(currentStep!.Engine);
                    var preparationRequest = BuildIdentityResolutionRequest(
                        intent, settings, new[] { currentEngine }, new[] { currentEngine });
                    var prepared = await _preparationCoordinator.PrepareAsync(
                        preparationRequest, revision, cancellationToken);
                    if (prepared is not null)
                    {
                        var applied = true;
                        if (_queueRepository is not null)
                        {
                            // Durable before dispatch: merged into the latest row so
                            // retries and restarts reuse it; a rejected merge never
                            // authorizes dispatch from an unconfirmed snapshot.
                            applied = await _queueRepository.MergeMatrixPreparationAsync(
                                item.QueueUuid,
                                revision,
                                new MatrixPreparationProgress(prepared, BuildMatrixPlatformOutcomes(prepared)),
                                cancellationToken);
                        }

                        if (applied)
                        {
                            if (_queueRepository is not null)
                            {
                                // Dispatch uses durable evidence re-read after the wait.
                                var durable = await _queueRepository.GetByUuidAsync(item.QueueUuid, cancellationToken);
                                var durablePayload = QueuePreResolutionPayload.ParseOrEmpty(durable?.PayloadJson);
                                ApplyDurableIdentity(intent, durablePayload);
                                capturedMatrixOutcomes = QueuePreResolutionPayload.ReadMatrixOutcomes(durablePayload);
                            }
                            else
                            {
                                ApplyResolvedIdentity(intent, prepared);
                                capturedMatrixOutcomes = BuildMatrixPlatformOutcomes(prepared);
                            }
                        }
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                           && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
                {
                    matrixFailure = ex;
                    _logger.LogWarning(ex, "Shared identity preparation for queued item {QueueUuid} failed; saved IDs alone decide this attempt.", item.QueueUuid);
                }
                finally
                {
                    RecordStageElapsed("identity_lookup", identityLookupStarted);
                }
            }
            else if (persistedMatrixOutcomes.Count == 0 && hasMissingEnabledIdentity && !currentHasIdentity)
            {
                var identityLookupStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var initialResolution = await ResolveIdentityOnceAsync();
                    capturedMatrixOutcomes = BuildMatrixPlatformOutcomes(initialResolution);
                    ApplyAcceptedCandidateIds(intent, initialResolution);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                           && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
                {
                    matrixFailure = ex;
                    _logger.LogWarning(ex, "Initial identity matrix for queued item {QueueUuid} failed; saved IDs alone decide this attempt.", item.QueueUuid);
                }
                finally
                {
                    RecordStageElapsed("identity_lookup", identityLookupStarted);
                }
            }
        }

        // Semantic identity-recovery stage, separate from the operational RetryGeneration:
        // after at least one retry, one bounded metadata pass targets still-missing,
        // non-conclusive plan IDs. Completion (and its evidence) is persisted, so no later
        // retry repeats it and a known ID is never searched again. Operational failures leave
        // the stage incomplete - they are never promoted into confirmed absence. A ready
        // current step is never delayed by recovery: it dispatches first, and recovery runs
        // on a later attempt only when the current step has no identity.
        if (IsMusicIntent(intent)
            && !currentStepHasIdentity
            && !IsAtmosIntent(payload)
            && !QueuePreResolutionPayload.IsMetadataRecoveryComplete(payload)
            && currentGeneration >= 1
            && persistedMatrixOutcomes.Count > 0)
        {
            var recoveryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await TryRunMetadataRecoveryPassAsync(item, intent, payload, settings, cancellationToken);
            }
            finally
            {
                RecordStageElapsed("metadata_recovery", recoveryStarted);
            }
        }

        string? lastSkipReason = null;
        for (var index = startIndex; index < fallbackPlan.Count; index++)
        {
            var step = fallbackPlan[index];
            if (string.IsNullOrWhiteSpace(step.Engine))
            {
                continue;
            }

            if (!IsSavedStepEligible(settings, step.Engine, step.Quality, payload))
            {
                lastSkipReason = "Engine or quality is disabled in the queue item's source settings.";
                RecordResolutionFailure(step, lastSkipReason, "source_disabled");
                continue;
            }

            // Audio dispatch is ID-only from here on: the matrix already decided which
            // platforms have this recording. A step with an approved ID downloads it
            // directly at the step's quality; a step without one is skipped with the
            // recorded matrix outcome and never triggers another catalog lookup.
            if (IsMatrixCatalogEngine(step.Engine) && IsMusicIntent(intent))
            {
                var directUrl = ResolveSourceUrlFromIntentIdentity(intent, step.Engine);
                if (directUrl is not null)
                {
                    // A saved ID for a lower-priority step never overtakes a higher-priority
                    // step that is unresolved (no ID and no conclusive answer). Later steps
                    // are still walked for their failure evidence, but nothing is dispatched
                    // past an unanswered higher-priority platform.
                    var unresolvedEarlier = fallbackPlan
                        .Skip(Math.Max(0, startIndex))
                        .Take(index - Math.Max(0, startIndex))
                        .FirstOrDefault(earlier =>
                            IsSavedStepEligible(settings, earlier.Engine, earlier.Quality, payload)
                            && IsMatrixCatalogEngine(earlier.Engine)
                            && ResolveSourceUrlFromIntentIdentity(intent, earlier.Engine) is null
                            && IsUnansweredMatrixStep(OutcomeFor(earlier.Engine), matrixFailure));
                    if (unresolvedEarlier is not null)
                    {
                        lastSkipReason =
                            $"{step.Engine} blocked behind unresolved higher-priority step {unresolvedEarlier.Engine}.";
                        RecordResolutionFailure(
                            step, lastSkipReason, FallbackFailureClassifier.IdentityUnresolved);
                        continue;
                    }

                    // Saved identities are reused without candidate artwork on matrix
                    // replay; recover catalogue artwork from a matched ID here too, as
                    // the admission path does.
                    await RecoverSavedIdentityDisplayArtworkAsync(intent, settings, cancellationToken);
                    return CreateResolutionResult(
                        item, intent, step.Engine, directUrl,
                        step.Quality, index, fallbackPlan, null, intent.QobuzId, intent.TidalId, intent.AmazonId,
                        fallbackHistory: resolutionHistory,
                        matrixOutcomes: capturedMatrixOutcomes);
                }

                var outcome = OutcomeFor(step.Engine);
                if (outcome is null && matrixFailure is not null)
                {
                    lastSkipReason = $"{step.Engine} matrix lookup failed: {matrixFailure.Message}";
                    RecordResolutionFailure(step, lastSkipReason,
                        FallbackFailureClassifier.Classify(matrixFailure), matrixFailure);
                    continue;
                }

                var errorClass = QueuePreResolutionPayload.MatrixOutcomeErrorClass(outcome);
                lastSkipReason = outcome?.Status switch
                {
                    MatrixPlatformOutcome.CompletedEmpty =>
                        $"{step.Engine} matrix lookup completed without this recording.",
                    MatrixPlatformOutcome.CompletedQualityUnavailable =>
                        $"{step.Engine} matrix established this recording without the requested quality.",
                    MatrixPlatformOutcome.Failed when outcome.LookupEvidence is not { Count: > 0 }
                        && !string.IsNullOrWhiteSpace(outcome.Detail) =>
                        // Legacy adapters carry no route evidence; keep the diagnosis
                        // wording ("tidal provider timed out: tidal-timeout") the old
                        // rejection path produced, beside the raw reason.
                        $"{step.Engine} {LegacyFailurePhrase(outcome.FailureClass)}: {outcome.Detail}",
                    MatrixPlatformOutcome.Failed when !string.IsNullOrWhiteSpace(outcome!.Detail) =>
                        outcome.Detail!,
                    _ => $"{step.Engine} has no matrix ID; skipping without a catalog search."
                };
                RecordResolutionFailure(step, lastSkipReason, errorClass);
                continue;
            }

            (string Engine, string? SourceUrl, string Message, string MappingSource) candidate;
            try
            {
                candidate = await ResolveIntentAsync(
                    intent,
                    step.Engine,
                    preferIsrcOnly: false,
                    preResolved: null,
                    effectiveSettings: settings,
                    cancellationToken,
                    resolveIdentity: ResolveIdentityOnceAsync);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
            {
                _logger.LogWarning(ex, "Saved-plan download source {Engine} failed during candidate resolution; trying the next source.", step.Engine);
                lastSkipReason = $"{step.Engine} candidate resolution failed: {ex.Message}";
                RecordResolutionFailure(step, lastSkipReason, FallbackFailureClassifier.Classify(ex), ex);
                continue;
            }
            if (!TryAcceptResolvedCandidate(step.Engine, candidate, out var skipReason))
            {
                lastSkipReason = string.IsNullOrWhiteSpace(candidate.Message) ? skipReason : candidate.Message;
                var errorClass = FallbackFailureClassifier.Classify(new InvalidOperationException(lastSkipReason));
                RecordResolutionFailure(step, lastSkipReason ?? "identity_unresolved",
                    errorClass == FallbackFailureClassifier.DownloadFailed ? FallbackFailureClassifier.IdentityUnresolved : errorClass);
                continue;
            }

            // A direct first-engine identity normally still completes this attempt's memoized
            // recording lookup exactly once, and its accepted identities reach the intent before
            // the payload is built. The exception is a persisted queue item whose identity
            // matrix is already complete apart from an optional Qobuz id: re-running the matrix
            // would only re-search Qobuz (the origin whose outage this queue is waiting out)
            // before a step that already has a mapped source can download. An optional target's
            // failure remains evidence only and never rejects a known download identity.
            var skipCrossPlatformMatrix = identityLookup is null
                && ShouldSkipCrossPlatformMatrixForDirectCandidate(intent, step, candidate);
            try
            {
                if (!skipCrossPlatformMatrix)
                {
                    var attemptResolution = await ResolveIdentityOnceAsync();
                    if (attemptResolution is not null)
                    {
                        ApplyResolvedIdentity(intent, attemptResolution);
                    }
                }
                await RecoverSavedIdentityDisplayArtworkAsync(intent, settings, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
            {
                _logger.LogWarning(ex,
                    "Cross-platform identity completion failed for a resolved {Engine} candidate; the accepted download identity is unaffected.",
                    step.Engine);
            }

            var sourceUrl = ResolveSourceUrlFromIntentIdentity(intent, step.Engine)
                ?? candidate.SourceUrl
                ?? intent.SourceUrl;
            ApplyResolvedSourceUrl(intent, sourceUrl);
            try
            {
                await PopulateIntentMetadataAsync(intent, settings, resolvedDownloadTagSource: null, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
            {
                _logger.LogWarning(ex, "Saved-plan download source {Engine} failed during metadata resolution; trying the next source.", step.Engine);
                lastSkipReason = $"{step.Engine} metadata resolution failed: {ex.Message}";
                RecordResolutionFailure(step, lastSkipReason, FallbackFailureClassifier.Classify(ex), ex);
                continue;
            }
            var qobuzId = FirstNonEmpty(
                intent.QobuzId,
                TryExtractQobuzTrackId(sourceUrl)?.ToString(CultureInfo.InvariantCulture));
            var tidalId = FirstNonEmpty(
                intent.TidalId,
                TryExtractTidalTrackId(sourceUrl));
            var amazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
                ?? EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, RegexTimeout);
            var identityError = ValidateQueuedResolvedIdentity(
                step.Engine,
                sourceUrl,
                intent.DeezerId,
                intent.AppleId,
                qobuzId,
                tidalId,
                amazonId);
            if (!string.IsNullOrWhiteSpace(identityError))
            {
                lastSkipReason = identityError;
                RecordResolutionFailure(step, identityError, FallbackFailureClassifier.IdentityUnresolved);
                continue;
            }

            return CreateResolutionResult(
                       item, intent, step.Engine, sourceUrl, step.Quality, index, fallbackPlan, null,
                       qobuzId, tidalId, amazonId,
                       BuildResolvedQueueMetadata(intent),
                       resolutionHistory,
                       matrixOutcomes: capturedMatrixOutcomes);
        }

        // One line on the item, same as everywhere else in the queue: the reason, and nothing the status beside
        // it already says. "Track unavailable in enabled download sources. Last skip: <reason>" was two
        // sentences for one fact.
        var operationalFailures = resolutionHistory.Where(attempt => attempt.ErrorClass != "source_disabled")
            .Select(attempt => attempt.Detail).Where(detail => !string.IsNullOrWhiteSpace(detail))
            .Distinct(StringComparer.Ordinal).ToList();
        var preResolutionError = operationalFailures.Count > 0
            ? string.Join("; ", operationalFailures)
            : string.IsNullOrWhiteSpace(lastSkipReason) ? "No enabled source has this track." : lastSkipReason.Trim();

        // The saved-plan matrix is exhausted. Fallback Search may now find one alternate
        // seed and hand it to the existing matrix; it never chooses a download itself.
        var seedOutcome = await TryResolveFallbackSeedAtExhaustionAsync(
            item, intent, fallbackPlan, settings, payload, resolutionHistory, currentGeneration, preResolutionError, cancellationToken);
        if (seedOutcome is not null)
        {
            return seedOutcome;
        }

        return CreateResolutionResult(
                   item, intent, item.Engine, null, null, null, fallbackPlan, preResolutionError,
                   intent.QobuzId, intent.TidalId, intent.AmazonId,
                   null,
                   resolutionHistory,
                   matrixOutcomes: capturedMatrixOutcomes);
    }

    /// <summary>
    /// Resumes an already matrix-mapped Fallback Search selection for the payload's
    /// current step. This runs no catalog search and no new matrix pass: the seed was
    /// accepted and mapped in an earlier invocation, and only an untried candidate for
    /// exactly this step may resume.
    /// </summary>
    private static QueuePreResolutionPayload.ResolutionResult? TryResumeFallbackSeedMappedSelection(
        DownloadQueueItem item,
        DownloadIntent intent,
        JsonObject payload,
        List<FallbackPlanStep> fallbackPlan,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        int startIndex,
        int currentGeneration)
    {
        var seed = ReadFallbackSeedIfCurrent(payload, currentGeneration);
        if (seed is null
            || startIndex < 0
            || startIndex >= fallbackPlan.Count)
        {
            return null;
        }

        var candidates = QueuePreResolutionPayload.ReadFallbackSeedMappedCandidates(payload);
        if (candidates.Count == 0)
        {
            return null;
        }

        var step = fallbackPlan[startIndex];
        var candidate = candidates.FirstOrDefault(mapped =>
            string.Equals(mapped.StepId, step.StepId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(mapped.Engine, step.Engine, StringComparison.OrdinalIgnoreCase));
        var mappedStepId = QueuePreResolutionPayload.ReadFallbackSeedMappedStepId(payload);
        if (candidate is null
            || (!string.IsNullOrWhiteSpace(mappedStepId)
                && !string.Equals(mappedStepId, candidate.StepId, StringComparison.OrdinalIgnoreCase))
            || !IsSavedStepEligible(settings, step.Engine, step.Quality, payload))
        {
            return null;
        }

        var attempted = QueuePreResolutionPayload.ReadFallbackSeedAttemptedStepIds(payload).ToList();
        return CreateFallbackSeedMappedResult(
            item, intent, fallbackPlan, step, startIndex, candidate, seed,
            QueuePreResolutionPayload.ReadFallbackSeedTriedKeys(payload),
            candidates, attempted, history: null, generation: currentGeneration);
    }

    /// <summary>
    /// The bounded metadata identity-recovery stage: resolves only the plan platforms that
    /// have no approved identity and no conclusive answer yet, validates the same recording,
    /// persists its evidence with the stage marker, and never searches an already known ID.
    /// </summary>
    private async Task TryRunMetadataRecoveryPassAsync(
        DownloadQueueItem item,
        DownloadIntent intent,
        JsonObject payload,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        // Every still-missing plan identity is a recovery target, whether its original
        // outcome was absent, failed or a completed negative: recovery is the explicit
        // metadata-based second attempt for exactly those IDs. Approved IDs never re-search.
        var targets = DownloadExecutionPlan.Read(payload)
            .Select(step => step.Engine)
            .Append(item.Engine)
            .Where(engine => !string.IsNullOrWhiteSpace(engine))
            .Select(engine => NormalizeEngineName(engine))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(engine => ResolveSourceUrlFromIntentIdentity(intent, engine) is null)
            .ToArray();

        // Metadata-based: the original source URL is deliberately not re-issued; the pass
        // uses title/artist/ISRC and the IDs already established for this recording.
        var request = BuildIdentityResolutionRequest(intent, settings, targets, targets) with { SourceUrl = null };
        if (targets.Length == 0)
        {
            // Nothing is missing: the stage is trivially complete, with no provider search.
            await PersistRecoveryEvidenceAsync(
                item, payload,
                new MatrixPreparationProgress(
                    TrackIdentityResolution.Empty(request),
                    Array.Empty<MatrixPlatformOutcome>(),
                    QueuePreResolutionPayload.MetadataRecoveryComplete),
                cancellationToken);
            return;
        }

        if (_trackIdentityResolver is null && _preparationCoordinator is null)
        {
            // No resolver available: never claim the stage completed.
            return;
        }

        TrackIdentityResolution? recovery;
        try
        {
            var revision = QueuePreResolutionPayload.EnsureRecordingRevision(payload);
            recovery = _preparationCoordinator is not null
                ? await _preparationCoordinator.PrepareAsync(
                    request, revision, QueueIdentityPreparationService.MetadataRecoveryFlightStage, cancellationToken)
                : await _trackIdentityResolver!.ResolveAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
        {
            // Operational failure: not absence. The stage stays incomplete so a later
            // permitted retry can finish it.
            _logger.LogWarning(ex,
                "Metadata identity recovery for queued item {QueueUuid} failed; a later retry may finish it.",
                item.QueueUuid);
            return;
        }

        if (recovery is not null)
        {
            ApplyResolvedIdentity(intent, recovery);
        }

        // The stage completes only when every target has a conclusive answer. A failed or
        // missing outcome is operational, not absence: keep the evidence but leave the stage
        // incomplete so a later permitted retry can finish it.
        var outcomes = BuildMatrixPlatformOutcomes(recovery);
        var hasUnfinished = targets.Any(target =>
        {
            var outcome = outcomes.FirstOrDefault(candidate =>
                string.Equals(candidate.Platform, target, StringComparison.OrdinalIgnoreCase));
            return outcome is null
                   || string.Equals(outcome.Status, MatrixPlatformOutcome.Failed, StringComparison.OrdinalIgnoreCase);
        });

        await PersistRecoveryEvidenceAsync(
            item,
            payload,
            new MatrixPreparationProgress(
                recovery ?? TrackIdentityResolution.Empty(request),
                outcomes,
                hasUnfinished ? null : QueuePreResolutionPayload.MetadataRecoveryComplete),
            cancellationToken);
    }

    private async Task PersistRecoveryEvidenceAsync(
        DownloadQueueItem item,
        JsonObject payload,
        MatrixPreparationProgress preparation,
        CancellationToken cancellationToken)
    {
        var revision = QueuePreResolutionPayload.EnsureRecordingRevision(payload);
        QueuePreResolutionPayload.ApplyMatrixPreparation(payload, preparation, DateTimeOffset.UtcNow);
        if (_queueRepository is not null)
        {
            await _queueRepository.MergeMatrixPreparationAsync(
                item.QueueUuid, revision, preparation, cancellationToken);
        }
    }

    /// <summary>
    /// Fallback Search at saved-plan exhaustion: only after the original matrix
    /// conclusively cannot map the requested edition (any unanswered outcome waits for
    /// the existing retry path), and only while the LIVE switch is on, find one
    /// alternate-edition seed and hand it to the existing matrix. The mapped result is
    /// returned as a separate acquisition selection; the requested edition's intent
    /// IDs, source URL and metadata are never replaced by the alternate pass. A seed
    /// that was accepted but maps to nothing is consumed for this generation and
    /// persisted on the error result, so discovery never repeats for it.
    /// </summary>
    private static void RecordStageElapsed(string stage, long startedTimestamp)
        => DownloadStageMetrics.Record(stage, (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

    /// <summary>
    /// Releases this generation's seed-search claim after an operational failure or an
    /// unusable result, so a later permitted attempt in the same generation can try again.
    /// </summary>
    private async Task ReleaseSeedReservationAsync(
        DownloadQueueItem item,
        JsonObject payload,
        int currentGeneration,
        CancellationToken cancellationToken)
    {
        QueuePreResolutionPayload.ClearFallbackSeedReservation(payload, currentGeneration);
        if (_queueRepository is null)
        {
            return;
        }

        try
        {
            await _queueRepository.ReleaseFallbackSeedReservationAsync(
                item.QueueUuid, currentGeneration, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Releasing the fallback-seed reservation for {QueueUuid} failed.", item.QueueUuid);
        }
    }

    private async Task<QueuePreResolutionPayload.ResolutionResult?> TryResolveFallbackSeedAtExhaustionAsync(
        DownloadQueueItem item,
        DownloadIntent intent,
        List<FallbackPlanStep> fallbackPlan,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        JsonObject payload,
        List<FallbackAttempt> resolutionHistory,
        int currentGeneration,
        string preResolutionError,
        CancellationToken cancellationToken)
    {
        if (_fallbackSearchService is null)
        {
            return null;
        }

        var applicableSteps = fallbackPlan
            .Select((step, index) => (step, index))
            .Where(candidate => IsMatrixCatalogEngine(candidate.step.Engine)
                                && IsSavedStepEligible(settings, candidate.step.Engine, candidate.step.Quality, payload))
            .ToList();
        if (applicableSteps.Count == 0)
        {
            return null;
        }

        var combinedHistory = ReadPayloadFallbackHistory(payload)
            .Concat(resolutionHistory)
            .ToList();
        var triedKeys = QueuePreResolutionPayload.ReadFallbackSeedTriedKeys(payload).ToList();
        var attempted = QueuePreResolutionPayload.ReadFallbackSeedAttemptedStepIds(payload).ToList();
        var seed = ReadFallbackSeedIfCurrent(payload, currentGeneration);
        // Another consumer already holds this generation's alternate-release search slot.
        if (QueuePreResolutionPayload.ReadFallbackSeedReservation(payload) is { } held
            && held.Generation == currentGeneration)
        {
            return null;
        }

        // The one authorization rule, shared with the acquisition-exhaustion entry point:
        // the LIVE switch (read now), no seed consumed for this stage, completed metadata
        // recovery, retry budget, and conclusive original-plan exhaustion.
        var liveSettings = _settingsService.LoadSettings();
        if (!FallbackFailureClassifier.IsAlternativeReleaseSearchAuthorized(
                new FallbackFailureClassifier.AlternativeReleaseAuthorization(
                    FallbackSearchEnabled: liveSettings.FallbackSearch,
                    Plan: fallbackPlan,
                    History: combinedHistory,
                    Snapshot: QueueSourceSettingsSnapshot.ReadFromPayload(payload),
                    CurrentGeneration: currentGeneration,
                    MultiQualityAtmosSecondary: IsAtmosSecondaryPayload(payload),
                    ContentType: ReadPayloadString(payload, "ContentType", "contentType"),
                    QualityBucket: ReadPayloadString(payload, "QualityBucket", "qualityBucket"),
                    MetadataRecoveryComplete: QueuePreResolutionPayload.IsMetadataRecoveryComplete(payload),
                    RetryAttemptCount: item.RetryAttemptCount,
                    MaxRetries: liveSettings.MaxRetries,
                    SeedAlreadyConsumed: seed is not null,
                    // Atmos is deferred: its queued authorization keeps prior behavior.
                    RequireIdentityRecovery: !IsAtmosIntent(payload))))
        {
            return null;
        }

        if (seed is null)
        {
            // Atomic claim before dispatching the search: two consumers (a queued resolution
            // and a concurrent worker walk) must not both pay for one seed.
            if (_queueRepository is not null
                && !await _queueRepository.TryClaimFallbackSeedReservationAsync(
                    item.QueueUuid, currentGeneration, cancellationToken))
            {
                return null;
            }

            QueuePreResolutionPayload.TryMarkFallbackSeedReservation(
                payload, currentGeneration, DateTimeOffset.UtcNow);
            var seedSearchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                seed = await _fallbackSearchService.FindAlternateEditionSeedAsync(
                    new DeezSpoTag.Services.Download.Fallback.FallbackSeedSearchRequest(
                        Title: intent.Title,
                        Artist: intent.Artist,
                        Album: intent.Album,
                        Isrc: intent.Isrc,
                        DurationMs: intent.DurationMs > 0 ? intent.DurationMs : item.DurationMs,
                        DeezerId: intent.DeezerId,
                        AppleId: intent.AppleId,
                        SpotifyId: intent.SpotifyId,
                        Storefront: settings.AppleMusic?.Storefront,
                        Language: EnglishUsLocale,
                        MediaUserToken: settings.AppleMusic?.MediaUserToken,
                        ExcludedDeezerIds: ExcludedSeedIdsFor(triedKeys, "deezer"),
                        ExcludedAppleIds: ExcludedSeedIdsFor(triedKeys, "apple"),
                        ExcludedSpotifyIds: ExcludedSeedIdsFor(triedKeys, "spotify")),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await ReleaseSeedReservationAsync(item, payload, currentGeneration, cancellationToken);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
            {
                await ReleaseSeedReservationAsync(item, payload, currentGeneration, cancellationToken);
                _logger.LogDebug(ex, "Fallback seed search failed for {QueueUuid}.", item.QueueUuid);
                return null;
            }

            finally
            {
                RecordStageElapsed("fallback_seed_search", seedSearchStarted);
            }

            if (seed is null || string.IsNullOrWhiteSpace(seed.Id) || string.IsNullOrWhiteSpace(seed.Url))
            {
                await ReleaseSeedReservationAsync(item, payload, currentGeneration, cancellationToken);
                return null;
            }

            var seedKey = $"{seed.Catalog.Trim().ToLowerInvariant()}:{seed.Id.Trim()}";
            if (!triedKeys.Contains(seedKey, StringComparer.OrdinalIgnoreCase))
            {
                triedKeys.Add(seedKey);
            }
        }

        var candidates = QueuePreResolutionPayload.ReadFallbackSeedMappedCandidates(payload);
        if (candidates.Count == 0)
        {
            candidates = await ResolveFallbackSeedMappedCandidatesAsync(
                seed, intent, fallbackPlan, settings, payload, cancellationToken);
        }

        var chosen = candidates.FirstOrDefault(candidate =>
            !attempted.Contains(candidate.StepId, StringComparer.OrdinalIgnoreCase));
        if (chosen is null)
        {
            return CreateFallbackSeedConsumedResult(
                item, intent, fallbackPlan, preResolutionError, resolutionHistory,
                seed, triedKeys, candidates, attempted, currentGeneration);
        }

        var chosenIndex = fallbackPlan.FindIndex(step =>
            string.Equals(step.StepId, chosen.StepId, StringComparison.OrdinalIgnoreCase));
        if (chosenIndex < 0)
        {
            return CreateFallbackSeedConsumedResult(
                item, intent, fallbackPlan, preResolutionError, resolutionHistory,
                seed, triedKeys, candidates, attempted, currentGeneration);
        }

        return CreateFallbackSeedMappedResult(
            item, intent, fallbackPlan, fallbackPlan[chosenIndex], chosenIndex, chosen,
            seed, triedKeys, candidates, attempted, resolutionHistory, currentGeneration);
    }

    /// <summary>
    /// Runs the existing identity matrix once for one accepted alternate seed. The
    /// request carries only the seed's own catalog identity; the requested edition's
    /// saved provider IDs are never inherited, so they cannot short-circuit the pass
    /// back to the original edition. Results keep saved-plan order.
    /// </summary>
    private async Task<IReadOnlyList<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate>>
        ResolveFallbackSeedMappedCandidatesAsync(
            DeezSpoTag.Services.Download.Fallback.FallbackSeed seed,
            DownloadIntent intent,
        List<FallbackPlanStep> fallbackPlan,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        if (_trackIdentityResolver is null)
        {
            return [];
        }

        var applicableSteps = fallbackPlan
            .Select((step, index) => (step, index))
            .Where(candidate => IsMatrixCatalogEngine(candidate.step.Engine)
                                && IsSavedStepEligible(settings, candidate.step.Engine, candidate.step.Quality, payload))
            .ToList();
        if (applicableSteps.Count == 0)
        {
            return [];
        }

        var targets = applicableSteps
            .Select(candidate => NormalizeEngineName(candidate.step.Engine))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var seedCatalog = seed.Catalog.Trim().ToLowerInvariant();
        var request = new TrackIdentityResolutionRequest(
            SourcePlatform: seedCatalog,
            SourceUrl: seed.Url,
            Title: string.IsNullOrWhiteSpace(seed.Title) ? intent.Title : seed.Title,
            Artist: string.IsNullOrWhiteSpace(seed.Artist) ? intent.Artist : seed.Artist,
            Album: seed.Album,
            Isrc: !string.IsNullOrWhiteSpace(seed.Isrc) ? seed.Isrc : intent.Isrc,
            DurationMs: seed.DurationMs ?? (intent.DurationMs > 0 ? intent.DurationMs : null),
            SpotifyId: seedCatalog == "spotify" ? seed.Id : null,
            DeezerId: seedCatalog == "deezer" ? seed.Id : null,
            AppleId: seedCatalog == "apple" ? seed.Id : null,
            QobuzId: null,
            TidalId: null,
            AmazonId: null,
            TargetPlatforms: targets,
            Storefront: settings.AppleMusic?.Storefront,
            Language: EnglishUsLocale,
            MediaUserToken: settings.AppleMusic?.MediaUserToken,
            RequiredPlatforms: targets);

        TrackIdentityResolution resolution;
        try
        {
            resolution = await _trackIdentityResolver.ResolveAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
        {
            _logger.LogDebug(ex, "Fallback seed matrix pass failed for seed {Catalog}:{Id}.", seedCatalog, seed.Id);
            return [];
        }

        if (resolution is null)
        {
            return [];
        }

        var candidates = new List<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate>();
        foreach (var (step, _) in applicableSteps)
        {
            var engine = NormalizeEngineName(step.Engine);
            var accepted = resolution.Candidates.FirstOrDefault(candidate =>
                candidate.Accepted
                && !string.IsNullOrWhiteSpace(candidate.Id)
                && string.Equals(candidate.Platform, engine, StringComparison.OrdinalIgnoreCase));
            var resolutionId = engine switch
            {
                "deezer" => resolution.DeezerId,
                "apple" => resolution.AppleId,
                "qobuz" => resolution.QobuzId,
                "tidal" => resolution.TidalId,
                "amazon" => resolution.AmazonId,
                _ => null
            };
            // The seed catalog's own identity arrives seeded rather than as a resolver
            // candidate; seed discovery already validated that recording and edition.
            var isSeedIdentity = string.Equals(engine, seedCatalog, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(
                                     NormalizeMappedEngineId(engine, resolutionId),
                                     NormalizeMappedEngineId(engine, seed.Id),
                                     StringComparison.OrdinalIgnoreCase);
            var mappedId = NormalizeMappedEngineId(engine, accepted?.Id ?? (isSeedIdentity ? resolutionId : null));
            if (string.IsNullOrWhiteSpace(mappedId)
                || string.Equals(mappedId, NormalizeMappedEngineId(engine, OriginalIntentIdFor(intent, engine)), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var mappedUrl = accepted?.Url
                            ?? ResolveSourceUrlFromIdentityResolution(resolution, engine)
                            ?? BuildMappedEngineUrl(engine, mappedId);
            if (string.IsNullOrWhiteSpace(mappedUrl))
            {
                continue;
            }

            if (string.Equals(engine, "tidal", StringComparison.OrdinalIgnoreCase))
            {
                var facts = new TidalTrackQualityFacts(
                    resolution.TidalAudioQuality ?? string.Empty,
                    resolution.TidalMediaTags ?? [],
                    resolution.TidalAudioModes ?? []);
                if (TidalDownloadService.HasKnownQualityFacts(facts)
                    && !TidalDownloadService.QualityFactsCanSatisfy(facts, step.Quality))
                {
                    continue;
                }
            }

            candidates.Add(new DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate(
                engine, mappedId, mappedUrl, step.StepId, step.Quality));
        }

        return candidates;
    }

    private static QueuePreResolutionPayload.ResolutionResult CreateFallbackSeedMappedResult(
        DownloadQueueItem item,
        DownloadIntent intent,
        List<FallbackPlanStep> fallbackPlan,
        FallbackPlanStep step,
        int index,
        DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate candidate,
        DeezSpoTag.Services.Download.Fallback.FallbackSeed seed,
        IReadOnlyList<string> triedKeys,
        IReadOnlyList<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate> candidates,
        IReadOnlyList<string> attemptedStepIds,
        IReadOnlyList<FallbackAttempt>? history,
        int generation)
    {
        var attempted = attemptedStepIds.ToList();
        if (!attempted.Contains(candidate.StepId, StringComparer.OrdinalIgnoreCase))
        {
            attempted.Add(candidate.StepId);
        }

        // SourceUrl stays null on purpose: ApplyResolved must never write the alternate
        // mapped URL over the requested edition's SourceUrl/ResolvedSourceUrl, and no
        // original provider ID or metadata field is populated from the alternate pass.
        return new QueuePreResolutionPayload.ResolutionResult(
            Engine: step.Engine,
            SourceUrl: null,
            Quality: step.Quality,
            AutoIndex: index,
            FallbackPlan: fallbackPlan,
            Error: null,
            DestinationFolderId: intent.DestinationFolderId ?? item.DestinationFolderId,
            ContentType: string.IsNullOrWhiteSpace(intent.ContentType) ? item.ContentType : intent.ContentType,
            FallbackHistory: history,
            FallbackSeedCatalog: seed.Catalog,
            FallbackSeedId: seed.Id,
            FallbackSeedUrl: seed.Url,
            FallbackSeedTitle: seed.Title,
            FallbackSeedArtist: seed.Artist,
            FallbackSeedAlbum: seed.Album,
            FallbackSeedIsrc: seed.Isrc,
            FallbackSeedDurationMs: seed.DurationMs,
            FallbackSeedGeneration: generation,
            FallbackSeedTriedKeys: triedKeys,
            FallbackSeedMappedCandidates: candidates,
            FallbackSeedAttemptedStepIds: attempted,
            FallbackSeedMappedEngine: candidate.Engine,
            FallbackSeedMappedId: candidate.Id,
            FallbackSeedMappedUrl: candidate.Url,
            FallbackSeedMappedStepId: candidate.StepId);
    }

    private static QueuePreResolutionPayload.ResolutionResult CreateFallbackSeedConsumedResult(
        DownloadQueueItem item,
        DownloadIntent intent,
        List<FallbackPlanStep> fallbackPlan,
        string preResolutionError,
        List<FallbackAttempt> resolutionHistory,
        DeezSpoTag.Services.Download.Fallback.FallbackSeed seed,
        IReadOnlyList<string> triedKeys,
        IReadOnlyList<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate> candidates,
        IReadOnlyList<string> attemptedStepIds,
        int generation)
        => CreateResolutionResult(
               item, intent, item.Engine, null, null, null, fallbackPlan, preResolutionError,
               intent.QobuzId, intent.TidalId, intent.AmazonId,
               null,
               resolutionHistory) with
        {
            FallbackSeedCatalog = seed.Catalog,
            FallbackSeedId = seed.Id,
            FallbackSeedUrl = seed.Url,
            FallbackSeedTitle = seed.Title,
            FallbackSeedArtist = seed.Artist,
            FallbackSeedAlbum = seed.Album,
            FallbackSeedIsrc = seed.Isrc,
            FallbackSeedDurationMs = seed.DurationMs,
            FallbackSeedGeneration = generation,
            FallbackSeedTriedKeys = triedKeys,
            FallbackSeedMappedCandidates = candidates,
            FallbackSeedAttemptedStepIds = attemptedStepIds
        };

    private static DeezSpoTag.Services.Download.Fallback.FallbackSeed? ReadFallbackSeedIfCurrent(
        JsonObject payload,
        int currentGeneration)
    {
        var catalog = QueuePreResolutionPayload.ReadFallbackSeedCatalog(payload);
        var id = QueuePreResolutionPayload.ReadFallbackSeedId(payload);
        var generation = QueuePreResolutionPayload.ReadFallbackSeedGeneration(payload);
        if (string.IsNullOrWhiteSpace(catalog)
            || string.IsNullOrWhiteSpace(id)
            || generation != currentGeneration)
        {
            return null;
        }

        return new DeezSpoTag.Services.Download.Fallback.FallbackSeed(
            catalog,
            id,
            QueuePreResolutionPayload.ReadFallbackSeedUrl(payload) ?? string.Empty,
            QueuePreResolutionPayload.ReadFallbackSeedTitle(payload),
            QueuePreResolutionPayload.ReadFallbackSeedArtist(payload),
            QueuePreResolutionPayload.ReadFallbackSeedAlbum(payload),
            QueuePreResolutionPayload.ReadFallbackSeedIsrc(payload),
            QueuePreResolutionPayload.ReadFallbackSeedDurationMs(payload));
    }

    private static List<FallbackAttempt> ReadPayloadFallbackHistory(JsonObject payload)
    {
        try
        {
            return (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                ?.Deserialize<List<FallbackAttempt>>() ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ExcludedSeedIdsFor(IReadOnlyList<string> triedKeys, string catalog)
    {
        var prefix = catalog + ":";
        return triedKeys
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(key => key[prefix.Length..].Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();
    }

    private static bool IsMatrixCatalogEngine(string? engine)
        => NormalizeEngineName(engine) is "deezer" or "apple" or "qobuz" or "tidal" or "amazon";

    /// <summary>
    /// A matrix answer that settles a step: a resolved identity or a conclusive negative.
    /// Failed/unknown/missing answers are operational and leave the step unresolved.
    /// </summary>
    private static bool IsConclusiveMatrixOutcome(MatrixPlatformOutcome? outcome)
        => outcome?.Status is MatrixPlatformOutcome.Resolved
            or MatrixPlatformOutcome.CompletedEmpty
            or MatrixPlatformOutcome.CompletedQualityUnavailable;

    /// <summary>
    /// A step with no answer at all: never looked up, or a pass ended without evidence. A
    /// recorded operational failure is answered evidence and keeps the existing
    /// retry/continue behavior; a conclusive answer settles the step.
    /// </summary>
    private static bool IsUnansweredMatrixStep(MatrixPlatformOutcome? outcome, Exception? matrixFailure)
        => outcome is null
            ? matrixFailure is null
            : string.Equals(outcome.Status, MatrixPlatformOutcome.Unknown, StringComparison.OrdinalIgnoreCase);

    private static string? OriginalIntentIdFor(DownloadIntent intent, string engine)
        => NormalizeEngineName(engine) switch
        {
            "deezer" => intent.DeezerId,
            "apple" => intent.AppleId,
            "qobuz" => intent.QobuzId,
            "tidal" => intent.TidalId,
            "amazon" => intent.AmazonId,
            _ => null
        };

    private static string? NormalizeMappedEngineId(string engine, string? id)
        => NormalizeEngineName(engine) switch
        {
            "deezer" => NormalizeDeezerTrackId(id),
            "amazon" => EngineLinkParser.NormalizeAmazonTrackId(id),
            "tidal" => EngineLinkParser.NormalizeNumericTrackId(id),
            _ => string.IsNullOrWhiteSpace(id) ? null : id.Trim()
        };

    private static string? BuildMappedEngineUrl(string engine, string id)
        => NormalizeEngineName(engine) switch
        {
            "deezer" => $"https://www.deezer.com/track/{id}",
            "apple" => $"https://music.apple.com/us/song/{id}?i={id}",
            "qobuz" => $"https://play.qobuz.com/track/{id}",
            "tidal" => $"https://tidal.com/browse/track/{id}",
            "amazon" => $"https://music.amazon.com/tracks/{id}",
            _ => null
        };

    /// <summary>
    /// Reduces one matrix pass to its typed per-platform answers. A resolved ID is the
    /// only positive audio answer; a completed empty/quality-unavailable lookup is a
    /// conclusive negative for that platform's steps; anything else is failed/unknown
    /// and never absence. Persisted with the queue item so no later dispatch re-asks.
    /// </summary>
    private static IReadOnlyList<MatrixPlatformOutcome> BuildMatrixPlatformOutcomes(TrackIdentityResolution? resolution)
    {
        string[] platforms = [SpotifyPlatform, DeezerPlatform, ApplePlatform, QobuzPlatform, TidalPlatform, AmazonPlatform];
        if (resolution is null)
        {
            return platforms
                .Select(platform => new MatrixPlatformOutcome(platform, MatrixPlatformOutcome.Unknown))
                .ToList();
        }

        var outcomes = new List<MatrixPlatformOutcome>(platforms.Length);
        foreach (var platform in platforms)
        {
            var resolutionId = platform switch
            {
                SpotifyPlatform => resolution.SpotifyId,
                DeezerPlatform => NormalizeDeezerTrackId(resolution.DeezerId),
                ApplePlatform => resolution.AppleId,
                QobuzPlatform => resolution.QobuzId,
                TidalPlatform => resolution.TidalId,
                AmazonPlatform => EngineLinkParser.NormalizeAmazonTrackId(resolution.AmazonId),
                _ => null
            };
            var candidates = resolution.Candidates
                .Where(candidate => string.Equals(candidate.Platform, platform, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!string.IsNullOrWhiteSpace(resolutionId)
                || candidates.Any(candidate => candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id)))
            {
                outcomes.Add(new MatrixPlatformOutcome(platform, MatrixPlatformOutcome.Resolved));
                continue;
            }

            if (candidates.Any(candidate => candidate.LookupStatus == EngineLookupStatus.CompletedEmpty))
            {
                outcomes.Add(new MatrixPlatformOutcome(platform, MatrixPlatformOutcome.CompletedEmpty,
                    LookupEvidence: candidates.SelectMany(candidate => candidate.LookupEvidence ?? []).ToArray()));
                continue;
            }

            if (candidates.Any(candidate => candidate.LookupStatus == EngineLookupStatus.CompletedQualityUnavailable))
            {
                outcomes.Add(new MatrixPlatformOutcome(platform, MatrixPlatformOutcome.CompletedQualityUnavailable,
                    LookupEvidence: candidates.SelectMany(candidate => candidate.LookupEvidence ?? []).ToArray()));
                continue;
            }

            var failed = candidates.FirstOrDefault(candidate => !candidate.Accepted);
            if (failed is not null)
            {
                var selected = FallbackFailureClassifier.SelectLookupFailure(failed.LookupEvidence);
                var failureClass = selected?.FailureClass ?? failed.FailureClass;
                if (string.IsNullOrWhiteSpace(failureClass))
                {
                    // Legacy adapters carry no typed class; keep the reason-wording
                    // classification the old walk used instead of flattening to unknown.
                    var detailText = FirstNonEmpty(failed.Reason, failed.Source) ?? string.Empty;
                    failureClass = detailText.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                        ? FallbackFailureClassifier.ProviderTimeout
                        : detailText.EndsWith("-error", StringComparison.OrdinalIgnoreCase)
                            ? FallbackFailureClassifier.CatalogLookupFailed
                            : FallbackFailureClassifier.IdentityUnresolved;
                }
                outcomes.Add(new MatrixPlatformOutcome(
                    platform,
                    MatrixPlatformOutcome.Failed,
                    string.IsNullOrWhiteSpace(failureClass) ? FallbackFailureClassifier.IdentityUnresolved : failureClass,
                    FirstNonEmpty(failed.Reason, failed.Source),
                    failed.LookupEvidence));
                continue;
            }

            outcomes.Add(new MatrixPlatformOutcome(platform, MatrixPlatformOutcome.Unknown));
        }

        return outcomes;
    }

    /// <summary>
    /// Fills any still-empty intent ID from an accepted matrix candidate (or its URL).
    /// Applied only after the single recorded matrix pass, so a platform the matrix
    /// approved dispatches its ID while every other platform stays ID-less and skipped.
    /// Never overwrites an ID the intent already carries.
    /// </summary>
    private static void ApplyAcceptedCandidateIds(DownloadIntent intent, TrackIdentityResolution? resolution)
    {
        if (resolution is null)
        {
            return;
        }

        foreach (var candidate in resolution.Candidates)
        {
            if (!candidate.Accepted || string.IsNullOrWhiteSpace(candidate.Id))
            {
                continue;
            }

            switch (NormalizeEngineName(candidate.Platform))
            {
                case DeezerPlatform when string.IsNullOrWhiteSpace(intent.DeezerId):
                    intent.DeezerId = NormalizeDeezerTrackId(candidate.Id) ?? candidate.Id.Trim();
                    break;
                case ApplePlatform when string.IsNullOrWhiteSpace(intent.AppleId):
                    intent.AppleId = candidate.Id.Trim();
                    break;
                case QobuzPlatform when string.IsNullOrWhiteSpace(intent.QobuzId):
                    intent.QobuzId = EngineLinkParser.NormalizeNumericTrackId(candidate.Id) ?? string.Empty;
                    break;
                case TidalPlatform when string.IsNullOrWhiteSpace(intent.TidalId):
                    intent.TidalId = EngineLinkParser.NormalizeNumericTrackId(candidate.Id) ?? string.Empty;
                    break;
                case AmazonPlatform when string.IsNullOrWhiteSpace(intent.AmazonId):
                    intent.AmazonId = EngineLinkParser.NormalizeAmazonTrackId(candidate.Id) ?? string.Empty;
                    break;
                case SpotifyPlatform when string.IsNullOrWhiteSpace(intent.SpotifyId):
                    intent.SpotifyId = candidate.Id.Trim();
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(intent.QobuzId)
            && TryExtractQobuzTrackId(resolution.QobuzUrl) is { } qobuzId)
        {
            intent.QobuzId = qobuzId.ToString(CultureInfo.InvariantCulture);
        }

        if (string.IsNullOrWhiteSpace(intent.TidalId)
            && TryExtractTidalTrackId(resolution.TidalUrl) is { } tidalId)
        {
            intent.TidalId = tidalId;
        }

        if (string.IsNullOrWhiteSpace(intent.DeezerId)
            && TryExtractDeezerTrackId(resolution.DeezerUrl) is { } deezerId)
        {
            intent.DeezerId = deezerId;
        }

        if (string.IsNullOrWhiteSpace(intent.AmazonId)
            && EngineLinkParser.TryExtractAmazonTrackId(resolution.AmazonUrl, RegexTimeout) is { } amazonId)
        {
            intent.AmazonId = amazonId;
        }
    }

    private static string LegacyFailurePhrase(string? failureClass)
        => failureClass switch
        {
            FallbackFailureClassifier.ProviderTimeout => "provider timed out",
            FallbackFailureClassifier.AuthenticationRequired => "authentication required",
            FallbackFailureClassifier.CatalogLookupFailed => "catalog lookup failed",
            _ => "identity_unresolved"
        };

    private static QueuePreResolutionPayload.ResolutionResult CreateResolutionResult(
        DownloadQueueItem item,
        DownloadIntent intent,
        string engine,
        string? sourceUrl,
        string? quality,
        int? autoIndex,
        IReadOnlyList<FallbackPlanStep>? fallbackPlan,
        string? error,
        string? qobuzId,
        string? tidalId,
        string? amazonId,
        QueuePreResolutionPayload.ResolvedMetadata? metadata = null,
        IReadOnlyList<FallbackAttempt>? fallbackHistory = null,
        IReadOnlyList<MatrixPlatformOutcome>? matrixOutcomes = null)
        => new(
            engine,
            sourceUrl,
            quality,
            autoIndex,
            fallbackPlan,
            error,
            Isrc: intent.Isrc,
            DeezerId: intent.DeezerId,
            DeezerAlbumId: intent.DeezerAlbumId,
            DeezerArtistId: intent.DeezerArtistId,
            SpotifyId: intent.SpotifyId,
            SpotifyArtistId: intent.SpotifyArtistId,
            AppleId: intent.AppleId,
            AppleArtistId: intent.AppleArtistId,
            AppleAlbumId: intent.AppleAlbumId,
            AppleAlbumName: intent.AppleAlbumName,
            AppleArtistName: intent.AppleArtistName,
            AppleIsrc: intent.AppleIsrc,
            AppleDurationMs: intent.AppleDurationMs,
            QobuzId: qobuzId,
            TidalId: tidalId,
            AmazonId: amazonId,
            DurationMs: intent.DurationMs > 0 ? intent.DurationMs : item.DurationMs,
            DestinationFolderId: intent.DestinationFolderId ?? item.DestinationFolderId,
            ContentType: string.IsNullOrWhiteSpace(intent.ContentType) ? item.ContentType : intent.ContentType,
            DisplayCoverUrl: intent.DisplayCoverUrl,
            DisplayCoverIdentityKey: intent.DisplayCoverIdentityKey,
            DisplayCoverCleared: intent.DisplayCoverInvalidatedByMatching,
            Metadata: metadata,
            FallbackHistory: fallbackHistory,
            MatrixOutcomes: matrixOutcomes);

    internal static int ResolveSavedPlanStartIndex(
        DownloadQueueItem item,
        JsonObject payload,
        IReadOnlyList<FallbackPlanStep> fallbackPlan)
    {
        if (fallbackPlan.Count == 0)
        {
            return 0;
        }

        var persistedIndex = ReadPayloadInt(payload, "AutoIndex", "autoIndex");
        var currentQuality = ReadPayloadString(payload, "Quality", "quality");
        if (persistedIndex >= 0 && persistedIndex < fallbackPlan.Count)
        {
            var indexedStep = fallbackPlan[persistedIndex];
            if (PlanStepMatches(indexedStep, item.Engine, currentQuality))
            {
                return persistedIndex;
            }
        }

        var exactIndex = fallbackPlan
            .Select((step, index) => (step, index))
            .FirstOrDefault(candidate => PlanStepMatches(candidate.step, item.Engine, currentQuality))
            .index;
        if (exactIndex > 0
            || PlanStepMatches(fallbackPlan[0], item.Engine, currentQuality))
        {
            return exactIndex;
        }

        var engineIndex = fallbackPlan
            .Select((step, index) => (step, index))
            .FirstOrDefault(candidate => string.Equals(
                candidate.step.Engine,
                item.Engine,
                StringComparison.OrdinalIgnoreCase))
            .index;
        return engineIndex > 0
            || string.Equals(fallbackPlan[0].Engine, item.Engine, StringComparison.OrdinalIgnoreCase)
                ? engineIndex
                : Math.Clamp(persistedIndex, 0, fallbackPlan.Count - 1);
    }

    private static bool PlanStepMatches(FallbackPlanStep step, string? engine, string? quality)
        => string.Equals(step.Engine, engine, StringComparison.OrdinalIgnoreCase)
           && (string.IsNullOrWhiteSpace(quality)
               || string.Equals(step.Quality, quality, StringComparison.OrdinalIgnoreCase));

    private static int ReadPayloadInt(JsonObject payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (payload[key] is JsonValue value && value.TryGetValue<int>(out var parsed))
            {
                return parsed;
            }

            if (int.TryParse(payload[key]?.ToString(), out parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static string? ReadPayloadString(JsonObject payload, params string[] keys)
    {
        foreach (var value in keys
                     .Select(key => payload[key]?.ToString()?.Trim())
                     .Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            return value;
        }

        return null;
    }

    private static string? ValidateQueuedResolvedIdentity(
        string engine,
        string? sourceUrl,
        string? deezerId,
        string? appleId,
        string? qobuzId,
        string? tidalId,
        string? amazonId)
    {
        var normalizedEngine = NormalizeEngineName(engine);
        var url = sourceUrl ?? string.Empty;
        return normalizedEngine switch
        {
            // The Deezer engine resolves metadata by id; a matching URL alone cannot run it.
            DeezerPlatform => !string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(deezerId))
                ? null
                : "Deezer identity unavailable for this track.",
            ApplePlatform => !string.IsNullOrWhiteSpace(appleId)
                || IsServiceUrlMatch(url, ApplePlatform)
                    ? null
                    : "Apple Music identity unavailable for this track.",
            QobuzPlatform => !string.IsNullOrWhiteSpace(qobuzId)
                || IsServiceUrlMatch(url, QobuzPlatform)
                    ? null
                    : "Qobuz identity unavailable for this track.",
            TidalPlatform => !string.IsNullOrWhiteSpace(tidalId)
                || IsServiceUrlMatch(url, TidalPlatform)
                    ? null
                    : "Tidal identity unavailable for this track.",
            AmazonPlatform => !string.IsNullOrWhiteSpace(amazonId)
                || IsServiceUrlMatch(url, AmazonPlatform)
                    ? null
                    : "Amazon Music identity unavailable for this track.",
            _ => null
        };
    }

    [ExcludeFromCodeCoverage]
    private async Task<QueuePreResolutionPayload.ResolutionResult> ResolveQueuedTidalAtmosPayloadAsync(
        DownloadQueueItem item,
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        var durationMs = intent.DurationMs > 0 ? intent.DurationMs : item.DurationMs;
        var durationSeconds = durationMs.HasValue && durationMs.Value > 0
            ? (int)Math.Round(durationMs.Value / 1000d)
            : 0;
        var resolvedAtmosTrack = await _tidalDownloadService.ResolveAtmosTrackAsync(
            intent.Title ?? string.Empty,
            intent.Artist ?? string.Empty,
            intent.Album ?? string.Empty,
            FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(intent.SourceUrl)) ?? string.Empty,
            intent.Isrc ?? string.Empty,
            durationSeconds,
            cancellationToken);
        var sourceUrl = resolvedAtmosTrack?.Url;
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return new QueuePreResolutionPayload.ResolutionResult(
                TidalPlatform,
                null,
                null,
                null,
                null,
                "Tidal Atmos track not found for ISRC or metadata.");
        }

        return new QueuePreResolutionPayload.ResolutionResult(
            TidalPlatform,
            sourceUrl,
            TidalAtmosQuality,
            0,
            Array.Empty<FallbackPlanStep>(),
            null,
            Isrc: FirstNonEmpty(resolvedAtmosTrack!.Isrc, intent.Isrc),
            SpotifyId: intent.SpotifyId,
            SpotifyArtistId: intent.SpotifyArtistId,
            TidalId: FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(sourceUrl)),
            DurationMs: durationMs,
            DestinationFolderId: intent.DestinationFolderId ?? item.DestinationFolderId,
            ContentType: DownloadContentTypes.Atmos,
            DisplayCoverUrl: intent.DisplayCoverUrl,
            DisplayCoverIdentityKey: intent.DisplayCoverIdentityKey,
            Album: ResolveResolvedAlbumForAtmos(intent.Album, resolvedAtmosTrack!.Album),
            AlbumArtist: FirstNonEmpty(intent.AlbumArtist, resolvedAtmosTrack!.Artist, intent.Artist),
            Metadata: new QueuePreResolutionPayload.ResolvedMetadata(
                TrackNumber: resolvedAtmosTrack.TrackNumber > 0 ? resolvedAtmosTrack.TrackNumber : intent.TrackNumber,
                DiscNumber: resolvedAtmosTrack.DiscNumber > 0 ? resolvedAtmosTrack.DiscNumber : intent.DiscNumber));
    }

    /// <summary>
    /// Reconstructs the intent for matrix resolution and folds in every platform identity
    /// its queued source URL already names. A row queued from another provider's
    /// availability URL must not reach the matrix with an empty id for the engine that
    /// owns that URL.
    /// </summary>
    private static DownloadIntent BuildIntentForQueuedResolution(DownloadQueueItem item)
    {
        var intent = BuildIntentFromQueueItem(item);
        ApplySourceUrlIdentity(intent);
        return intent;
    }

    /// <summary>
    /// Builds the identity-only preparation request for one queued row: the same reconstructed
    /// intent dispatch uses, restricted to the platforms with no durable answer yet, with the
    /// existing matrix target set (plan providers plus configured artwork/lyrics providers).
    /// </summary>
    internal static TrackIdentityResolutionRequest? BuildPreparationRequest(
        DownloadQueueItem item,
        DeezSpoTagSettings settings,
        IReadOnlyCollection<string> targets)
    {
        ArgumentNullException.ThrowIfNull(item);
        return BuildPreparationRequest(BuildIntentForQueuedResolution(item), settings, targets);
    }

    /// <summary>Same request from an already reconstructed intent.</summary>
    internal static TrackIdentityResolutionRequest? BuildPreparationRequest(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        IReadOnlyCollection<string> targets)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(settings);
        var engines = BuildIdentityTargetsForDownload(settings, targets).ToArray();
        return engines.Length == 0
            ? null
            : BuildIdentityResolutionRequest(intent, settings, engines, engines);
    }

    /// <summary>Turns a validated matrix result into the durable preparation evidence.</summary>
    internal static MatrixPreparationProgress BuildPreparationProgress(
        TrackIdentityResolution resolution,
        string? stage)
        => new(resolution, BuildMatrixPlatformOutcomes(resolution), stage);

    [ExcludeFromCodeCoverage]
    private static DownloadIntent BuildIntentFromQueueItem(DownloadQueueItem item)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        return new DownloadIntent
        {
            SourceService = ReadPayloadString(payload, "SourceService", "sourceService") ?? item.Engine,
            DownloadOrigin = ReadPayloadString(payload, "DownloadOrigin", "downloadOrigin") ?? string.Empty,
            SourceUrl = ReadPayloadString(payload, "SourceUrl", "sourceUrl") ?? string.Empty,
            Url = ReadPayloadString(payload, "Url", "url") ?? string.Empty,
            // Queue reconstruction is the one trusted path: these were validated during the original
            // preparation and persisted in the payload. The initial UI request never sets them.
            TrustPersistedYouTubeSongIdentity = true,
            YouTubeMusicId = ReadPayloadString(payload, "YouTubeMusicId", "youtubeMusicId") ?? string.Empty,
            YouTubeMusicUrl = ReadPayloadString(payload, "YouTubeMusicUrl", "youtubeMusicUrl") ?? string.Empty,
            OriginalYouTubeMusicId = ReadPayloadString(payload, "OriginalYouTubeMusicId", "originalYouTubeMusicId") ?? string.Empty,
            OriginalYouTubeMusicUrl = ReadPayloadString(payload, "OriginalYouTubeMusicUrl", "originalYouTubeMusicUrl") ?? string.Empty,
            ResolvedYouTubeSongId = ReadPayloadString(payload, "ResolvedYouTubeSongId", "resolvedYouTubeSongId") ?? string.Empty,
            ResolvedYouTubeSongUrl = ReadPayloadString(payload, "ResolvedYouTubeSongUrl", "resolvedYouTubeSongUrl") ?? string.Empty,
            ResolvedYouTubeSongDurationMs = ReadPayloadNullableInt32(payload, "ResolvedYouTubeSongDurationMs", "resolvedYouTubeSongDurationMs"),
            PreferredEngine = ReadPayloadString(payload, "Engine", "engine") ?? item.Engine,
            Quality = ReadPayloadString(payload, "Quality", "quality") ?? string.Empty,
            ContentType = ReadPayloadString(payload, "ContentType", "contentType") ?? item.ContentType ?? string.Empty,
            SpotifyId = FirstNonEmpty(
                ReadPayloadString(payload, "SpotifyId", "spotifyId"),
                item.SpotifyTrackId) ?? string.Empty,
            SpotifyArtistId = FirstNonEmpty(
                ReadPayloadString(payload, "SpotifyArtistId", "spotifyArtistId"),
                item.SpotifyArtistId) ?? string.Empty,
            DeezerId = FirstNonEmpty(
                ReadPayloadString(payload, "DeezerId", "deezerId"),
                item.DeezerTrackId) ?? string.Empty,
            DeezerAlbumId = FirstNonEmpty(
                ReadPayloadString(payload, "DeezerAlbumId", "deezerAlbumId"),
                item.DeezerAlbumId) ?? string.Empty,
            DeezerArtistId = FirstNonEmpty(
                ReadPayloadString(payload, "DeezerArtistId", "deezerArtistId"),
                item.DeezerArtistId) ?? string.Empty,
            AppleId = FirstNonEmpty(
                ReadPayloadString(payload, "AppleId", "appleId"),
                item.AppleTrackId) ?? string.Empty,
            AppleArtistId = FirstNonEmpty(
                ReadPayloadString(payload, "AppleArtistId", "appleArtistId"),
                item.AppleArtistId) ?? string.Empty,
            AppleAlbumId = FirstNonEmpty(
                ReadPayloadString(payload, "AppleAlbumId", "appleAlbumId"),
                item.AppleAlbumId) ?? string.Empty,
            AppleAlbumName = ReadPayloadString(payload, "AppleAlbumName", "appleAlbumName") ?? string.Empty,
            AppleArtistName = ReadPayloadString(payload, "AppleArtistName", "appleArtistName") ?? string.Empty,
            AppleIsrc = ReadPayloadString(payload, "AppleIsrc", "appleIsrc") ?? string.Empty,
            AppleDurationMs = ReadPayloadNullableInt32(payload, "AppleDurationMs", "appleDurationMs"),
            QobuzId = EngineLinkParser.NormalizeNumericTrackId(
                FirstNonEmpty(item.QobuzTrackId, ReadPayloadStringAny(payload, "QobuzId", "qobuzId", "QobuzTrackId", "qobuzTrackId"))) ?? string.Empty,
            TidalId = EngineLinkParser.NormalizeNumericTrackId(
                FirstNonEmpty(item.TidalTrackId, ReadPayloadStringAny(payload, "TidalId", "tidalId", "TidalTrackId", "tidalTrackId"))) ?? string.Empty,
            TidalAudioQuality = ReadPayloadString(payload, "TidalAudioQuality", "tidalAudioQuality") ?? string.Empty,
            TidalMediaTags = ReadPayloadStringList(payload, "TidalMediaTags", "tidalMediaTags"),
            TidalAudioModes = ReadPayloadStringList(payload, "TidalAudioModes", "tidalAudioModes"),
            AmazonId = EngineLinkParser.NormalizeAmazonTrackId(
                FirstNonEmpty(item.AmazonTrackId, ReadPayloadStringAny(payload, "AmazonId", "amazonId", "AmazonTrackId", "amazonTrackId"))) ?? string.Empty,
            Isrc = FirstNonEmpty(
                ReadPayloadString(payload, "Isrc", "isrc"),
                item.Isrc) ?? string.Empty,
            Title = ReadPayloadString(payload, "Title", "title") ?? item.TrackTitle,
            Artist = ReadPayloadString(payload, "Artist", "artist") ?? item.ArtistName,
            Album = ReadPayloadString(payload, "Album", "album") ?? string.Empty,
            AlbumArtist = ReadPayloadString(payload, "AlbumArtist", "albumArtist") ?? string.Empty,
            Cover = NormalizeQueueCover(ReadPayloadString(payload, "Cover", "cover")),
            DisplayCoverUrl = NormalizeQueueCover(ReadPayloadString(payload, "DisplayCoverUrl", "displayCoverUrl")),
            DisplayCoverIdentityKey = ReadPayloadString(payload, "DisplayCoverIdentityKey", "displayCoverIdentityKey") ?? string.Empty,
            Genres = ReadPayloadStringList(payload, "Genres", "genres"),
            Label = ReadPayloadString(payload, "Label", "label") ?? string.Empty,
            Copyright = ReadPayloadString(payload, "Copyright", "copyright") ?? string.Empty,
            Explicit = ReadPayloadBool(payload, "Explicit", "explicit"),
            Composer = ReadPayloadString(payload, "Composer", "composer") ?? string.Empty,
            ReleaseDate = ReadPayloadString(payload, "ReleaseDate", "releaseDate") ?? string.Empty,
            TrackNumber = ReadPayloadInt32(payload, "TrackNumber", "trackNumber"),
            DiscNumber = ReadPayloadInt32(payload, "DiscNumber", "discNumber"),
            TrackTotal = ReadPayloadInt32(payload, "TrackTotal", "trackTotal"),
            DiscTotal = ReadPayloadInt32(payload, "DiscTotal", "discTotal"),
            Barcode = ReadPayloadString(payload, "Barcode", "barcode") ?? string.Empty,
            Danceability = ReadPayloadDouble(payload, "Danceability", "danceability"),
            Energy = ReadPayloadDouble(payload, "Energy", "energy"),
            Valence = ReadPayloadDouble(payload, "Valence", "valence"),
            Acousticness = ReadPayloadDouble(payload, "Acousticness", "acousticness"),
            Instrumentalness = ReadPayloadDouble(payload, "Instrumentalness", "instrumentalness"),
            Speechiness = ReadPayloadDouble(payload, "Speechiness", "speechiness"),
            Loudness = ReadPayloadDouble(payload, "Loudness", "loudness"),
            Tempo = ReadPayloadDouble(payload, "Tempo", "tempo"),
            TimeSignature = ReadPayloadNullableInt32(payload, "TimeSignature", "timeSignature"),
            Liveness = ReadPayloadDouble(payload, "Liveness", "liveness"),
            MusicKey = ReadPayloadString(payload, "MusicKey", "musicKey") ?? string.Empty,
            DurationMs = item.DurationMs ?? ResolvePayloadDurationMs(payload),
            DestinationFolderId = item.DestinationFolderId ?? ReadPayloadInt64(payload, "DestinationFolderId", "destinationFolderId"),
            WatchlistSource = ReadPayloadString(payload, "WatchlistSource", "watchlistSource") ?? string.Empty,
            WatchlistPlaylistId = ReadPayloadString(payload, "WatchlistPlaylistId", "watchlistPlaylistId") ?? string.Empty,
            WatchlistTrackId = ReadPayloadString(payload, "WatchlistTrackId", "watchlistTrackId") ?? string.Empty,
            WatchlistOrigin = ReadPayloadString(payload, "WatchlistOrigin", "watchlistOrigin") ?? string.Empty,
            WatchlistUnavailableSettingsFingerprint = ReadPayloadString(
                payload,
                "WatchlistUnavailableSettingsFingerprint",
                "watchlistUnavailableSettingsFingerprint") ?? string.Empty,
            EnhancementBatchId = ReadPayloadString(payload, "EnhancementBatchId", "enhancementBatchId") ?? string.Empty,
            EnhancementOperation = ReadPayloadString(payload, "EnhancementOperation", "enhancementOperation") ?? string.Empty,
            EnhancementSourceTrackId = ReadPayloadInt64(payload, "EnhancementSourceTrackId", "enhancementSourceTrackId") ?? 0,
            EnhancementSourceAlbumId = ReadPayloadInt64(payload, "EnhancementSourceAlbumId", "enhancementSourceAlbumId") ?? 0,
            EnhancementSourceAudioFileId = ReadPayloadInt64(payload, "EnhancementSourceAudioFileId", "enhancementSourceAudioFileId") ?? 0,
            EnhancementSourceAudioPath = ReadPayloadString(payload, "EnhancementSourceAudioPath", "enhancementSourceAudioPath") ?? string.Empty,
            EnhancementDuplicatesFolderName = ReadPayloadString(
                payload,
                "EnhancementDuplicatesFolderName",
                "enhancementDuplicatesFolderName") ?? string.Empty,

            // The Soulseek peer file, for the same reason as the SoundCloud permalink below: the payload is the
            // only place the pin lives, because no column stores it. Without these three a queued item that is
            // retried, resumed or re-resolved comes back as a plain track request, the engine runs a fresh search
            // in front of it, and it downloads some other peer's copy of the track in some other quality. That
            // is why a manual peer pick has to arrive here as the exact file the reader chose.
            SoulseekUsername = ReadPayloadString(payload, "SoulseekUsername", "soulseekUsername") ?? string.Empty,
            SoulseekRemotePath = ReadPayloadString(payload, "SoulseekRemotePath", "soulseekRemotePath") ?? string.Empty,
            SoulseekRemoteSizeBytes = ReadPayloadInt64(payload, "SoulseekRemoteSizeBytes", "soulseekRemoteSizeBytes") ?? 0,

            // The SoundCloud identity, for the same reason: without the permalink a retried, resumed, or
            // re-resolved item would fall back to a metadata search and could download a different upload of the
            // same track under the same name.
            SoundCloudId = ReadPayloadString(payload, "SoundCloudId", "soundCloudId") ?? string.Empty,
            SoundCloudUrl = ReadPayloadString(payload, "SoundCloudResolvedUrl", "soundCloudResolvedUrl")
                            ?? string.Empty
        };
    }

    /// <summary>
    ///     Reads a length from the payload, accepting only a value a peer could plausibly have advertised.
    /// </summary>
    private static long ReadPayloadPositiveInt64(JsonObject payload, string pascalKey, string camelKey)
        => Math.Max(0, ReadPayloadInt64(payload, pascalKey, camelKey) ?? 0);

    private static QueuePreResolutionPayload.ResolvedMetadata BuildResolvedQueueMetadata(DownloadIntent intent)
        => new(
            Title: intent.Title,
            Artist: intent.Artist,
            Album: intent.Album,
            AlbumArtist: intent.AlbumArtist,
            Cover: NormalizeQueueCover(intent.Cover),
            Genres: intent.Genres,
            Label: intent.Label,
            Copyright: intent.Copyright,
            Explicit: intent.Explicit,
            Composer: intent.Composer,
            ReleaseDate: intent.ReleaseDate,
            TrackNumber: intent.TrackNumber,
            DiscNumber: intent.DiscNumber,
            TrackTotal: intent.TrackTotal,
            DiscTotal: intent.DiscTotal,
            Url: intent.Url,
            Barcode: intent.Barcode,
            Danceability: intent.Danceability,
            Energy: intent.Energy,
            Valence: intent.Valence,
            Acousticness: intent.Acousticness,
            Instrumentalness: intent.Instrumentalness,
            Speechiness: intent.Speechiness,
            Loudness: intent.Loudness,
            Tempo: intent.Tempo,
            TimeSignature: intent.TimeSignature,
            Liveness: intent.Liveness,
            MusicKey: intent.MusicKey);

    private static string NormalizeQueueCover(string? cover)
        => string.Equals(cover?.Trim(), "/images/default-cover.png", StringComparison.OrdinalIgnoreCase)
           || string.Equals(cover?.Trim(), "/images/unavailable/unavailable.jpg", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : cover?.Trim() ?? string.Empty;

    [ExcludeFromCodeCoverage]
    private static string? ReadPayloadString(JsonObject payload, string pascalKey, string camelKey)
    {
        var node = payload[pascalKey] ?? payload[camelKey];
        var value = node?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    [ExcludeFromCodeCoverage]
    private static string? ReadPayloadStringAny(JsonObject payload, params string[] keys)
    {
        foreach (var value in keys
                     .Select(key => payload[key]?.ToString())
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Select(value => value!))
        {
            return value.Trim();
        }

        return null;
    }

    private static List<string> ReadPayloadStringList(JsonObject payload, string pascalKey, string camelKey)
    {
        var node = payload[pascalKey] ?? payload[camelKey];
        if (node is not JsonArray values)
        {
            return new List<string>();
        }

        return values
            .Select(value => value?.ToString()?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool? ReadPayloadBool(JsonObject payload, string pascalKey, string camelKey)
    {
        var value = ReadPayloadString(payload, pascalKey, camelKey);
        return bool.TryParse(value, out var parsed) ? parsed : null;
    }

    private static int ReadPayloadInt32(JsonObject payload, string pascalKey, string camelKey)
        => ReadPayloadNullableInt32(payload, pascalKey, camelKey) ?? 0;

    private static int? ReadPayloadNullableInt32(JsonObject payload, string pascalKey, string camelKey)
    {
        var value = ReadPayloadString(payload, pascalKey, camelKey);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static double? ReadPayloadDouble(JsonObject payload, string pascalKey, string camelKey)
    {
        var value = ReadPayloadString(payload, pascalKey, camelKey);
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    [ExcludeFromCodeCoverage]
    private static long? ReadPayloadInt64(JsonObject payload, string pascalKey, string camelKey)
    {
        var value = ReadPayloadString(payload, pascalKey, camelKey);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    [ExcludeFromCodeCoverage]
    private static int ResolvePayloadDurationMs(JsonObject payload)
    {
        var durationMs = ReadPayloadInt64(payload, "DurationMs", "durationMs");
        if (durationMs.HasValue)
        {
            return (int)Math.Clamp(durationMs.Value, 0, int.MaxValue);
        }

        var durationSeconds = ReadPayloadInt64(payload, "DurationSeconds", "durationSeconds");
        return durationSeconds.HasValue
            ? (int)Math.Clamp(durationSeconds.Value * 1000, 0, int.MaxValue)
            : 0;
    }

    private async Task<AmazonCatalogItem?> ResolveAmazonAtmosAvailabilityAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        var amazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.TryExtractAmazonTrackId(intent.SourceUrl, RegexTimeout);
        var resolved = await _amazonMusicMetadataService.ResolveAtmosTrackAsync(
            intent.Title,
            intent.Artist,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            intent.Isrc,
            amazonId,
            cancellationToken);
        if (resolved is null
            || !resolved.HasAtmos
            || string.IsNullOrWhiteSpace(resolved.Id)
            || string.IsNullOrWhiteSpace(resolved.Url))
        {
            return null;
        }

        intent.AmazonId = resolved.Id;
        return resolved;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }

    private async Task<DestinationRoutingResult> ResolveDestinationRoutingAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        bool useMultiQuality,
        bool useAtmosStereoDual,
        string engine,
        CancellationToken cancellationToken)
    {
        var multiQuality = settings.MultiQuality;
        var primaryDestinationFolderId = useMultiQuality
            ? (intent.DestinationFolderId ?? multiQuality!.PrimaryDestinationFolderId)
            : intent.DestinationFolderId;
        var secondaryDestinationFolderId = useMultiQuality
            ? (intent.SecondaryDestinationFolderId ?? multiQuality!.SecondaryDestinationFolderId)
            : null;
        if (!useAtmosStereoDual)
        {
            return new DestinationRoutingResult(primaryDestinationFolderId, secondaryDestinationFolderId, null);
        }

        // Dual quality needs one folder per kind. When the caller and the settings both left a slot
        // empty, the folders themselves answer it: exactly one folder of that kind is the only
        // answer there is, so the download proceeds instead of demanding a destination the user
        // already has. Several folders still leave the slot empty and the message below stands.
        primaryDestinationFolderId ??= await ResolveDefaultDestinationFolderIdAsync(
            FolderContentRole.Stereo,
            cancellationToken);
        secondaryDestinationFolderId ??= await ResolveDefaultDestinationFolderIdAsync(
            FolderContentRole.Atmos,
            cancellationToken);

        if (!secondaryDestinationFolderId.HasValue)
        {
            return new DestinationRoutingResult(
                primaryDestinationFolderId,
                secondaryDestinationFolderId,
                new DownloadIntentResult
                {
                    Success = false,
                    Engine = engine,
                    Message = "Dual-quality routing requires a dedicated Atmos destination folder."
                });
        }

        if (primaryDestinationFolderId.HasValue
            && primaryDestinationFolderId.Value == secondaryDestinationFolderId.Value)
        {
            return new DestinationRoutingResult(
                primaryDestinationFolderId,
                secondaryDestinationFolderId,
                new DownloadIntentResult
                {
                    Success = false,
                    Engine = engine,
                    Message = "Stereo and Atmos destination folders must be different in dual-quality mode."
                });
        }

        var distinctRootCheck = await DownloadDestinationGuard.ValidateDistinctRootsAsync(
            primaryDestinationFolderId,
            secondaryDestinationFolderId,
            _libraryRepository,
            cancellationToken);
        if (!distinctRootCheck.Ok)
        {
            return new DestinationRoutingResult(
                primaryDestinationFolderId,
                secondaryDestinationFolderId,
                new DownloadIntentResult
                {
                    Success = false,
                    Engine = engine,
                    Message = distinctRootCheck.Error ?? "Stereo and Atmos destinations must resolve to different folder roots."
                });
        }

        return new DestinationRoutingResult(primaryDestinationFolderId, secondaryDestinationFolderId, null);
    }

    private async Task<(DownloadIntentResult? Failure, EnqueueResolutionState? State)> TryPrepareEnqueueResolutionAsync(
        DownloadIntent intent,
        bool preferIsrcOnly,
        bool allowManualQueueDuringEnrichment,
        bool allowAutomaticSecondaryQuality,
        QueueSourceSettingsSnapshot? sourceSettingsSnapshot,
        CancellationToken cancellationToken,
        bool skipDownloadGate = false)
    {
        if (!skipDownloadGate)
        {
            var gateFailure = await TryBlockByDownloadGateAsync(allowManualQueueDuringEnrichment, cancellationToken);
            if (gateFailure != null)
            {
                return (gateFailure, null);
            }
        }

        var preparation = await PrepareEnqueueAsync(intent, allowManualQueueDuringEnrichment, cancellationToken, sourceSettingsSnapshot);
        var profileValidation = await TryValidateEnqueueProfileAsync(intent, preparation, cancellationToken);
        if (profileValidation.Failure != null)
        {
            return (profileValidation.Failure, null);
        }

        if (!ShouldSkipWatchlistPreEnqueueMetadataHydration(intent))
        {
            await PopulateIntentMetadataAsync(intent, preparation.Settings, profileValidation.ResolvedDownloadTagSource, cancellationToken);
        }
        var settings = preparation.Settings;
        var routingFailure = TryValidateExplicitEngineRouting(intent, preparation);
        if (routingFailure != null)
        {
            return (routingFailure, null);
        }

        var routing = PrepareEnqueueRouting(
            intent,
            preparation,
            allowAutomaticSecondaryQuality);
        var noSourcesFailure = TryValidateRoutingSources(routing);
        if (noSourcesFailure != null)
        {
            return (noSourcesFailure, null);
        }

        var resolvedTarget = BuildPendingEnqueueTarget(intent, routing, settings);

        return (null, new EnqueueResolutionState(settings, routing, resolvedTarget));
    }

    private static ResolvedEnqueueTarget BuildPendingEnqueueTarget(
        DownloadIntent intent,
        EnqueueRoutingState routing,
        DeezSpoTagSettings settings)
    {
        if (SoulseekPinnedCandidatePolicy.IsManualSelection(intent))
        {
            return new ResolvedEnqueueTarget(
                SoulseekPlatform,
                intent.Quality,
                0,
                false,
                string.Empty,
                (SoulseekPlatform, null, string.Empty, "queue-pending"),
                ResolveVisiblePreResolutionSources(intent, settings, SoulseekPlatform, intent.Quality, intent.ContentType));
        }

        var isAuto = !IsIntentPodcast(intent, intent.SourceUrl ?? string.Empty)
            && (routing.IntentRequestsAuto || IsMultiEngineService(settings.Service));
        // A pinned Soulseek file is one file on one peer. Allowing a cross-engine fallback would let a failed
        // transfer leave that peer for a catalogue source, which is a different download of a different file -
        // so "queue this file" would quietly stop meaning this file. Only an unpinned request may roam.
        var allowCrossEngineFallback = !IsIntentPodcast(intent, intent.SourceUrl ?? string.Empty)
            && isAuto
            && !SoulseekPinnedCandidatePolicy.IsManualSelection(intent);
        var autoIndex = ResolveAutoStartIndex(intent.PreferredEngine, routing.PreferredEngine, routing.AutoSources);
        var selectedEngine = routing.AppleOnlyRequired
            ? ApplePlatform
            : isAuto
                ? DownloadSourceOrder.DecodeAutoSource(routing.AutoSources[Math.Clamp(autoIndex, 0, routing.AutoSources.Count - 1)]).Source
                : routing.PreferredEngine;
        var selectedQuality = isAuto
            ? DownloadSourceOrder.DecodeAutoSource(routing.AutoSources[Math.Clamp(autoIndex, 0, routing.AutoSources.Count - 1)]).Quality ?? routing.TargetQuality
            : routing.TargetQuality;

        return new ResolvedEnqueueTarget(
            selectedEngine,
            selectedQuality,
            autoIndex,
            allowCrossEngineFallback,
            string.Empty,
            (selectedEngine, null, string.Empty, "queue-pending"),
            routing.AutoSources);
    }

    /// <summary>
    ///     Whether Soulseek has a verified login, for plan construction.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Asked once per enqueue rather than cached here, because the answer is about the network and the
    ///         connection service already owns how long its own answer stays fresh.
    ///     </para>
    ///     <para>
    ///         A host with no Soulseek engine registered resolves as eligible. That keeps the plan identical to
    ///         today's for those deployments instead of failing every enqueue over a service they do not use,
    ///         and no Soulseek step can exist there to be affected either way.
    ///     </para>
    /// </remarks>
    private async Task<bool> ResolveSoulseekEligibilityAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = _serviceProvider.GetService<ISoulseekConnectionService>();
            if (connection is null)
            {
                // A host registering only the non-Soulseek engines has no connection authority, and no
                // verified login. Reporting eligible here would leave those builds with a plan that names
                // Soulseek the same as an installed engine that cannot answer. The honest report is
                // inactive: an absent authority is indistinguishable from an absent login.
                return false;
            }

            return (await connection.GetEligibilityAsync(cancellationToken).ConfigureAwait(false)).IsUsable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A probe that cannot answer must not silently remove a source the reader chose and had working.
            // Treating it as eligible leaves the admission gate to refuse the download with a precise reason,
            // which is recoverable; dropping the step is not.
            _logger.LogDebug(ex, "Could not determine Soulseek eligibility while building a fallback plan.");
            return false;
        }
    }

    private (List<FallbackPlanStep> FallbackPlan, List<string> AutoSources, int AutoIndex) BuildEnqueueFallbackInfo(
        EnqueueFallbackRequest request)
    {
        var intent = request.Intent;
        var settings = request.Settings;
        var engine = request.TargetEngine;
        var quality = request.Quality;
        // A pinned Soulseek file is one file on one peer, so the plan is that single step whatever the caller
        // asked for. Trusting the flag alone is not enough: this is the point where a plan becomes executable,
        // and a plan that walks to another engine or another quality would replace the file the reader chose
        // with one they did not.
        var allowCrossEngineFallback = request.AllowCrossEngineFallback
            && !SoulseekPinnedCandidatePolicy.IsManualSelection(intent);
        var useAtmosStereoDual = request.UseAtmosStereoDual;
        var autoSources = request.AutoSources;
        if (!request.MusicIntent)
        {
            var nonMusicQuality = quality;
            if (string.Equals(NormalizeContentType(intent.ContentType), DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
                || IsPodcastSource(intent.SourceUrl, null))
            {
                nonMusicQuality = DownloadContentTypes.Podcast;
            }
            else if (string.Equals(NormalizeContentType(intent.ContentType), DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
                     || IsVideoSource(intent.SourceUrl, null))
            {
                nonMusicQuality = DownloadContentTypes.Video;
            }

            var nonMusicSources = new List<string> { DownloadSourceOrder.EncodeAutoSource(engine, nonMusicQuality) };
            var nonMusicPlan = BuildFallbackPlanFromSources(intent, nonMusicSources, settings.FallbackSearch);
            return (nonMusicPlan, nonMusicSources, 0);
        }

        // A pinned Soulseek file gets exactly one step: its own engine and its own quality. Even on this
        // engine the ladder would otherwise offer LOSSLESS, MP3_320 and the rest, and a failed transfer would
        // go looking for a different file the reader never picked.
        var pinnedSoulseek = SoulseekPinnedCandidatePolicy.IsManualSelection(intent);

        // A plan is built once and can then sit in the queue for a while, so it is built against what is known
        // now and the engine is re-checked again when a Soulseek step is actually reached. Omitting Soulseek
        // here is what stops a plan from being born with a step that cannot run; the re-check is what stops a
        // login that has since been revoked from being served out of a plan built before it.
        var soulseekEligible = request.SoulseekEligible;

        var payloadSources = pinnedSoulseek
            ? [DownloadSourceOrder.EncodeAutoSource(engine, quality ?? string.Empty)]
            : IsAtmosSourceRequest(intent.ContentType, quality)
            ? autoSources.Where(IsAtmosEncodedSource).ToList()
            : allowCrossEngineFallback
                ? ResolveCrossEngineFallbackSources(intent, autoSources, settings, engine, quality, soulseekEligible)
                : DownloadSourceOrder.ResolveEngineQualitySources(
                    settings,
                    engine,
                    quality,
                    strict: UseStrictQualityFallback(settings, engine, quality),
                    soulseekEligible: soulseekEligible);
        payloadSources = PrioritizeFallbackSourcesByHealth(
            payloadSources,
            settings,
            allowCrossEngineFallback,
            engine,
            _apiHealthTracker);

        if (useAtmosStereoDual
            && string.Equals(engine, ApplePlatform, StringComparison.OrdinalIgnoreCase)
            && !IsAtmosQuality(quality))
        {
            payloadSources = payloadSources
                .Where(source =>
                {
                    var decoded = DownloadSourceOrder.DecodeAutoSource(source);
                    return !IsAtmosQuality(decoded.Quality);
                })
                .ToList();
        }

        var plan = BuildFallbackPlanFromSources(intent, payloadSources, settings.FallbackSearch);
        var index = DownloadSourceOrder.FindAutoIndex(payloadSources, engine, quality);
        var clampedIndex = payloadSources.Count == 0 ? 0 : Math.Max(0, Math.Min(index, payloadSources.Count - 1));
        return (plan, payloadSources, clampedIndex);
    }

    private static List<string> ResolveCrossEngineFallbackSources(
        DownloadIntent intent,
        List<string> autoSources,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string engine,
        string? quality,
        bool soulseekEligible)
    {
        if (IsAtmosSourceRequest(intent.ContentType, quality))
        {
            return DownloadSourceOrder.CollapseAutoSourcesByService(autoSources)
                .Where(IsAtmosEncodedSource)
                .ToList();
        }

        var strict = UseStrictQualityFallback(settings, engine, quality);
        return DownloadSourceOrder.ResolveFallbackPlanSources(
            settings,
            autoSources,
            engine,
            quality,
            strict,
            includeDeezer: true,
            soulseekEligible);
    }

    private static bool IsAtmosSourceRequest(string? contentType, string? quality)
        => string.Equals(contentType?.Trim(), DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)
           || IsAtmosQuality(quality);

    private static bool IsAtmosEncodedSource(string encodedSource)
    {
        var decoded = DownloadSourceOrder.DecodeAutoSource(encodedSource);
        return IsAtmosSourceRequest(null, decoded.Quality)
            && (string.Equals(decoded.Source, ApplePlatform, StringComparison.OrdinalIgnoreCase)
                || string.Equals(decoded.Source, TidalPlatform, StringComparison.OrdinalIgnoreCase)
                || string.Equals(decoded.Source, AmazonPlatform, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildTidalTrackUrl(string tidalId)
        => $"https://tidal.com/browse/track/{Uri.EscapeDataString(tidalId)}";

    private static string BuildQobuzTrackUrl(string qobuzId)
        => $"https://play.qobuz.com/track/{Uri.EscapeDataString(qobuzId)}";

    private static string? ResolveDeezerTrackIdForEnqueue(
        DownloadIntent intent,
        string? resolvedSourceUrl,
        bool isPodcastIntent)
    {
        var deezerTrackId = NormalizeDeezerTrackId(intent.DeezerId);
        var sourceUrl = resolvedSourceUrl ?? intent.SourceUrl;
        if (string.IsNullOrWhiteSpace(deezerTrackId) && isPodcastIntent)
        {
            deezerTrackId = NormalizeDeezerTrackId(TryExtractDeezerEpisodeId(sourceUrl));
        }
        if (string.IsNullOrWhiteSpace(deezerTrackId))
        {
            deezerTrackId = NormalizeDeezerTrackId(TryExtractDeezerTrackId(sourceUrl));
        }

        return deezerTrackId;
    }

    private static string ResolveDeezerCollectionType(DownloadIntent intent, bool isPodcastIntent)
    {
        if (isPodcastIntent)
        {
            return EpisodeType;
        }

        return string.IsNullOrWhiteSpace(intent.Album) ? TrackType : AlbumType;
    }

    private static string? ResolveDeezerSourceUrl(string? resolvedSourceUrl, string deezerTrackId, bool isPodcastIntent)
    {
        var sourceUrl = resolvedSourceUrl;
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            sourceUrl = isPodcastIntent
                ? $"https://www.deezer.com/episode/{deezerTrackId}"
                : $"https://www.deezer.com/track/{deezerTrackId}";
        }
        if (isPodcastIntent
            && !IsPodcastSource(sourceUrl, null)
            && !IsUsablePodcastStreamUrl(sourceUrl))
        {
            sourceUrl = $"https://www.deezer.com/episode/{deezerTrackId}";
        }

        return sourceUrl;
    }

    private async Task<(bool Applied, string? Error, string? ResolvedDownloadTagSource)> ApplyDownloadProfileOverridesAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        long? destinationFolderId,
        CancellationToken cancellationToken)
    {
        try
        {
            var profile = await _downloadTagSettingsResolver.ResolveProfileAsync(destinationFolderId, cancellationToken);
            if (profile == null)
            {
                return (false, "Destination music folder requires a valid AutoTag profile.", null);
            }

            var engineContext = string.IsNullOrWhiteSpace(intent.PreferredEngine)
                || string.Equals(intent.PreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase)
                ? intent.SourceService
                : intent.PreferredEngine;

            var resolvedSource = DownloadEngineSettingsHelper.ApplyResolvedProfileToSettings(
                settings,
                profile,
                currentEngine: engineContext);
            var storedDownloadTagSource = DownloadTagSourceHelper.NormalizeStoredSource(
                profile.DownloadTagSource,
                DownloadTagSourceHelper.DeezerSource);
            var metadataTagSource = string.Equals(
                storedDownloadTagSource,
                DownloadTagSourceHelper.FollowDownloadEngineSource,
                StringComparison.OrdinalIgnoreCase)
                ? null
                : resolvedSource;
            return (true, null, metadataTagSource);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to apply download profile overrides for folder {FolderId}", destinationFolderId);
            }

            if (ex is InvalidOperationException invalidOperationException
                && (invalidOperationException.Message.StartsWith("Destination music folder requires a valid AutoTag profile.", StringComparison.Ordinal)
                    || invalidOperationException.Message.StartsWith("Download profile source resolution failed:", StringComparison.Ordinal)))
            {
                return (false, invalidOperationException.Message, null);
            }

            return (false, "Failed to apply destination profile settings.", null);
        }
    }

    private async Task<string?> ResolveAppleIdForStorefrontAsync(
        string? appleId,
        string sourceUrl,
        string? isrc,
        bool isVideo,
        bool preferSourceAppleId,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        appleId = ResolveAppleIdFromSourcePreference(appleId, sourceUrl, preferSourceAppleId, out var shouldReturnPreferredSourceId);
        if (shouldReturnPreferredSourceId
            || IsAppleStationId(appleId)
            || IsAppleStationUrl(sourceUrl))
        {
            return appleId;
        }

        var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront) ? "us" : settings.AppleMusic!.Storefront;
        var mediaUserToken = settings.AppleMusic?.MediaUserToken;

        if (isVideo)
        {
            if (string.IsNullOrWhiteSpace(appleId))
            {
                return appleId;
            }

            return await ResolveAppleVideoIdOrFallbackAsync(appleId, storefront, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(appleId))
        {
            var songResolved = await TryResolveAppleSongIdAsync(appleId, storefront, mediaUserToken, cancellationToken);
            if (!string.IsNullOrWhiteSpace(songResolved))
            {
                return songResolved;
            }
        }

        var isrcResolved = await TryResolveAppleSongIdByIsrcAsync(isrc, storefront, mediaUserToken, cancellationToken);
        if (!string.IsNullOrWhiteSpace(isrcResolved))
        {
            return isrcResolved;
        }

        return appleId;
    }

    private static string? ResolveAppleIdFromSourcePreference(
        string? appleId,
        string sourceUrl,
        bool preferSourceAppleId,
        out bool shouldReturnPreferredSourceId)
    {
        shouldReturnPreferredSourceId = false;
        var sourceAppleId = AppleIdParser.TryExtractFromUrl(sourceUrl);
        if (string.IsNullOrWhiteSpace(sourceAppleId) || IsAppleStationId(sourceAppleId))
        {
            return appleId;
        }

        if (preferSourceAppleId)
        {
            // For Atmos-targeted intents keep the explicit URL track id to avoid storefront remaps
            // landing on a stereo-only catalog variant.
            shouldReturnPreferredSourceId = true;
            return sourceAppleId;
        }

        return sourceAppleId;
    }

    private async Task<string?> ResolveAppleVideoIdOrFallbackAsync(string appleId, string storefront, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await _appleCatalogService.GetMusicVideoAsync(appleId, storefront, EnglishUsLocale, cancellationToken);
            var resolved = TryExtractAppleIdFromCatalog(doc);
            return string.IsNullOrWhiteSpace(resolved) ? appleId : resolved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple catalog video lookup failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }
            return appleId;
        }
    }

    private async Task<string?> TryResolveAppleSongIdAsync(
        string appleId,
        string storefront,
        string? mediaUserToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await _appleCatalogService.GetSongAsync(appleId, storefront, EnglishUsLocale, cancellationToken, mediaUserToken);
            return TryExtractAppleIdFromCatalog(doc);
        }
        catch (HttpRequestException ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple catalog song lookup failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }
            return null;
        }
        catch (JsonException ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple catalog song payload could not be parsed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }
            return null;
        }
    }

    private async Task<string?> TryResolveAppleSongIdByIsrcAsync(
        string? isrc,
        string storefront,
        string? mediaUserToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        try
        {
            using var isrcDoc = await _appleCatalogService.GetSongByIsrcAsync(isrc, storefront, EnglishUsLocale, cancellationToken, mediaUserToken);
            return TryExtractAppleIdFromCatalog(isrcDoc);
        }
        catch (HttpRequestException ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple catalog ISRC lookup failed for {Isrc}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
            }
            return null;
        }
        catch (JsonException ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple catalog ISRC payload could not be parsed for {Isrc}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
            }
            return null;
        }
    }

    private static string? TryExtractAppleIdFromCatalog(JsonDocument? doc)
    {
        if (doc == null)
        {
            return null;
        }

        var root = doc.RootElement;
        if (root.TryGetProperty("data", out var dataArr)
            && dataArr.ValueKind == JsonValueKind.Array
            && dataArr.GetArrayLength() > 0)
        {
            return dataArr[0].TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        }

        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Object &&
            results.TryGetProperty(SongsField, out var songs) && songs.ValueKind == JsonValueKind.Object &&
            songs.TryGetProperty("data", out var songData) && songData.ValueKind == JsonValueKind.Array &&
            songData.GetArrayLength() > 0)
        {
            return songData[0].TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        }

        return null;
    }

    private async Task<DownloadIntentResult?> TryBlockByDownloadGateAsync(
        bool allowManualQueueDuringEnrichment,
        CancellationToken cancellationToken)
    {
        var downloadGate = allowManualQueueDuringEnrichment
            ? await _orchestrationService.EvaluateManualQueueGateAsync(cancellationToken)
            : await _orchestrationService.EvaluateDownloadGateAsync(cancellationToken);
        if (downloadGate.Allowed)
        {
            return null;
        }

        return new DownloadIntentResult
        {
            Success = false,
            Message = string.IsNullOrWhiteSpace(downloadGate.Message)
                ? "Downloads paused while AutoTag is running."
                : downloadGate.Message,
            Engine = string.Empty,
            SkipReasonCodes = new List<string> { "download_gate_paused" },
            SkipReasons = new List<string>
            {
                string.IsNullOrWhiteSpace(downloadGate.Message)
                    ? "Downloads paused while AutoTag is running."
                    : downloadGate.Message
            }
        };
    }

    private async Task<EnqueuePreparation> PrepareEnqueueAsync(
        DownloadIntent intent,
        bool applyManualDownloadPreference,
        CancellationToken cancellationToken,
        QueueSourceSettingsSnapshot? sourceSettingsSnapshot = null,
        bool deferRecordingMatch = false)
    {
        var settings = _settingsService.LoadSettings();
        if (sourceSettingsSnapshot?.HasValues == true)
        {
            settings = sourceSettingsSnapshot.ApplyTo(settings);
        }
        var youtubeId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl);
        if (youtubeId is not null || intent.SourceService is "ytmusic" or "youtube")
        {
            if (youtubeId is null) throw new ArgumentException("YouTube downloads require an exact video URL.");
            intent.SourceService = "ytmusic";
            // Page images may be video stills. Only artwork accepted from a validated catalogue identity
            // may be shown. A fresh browser request has none; a trusted queue reconstruction already
            // carries the image the application accepted and keeps it through retries and restarts.
            intent.Cover = string.Empty;
            if (!intent.TrustPersistedYouTubeSongIdentity)
            {
                intent.DisplayCoverUrl = string.Empty;
                intent.DisplayCoverIdentityKey = string.Empty;
            }
            intent.SourceUrl = "https://music.youtube.com/watch?v=" + youtubeId;
            intent.SpotifyId = intent.DeezerId = intent.QobuzId = intent.TidalId = intent.AmazonId = intent.AppleId = intent.Isrc = "";
            // Manual admission persists the unresolved item first. The queue resolver calls
            // this same preparation with matching enabled and retains the identity checks.
            if (!deferRecordingMatch)
            {
                var identity = await ResolveTrackIdentityMatrixAsync(intent, settings, AllIdentityEngines, cancellationToken);
                if (identity is null || !identity.Candidates.Any(candidate => candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id)))
                {
                    _logger.LogWarning("YouTube recording {VideoId} could not be resolved. Catalog results: {Results}",
                        DeezSpoTag.Core.Security.LogSanitizer.OneLine(youtubeId),
                        DeezSpoTag.Core.Security.LogSanitizer.OneLine(identity is null
                            ? "no resolution"
                            : string.Join(", ", identity.Candidates.Select(candidate =>
                                candidate.Platform + ": " + candidate.Reason))));
                    throw new InvalidOperationException("Could not find a verified match for this YouTube Music song. Download blocked.");
                }
                // Artwork already available from the validated identity is part of the initial queue payload.
                ApplyValidatedDisplayCover(intent, identity, isYouTube: true);
            }
        }
        NormalizeEnqueueSettings(settings);
        var isPodcastIntent = NormalizeIntentContentType(intent);
        ApplyIntentDownloadEngineOrder(intent, settings);
        if (applyManualDownloadPreference && !isPodcastIntent && IsMusicIntent(intent))
        {
            ApplyManualDownloadPreferenceIfMissing(intent, settings);
        }

        if (!intent.DestinationFolderId.HasValue)
        {
            intent.DestinationFolderId = await ResolveRoutedDestinationFolderIdAsync(intent, settings, cancellationToken);
        }

        return new EnqueuePreparation(settings, isPodcastIntent, ResolveMetadataDestinationFolderId(intent, settings));
    }

    private static void ApplyManualDownloadPreferenceIfMissing(DownloadIntent intent, DeezSpoTagSettings settings)
    {
        if (string.IsNullOrWhiteSpace(intent.PreferredEngine))
        {
            intent.PreferredEngine = ManualDownloadPreferenceResolver.ResolvePreferredEngine(settings);
        }
    }

    private static void ApplyIntentDownloadEngineOrder(DownloadIntent intent, DeezSpoTagSettings settings)
    {
        if (intent.DownloadEngineOrder == null)
        {
            return;
        }

        var normalized = DownloadSourceOrder.NormalizeDownloadEngineOrderSettings(intent.DownloadEngineOrder);
        normalized.Enabled = true;
        settings.DownloadEngineOrder = normalized;
        settings.Service = DownloadSourceCatalog.Custom;
        intent.PreferredEngine = DownloadSourceCatalog.Custom;
    }

    private static void NormalizeEnqueueSettings(DeezSpoTagSettings settings)
    {
        if (string.Equals(settings.Service, SpotifyPlatform, StringComparison.OrdinalIgnoreCase))
        {
            settings.Service = AutoService;
        }
    }

    private static bool NormalizeIntentContentType(DownloadIntent intent)
    {
        if (string.Equals(intent.ContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || IsVideoSource(intent.SourceUrl, null))
        {
            intent.ContentType = DownloadContentTypes.Video;
            intent.Quality ??= DownloadContentTypes.Video;
            return false;
        }

        var isPodcastIntent = string.Equals(intent.ContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            || IsPodcastSource(intent.SourceUrl, null)
            || string.Equals(NormalizeContentType(intent.ContentType), DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase);
        if (isPodcastIntent)
        {
            intent.ContentType = DownloadContentTypes.Podcast;
            intent.Quality = DownloadContentTypes.Podcast;
        }

        return isPodcastIntent;
    }

    private static long? ResolveMetadataDestinationFolderId(DownloadIntent intent, DeezSpoTagSettings settings)
    {
        var routingMultiQuality = settings.MultiQuality;
        var useMultiQualityForRouting = IsMultiQualityDualEnabled(routingMultiQuality);
        return useMultiQualityForRouting
            ? (intent.DestinationFolderId ?? routingMultiQuality!.PrimaryDestinationFolderId)
            : intent.DestinationFolderId;
    }

    private static DownloadIntentResult? TryValidateExplicitEngineRouting(DownloadIntent intent, EnqueuePreparation preparation)
    {
        var normalizedPreferredEngine = intent.PreferredEngine?.Trim().ToLowerInvariant() ?? string.Empty;
        var intentRequestsAuto = string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase);
        var targetQuality = string.IsNullOrWhiteSpace(intent.Quality) ? null : intent.Quality;
        if (RequiresAppleOnly(intent, targetQuality)
            && !string.IsNullOrWhiteSpace(normalizedPreferredEngine)
            && !intentRequestsAuto
            && !string.Equals(normalizedPreferredEngine, ApplePlatform, StringComparison.OrdinalIgnoreCase))
        {
            return new DownloadIntentResult
            {
                Success = false,
                Message = "Apple video downloads must use the Apple engine.",
                Engine = string.Empty
            };
        }

        if (!preparation.IsPodcastIntent)
        {
            return null;
        }

        var podcastEngine = ResolvePodcastEngine(intent, normalizedPreferredEngine);
        return string.IsNullOrWhiteSpace(podcastEngine)
            ? new DownloadIntentResult
            {
                Success = false,
                Message = "Podcast downloads require an explicit supported engine/source URL. No fallback is allowed.",
                Engine = string.Empty
            }
            : null;
    }

    private EnqueueRoutingState PrepareEnqueueRouting(
        DownloadIntent intent,
        EnqueuePreparation preparation,
        bool allowAutomaticSecondaryQuality)
    {
        var settings = preparation.Settings;
        var initialRouting = ApplyInitialContentRouting(intent, preparation);
        var explicitStereoRequest = initialRouting.ExplicitStereoRequest;
        var targetQuality = initialRouting.TargetQuality;

        PlatformLinkResult? availability = null;
        var multiQuality = settings.MultiQuality;
        var useMultiQuality = allowAutomaticSecondaryQuality && IsMultiQualityDualEnabled(multiQuality);

        // Secondary Atmos queueing should not depend solely on pre-hydrated Atmos metadata.
        // In dual-profile mode we always keep a stereo primary + Atmos secondary path for
        // music intents (except videos), even when the incoming request explicitly mentions Atmos.
        var useAtmosStereoDual = useMultiQuality && IsMusicIntent(intent) && !IsVideoIntent(intent);
        var normalizedPreferredEngine = intent.PreferredEngine?.Trim().ToLowerInvariant() ?? string.Empty;
        var intentRequestsAuto = string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase);
        var appleOnlyRequired = RequiresAppleOnly(intent, targetQuality);
        if (appleOnlyRequired)
        {
            normalizedPreferredEngine = ApplePlatform;
            intent.PreferredEngine = ApplePlatform;
            intentRequestsAuto = false;
        }

        if (preparation.IsPodcastIntent)
        {
            normalizedPreferredEngine = ResolvePodcastEngine(intent, normalizedPreferredEngine);
            intent.PreferredEngine = normalizedPreferredEngine;
            intentRequestsAuto = false;
        }

        if (useAtmosStereoDual && appleOnlyRequired && !IsVideoIntent(intent))
        {
            appleOnlyRequired = false;
        }

        var routingServiceOverride = ResolveRoutingServiceOverride(normalizedPreferredEngine);
        var autoSources = preparation.IsPodcastIntent
            ? DownloadSourceOrder.ResolveEngineQualitySources(settings, normalizedPreferredEngine, DownloadContentTypes.Podcast, strict: true)
            : DownloadSourceOrder.ResolveQualityAutoSources(
                settings,
                includeDeezer: true,
                targetQuality: targetQuality,
                forcedServiceOverride: routingServiceOverride);
        autoSources = PrioritizeAutoSourcesByHealth(autoSources, settings, intentRequestsAuto, normalizedPreferredEngine);
        var preferredEngine = ResolvePreferredEngine(normalizedPreferredEngine, intentRequestsAuto, appleOnlyRequired, preparation.IsPodcastIntent, autoSources);
        targetQuality = NormalizeTargetQuality(intent, settings, preferredEngine, targetQuality, explicitStereoRequest, useAtmosStereoDual);
        targetQuality = ResolveEnabledDownloadQuality(settings, preferredEngine, targetQuality);
        if (useAtmosStereoDual)
        {
            autoSources = RemoveAtmosAutoSources(autoSources);
        }

        intent.SpotifyId = FirstNonEmpty(intent.SpotifyId, TryExtractSpotifyId(intent.SourceUrl)) ?? string.Empty;

        return new EnqueueRoutingState(normalizedPreferredEngine, intentRequestsAuto, appleOnlyRequired, autoSources, preferredEngine, targetQuality, availability, useAtmosStereoDual);
    }

    private static InitialContentRoutingState ApplyInitialContentRouting(
        DownloadIntent intent,
        EnqueuePreparation preparation)
    {
        var normalizedRequestedContentType = NormalizeContentType(intent.ContentType);
        var explicitAtmosRequest = string.Equals(normalizedRequestedContentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase);
        var explicitStereoRequest = string.Equals(normalizedRequestedContentType, DownloadContentTypes.Stereo, StringComparison.OrdinalIgnoreCase);
        if (explicitAtmosRequest && string.IsNullOrWhiteSpace(intent.Quality))
        {
            intent.Quality = AtmosQuality;
        }

        var targetQuality = string.IsNullOrWhiteSpace(intent.Quality) ? null : intent.Quality;
        if (ShouldApplySettingsAtmosSource(intent, preparation, explicitStereoRequest))
        {
            var atmosEngine = NormalizeAtmosEngine(preparation.Settings.MultiQuality?.AtmosEngine);
            intent.ContentType = DownloadContentTypes.Atmos;
            targetQuality = ResolveAtmosQualityForEngine(atmosEngine);
            intent.Quality = targetQuality;
            explicitAtmosRequest = true;
        }

        return new InitialContentRoutingState(explicitAtmosRequest, explicitStereoRequest, targetQuality);
    }

    private static bool ShouldApplySettingsAtmosSource(
        DownloadIntent intent,
        EnqueuePreparation preparation,
        bool explicitStereoRequest)
    {
        return SettingsRequestsAtmosSource(preparation.Settings)
            && IsMusicIntent(intent)
            && !IsVideoIntent(intent)
            && !preparation.IsPodcastIntent
            && !explicitStereoRequest;
    }

    private static string? ResolveRoutingServiceOverride(string normalizedPreferredEngine)
    {
        if (string.IsNullOrWhiteSpace(normalizedPreferredEngine))
        {
            return null;
        }

        return string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase)
            ? AutoService
            : normalizedPreferredEngine;
    }

    private static DownloadIntentResult? TryValidateRoutingSources(EnqueueRoutingState routing)
    {
        if (routing.AutoSources.Count != 0)
        {
            return null;
        }

        return new DownloadIntentResult
        {
            Success = false,
            Message = "No auto sources available for fallback.",
            Engine = string.Empty
        };
    }

    private static int ResolveAutoStartIndex(string? preferredEngine, string resolvedPreferredEngine, List<string> autoSources)
    {
        if (string.IsNullOrWhiteSpace(preferredEngine))
        {
            return 0;
        }

        for (var i = 0; i < autoSources.Count; i++)
        {
            var step = DownloadSourceOrder.DecodeAutoSource(autoSources[i]);
            if (string.Equals(step.Source, resolvedPreferredEngine, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static bool TryAcceptResolvedCandidate(
        string candidateEngine,
        (string Engine, string? SourceUrl, string Message, string MappingSource) candidate,
        out string reason)
    {
        reason = string.Empty;
        if (!string.IsNullOrWhiteSpace(candidate.Message) && candidate.Engine == string.Empty)
        {
            reason = candidate.Message;
            return false;
        }

        var missingUrl = string.IsNullOrWhiteSpace(candidate.SourceUrl)
            && candidateEngine is DeezerPlatform or QobuzPlatform or TidalPlatform or AmazonPlatform or ApplePlatform;
        if (missingUrl)
        {
            reason = "missing_url";
            return false;
        }

        return true;
    }

    private static string ResolvePreferredEngine(
        string normalizedPreferredEngine,
        bool intentRequestsAuto,
        bool appleOnlyRequired,
        bool isPodcastIntent,
        List<string> autoSources)
    {
        if (appleOnlyRequired)
        {
            return ApplePlatform;
        }

        if (isPodcastIntent)
        {
            return normalizedPreferredEngine;
        }

        var shouldUseAutoSource = string.IsNullOrWhiteSpace(normalizedPreferredEngine)
            || intentRequestsAuto
            || IsMultiEngineService(normalizedPreferredEngine);
        return shouldUseAutoSource
            ? DownloadSourceOrder.DecodeAutoSource(autoSources[0]).Source
            : normalizedPreferredEngine;
    }

    private static string? NormalizeTargetQuality(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        string preferredEngine,
        string? targetQuality,
        bool explicitStereoRequest,
        bool useAtmosStereoDual)
    {
        if (string.IsNullOrWhiteSpace(targetQuality))
        {
            targetQuality = ResolvePreferredQuality(settings, preferredEngine);
        }

        if (explicitStereoRequest && (string.IsNullOrWhiteSpace(targetQuality) || IsAtmosQuality(targetQuality)))
        {
            targetQuality = ResolveStereoPreferredQuality(settings, preferredEngine) ?? targetQuality;
        }

        if (!useAtmosStereoDual)
        {
            return targetQuality;
        }

        if (string.IsNullOrWhiteSpace(targetQuality) || IsAtmosQuality(targetQuality))
        {
            targetQuality = ResolveStereoPreferredQuality(settings, preferredEngine) ?? targetQuality;
        }

        if (!string.IsNullOrWhiteSpace(intent.Quality) && IsAtmosQuality(intent.Quality))
        {
            intent.Quality = targetQuality ?? intent.Quality;
        }

        return targetQuality;
    }

    private static List<string> RemoveAtmosAutoSources(IEnumerable<string> autoSources)
    {
        return autoSources
            .Where(source =>
            {
                var decoded = DownloadSourceOrder.DecodeAutoSource(source);
                return !IsAtmosQuality(decoded.Quality);
            })
            .ToList();
    }

    private static bool IsVideoIntent(DownloadIntent intent)
    {
        return IsVideoSource(intent.SourceUrl, null)
            || string.Equals(intent.ContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase);
    }

    private string? ApplyResolvedQuality(DownloadIntent intent, DeezSpoTagSettings settings, string engine, string? selectedQuality)
    {
        if (!IsMusicIntent(intent))
        {
            return ResolveNonMusicResolvedQuality(intent, selectedQuality);
        }

        return selectedQuality;
    }

    private static string? ResolveEnabledDownloadQuality(DeezSpoTagSettings settings, string? engine, string? selectedQuality)
    {
        if (settings.DownloadEngineOrder?.Enabled != true || string.IsNullOrWhiteSpace(engine))
        {
            return selectedQuality;
        }

        var enabledQualities = DownloadSourceOrder.ResolveEngineQualitySources(
                settings,
                engine,
                requestedQuality: null,
                strict: false)
            .Select(DownloadSourceOrder.DecodeAutoSource)
            .Where(step => string.Equals(step.Source, engine, StringComparison.OrdinalIgnoreCase))
            .Select(step => step.Quality)
            .Where(quality => !string.IsNullOrWhiteSpace(quality))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (enabledQualities.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(selectedQuality)
            && enabledQualities.Any(quality => string.Equals(quality, selectedQuality, StringComparison.OrdinalIgnoreCase)))
        {
            return selectedQuality;
        }

        return enabledQualities[0];
    }

    private static string? ResolveNonMusicResolvedQuality(DownloadIntent intent, string? selectedQuality)
    {
        var normalizedContentType = NormalizeContentType(intent.ContentType);
        if (string.Equals(normalizedContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            || IsPodcastSource(intent.SourceUrl, null))
        {
            return DownloadContentTypes.Podcast;
        }

        if (string.Equals(normalizedContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || IsVideoSource(intent.SourceUrl, null))
        {
            return DownloadContentTypes.Video;
        }

        return selectedQuality;
    }

    private async Task<(DownloadIntentResult? Failure, string? ResolvedDownloadTagSource)> TryValidateEnqueueProfileAsync(DownloadIntent intent, EnqueuePreparation preparation, CancellationToken cancellationToken)
    {
        if (!IsMusicIntent(intent))
        {
            return (null, null);
        }

        var profileResult = await ApplyDownloadProfileOverridesAsync(intent, preparation.Settings, preparation.MetadataDestinationFolderId, cancellationToken);
        if (profileResult.Applied)
        {
            return (null, profileResult.ResolvedDownloadTagSource);
        }

        return (new DownloadIntentResult
        {
            Success = false,
            Engine = string.Empty,
            Message = profileResult.Error ?? "Destination music folder requires a valid AutoTag profile."
        }, null);
    }

    private async Task<(string Engine, string? SourceUrl, string Message, string MappingSource)> ResolveIntentAsync(
        DownloadIntent intent,
        string engine,
        bool preferIsrcOnly,
        PlatformLinkResult? preResolved,
        DeezSpoTagSettings? effectiveSettings,
        CancellationToken cancellationToken,
        Func<Task<TrackIdentityResolution?>>? resolveIdentity = null)
    {
        var bootstrap = BootstrapIntentResolution(intent);
        var sourceUrl = bootstrap.SourceUrl;
        var settings = effectiveSettings ?? _settingsService.LoadSettings();
        await TryHydrateIntentIsrcFromBootstrapAsync(intent, bootstrap);
        var directIdentityResult = TryResolveDirectEngineIdentity(intent, engine, sourceUrl);
        if (directIdentityResult.HasValue)
        {
            return directIdentityResult.Value;
        }

        var directResult = TryResolveDirectIntentSource(engine, sourceUrl, bootstrap.NormalizedDeezerId, bootstrap.IsPodcastIntent);
        if (directResult.HasValue)
        {
            return directResult.Value;
        }

        var identityResolution = resolveIdentity is not null
            ? await resolveIdentity()
            : await ResolveTrackIdentityMatrixAsync(
                intent, settings, BuildIdentityTargetsForDownload(settings, new[] { engine }), cancellationToken);
        var catalogAlreadyAttempted = resolveIdentity is not null && identityResolution?.Candidates.Any(candidate =>
            string.Equals(candidate.Platform, engine, StringComparison.OrdinalIgnoreCase)) == true;
        if (resolveIdentity is not null && identityResolution is not null)
            preResolved ??= BuildAvailabilityFromIdentity(identityResolution) ?? new PlatformLinkResult();

        (string Engine, string? SourceUrl, string Message, string MappingSource) PreserveIdentityRejection(
            (string Engine, string? SourceUrl, string Message, string MappingSource) candidate)
        {
            if (candidate.Engine == engine && IsServiceUrlMatch(candidate.SourceUrl ?? string.Empty, engine))
            {
                return candidate;
            }
            var rejections = identityResolution?.Candidates
                .Where(candidate => !candidate.Accepted && string.Equals(candidate.Platform, engine, StringComparison.OrdinalIgnoreCase))
                .Select(candidate => FirstNonEmpty(candidate.Reason, candidate.Source))
                .Where(static reason => !string.IsNullOrWhiteSpace(reason)).Distinct().ToList();
            if (rejections is not { Count: > 0 })
            {
                return candidate;
            }
            var failed = identityResolution!.Candidates
                .Where(candidate => !candidate.Accepted && string.Equals(candidate.Platform, engine, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var allEvidence = failed.SelectMany(static candidate => candidate.LookupEvidence ?? []).ToList();
            var selected = FallbackFailureClassifier.SelectLookupFailure(allEvidence);
            var reason = string.Join("; ", rejections);
            // The shared reducer decides the cause; reason suffixes are only a legacy fallback
            // when a provider adapter supplied no evidence at all.
            var family = selected?.FailureClass
                ?? failed.Select(static candidate => candidate.FailureClass)
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?? (rejections.Any(static value => value!.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                    ? FallbackFailureClassifier.ProviderTimeout
                    : rejections.Any(static value => value!.EndsWith("-error", StringComparison.OrdinalIgnoreCase))
                        ? FallbackFailureClassifier.CatalogLookupFailed
                        : FallbackFailureClassifier.IdentityUnresolved);
            string diagnosis;
            if (allEvidence.Count > 0)
            {
                diagnosis = FallbackFailureClassifier.BuildLookupFailureDetail(engine, null, allEvidence);
            }
            else
            {
                // Legacy adapters carry no route evidence; keep their truthful reason wording.
                diagnosis = family.Contains(FallbackFailureClassifier.ProviderTimeout, StringComparison.OrdinalIgnoreCase)
                    ? "provider timed out"
                    : family.Contains(FallbackFailureClassifier.AuthenticationRequired, StringComparison.OrdinalIgnoreCase)
                        ? "authentication required"
                        : family.Contains(FallbackFailureClassifier.CatalogLookupFailed, StringComparison.OrdinalIgnoreCase)
                            ? "catalog lookup failed"
                            : "identity_unresolved";
                var legacyStatus = failed.FirstOrDefault(value => value.HttpStatusCode is > 0)?.HttpStatusCode;
                if (legacyStatus is > 0)
                {
                    diagnosis += " (HTTP " + legacyStatus.Value.ToString(CultureInfo.InvariantCulture) + ")";
                }
            }
            var diagnosisWithEngine = allEvidence.Count > 0 ? diagnosis : $"{engine} {diagnosis}";
            return (string.Empty, null, $"{candidate.Message} {diagnosisWithEngine}: {reason}".Trim(), candidate.MappingSource);
        }

        var generatedIdentityResult = TryResolveDirectEngineIdentity(intent, engine, sourceUrl);
        if (generatedIdentityResult.HasValue)
        {
            return generatedIdentityResult.Value;
        }

        var amazonDeezerResult = TryResolveAmazonMappedDeezerSource(intent, engine);
        if (amazonDeezerResult.HasValue)
        {
            return amazonDeezerResult.Value;
        }

        var userCountry = settings.DeezerCountry;
        var strictSpotifyDeezerMode = IsStrictSpotifyDeezerMode(settings, engine, sourceUrl, intent.SpotifyId);
        var resolverStrictMode = settings.StrictSpotifyDeezerMode;

        // The queue's matrix already ran this native lookup; quality changes do not
        // justify repeating the same catalog request and timeout within this attempt.
        var isrcFastResult = catalogAlreadyAttempted ? null
            : await TryResolveIsrcIntentSourceAsync(intent, engine, preferIsrcOnly, cancellationToken);
        if (isrcFastResult.HasValue)
        {
            return isrcFastResult.Value;
        }

        if (strictSpotifyDeezerMode)
        {
            return BuildStrictSpotifyDeezerFailure(intent.Isrc);
        }

        var nativeResolutionResult = catalogAlreadyAttempted ? null
            : await TryResolveEngineSpecificIntentUrlAsync(intent, engine, cancellationToken);
        if (nativeResolutionResult.HasValue)
        {
            return PreserveIdentityRejection(nativeResolutionResult.Value);
        }

        if (string.Equals(engine, SpotifyPlatform, StringComparison.OrdinalIgnoreCase)
            || string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var nativeMismatchResult = BuildMismatchedEngineResolution(engine, sourceUrl, intent.Isrc);
            return PreserveIdentityRejection(nativeMismatchResult ?? (engine, sourceUrl, string.Empty, string.Empty));
        }

        PlatformLinkResult? platformLinks = await ResolvePlatformLinksForIntentAsync(
            intent,
            sourceUrl,
            bootstrap.NormalizedDeezerId,
            userCountry,
            preResolved,
            cancellationToken);
        await TryHydrateIntentIsrcFromSourceUrlAsync(intent, platformLinks, sourceUrl);

        var mappedResult = await TryResolveViaPlatformLinksAsync(
            intent,
            platformLinks,
            engine,
            sourceUrl,
            userCountry,
            "platform-link",
            cancellationToken);
        if (mappedResult.HasValue)
        {
            return mappedResult.Value;
        }

        platformLinks = await TryResolveFallbackPlatformLinksAsync(intent, engine, settings, resolverStrictMode, userCountry, platformLinks, cancellationToken);
        mappedResult = await TryResolveViaPlatformLinksAsync(
            intent,
            platformLinks,
            engine,
            sourceUrl,
            userCountry,
            "platform-link-fallback-search",
            cancellationToken);
        if (mappedResult.HasValue)
        {
            return mappedResult.Value;
        }

        await TryHydrateQobuzIntentIsrcAsync(intent, platformLinks, engine, settings, cancellationToken);

        var mismatchResult = BuildMismatchedEngineResolution(engine, sourceUrl, intent.Isrc);
        if (mismatchResult.HasValue)
        {
            return PreserveIdentityRejection(mismatchResult.Value);
        }

        return PreserveIdentityRejection((engine, sourceUrl, string.Empty, string.Empty));
    }

    private static bool ShouldSkipWatchlistPreEnqueueMetadataHydration(DownloadIntent intent)
    {
        var isWatchlistIntent = !string.IsNullOrWhiteSpace(intent.WatchlistOrigin)
            || !string.IsNullOrWhiteSpace(intent.WatchlistSource)
            || !string.IsNullOrWhiteSpace(intent.WatchlistPlaylistId)
            || !string.IsNullOrWhiteSpace(intent.WatchlistTrackId);
        if (!isWatchlistIntent)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(intent.SourceUrl)
            && string.IsNullOrWhiteSpace(intent.SpotifyId)
            && string.IsNullOrWhiteSpace(intent.DeezerId)
            && string.IsNullOrWhiteSpace(intent.AppleId)
            && string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return false;
        }

        if (string.Equals(intent.SourceService, "boomplay", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(intent.Title)
            && !string.IsNullOrWhiteSpace(intent.Artist);
    }

    private static IntentResolutionBootstrap BootstrapIntentResolution(DownloadIntent intent)
    {
        var sourceUrl = intent.SourceUrl ?? string.Empty;
        var isPodcastIntent = IsIntentPodcast(intent, sourceUrl);
        var normalizedDeezerId = BootstrapIntentDeezerIdentity(intent, sourceUrl, isPodcastIntent, ref sourceUrl);
        return new IntentResolutionBootstrap(sourceUrl, isPodcastIntent, normalizedDeezerId);
    }

    private async Task TryHydrateIntentIsrcFromBootstrapAsync(
        DownloadIntent intent,
        IntentResolutionBootstrap bootstrap)
    {
        if (bootstrap.IsPodcastIntent
            || !string.IsNullOrWhiteSpace(intent.Isrc)
            || string.IsNullOrWhiteSpace(bootstrap.NormalizedDeezerId))
        {
            return;
        }

        intent.Isrc = await ResolveDeezerIsrcAsync(bootstrap.NormalizedDeezerId) ?? string.Empty;
    }

    private async Task TryHydrateIntentFromAmazonAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        var amazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.TryExtractAmazonTrackId(intent.SourceUrl, RegexTimeout);
        if (string.IsNullOrWhiteSpace(amazonId))
        {
            intent.AmazonId = string.Empty;
            return;
        }

        intent.AmazonId = amazonId;

        if (string.IsNullOrWhiteSpace(intent.DeezerId))
        {
            intent.DeezerId = await ResolveDeezerTrackIdFromMetadataAsync(intent) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(intent.Isrc))
        {
            var normalizedDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
            if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
            {
                intent.DeezerId = normalizedDeezerId;
                intent.Isrc = await ResolveDeezerIsrcAsync(normalizedDeezerId) ?? string.Empty;
            }
        }
    }

    private static (string Engine, string? SourceUrl, string Message, string MappingSource)? TryResolveAmazonMappedDeezerSource(
        DownloadIntent intent,
        string engine)
    {
        if (!string.Equals(engine, DeezerPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalizedDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
        return string.IsNullOrWhiteSpace(normalizedDeezerId)
            ? null
            : (engine, $"https://www.deezer.com/track/{normalizedDeezerId}", string.Empty, "amazon-id-deezer-metadata");
    }

    private static bool IsStrictSpotifyDeezerMode(
        DeezSpoTagSettings settings,
        string engine,
        string sourceUrl,
        string? spotifyId)
    {
        return settings.StrictSpotifyDeezerMode
            && string.Equals(engine, DeezerPlatform, StringComparison.OrdinalIgnoreCase)
            && IsSpotifyDrivenIntent(sourceUrl, spotifyId);
    }

    private static (string Engine, string? SourceUrl, string Message, string MappingSource) BuildStrictSpotifyDeezerFailure(string? isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return (string.Empty, string.Empty, "Strict Spotify->Deezer mode requires an ISRC to resolve an exact match.", string.Empty);
        }

        return (string.Empty, string.Empty, "Strict Spotify->Deezer mode could not resolve an exact Deezer match by ISRC.", string.Empty);
    }

    private async Task TryHydrateIntentIsrcFromSourceUrlAsync(
        DownloadIntent intent,
        PlatformLinkResult? platformLinks,
        string sourceUrl)
    {
        if (platformLinks != null || !string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return;
        }

        var deezerTrackId = TryExtractDeezerTrackId(sourceUrl);
        if (!string.IsNullOrWhiteSpace(deezerTrackId))
        {
            intent.Isrc = await ResolveDeezerIsrcAsync(deezerTrackId) ?? string.Empty;
        }
    }

    private async Task<(string Engine, string? SourceUrl, string Message, string MappingSource)?> TryResolveViaPlatformLinksAsync(
        DownloadIntent intent,
        PlatformLinkResult? platformLinks,
        string engine,
        string sourceUrl,
        string userCountry,
        string mappingSource,
        CancellationToken cancellationToken)
    {
        if (platformLinks == null)
        {
            return null;
        }

        var mapped = await TryResolvePlatformLinkMappingAsync(
            intent,
            platformLinks,
            engine,
            sourceUrl,
            userCountry,
            mappingSource,
            cancellationToken);
        if (!mapped.Resolved || string.IsNullOrWhiteSpace(mapped.Url) || !IsServiceUrlMatch(mapped.Url, engine))
        {
            return null;
        }

        return (engine, mapped.Url, string.Empty, mapped.MappingSource);
    }

    private async Task TryHydrateQobuzIntentIsrcAsync(
        DownloadIntent intent,
        PlatformLinkResult? platformLinks,
        string engine,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return;
        }

        var deezerId = await ResolveQobuzDeezerIdAsync(intent, platformLinks, cancellationToken);
        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            var normalizedDeezerId = NormalizeDeezerTrackId(deezerId);
            if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
            {
                intent.Isrc = await ResolveDeezerIsrcAsync(normalizedDeezerId) ?? string.Empty;
            }
        }

        if (!string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return;
        }

        try
        {
            var normalized = await ResolveFallbackDeezerIdAsync(
                intent,
                settings.FallbackSearch,
                settings.StrictSpotifyDeezerMode,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                intent.Isrc = await ResolveDeezerIsrcAsync(normalized) ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Fallback Deezer lookup failed for Spotify intent.");
        }
    }

    private async Task<string> ResolveQobuzDeezerIdAsync(
        DownloadIntent intent,
        PlatformLinkResult? platformLinks,
        CancellationToken cancellationToken)
    {
        var deezerId = string.IsNullOrWhiteSpace(intent.DeezerId) ? string.Empty : intent.DeezerId;
        if (platformLinks != null)
        {
            deezerId = !string.IsNullOrWhiteSpace(platformLinks.DeezerId)
                ? platformLinks.DeezerId
                : TryExtractDeezerTrackId(platformLinks.DeezerUrl ?? string.Empty) ?? string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            return deezerId;
        }

        var spotifyId = string.IsNullOrWhiteSpace(intent.SpotifyId)
            ? platformLinks?.SpotifyId
            : intent.SpotifyId;
        if (string.IsNullOrWhiteSpace(spotifyId))
        {
            return string.Empty;
        }

        intent.SpotifyId = spotifyId;
        await EnsureSpotifyMappedDeezerIdentityAsync(intent, _settingsService.LoadSettings(), cancellationToken);
        return NormalizeDeezerTrackId(intent.DeezerId) ?? string.Empty;
    }

    private async Task<(string Engine, string? SourceUrl, string Message, string MappingSource)?> TryResolveEngineSpecificIntentUrlAsync(
        DownloadIntent intent,
        string engine,
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var normalizedEngine = NormalizeEngineName(engine);
        var resolution = await _trackIdentityResolver.ResolveAsync(
            BuildIdentityResolutionRequest(intent, settings, new[] { normalizedEngine }, new[] { normalizedEngine }),
            cancellationToken);
        ApplyResolvedIdentity(intent, resolution);
        var resolvedUrl = ResolveSourceUrlFromIdentityResolution(resolution, normalizedEngine)
            ?? ResolveSourceUrlFromIntentIdentity(intent, normalizedEngine);
        return string.IsNullOrWhiteSpace(resolvedUrl)
            ? null
            : (engine, resolvedUrl, string.Empty, "central-identity");
    }

    private static TrackIdentityResolutionRequest BuildIdentityResolutionRequest(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        IReadOnlyList<string> targets,
        IReadOnlyList<string> required)
        => new(
            SourcePlatform: FirstNonEmpty(intent.SourceService, InferPlatformFromUrl(intent.SourceUrl)),
            SourceUrl: FirstNonEmpty(intent.SourceUrl, intent.Url),
            Title: intent.Title,
            Artist: intent.Artist,
            Album: intent.Album,
            Isrc: intent.Isrc,
            DurationMs: intent.DurationMs > 0 ? intent.DurationMs : null,
            SpotifyId: intent.SpotifyId,
            DeezerId: intent.DeezerId,
            AppleId: intent.AppleId,
            QobuzId: intent.QobuzId,
            TidalId: intent.TidalId,
            AmazonId: intent.AmazonId,
            TargetPlatforms: targets,
            Storefront: settings.AppleMusic?.Storefront,
            Language: EnglishUsLocale,
            MediaUserToken: settings.AppleMusic?.MediaUserToken,
            RequiredPlatforms: required,
            ResolvedYouTubeSongId: intent.TrustPersistedYouTubeSongIdentity ? intent.ResolvedYouTubeSongId : null,
            ResolvedYouTubeSongUrl: intent.TrustPersistedYouTubeSongIdentity ? intent.ResolvedYouTubeSongUrl : null,
            ResolvedYouTubeSongDurationMs: intent.TrustPersistedYouTubeSongIdentity ? intent.ResolvedYouTubeSongDurationMs : null,
            TrustPersistedSongIdentity: intent.TrustPersistedYouTubeSongIdentity,
            OriginalYouTubeMusicId: intent.OriginalYouTubeMusicId,
            OriginalYouTubeMusicUrl: intent.OriginalYouTubeMusicUrl,
            TidalAudioQuality: string.IsNullOrWhiteSpace(intent.TidalAudioQuality) ? null : intent.TidalAudioQuality,
            TidalMediaTags: intent.TidalMediaTags,
            TidalAudioModes: intent.TidalAudioModes);

    private static string? ResolveSourceUrlFromIdentityResolution(
        TrackIdentityResolution resolution,
        string engine)
        => NormalizeEngineName(engine) switch
        {
            SpotifyPlatform => resolution.SpotifyUrl,
            DeezerPlatform => resolution.DeezerUrl,
            ApplePlatform => resolution.AppleUrl,
            QobuzPlatform => resolution.QobuzUrl,
            TidalPlatform => resolution.TidalUrl,
            AmazonPlatform => resolution.AmazonUrl,
            _ => null
        };

    private static (string Engine, string? SourceUrl, string Message, string MappingSource)? BuildMismatchedEngineResolution(
        string engine,
        string sourceUrl,
        string? isrc)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl) || IsServiceUrlMatch(sourceUrl, engine))
        {
            return null;
        }

        if (string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(isrc)
                ? (string.Empty, string.Empty, "missing_isrc", string.Empty)
                : (engine, string.Empty, string.Empty, "qobuz-isrc");
        }

        return (string.Empty, string.Empty, "Unable to resolve mapping for requested engine.", string.Empty);
    }

    private async Task<PlatformLinkResult?> ResolveAvailabilityAsync(DownloadIntent intent, CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var userCountry = settings.DeezerCountry;
        ApplySourceUrlIdentity(intent);
        var platformLinks = await ResolveInitialAvailabilityAsync(intent, userCountry, cancellationToken);
        platformLinks = await ApplyQobuzAvailabilityFallbackAsync(intent, platformLinks, cancellationToken);
        ApplyAvailabilityIdentity(intent, platformLinks);
        await ResolveMissingAppleIdentityAsync(intent, settings, cancellationToken);
        return platformLinks;
    }

    private async Task<TrackIdentityResolution?> ResolveTrackIdentityMatrixAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        IEnumerable<string>? targetEngines,
        CancellationToken cancellationToken)
    {
        ApplySourceUrlIdentity(intent);
        var engines = BuildIdentityEngineSet(targetEngines);
        if (engines.Count == 0)
        {
            return null;
        }

        var resolution = await ResolveCentralIdentityAsync(intent, settings, engines, cancellationToken);
        ApplyResolvedIdentity(intent, resolution);
        return resolution;
    }

    private static IEnumerable<string> BuildIdentityTargetsForDownload(
        DeezSpoTagSettings settings,
        IEnumerable<string> targetEngines)
    {
        var engines = targetEngines
            .Where(engine => !string.IsNullOrWhiteSpace(engine))
            .Select(engine => engine.Trim())
            .ToList();

        // Every music download carries the independently resolved stereo identity matrix.
        // A catalog where the track is unavailable remains empty; it must not prevent the
        // other platform identities from being resolved and retained.
        AddIdentityTargets(
            engines,
            [SpotifyPlatform, DeezerPlatform, ApplePlatform, QobuzPlatform, TidalPlatform, AmazonPlatform]);

        if (ShouldResolveAppleIdentityForArtwork(settings)
            && !engines.Contains(ApplePlatform, StringComparer.OrdinalIgnoreCase))
        {
            engines.Add(ApplePlatform);
        }

        if (settings.SaveArtwork || settings.Tags?.Cover == true)
        {
            AddIdentityTargets(engines, ArtworkFallbackHelper.ResolveOrder(settings));
        }

        if (settings.SaveArtworkArtist)
        {
            AddIdentityTargets(engines, ArtworkFallbackHelper.ResolveArtistOrder(settings));
        }

        if (LyricsSettingsPolicy.CanFetchLyrics(settings))
        {
            var lyricsProviders = string.IsNullOrWhiteSpace(settings.LyricsFallbackOrder)
                ? new[] { ApplePlatform, DeezerPlatform, SpotifyPlatform }
                : settings.LyricsFallbackOrder.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            AddIdentityTargets(
                engines,
                settings.LyricsFallbackEnabled ? lyricsProviders : lyricsProviders.Take(1));
        }

        return engines;
    }

    private static void AddIdentityTargets(List<string> engines, IEnumerable<string> sources)
    {
        foreach (var normalized in sources
                     .Select(source => source.Trim().ToLowerInvariant() switch
                     {
                         "applemusic" or "apple-music" or "apple_music" or "itunes" => ApplePlatform,
                         _ => source.Trim().ToLowerInvariant()
                     })
                     .Where(normalized => normalized is (ApplePlatform or DeezerPlatform or SpotifyPlatform
                             or QobuzPlatform or TidalPlatform or AmazonPlatform)
                         && !engines.Contains(normalized, StringComparer.OrdinalIgnoreCase)))
        {
            engines.Add(normalized);
        }
    }

    private static bool ShouldResolveAppleIdentityForArtwork(DeezSpoTagSettings settings)
    {
        if (settings.SaveAnimatedArtwork
            || settings.SaveSquareAnimatedArtwork
            || settings.SaveTallAnimatedArtwork)
        {
            return true;
        }

        var needsCoverArtwork = settings.SaveArtwork || settings.Tags?.Cover == true;
        return needsCoverArtwork
               && (string.IsNullOrWhiteSpace(settings.ArtworkFallbackOrder)
                   || settings.ArtworkFallbackOrder.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Any(source => string.Equals(source, ApplePlatform, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Resolves the full identity matrix for a watchlist track at missing-table insert
    /// time, reusing the exact central resolution path downloads use today. The matrix
    /// design is unchanged; the result is stored on the missing row so admission can
    /// transfer the track to the download queue with all platform IDs already resolved.
    /// </summary>
    internal Task<TrackIdentityResolution> ResolveIdentityForWatchlistTrackAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
        => ResolveCentralIdentityAsync(intent, _settingsService.LoadSettings(), AllIdentityEngines, cancellationToken);

    /// <summary>
    /// Applies a previously stored identity-matrix resolution onto a dispatch intent.
    /// Identical to <see cref="ApplyResolvedIdentity"/>; exposed so missing-table
    /// admission can reuse the stored resolution instead of re-resolving live.
    /// </summary>
    internal static void ApplyStoredIdentityResolution(DownloadIntent intent, TrackIdentityResolution resolution)
        => ApplyResolvedIdentity(intent, resolution);

    private Task<TrackIdentityResolution> ResolveCentralIdentityAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        IEnumerable<string>? targetEngines,
        CancellationToken cancellationToken)
    {
        var engines = BuildIdentityEngineSet(targetEngines);
        return _trackIdentityResolver.ResolveAsync(
            BuildIdentityResolutionRequest(intent, settings, engines.ToArray(), engines.ToArray()),
            cancellationToken);
    }

    private static PlatformLinkResult? BuildAvailabilityFromIdentity(TrackIdentityResolution resolution)
    {
        var availability = new PlatformLinkResult
        {
            Isrc = resolution.Isrc,
            SpotifyId = resolution.SpotifyId,
            SpotifyUrl = resolution.SpotifyUrl,
            DeezerId = resolution.DeezerId,
            DeezerUrl = resolution.DeezerUrl,
            AppleMusicUrl = resolution.AppleUrl,
            QobuzUrl = resolution.QobuzUrl,
            TidalUrl = resolution.TidalUrl,
            AmazonUrl = resolution.AmazonUrl,
            SourceTitle = resolution.Title,
            SourceArtist = resolution.Artist,
            SourceType = TrackType
        };

        return availability.HasAnyResolvedLink() || !string.IsNullOrWhiteSpace(availability.Isrc)
            ? availability
            : null;
    }

    private async Task<string?> ResolveQobuzUrlFromCentralIdentityAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var resolution = await ResolveCentralIdentityAsync(intent, settings, new[] { QobuzPlatform }, cancellationToken);
        ApplyResolvedIdentity(intent, resolution);
        return resolution.QobuzUrl ?? ResolveSourceUrlFromIntentIdentity(intent, QobuzPlatform);
    }

    /// <summary>
    /// Re-applies identity from the durable queue payload after a preparation merge. Dispatch
    /// uses the persisted row, never an in-memory snapshot whose merge was rejected.
    /// </summary>
    private static void ApplyDurableIdentity(DownloadIntent intent, JsonObject payload)
    {
        static string? Read(JsonObject source, string pascal, string camel)
            => FirstNonEmpty(source[pascal]?.ToString(), source[camel]?.ToString());

        intent.Isrc = FirstNonEmpty(intent.Isrc, Read(payload, "Isrc", "isrc")) ?? string.Empty;
        intent.SpotifyId = FirstNonEmpty(intent.SpotifyId, Read(payload, "SpotifyId", "spotifyId")) ?? string.Empty;
        intent.DeezerId = FirstNonEmpty(intent.DeezerId, Read(payload, "DeezerId", "deezerId")) ?? string.Empty;
        intent.AppleId = FirstNonEmpty(intent.AppleId, Read(payload, "AppleId", "appleId")) ?? string.Empty;
        intent.QobuzId = FirstNonEmpty(intent.QobuzId, Read(payload, "QobuzId", "qobuzId")) ?? string.Empty;
        intent.TidalId = FirstNonEmpty(intent.TidalId, Read(payload, "TidalId", "tidalId")) ?? string.Empty;
        intent.AmazonId = FirstNonEmpty(intent.AmazonId, Read(payload, "AmazonId", "amazonId")) ?? string.Empty;
        intent.TidalAudioQuality = FirstNonEmpty(
            intent.TidalAudioQuality,
            Read(payload, "TidalAudioQuality", "tidalAudioQuality")) ?? string.Empty;
    }

    private static void ApplyResolvedIdentity(DownloadIntent intent, TrackIdentityResolution resolution)
    {
        var isYouTube = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is not null;
        if (isYouTube && (resolution.ResolvedYouTubeSongId is not null
                          || resolution.Candidates.Any(candidate => candidate.Accepted)))
        {
            // A validated song entry is itself trusted metadata for a YouTube download, even when
            // this attempt produced no accepted catalogue candidate.
            intent.Title = resolution.Title ?? ""; intent.Artist = resolution.Artist ?? ""; intent.Album = resolution.Album ?? "";
            intent.DurationMs = resolution.DurationMs ?? 0;
        }
        intent.Isrc = FirstNonEmpty(intent.Isrc, resolution.Isrc) ?? string.Empty;
        intent.Title = FirstNonEmpty(intent.Title, resolution.Title) ?? string.Empty;
        intent.Artist = FirstNonEmpty(intent.Artist, resolution.Artist) ?? string.Empty;
        intent.Album = FirstNonEmpty(intent.Album, resolution.DeezerAlbumTitle, resolution.Album) ?? string.Empty;
        if (intent.DurationMs <= 0
            && resolution.DurationMs is > 0
            && !IsPreviewLikeAppleDurationMs(resolution.DurationMs.Value, resolution.AppleDurationMs))
        {
            intent.DurationMs = resolution.DurationMs.Value;
        }

        // An accepted matrix candidate is authoritative for audio dispatch: it outranks
        // any conflicting ID already populated on the intent (for example a watchlist
        // candidate ID when a stored matrix result is applied at transfer). Without an
        // accepted candidate for the platform, the existing intent/source identity
        // stands exactly as before.
        string? AcceptedResolutionId(string platform, string? resolutionId, Func<string?, string?> normalize)
        {
            var normalizedResolutionId = normalize(resolutionId);
            if (string.IsNullOrWhiteSpace(normalizedResolutionId))
            {
                return null;
            }

            return resolution.Candidates.Any(candidate => candidate.Accepted
                && string.Equals(candidate.Platform, platform, StringComparison.OrdinalIgnoreCase)
                && string.Equals(normalize(candidate.Id), normalizedResolutionId, StringComparison.OrdinalIgnoreCase))
                ? normalizedResolutionId
                : null;
        }

        string PickPlatformId(string platform, string? existing, string? resolutionId, Func<string?, string?> normalize)
            => AcceptedResolutionId(platform, resolutionId, normalize)
               ?? FirstNonEmpty(normalize(existing), normalize(resolutionId))
               ?? string.Empty;

        static string? TrimmedId(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        intent.SpotifyId = PickPlatformId(SpotifyPlatform, intent.SpotifyId, resolution.SpotifyId, TrimmedId);
        intent.DeezerId = PickPlatformId(DeezerPlatform, intent.DeezerId, resolution.DeezerId, NormalizeDeezerTrackId);
        intent.DeezerAlbumId = FirstNonEmpty(intent.DeezerAlbumId, resolution.DeezerAlbumId) ?? string.Empty;
        intent.AppleId = PickPlatformId(ApplePlatform, intent.AppleId, resolution.AppleId, TrimmedId);
        intent.AppleAlbumId = FirstNonEmpty(intent.AppleAlbumId, resolution.AppleAlbumId) ?? string.Empty;
        intent.AppleAlbumName = FirstNonEmpty(intent.AppleAlbumName, resolution.AppleAlbumName) ?? string.Empty;
        intent.AppleArtistName = FirstNonEmpty(intent.AppleArtistName, resolution.AppleArtistName) ?? string.Empty;
        intent.AppleIsrc = FirstNonEmpty(intent.AppleIsrc, resolution.AppleIsrc) ?? string.Empty;
        intent.AppleDurationMs ??= resolution.AppleDurationMs;
        intent.QobuzId = PickPlatformId(QobuzPlatform, intent.QobuzId, resolution.QobuzId, TrimmedId);
        var acceptedTidalId = AcceptedResolutionId(TidalPlatform, resolution.TidalId, TrimmedId);
        intent.TidalId = acceptedTidalId
            ?? FirstNonEmpty(TrimmedId(intent.TidalId), TrimmedId(resolution.TidalId))
            ?? string.Empty;
        if (acceptedTidalId is not null)
        {
            // The accepted Tidal identity carries its established quality facts with
            // it; a conflicting pre-existing ID's facts must not survive the switch.
            intent.TidalAudioQuality = resolution.TidalAudioQuality ?? string.Empty;
            intent.TidalMediaTags = resolution.TidalMediaTags is { } tidalTags
                ? new List<string>(tidalTags)
                : new List<string>();
            intent.TidalAudioModes = resolution.TidalAudioModes is { } tidalModes
                ? new List<string>(tidalModes)
                : new List<string>();
        }
        intent.AmazonId = PickPlatformId(AmazonPlatform, intent.AmazonId, resolution.AmazonId, EngineLinkParser.NormalizeAmazonTrackId);

        // The matrix YouTube identity is the validated SONG; the exact video the reader selected
        // is retained separately as provenance and never changes because of a search result.
        var sourceVideoId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl);
        if (sourceVideoId is not null)
        {
            intent.OriginalYouTubeMusicId = sourceVideoId;
            intent.OriginalYouTubeMusicUrl = intent.SourceUrl ?? string.Empty;
        }
        var resolvedSongId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(resolution.ResolvedYouTubeSongUrl)
            ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId($"https://music.youtube.com/watch?v={resolution.ResolvedYouTubeSongId}");
        if (sourceVideoId is not null && resolvedSongId is not null)
        {
            intent.YouTubeMusicId = resolvedSongId;
            intent.YouTubeMusicUrl = $"https://music.youtube.com/watch?v={resolvedSongId}";
        }
        else
        {
            intent.YouTubeMusicId = FirstNonEmpty(
                DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(resolution.YouTubeMusicUrl),
                resolution.YouTubeMusicId) ?? string.Empty;
            intent.YouTubeMusicUrl = FirstNonEmpty(resolution.YouTubeMusicUrl, intent.YouTubeMusicUrl) ?? string.Empty;
        }

        if (sourceVideoId is not null)
        {
            // The resolved song is a separate identity: a saved song id validated for one selected
            // video must not be replayed when the reader selects a different video.
            var resolvedId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(resolution.ResolvedYouTubeSongUrl)
                ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId($"https://music.youtube.com/watch?v={resolution.ResolvedYouTubeSongId}");
            intent.ResolvedYouTubeSongId = resolvedId ?? string.Empty;
            intent.ResolvedYouTubeSongUrl = resolvedId is null
                ? string.Empty
                : $"https://music.youtube.com/watch?v={resolvedId}";
            intent.ResolvedYouTubeSongDurationMs = resolution.ResolvedYouTubeSongDurationMs;
        }

        ApplyValidatedDisplayCover(intent, resolution, isYouTube);
    }

    /// <summary>
    ///     Applies only catalogue artwork accepted from a validated identity. An empty matching result
    ///     never clears an image the application already accepted; a result for a different validated
    ///     recording does, even when that result carries no artwork of its own.
    /// </summary>
    private static void ApplyValidatedDisplayCover(
        DownloadIntent intent,
        TrackIdentityResolution resolution,
        bool isYouTube)
    {
        var accepted = resolution.Candidates
            .Where(candidate => candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id))
            .ToArray();
        var withArtwork = accepted
            .Select(candidate => (Candidate: candidate, Cover: NormalizeQueueCover(candidate.CoverUrl)))
            .FirstOrDefault(entry => !string.IsNullOrWhiteSpace(entry.Cover));
        if (withArtwork.Candidate is not null)
        {
            intent.DisplayCoverUrl = withArtwork.Cover;
            intent.DisplayCoverIdentityKey = BuildDisplayCoverIdentityKey(intent, resolution, withArtwork.Candidate);
            intent.DisplayCoverInvalidatedByMatching = false;
            return;
        }

        var existing = ParseDisplayCoverIdentityKey(intent.DisplayCoverIdentityKey);
        var current = ParseDisplayCoverIdentityKey(BuildDisplayCoverIdentityKey(intent, resolution, null));
        if (IsDifferentRecording(existing, current))
        {
            // Positive evidence of a different recording (a conflicting ISRC or resolved song),
            // not merely the absence of the old provider's token, invalidates the old image.
            intent.DisplayCoverUrl = string.Empty;
            intent.DisplayCoverIdentityKey = string.Empty;
            intent.DisplayCoverInvalidatedByMatching = true;
            return;
        }

        var existingKey = intent.DisplayCoverIdentityKey?.Trim() ?? string.Empty;
        if (existingKey.Length == 0
            && !string.IsNullOrWhiteSpace(intent.DisplayCoverUrl)
            && isYouTube
            && resolution.Candidates.Count > 0)
        {
            // Nothing accepted this image. A browser or video-page thumbnail must never become
            // catalogue or file artwork, so an actual matching attempt discards it.
            intent.DisplayCoverUrl = string.Empty;
            intent.DisplayCoverInvalidatedByMatching = true;
        }
    }

    private static string DisplayCoverIdentityToken(PlatformIdentityCandidate candidate)
    {
        var platform = candidate.Platform?.Trim().ToLowerInvariant() ?? string.Empty;
        var id = candidate.Id?.Trim() ?? string.Empty;
        return platform.Length > 0 && id.Length > 0 ? platform + ":" + id : string.Empty;
    }

    /// <summary>
    ///     When a saved identity is reused without candidate artwork and no image was persisted,
    ///     recovers queue presentation artwork through the existing per-provider catalogue artwork
    ///     lookups using the matched ID. No downloaded-file artwork setting is read or written here.
    /// </summary>
    private async Task RecoverSavedIdentityDisplayArtworkAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(intent.DisplayCoverUrl)
            || string.IsNullOrWhiteSpace(intent.SpotifyId)
                && string.IsNullOrWhiteSpace(intent.AppleId)
                && string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId)))
        {
            return;
        }

        var artworkStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await RecoverSavedIdentityDisplayArtworkCoreAsync(intent, settings, cancellationToken);
        }
        finally
        {
            RecordStageElapsed("artwork", artworkStarted);
        }
    }

    private async Task RecoverSavedIdentityDisplayArtworkCoreAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(intent.DisplayCoverUrl)
            || string.IsNullOrWhiteSpace(intent.SpotifyId)
                && string.IsNullOrWhiteSpace(intent.AppleId)
                && string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId)))
        {
            return;
        }

        string? cover = null;
        foreach (var provider in ArtworkFallbackHelper.ResolveOrder(settings))
        {
            try
            {
                if (provider.Equals("spotify", StringComparison.OrdinalIgnoreCase))
                {
                    var resolver = _serviceProvider?.GetService<ISpotifyArtworkResolver>();
                    if (resolver is not null && !string.IsNullOrWhiteSpace(intent.SpotifyId))
                    {
                        cover = await resolver.ResolveAlbumCoverUrlAsync(
                            intent.SpotifyId,
                            cancellationToken,
                            ArtworkFallbackHelper.ResolveAlbumConstraintForArtwork(intent.Album));
                    }
                }
                else if (provider.Equals("apple", StringComparison.OrdinalIgnoreCase))
                {
                    cover = await ArtworkFallbackHelper.TryResolveAppleCoverAsync(
                        _appleCatalogService,
                        _serviceProvider?.GetService<System.Net.Http.IHttpClientFactory>(),
                        new ArtworkFallbackHelper.AppleCoverLookupRequest(
                            settings, intent.AppleId, intent.Title, intent.Artist, intent.Album),
                        _logger,
                        cancellationToken);
                }
                else if (provider.Equals("deezer", StringComparison.OrdinalIgnoreCase))
                {
                    cover = await ArtworkFallbackHelper.TryResolveDeezerCoverAsync(
                        _deezerClient,
                        NormalizeDeezerTrackId(intent.DeezerId),
                        settings.LocalArtworkSize,
                        _logger,
                        cancellationToken,
                        intent.Album);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && FallbackFailureClassifier.IsRecoverableProviderFailure(ex))
            {
                _logger.LogDebug(ex, "Queue display artwork lookup through {Provider} failed; the placeholder is kept.", provider);
            }

            if (!string.IsNullOrWhiteSpace(cover))
            {
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(cover))
        {
            return;
        }

        intent.DisplayCoverUrl = NormalizeQueueCover(cover);
        intent.DisplayCoverIdentityKey = BuildDisplayCoverIdentityKeyFromIntent(intent);
        intent.DisplayCoverInvalidatedByMatching = false;
    }

    private static string BuildDisplayCoverIdentityKeyFromIntent(DownloadIntent intent)
    {
        var parts = new List<string>();
        var isrc = TrackCandidateValidator.NormalizeIsrc(intent.Isrc);
        if (isrc.Length > 0)
        {
            parts.Add("isrc:" + isrc);
        }        if (!string.IsNullOrWhiteSpace(intent.ResolvedYouTubeSongId))
        {
            parts.Add("song:" + intent.ResolvedYouTubeSongId.Trim());
        }
        var providerToken = !string.IsNullOrWhiteSpace(intent.SpotifyId)
            ? "spotify:" + intent.SpotifyId.Trim()
            : !string.IsNullOrWhiteSpace(intent.AppleId)
                ? "apple:" + intent.AppleId.Trim()
                : !string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId))
                    ? "deezer:" + NormalizeDeezerTrackId(intent.DeezerId)
                    : string.Empty;
        if (providerToken.Length > 0)
        {
            parts.Add("track:" + providerToken);
        }
        return string.Join("|", parts);
    }

    /// <summary>
    ///     Recording-level anchors for accepted display artwork. Provider tokens are kept for
    ///     diagnostics, but only ISRC and the resolved song id can prove the recording changed:
    ///     the same recording routinely resolves on a different platform on a later attempt.
    /// </summary>
    private readonly record struct DisplayCoverAnchors(string Isrc, string Song, string Track);

    private static string BuildDisplayCoverIdentityKey(
        DownloadIntent intent,
        TrackIdentityResolution resolution,
        PlatformIdentityCandidate? artCandidate)
    {
        var parts = new List<string>();
        var isrc = TrackCandidateValidator.NormalizeIsrc(resolution.Isrc);
        if (isrc.Length == 0)
        {
            isrc = TrackCandidateValidator.NormalizeIsrc(intent.Isrc);
        }
        if (isrc.Length > 0)
        {
            parts.Add("isrc:" + isrc);
        }

        var songId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(resolution.ResolvedYouTubeSongUrl)
            ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId($"https://music.youtube.com/watch?v={resolution.ResolvedYouTubeSongId}")
            ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(resolution.YouTubeMusicUrl)
            ?? intent.ResolvedYouTubeSongId;
        if (!string.IsNullOrWhiteSpace(songId))
        {
            parts.Add("song:" + songId.Trim());
        }

        var token = artCandidate is null ? string.Empty : DisplayCoverIdentityToken(artCandidate);
        if (token.Length > 0)
        {
            parts.Add("track:" + token);
        }

        return string.Join("|", parts);
    }

    private static DisplayCoverAnchors ParseDisplayCoverIdentityKey(string? key)
    {
        var isrc = string.Empty;
        var song = string.Empty;
        var track = string.Empty;
        foreach (var part in (key ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("isrc:", StringComparison.OrdinalIgnoreCase))
            {
                isrc = part[5..];
            }
            else if (part.StartsWith("song:", StringComparison.OrdinalIgnoreCase))
            {
                song = part[5..];
            }
            else if (part.StartsWith("track:", StringComparison.OrdinalIgnoreCase))
            {
                track = part[6..];
            }
            else if (part.Contains(':'))
            {
                // Keys written before recording anchors existed held only a provider token.
                track = part;
            }
        }

        return new DisplayCoverAnchors(isrc, song, track);
    }

    private static bool IsDifferentRecording(DisplayCoverAnchors stored, DisplayCoverAnchors current)
        => (!string.IsNullOrEmpty(stored.Isrc) && !string.IsNullOrEmpty(current.Isrc)
            && !string.Equals(stored.Isrc, current.Isrc, StringComparison.OrdinalIgnoreCase))
           || (!string.IsNullOrEmpty(stored.Song) && !string.IsNullOrEmpty(current.Song)
               && !string.Equals(stored.Song, current.Song, StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> BuildIdentityEngineSet(IEnumerable<string>? targetEngines)
    {
        var engines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (targetEngines == null)
        {
            return engines;
        }

        foreach (var normalized in targetEngines
                     .Select(NormalizeEngineName)
                     .Where(normalized => !string.IsNullOrWhiteSpace(normalized)))
        {
            engines.Add(normalized);
        }

        return engines;
    }

    private async Task<string?> ResolveTidalUrlFromBuiltInLookupAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        var tidalId = FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(intent.SourceUrl), TryExtractTidalTrackId(intent.Url));
        if (!string.IsNullOrWhiteSpace(tidalId))
        {
            var persistedUrl = BuildTidalTrackUrl(tidalId);
            var persistedDurationSeconds = intent.DurationMs > 0
                ? Math.Max(1, (int)Math.Round(intent.DurationMs / 1000d))
                : 0;
            if (await _tidalDownloadService.ValidateTrackUrlAsync(
                    persistedUrl,
                    intent.Title ?? string.Empty,
                    intent.Artist ?? string.Empty,
                    intent.Album ?? string.Empty,
                    intent.Isrc ?? string.Empty,
                    persistedDurationSeconds,
                    cancellationToken))
            {
                intent.TidalId = tidalId;
                return persistedUrl;
            }

            intent.TidalId = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(intent.Title) || string.IsNullOrWhiteSpace(intent.Artist))
        {
            return null;
        }

        var durationSeconds = intent.DurationMs > 0
            ? Math.Max(1, (int)Math.Round(intent.DurationMs / 1000d))
            : 0;
        return await _tidalDownloadService.ResolveTrackUrlAsync(
            intent.Title,
            intent.Artist,
            intent.Isrc ?? string.Empty,
            durationSeconds,
            cancellationToken);
    }

    private static string? ResolveSourceUrlFromIntentIdentity(DownloadIntent intent, string engine)
    {
        var normalizedEngine = NormalizeEngineName(engine);
        var sourceUrl = intent.SourceUrl;
        var sourceMatches = !string.IsNullOrWhiteSpace(sourceUrl)
            && IsServiceUrlMatch(sourceUrl, normalizedEngine);

        // A saved (matrix) identity outranks the source URL for audio dispatch. The
        // verbatim source URL is kept only when the two identities agree, so episode
        // URLs and locale-specific links are not rebuilt unnecessarily.
        var savedUrl = normalizedEngine switch
        {
            DeezerPlatform => string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId))
                ? null
                : $"https://www.deezer.com/track/{NormalizeDeezerTrackId(intent.DeezerId)}",
            SpotifyPlatform => string.IsNullOrWhiteSpace(intent.SpotifyId)
                ? null
                : $"https://open.spotify.com/track/{Uri.EscapeDataString(intent.SpotifyId)}",
            QobuzPlatform => string.IsNullOrWhiteSpace(intent.QobuzId)
                ? null
                : BuildQobuzTrackUrl(intent.QobuzId),
            TidalPlatform => string.IsNullOrWhiteSpace(intent.TidalId)
                ? null
                : BuildTidalTrackUrl(intent.TidalId),
            AmazonPlatform => string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId))
                ? null
                : $"https://music.amazon.com/tracks/{EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)}",
            ApplePlatform => string.IsNullOrWhiteSpace(intent.AppleId)
                ? null
                : $"https://music.apple.com/us/song/{Uri.EscapeDataString(intent.AppleId.Trim())}?i={Uri.EscapeDataString(intent.AppleId.Trim())}",

            // SoundCloud's permalink is used verbatim rather than rebuilt from the id, because the path
            // carries the uploader and track slugs and cannot be reconstructed from the numeric id.
            SoundCloudPlatform => SoundCloudHydrationParser.IsSoundCloudTrackUrl(intent.SoundCloudUrl)
                ? intent.SoundCloudUrl
                : null,
            _ => null
        };

        if (savedUrl is null)
        {
            return sourceMatches ? sourceUrl : null;
        }

        if (!sourceMatches)
        {
            return savedUrl;
        }

        return IntentSavedAndSourceIdsAgree(intent, normalizedEngine, sourceUrl!)
            ? sourceUrl
            : savedUrl;
    }

    /// <summary>
    /// Whether the saved identity on the intent and the identity embedded in a
    /// same-engine source URL describe the same catalog track. Used only to decide
    /// whether the verbatim source URL may be kept over the rebuilt saved-ID URL.
    /// </summary>
    private static bool IntentSavedAndSourceIdsAgree(DownloadIntent intent, string normalizedEngine, string sourceUrl)
    {
        return normalizedEngine switch
        {
            DeezerPlatform => string.Equals(
                NormalizeDeezerTrackId(intent.DeezerId),
                EngineLinkParser.TryExtractDeezerTrackId(sourceUrl),
                StringComparison.OrdinalIgnoreCase),
            SpotifyPlatform => string.Equals(
                intent.SpotifyId,
                TryExtractSpotifyId(sourceUrl),
                StringComparison.OrdinalIgnoreCase),
            QobuzPlatform => string.Equals(
                EngineLinkParser.NormalizeNumericTrackId(intent.QobuzId),
                TryExtractQobuzTrackId(sourceUrl)?.ToString(CultureInfo.InvariantCulture),
                StringComparison.OrdinalIgnoreCase),
            TidalPlatform => string.Equals(
                EngineLinkParser.NormalizeNumericTrackId(intent.TidalId),
                TryExtractTidalTrackId(sourceUrl),
                StringComparison.OrdinalIgnoreCase),
            AmazonPlatform => string.Equals(
                EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId),
                EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, RegexTimeout),
                StringComparison.OrdinalIgnoreCase),
            ApplePlatform => string.Equals(
                intent.AppleId,
                AppleIdParser.TryExtractFromUrl(sourceUrl),
                StringComparison.OrdinalIgnoreCase),
            SoundCloudPlatform => string.Equals(
                intent.SoundCloudUrl?.Trim(),
                sourceUrl.Trim(),
                StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    /// <summary>
    /// Whether the intent already carries a saved (matrix) ID for this engine. Such a
    /// step must not wait for cross-platform matrix completion before audio dispatch.
    /// </summary>
    private static bool HasSavedIntentId(DownloadIntent intent, string engine)
    {
        if (string.Equals(engine, SpotifyPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(intent.SpotifyId);
        }

        if (string.Equals(engine, DeezerPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(intent.DeezerId));
        }

        if (string.Equals(engine, ApplePlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(intent.AppleId);
        }

        if (string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(intent.QobuzId));
        }

        if (string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(intent.TidalId));
        }

        if (string.Equals(engine, AmazonPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId));
        }

        return false;
    }

    private async Task<PlatformLinkResult?> ResolveInitialAvailabilityAsync(
        DownloadIntent intent,
        string? userCountry,
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var resolution = await ResolveCentralIdentityAsync(intent, settings, AllIdentityEngines, cancellationToken);
        ApplyResolvedIdentity(intent, resolution);
        return BuildAvailabilityFromIdentity(resolution);
    }

    private static void ApplyAvailabilityIdentity(DownloadIntent intent, PlatformLinkResult? platformLinks)
    {
        if (platformLinks == null)
        {
            return;
        }

        intent.Isrc = FirstNonEmpty(intent.Isrc, platformLinks.Isrc) ?? string.Empty;
        intent.SpotifyId = FirstNonEmpty(intent.SpotifyId, platformLinks.SpotifyId) ?? string.Empty;
    }

    /// <summary>
    /// Adopts the source URL the matrix selected for this step and folds its platform
    /// identities back into the intent before validation. The matrix decides the URL; this
    /// only keeps the IDs derived from it in the same pass instead of one engine later.
    /// </summary>
    private static void ApplyResolvedSourceUrl(DownloadIntent intent, string? sourceUrl)
    {
        if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null)
        {
            intent.SourceUrl = sourceUrl ?? string.Empty;
        }
        ApplySourceUrlIdentity(intent);
    }

    private static void ApplySourceUrlIdentity(DownloadIntent intent)
    {
        var sourceUrl = intent.SourceUrl;
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return;
        }

        intent.SpotifyId = FirstNonEmpty(intent.SpotifyId, TryExtractSpotifyId(sourceUrl)) ?? string.Empty;
        intent.DeezerId = FirstNonEmpty(
            NormalizeDeezerTrackId(intent.DeezerId),
            NormalizeDeezerTrackId(TryExtractDeezerTrackId(sourceUrl))) ?? string.Empty;
        intent.AppleId = FirstNonEmpty(intent.AppleId, AppleIdParser.TryExtractFromUrl(sourceUrl)) ?? string.Empty;
        intent.TidalId = FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(sourceUrl)) ?? string.Empty;
        intent.QobuzId = FirstNonEmpty(
            intent.QobuzId,
            TryExtractQobuzTrackId(sourceUrl)?.ToString(CultureInfo.InvariantCulture)) ?? string.Empty;
        intent.AmazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, RegexTimeout)
            ?? string.Empty;

        // A pasted SoundCloud link arrives as the source URL. Both the id and the permalink are kept: the
        // permalink is what the engine downloads, the id is what the queue records. An already supplied
        // permalink outranks the URL like every other platform identity above; overwriting it would make
        // the engine download a different track than the one the row named.
        if (SoundCloudHydrationParser.IsSoundCloudTrackUrl(sourceUrl))
        {
            if (string.IsNullOrWhiteSpace(intent.SoundCloudUrl))
            {
                // Adopting a new permalink: an id that belonged to no permalink must not
                // be paired with it. Canonical permalinks rarely expose an id, and the
                // engine re-resolves from the permalink anyway.
                intent.SoundCloudUrl = sourceUrl;
                intent.SoundCloudId = SoundCloudHydrationParser.TryExtractTrackId(sourceUrl) ?? string.Empty;
            }
            else if (string.Equals(intent.SoundCloudUrl.Trim(), sourceUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                intent.SoundCloudId = SoundCloudHydrationParser.TryExtractTrackId(sourceUrl) ?? intent.SoundCloudId;
            }
        }
    }

    private async Task ResolveMissingAppleIdentityAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(intent.AppleId)
            || (string.IsNullOrWhiteSpace(intent.Isrc)
                && (string.IsNullOrWhiteSpace(intent.Title) || string.IsNullOrWhiteSpace(intent.Artist))))
        {
            return;
        }

        try
        {
            var appleUrl = IsServiceUrlMatch(intent.SourceUrl ?? string.Empty, ApplePlatform)
                ? intent.SourceUrl ?? string.Empty
                : string.Empty;

            intent.AppleId = await ResolveAppleIdForStorefrontAsync(
                intent.AppleId,
                appleUrl,
                intent.Isrc,
                IsVideoIntent(intent),
                preferSourceAppleId: false,
                settings,
                cancellationToken) ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(intent.AppleId))
            {
                return;
            }

            intent.AppleId = await ResolveAppleIdViaItunesMatcherAsync(intent, settings, cancellationToken) ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Apple identity resolution failed before queue persistence: title='{Title}' artist='{Artist}' isrc='{Isrc}'",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Title),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Artist),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Isrc));
        }
    }

    private async Task<string?> ResolveAppleIdViaItunesMatcherAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(intent.Title) || string.IsNullOrWhiteSpace(intent.Artist))
        {
            return null;
        }

        var info = new AutoTag.AutoTagAudioInfo
        {
            Title = intent.Title,
            Artist = intent.Artist,
            Artists = new List<string> { intent.Artist },
            Album = string.IsNullOrWhiteSpace(intent.Album) ? null : intent.Album,
            DurationSeconds = intent.DurationMs > 0 ? (int?)Math.Max(1, (int)Math.Round(intent.DurationMs / 1000d)) : null,
            Isrc = intent.Isrc
        };
        var config = new AutoTag.AutoTagMatchingConfig
        {
            MatchDuration = intent.DurationMs > 0,
            MaxDurationDifferenceSeconds = 8,
            Strictness = 0.82
        };
        var itunesConfig = new AutoTag.ItunesMatchConfig
        {
            Country = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront) ? "us" : settings.AppleMusic!.Storefront,
            SearchLimit = 10,
            MatchById = false
        };
        var match = await _itunesMatcher.MatchAsync(info, config, itunesConfig, cancellationToken);
        var trackId = match?.Track?.TrackId;
        if (match == null || string.IsNullOrWhiteSpace(trackId) || match.Accuracy < config.Strictness)
        {
            return null;
        }

        if (IsrcValidator.IsValid(intent.Isrc)
            && IsrcValidator.IsValid(match.Track.Isrc)
            && !string.Equals(intent.Isrc, match.Track.Isrc, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trackId;
    }

    private async Task<PlatformLinkResult?> ApplyQobuzAvailabilityFallbackAsync(
        DownloadIntent intent,
        PlatformLinkResult? platformLinks,
        CancellationToken cancellationToken)
    {
        if (!CanResolveQobuzByMetadata(intent)
            || (platformLinks != null && !string.IsNullOrWhiteSpace(platformLinks.QobuzUrl)))
        {
            return platformLinks;
        }

        if (IsrcValidator.IsValid(intent.Isrc))
        {
            // A valid ISRC is sufficient for the queued Qobuz processor to resolve the final source.
            // Do not block user-visible queue insertion on an extra Qobuz metadata lookup here.
            return platformLinks;
        }

        string? qobuzUrl;
        try
        {
            qobuzUrl = await ResolveQobuzUrlFromBuiltInLookupAsync(intent, cancellationToken)
                ?? await ResolveQobuzUrlFromCentralIdentityAsync(intent, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            _activityLog.Warn($"Qobuz fallback throttled before queue insert: title='{intent.Title}' artist='{intent.Artist}' isrc='{intent.Isrc}'");
            return platformLinks;
        }

        if (string.IsNullOrWhiteSpace(qobuzUrl))
        {
            LogQobuzFallbackMiss(intent, platformLinks);
            return platformLinks;
        }

        if (platformLinks == null)
        {
            platformLinks = new PlatformLinkResult();
            _activityLog.Info($"Qobuz fallback hit (no platform-link): title='{intent.Title}' artist='{intent.Artist}' url='{qobuzUrl}'");
        }
        else
        {
            _activityLog.Info($"Qobuz fallback hit: title='{intent.Title}' artist='{intent.Artist}' url='{qobuzUrl}'");
        }

        platformLinks.QobuzUrl = qobuzUrl;
        return platformLinks;
    }

    private void LogQobuzFallbackMiss(DownloadIntent intent, PlatformLinkResult? platformLinks)
    {
        if (platformLinks == null)
        {
            _activityLog.Warn($"Qobuz fallback miss (no platform-link): title='{intent.Title}' artist='{intent.Artist}' isrc='{intent.Isrc}'");
            return;
        }

        _activityLog.Warn($"Qobuz fallback miss: title='{intent.Title}' artist='{intent.Artist}' isrc='{intent.Isrc}'");
    }

    private static bool CanResolveQobuzByMetadata(DownloadIntent intent)
    {
        return !string.IsNullOrWhiteSpace(intent.Isrc)
            || (!string.IsNullOrWhiteSpace(intent.Title)
                && !string.IsNullOrWhiteSpace(intent.Artist));
    }

    private async Task<string?> ResolveQobuzUrlFromBuiltInLookupAsync(
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(intent.Isrc)
            && (string.IsNullOrWhiteSpace(intent.Title) || string.IsNullOrWhiteSpace(intent.Artist)))
        {
            return null;
        }

        var resolution = await _qobuzTrackResolver.ResolveTrackAsync(
            intent.Isrc,
            intent.Title,
            intent.Artist,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            cancellationToken);
        return resolution?.Track.Id > 0
            ? $"https://play.qobuz.com/track/{resolution.Track.Id}"
            : null;
    }

    private async Task TryHydrateAtmosCapabilityAsync(
        DownloadIntent intent,
        PlatformLinkResult? availability,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (intent.HasAtmos)
        {
            return;
        }

        var sourceUrl = intent.SourceUrl ?? string.Empty;
        string? appleUrl = null;
        if (!string.IsNullOrWhiteSpace(sourceUrl)
            && sourceUrl.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase))
        {
            appleUrl = sourceUrl;
        }
        else if (!string.IsNullOrWhiteSpace(availability?.AppleMusicUrl))
        {
            appleUrl = availability.AppleMusicUrl;
        }

        if (string.IsNullOrWhiteSpace(appleUrl))
        {
            return;
        }

        await PopulateAppleMetadataAsync(intent, appleUrl, settings, cancellationToken);
        if (intent.HasAtmos)
        {
            _activityLog.Info(
                $"Atmos capability detected from Apple metadata: title='{intent.Title ?? string.Empty}' artist='{intent.Artist ?? string.Empty}'");
        }
    }

    private static string? GetAvailabilityUrl(PlatformLinkResult availability, string engine)
    {
        return engine switch
        {
            DeezerPlatform => availability.DeezerUrl,
            ApplePlatform => availability.AppleMusicUrl,
            TidalPlatform => availability.TidalUrl,
            AmazonPlatform => availability.AmazonUrl,
            QobuzPlatform => availability.QobuzUrl,
            _ => null
        };
    }

    private async Task<(bool Resolved, string Url, string MappingSource)> TryResolvePlatformLinkMappingAsync(
        DownloadIntent intent,
        PlatformLinkResult platformLinks,
        string engine,
        string sourceUrl,
        string userCountry,
        string mappingSource,
        CancellationToken cancellationToken)
    {
        intent.Isrc = string.IsNullOrWhiteSpace(intent.Isrc) ? platformLinks.Isrc ?? string.Empty : intent.Isrc;
        if (string.IsNullOrWhiteSpace(intent.SpotifyId) && !string.IsNullOrWhiteSpace(platformLinks.SpotifyId))
        {
            intent.SpotifyId = platformLinks.SpotifyId;
        }

        var mappedUrl = ResolvePlatformMappedUrl(platformLinks, engine, sourceUrl);
        if (!string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return (true, mappedUrl ?? string.Empty, mappingSource);
        }

        if (string.IsNullOrWhiteSpace(mappedUrl))
        {
            return (false, string.Empty, string.Empty);
        }

        var mappedTrackId = TryExtractQobuzTrackId(mappedUrl);
        if (!mappedTrackId.HasValue)
        {
            return (false, string.Empty, string.Empty);
        }

        if (!QobuzTrackId.TryCreate(mappedTrackId.Value, out var qobuzTrackId))
        {
            return (false, string.Empty, string.Empty);
        }

        var validated = await _qobuzTrackResolver.ValidateTrackIdAsync(
            qobuzTrackId,
            intent.Isrc,
            intent.Title,
            intent.Artist,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            cancellationToken);
        if (validated?.Track.Id > 0)
        {
            return (true, $"https://play.qobuz.com/track/{validated.Track.Id}", $"{mappingSource}:validated");
        }

        _activityLog.Warn(
            $"Rejected Qobuz mapped URL that did not match requested track: title='{intent.Title}' artist='{intent.Artist}' isrc='{intent.Isrc}'");
        return (false, string.Empty, string.Empty);
    }

    private static int? TryExtractQobuzTrackId(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsed)
            || !parsed.Host.Contains(QobuzDomain, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = parsed.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("track", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(segments[i + 1], out var trackId)
                && trackId > 0)
            {
                return trackId;
            }
        }

        return null;
    }

    private static string? ResolvePlatformMappedUrl(PlatformLinkResult platformLinks, string engine, string sourceUrl)
        => engine switch
        {
            DeezerPlatform => platformLinks.DeezerUrl,
            ApplePlatform => platformLinks.AppleMusicUrl,
            AmazonPlatform => null,
            QobuzPlatform => platformLinks.QobuzUrl,
            _ => sourceUrl
        };

    private static string? TryExtractSpotifyId(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            sourceUrl,
            @"spotify\.com\/track\/(?<id>[a-zA-Z0-9]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            RegexTimeout);
        return match.Success ? match.Groups["id"].Value : null;
    }

    private async Task<AppleVideoMetadata?> TryGetAppleVideoMetadataAsync(
        string sourceUrl,
        string? appleId,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (!AppleVideoClassifier.IsVideoUrl(sourceUrl))
        {
            return null;
        }

        appleId = string.IsNullOrWhiteSpace(appleId) ? AppleIdParser.TryExtractFromUrl(sourceUrl) : appleId;
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        try
        {
            var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic.Storefront) ? "us" : settings.AppleMusic.Storefront;
            using var doc = await _appleCatalogService.GetMusicVideoAsync(appleId, storefront, EnglishUsLocale, cancellationToken);
            if (!TryExtractVideoAttributes(doc.RootElement, out var attrs))
            {
                return null;
            }

            return new AppleVideoMetadata(
                attrs.Name,
                attrs.ArtistName,
                attrs.AlbumName,
                attrs.Isrc,
                attrs.ReleaseDate,
                attrs.ArtworkUrl,
                attrs.DurationSeconds,
                attrs.HasAtmos);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple MV metadata lookup failed for {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceUrl));
            }
            return null;
        }
    }

    private static bool TryExtractVideoAttributes(JsonElement root, out AppleCatalogVideoAttributes attrs)
    {
        return AppleCatalogVideoAttributeParser.TryParse(root, AttributesField, out attrs);
    }

    private static bool IsAppleStationId(string? appleId)
        => !string.IsNullOrWhiteSpace(appleId)
           && appleId.StartsWith("ra.", StringComparison.OrdinalIgnoreCase);

    private static bool IsAppleStationUrl(string? sourceUrl)
        => !string.IsNullOrWhiteSpace(sourceUrl)
           && sourceUrl.Contains("/station/", StringComparison.OrdinalIgnoreCase);

    private static string? TryExtractDeezerTrackId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!url.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Only a /track/<id> URL names a track. Album, playlist, episode and
        // smarttracklist URLs also end in a numeric id; returning that as a Deezer
        // track id would poison every saved identity and the post-download tagger.
        // This mirrors the Qobuz and Tidal extractors, which require their segment.
        var parts = url.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (!string.Equals(parts[index], TrackType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = StripQueryAndFragment(parts[index + 1]);
            return long.TryParse(id, out var numeric) && numeric > 0
                ? numeric.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        return null;
    }

    private static string? TryExtractDeezerEpisodeId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!url.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!string.Equals(segments[i], EpisodeType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = StripQueryAndFragment(segments[i + 1]);
            if (long.TryParse(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string StripQueryAndFragment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var separatorIndex = value.AsSpan().IndexOfAny(QueryFragmentSeparators);
        return separatorIndex >= 0 ? value[..separatorIndex] : value;
    }

    private async Task<string?> ResolveDeezerIsrcAsync(string trackId)
    {
        try
        {
            var gwTrack = await _deezerClient.GetTrackWithFallbackAsync(trackId);
            if (!string.IsNullOrWhiteSpace(gwTrack?.Isrc))
            {
                return gwTrack.Isrc;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Deezer GW ISRC lookup failed for {TrackId}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackId));
            }
        }

        try
        {
            var apiTrack = await _deezerClient.GetTrack(trackId);
            if (!string.IsNullOrWhiteSpace(apiTrack?.Isrc))
            {
                return apiTrack.Isrc;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Deezer API ISRC lookup failed for {TrackId}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackId));
            }
        }

        return null;
    }

    private static SpotifyTrackSummary BuildSpotifyTrackSummary(DownloadIntent intent)
    {
        return new SpotifyTrackSummary(
            string.IsNullOrWhiteSpace(intent.SpotifyId) ? string.Empty : intent.SpotifyId,
            intent.Title ?? string.Empty,
            intent.Artist ?? string.Empty,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            intent.SourceUrl ?? string.Empty,
            intent.Cover,
            intent.Isrc);
    }

    private async Task<string?> ResolveFallbackDeezerIdAsync(
        DownloadIntent intent,
        bool fallbackSearch,
        bool strictMode,
        CancellationToken cancellationToken)
    {
        var resolvedDeezerId = await SpotifyTracklistResolver.ResolveDeezerTrackIdAsync(
            _deezerClient,
            BuildSpotifyTrackSummary(intent),
            new SpotifyTrackResolveOptions(
                AllowFallbackSearch: fallbackSearch,
                PreferIsrcOnly: false,
                StrictMode: strictMode,
                BypassNegativeCanonicalCache: false,
                Logger: _logger,
                CancellationToken: cancellationToken));
        return NormalizeDeezerTrackId(resolvedDeezerId);
    }

    private async Task EnsureSpotifyMappedDeezerIdentityAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var normalizedExistingDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
        if (!string.IsNullOrWhiteSpace(normalizedExistingDeezerId))
        {
            intent.DeezerId = normalizedExistingDeezerId;
            await EnsureDeezerBackedIsrcAsync(intent);
            return;
        }

        var spotifyId = FirstNonEmpty(
            intent.SpotifyId,
            TryExtractSpotifyId(intent.SourceUrl),
            TryExtractSpotifyId(intent.Url));
        if (string.IsNullOrWhiteSpace(spotifyId))
        {
            return;
        }

        intent.SpotifyId = spotifyId;
        var summary = BuildSpotifyTrackSummary(intent);
        var cachedDeezerId = SpotifyTracklistResolver.TryResolveCachedDeezerTrackId(summary, _logger);
        if (!string.IsNullOrWhiteSpace(cachedDeezerId))
        {
            intent.DeezerId = cachedDeezerId;
            await EnsureDeezerBackedIsrcAsync(intent);
            return;
        }

        if (string.IsNullOrWhiteSpace(summary.Name)
            || string.IsNullOrWhiteSpace(summary.Artists))
        {
            return;
        }

        var resolvedDeezerId = await SpotifyTracklistResolver.ResolveDeezerTrackIdAsync(
            _deezerClient,
            summary,
            new SpotifyTrackResolveOptions(
                AllowFallbackSearch: true,
                PreferIsrcOnly: false,
                StrictMode: settings.StrictSpotifyDeezerMode,
                BypassNegativeCanonicalCache: false,
                Logger: _logger,
                CancellationToken: cancellationToken));
        var normalizedDeezerId = NormalizeDeezerTrackId(resolvedDeezerId);
        if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            intent.DeezerId = normalizedDeezerId;
            await EnsureDeezerBackedIsrcAsync(intent);
        }
    }

    private async Task EnsureDeezerBackedIsrcAsync(DownloadIntent intent)
    {
        if (!string.IsNullOrWhiteSpace(intent.Isrc)
            || string.IsNullOrWhiteSpace(intent.DeezerId))
        {
            return;
        }

        intent.Isrc = await ResolveDeezerIsrcAsync(intent.DeezerId) ?? string.Empty;
    }

    private static string? NormalizeDeezerTrackId(string? trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        return long.TryParse(trackId, out var numeric) && numeric > 0
            ? numeric.ToString(CultureInfo.InvariantCulture)
            : null;
    }


    private static bool SupportsIsrcResolution(string engine)
    {
        return string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase)
               || string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase)
               || string.Equals(engine, ApplePlatform, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ResolveIsrcUrlAsync(
        string engine,
        DownloadIntent intent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return null;
        }

        if (string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveQobuzUrlFromBuiltInLookupAsync(intent, cancellationToken)
                ?? await ResolveQobuzUrlFromCentralIdentityAsync(intent, cancellationToken);
        }

        if (string.Equals(engine, ApplePlatform, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveAppleSongUrlAsync(intent, cancellationToken);
        }

        if (string.Equals(engine, DeezerPlatform, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var apiTrack = await _deezerClient.GetTrackByIsrcAsync(intent.Isrc);
                var deezerId = apiTrack?.Id?.ToString();
                if (!string.IsNullOrWhiteSpace(deezerId))
                {
                    return $"https://www.deezer.com/track/{deezerId}";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Deezer ISRC URL resolve failed for {Isrc}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Isrc));
                }
            }

            return null;
        }

        if (string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var durationSeconds = intent.DurationMs > 0 ? (int)Math.Round(intent.DurationMs / 1000d) : 0;
            return await _tidalDownloadService.ResolveTrackUrlAsync(
                intent.Title ?? string.Empty,
                intent.Artist ?? string.Empty,
                intent.Isrc ?? string.Empty,
                durationSeconds,
                cancellationToken);
        }

        return null;
    }

    private async Task<string?> ResolveAppleSongUrlAsync(DownloadIntent intent, CancellationToken cancellationToken)
    {
        try
        {
            var settings = _settingsService.LoadSettings();
            var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic.Storefront) ? "us" : settings.AppleMusic.Storefront;
            var language = EnglishUsLocale;

            if (!string.IsNullOrWhiteSpace(intent.Isrc))
            {
                using var isrcDoc = await _appleCatalogService.SearchAsync(
                    intent.Isrc,
                    limit: 5,
                    storefront: storefront,
                    language: language,
                    cancellationToken: cancellationToken,
                    options: new AppleMusicCatalogService.AppleSearchOptions(
                        TypesOverride: SongsField));
                var isrcMatch = TryExtractAppleSongUrl(isrcDoc.RootElement, intent.Isrc);
                if (!string.IsNullOrWhiteSpace(isrcMatch))
                {
                    return isrcMatch;
                }
            }

            var term = string.Join(' ', new[] { intent.Artist, intent.Title }.Where(part => !string.IsNullOrWhiteSpace(part)));
            if (string.IsNullOrWhiteSpace(term))
            {
                return null;
            }

            using var doc = await _appleCatalogService.SearchAsync(
                term,
                limit: 5,
                storefront: storefront,
                language: language,
                cancellationToken: cancellationToken,
                options: new AppleMusicCatalogService.AppleSearchOptions(
                    TypesOverride: SongsField));
            return TryExtractAppleSongUrl(doc.RootElement, intent.Isrc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Apple catalog search failed for {Title} - {Artist}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Title),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Artist));
            return null;
        }
    }

    private async Task PopulateIntentMetadataAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        string? resolvedDownloadTagSource,
        CancellationToken cancellationToken)
    {
        var sourceUrl = intent.SourceUrl ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sourceUrl) && !string.IsNullOrWhiteSpace(intent.SpotifyId))
        {
            sourceUrl = $"https://open.spotify.com/track/{intent.SpotifyId}";
        }
        var isBoomplaySource = BoomplayMetadataService.IsBoomplayUrl(sourceUrl)
            || string.Equals(intent.SourceService, "boomplay", StringComparison.OrdinalIgnoreCase);

        var downloadTagSource = DownloadTagSourceHelper.NormalizeResolvedDownloadTagSource(resolvedDownloadTagSource);
        if (!string.IsNullOrWhiteSpace(downloadTagSource))
        {
            await PopulatePreferredMetadataSourceAsync(intent, downloadTagSource, sourceUrl, cancellationToken);
        }

        if (isBoomplaySource)
        {
            await PopulateBoomplayIntentMetadataAsync(intent, sourceUrl, cancellationToken);
        }

        if (HasCompleteIntentMetadata(intent))
        {
            await PopulateAppleMetadataWhenNeededAsync(intent, sourceUrl, settings, cancellationToken);
            return;
        }

        await PopulateSourceSpecificMetadataAsync(intent, sourceUrl, settings, cancellationToken);
    }

    private async Task PopulatePreferredMetadataSourceAsync(
        DownloadIntent intent,
        string downloadTagSource,
        string sourceUrl,
        CancellationToken cancellationToken)
    {
        if (string.Equals(downloadTagSource, SpotifyPlatform, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureSpotifyIdentityAsync(intent, sourceUrl, cancellationToken);

            var spotifyUrl = !string.IsNullOrWhiteSpace(intent.SpotifyId)
                ? $"https://open.spotify.com/track/{intent.SpotifyId}"
                : sourceUrl;

            if (!string.IsNullOrWhiteSpace(spotifyUrl))
            {
                await PopulateSpotifyMetadataAsync(intent, spotifyUrl, cancellationToken, overwriteExisting: true);
            }

            return;
        }

        if (string.Equals(downloadTagSource, DeezerPlatform, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureDeezerIdentityAsync(intent, sourceUrl);

            var deezerUrl = !string.IsNullOrWhiteSpace(intent.DeezerId)
                ? $"https://www.deezer.com/track/{intent.DeezerId}"
                : sourceUrl;

            if (!string.IsNullOrWhiteSpace(deezerUrl))
            {
                await PopulateDeezerMetadataAsync(intent, deezerUrl, overwriteExisting: true);
            }
        }
    }

    private async Task EnsureSpotifyIdentityAsync(DownloadIntent intent, string sourceUrl, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(intent.SpotifyId))
        {
            return;
        }

        await PopulateTidalMetadataWhenNeededAsync(intent, sourceUrl, cancellationToken);

        var spotifyId = TryExtractSpotifyId(sourceUrl);
        if (!string.IsNullOrWhiteSpace(spotifyId))
        {
            intent.SpotifyId = spotifyId;
            return;
        }

        intent.SpotifyId = await _spotifyIdResolver.ResolveTrackIdAsync(
            intent.Title ?? string.Empty,
            intent.Artist ?? string.Empty,
            intent.Album,
            intent.Isrc,
            cancellationToken) ?? string.Empty;
    }

    private async Task EnsureDeezerIdentityAsync(DownloadIntent intent, string sourceUrl)
    {
        var normalizedExistingDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
        if (!string.IsNullOrWhiteSpace(normalizedExistingDeezerId))
        {
            intent.DeezerId = normalizedExistingDeezerId;
            return;
        }
        intent.DeezerId = string.Empty;

        var deezerId = NormalizeDeezerTrackId(TryExtractDeezerTrackId(sourceUrl));
        if (!string.IsNullOrWhiteSpace(deezerId))
        {
            intent.DeezerId = deezerId;
            return;
        }

        var deezerByIsrc = await ResolveDeezerTrackIdFromIsrcAsync(intent.Isrc);
        if (!string.IsNullOrWhiteSpace(deezerByIsrc))
        {
            intent.DeezerId = deezerByIsrc;
            return;
        }

        var deezerByMetadata = await ResolveDeezerTrackIdFromMetadataAsync(intent);
        if (!string.IsNullOrWhiteSpace(deezerByMetadata))
        {
            intent.DeezerId = deezerByMetadata;
        }
    }

    private async Task<string?> ResolveDeezerTrackIdFromIsrcAsync(string? isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        try
        {
            var normalizedIsrc = isrc.Trim().ToUpperInvariant();
            var track = await _deezerClient.GetTrackByIsrcAsync(normalizedIsrc);
            return NormalizeDeezerTrackId(track?.Id?.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Deezer ID ISRC lookup failed for {Isrc}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
            }

            return null;
        }
    }

    private async Task<string?> ResolveDeezerTrackIdFromMetadataAsync(DownloadIntent intent)
    {
        if (string.IsNullOrWhiteSpace(intent.Title)
            || string.IsNullOrWhiteSpace(intent.Artist))
        {
            return null;
        }

        try
        {
            var durationMs = intent.DurationMs > 0 ? intent.DurationMs : (int?)null;
            var resolvedId = await _deezerClient.GetTrackIdFromMetadataAsync(
                intent.Artist,
                intent.Title,
                intent.Album ?? string.Empty,
                durationMs);
            return NormalizeDeezerTrackId(resolvedId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Deezer ID metadata lookup failed for '{Title}' by '{Artist}'",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Title),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(intent.Artist));
            }

            return null;
        }
    }

    private static bool HasCompleteIntentMetadata(DownloadIntent intent)
    {
        return !string.IsNullOrWhiteSpace(intent.Title)
            && !string.IsNullOrWhiteSpace(intent.Artist)
            && !string.IsNullOrWhiteSpace(intent.Album)
            && !string.IsNullOrWhiteSpace(intent.Isrc)
            && !string.IsNullOrWhiteSpace(intent.Cover)
            && intent.DurationMs > 0
            && (!IsMusicIntent(intent) || intent.TrackNumber > 0
                || intent.SourceService is SoundCloudPlatform or SoulseekPlatform);
    }

    private static bool ShouldOverwriteString(bool overwriteExisting, string? existingValue, string? resolvedValue) =>
        (overwriteExisting || string.IsNullOrWhiteSpace(existingValue))
        && !string.IsNullOrWhiteSpace(resolvedValue);

    private static bool ShouldOverwriteInt(bool overwriteExisting, int existingValue, int resolvedValue) =>
        (overwriteExisting || existingValue <= 0)
        && resolvedValue > 0;

    private static bool ShouldOverwriteNullable<T>(bool overwriteExisting, T? existingValue, T? resolvedValue)
        where T : struct =>
        (overwriteExisting || !existingValue.HasValue)
        && resolvedValue.HasValue;

    private static void ApplyIntentStringValue(bool overwriteExisting, string? existingValue, string? resolvedValue, Action<string> assign)
    {
        if (ShouldOverwriteString(overwriteExisting, existingValue, resolvedValue))
        {
            assign(resolvedValue!);
        }
    }

    private static void ApplyIntentIntValue(bool overwriteExisting, int existingValue, int resolvedValue, Action<int> assign)
    {
        if (ShouldOverwriteInt(overwriteExisting, existingValue, resolvedValue))
        {
            assign(resolvedValue);
        }
    }

    private static void ApplyIntentNullableValue<T>(bool overwriteExisting, T? existingValue, T? resolvedValue, Action<T> assign)
        where T : struct
    {
        if (ShouldOverwriteNullable(overwriteExisting, existingValue, resolvedValue))
        {
            assign(resolvedValue!.Value);
        }
    }

    private static string ResolveAlbumArtist(string? albumArtist, string? artist) =>
        !string.IsNullOrWhiteSpace(albumArtist) ? albumArtist : artist ?? string.Empty;

    private List<string> NormalizeGenres(IEnumerable<string>? values)
    {
        var aliasMap = GetGenreAliasMap();
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
            values,
            aliasMap,
            _genreTagNormalizationEnabled,
            GetGenreBlockList(),
            _genreIsAtomic,
            _genreSpellingConventions);
    }

    private IReadOnlyDictionary<string, string> GetGenreAliasMap()
    {
        if (_genreAliasMap != null)
        {
            return _genreAliasMap;
        }

        // Genre Intelligence owns the genre-spelling preferences; the settings
        // object carries them so this stays a single load.
        var normalization = _settingsService.LoadSettings().GenreNormalization;
        _genreTagNormalizationEnabled = normalization.Enabled;
        _genreBlockList = normalization.BlockList;
        _genreAliasMap = normalization.AliasMap;
        _genreIsAtomic = normalization.IsAtomic;
        _genreSpellingConventions = normalization.SpellingConventions;
        return _genreAliasMap;
    }

    private IReadOnlyList<string> GetGenreBlockList()
    {
        _ = GetGenreAliasMap();
        return _genreBlockList ?? GenreTagAliasNormalizer.DefaultBlockedGenres;
    }

    private async Task<List<string>> ResolveSpotifyGenresAsync(
        IEnumerable<string>? artistIds,
        CancellationToken cancellationToken)
    {
        if (artistIds == null)
        {
            return new List<string>();
        }

        foreach (var artistId in artistIds)
        {
            var cachedGenres = await _artistPageCacheRepository.GetGenresAsync(SpotifyPlatform, artistId, cancellationToken);
            var normalizedCachedGenres = NormalizeGenres(cachedGenres);
            if (normalizedCachedGenres.Count > 0)
            {
                return normalizedCachedGenres;
            }

            var artist = await _spotifyPathfinderClient.FetchArtistOverviewAsync(artistId, cancellationToken);
            var pathfinderGenres = NormalizeGenres(artist?.Genres);
            if (pathfinderGenres.Count > 0)
            {
                await _artistPageCacheRepository.UpsertGenresAsync(SpotifyPlatform, artistId, pathfinderGenres, cancellationToken);
                return pathfinderGenres;
            }

            var fallbackGenres = NormalizeGenres(await _spotifyMetadataService.FetchArtistGenresFromSpotifyAsync(artistId, cancellationToken));
            if (fallbackGenres.Count > 0)
            {
                await _artistPageCacheRepository.UpsertGenresAsync(SpotifyPlatform, artistId, fallbackGenres, cancellationToken);
                return fallbackGenres;
            }
        }

        return new List<string>();
    }

    private async Task PopulateSpotifyMetadataAsync(
        DownloadIntent intent,
        string sourceUrl,
        CancellationToken cancellationToken,
        bool overwriteExisting = false)
    {
        try
        {
            var metadata = await _spotifyMetadataService.FetchByUrlAsync(sourceUrl, cancellationToken);
            if (metadata == null)
            {
                return;
            }

            var summary = metadata.TrackList.FirstOrDefault();
            var resolvedSourceUrl = metadata.SourceUrl ?? string.Empty;
            var resolvedSpotifyId = metadata.Id ?? string.Empty;
            var resolvedTitle = metadata.Name ?? summary?.Name ?? string.Empty;
            var resolvedArtist = metadata.Subtitle ?? summary?.Artists ?? string.Empty;
            var resolvedAlbum = summary?.Album ?? string.Empty;
            var resolvedCover = metadata.ImageUrl ?? summary?.ImageUrl ?? string.Empty;
            var resolvedDuration = metadata.DurationMs ?? summary?.DurationMs ?? 0;
            var resolvedIsrc = summary?.Isrc ?? string.Empty;
            var resolvedReleaseDate = summary?.ReleaseDate ?? string.Empty;
            var resolvedTrackNumber = summary?.TrackNumber ?? 0;
            var resolvedDiscNumber = summary?.DiscNumber ?? 0;
            var resolvedTrackTotal = summary?.TrackTotal ?? 0;
            var resolvedExplicit = summary?.Explicit;
            var resolvedLabel = summary?.Label ?? string.Empty;
            var resolvedGenres = summary?.Genres;
            ApplyIntentStringValue(overwriteExisting, intent.SourceUrl, resolvedSourceUrl, value => { if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null) intent.SourceUrl = value; });
            ApplyIntentStringValue(overwriteExisting, intent.SpotifyId, resolvedSpotifyId, value => intent.SpotifyId = value);
            ApplyIntentStringValue(overwriteExisting, intent.Title, resolvedTitle, value => intent.Title = value);
            ApplyIntentStringValue(overwriteExisting, intent.Artist, resolvedArtist, value => intent.Artist = value);
            ApplyIntentStringValue(overwriteExisting, intent.Album, resolvedAlbum, value => intent.Album = value);
            ApplyIntentStringValue(overwriteExisting, intent.AlbumArtist, resolvedArtist, value => intent.AlbumArtist = value);
            ApplyIntentStringValue(overwriteExisting, intent.Cover, resolvedCover, value => intent.Cover = value);
            ApplyIntentIntValue(overwriteExisting, intent.DurationMs, resolvedDuration, value => intent.DurationMs = value);
            ApplyIntentStringValue(overwriteExisting, intent.Isrc, resolvedIsrc, value => intent.Isrc = value);
            ApplyIntentStringValue(overwriteExisting, intent.ReleaseDate, resolvedReleaseDate, value => intent.ReleaseDate = value);
            ApplyIntentIntValue(overwriteExisting, intent.TrackNumber, resolvedTrackNumber, value => intent.TrackNumber = value);
            ApplyIntentIntValue(overwriteExisting, intent.DiscNumber, resolvedDiscNumber, value => intent.DiscNumber = value);
            ApplyIntentIntValue(overwriteExisting, intent.TrackTotal, resolvedTrackTotal, value => intent.TrackTotal = value);
            ApplyIntentStringValue(overwriteExisting, intent.Label, resolvedLabel, value => intent.Label = value);
            ApplyIntentNullableValue(overwriteExisting, intent.Explicit, resolvedExplicit, value => intent.Explicit = value);

            var artistIds = summary?.ArtistIds;
            var primaryArtistId = artistIds?.FirstOrDefault();
            ApplyIntentStringValue(
                overwriteExisting,
                intent.SpotifyArtistId,
                primaryArtistId ?? string.Empty,
                value => intent.SpotifyArtistId = value);
            if (overwriteExisting || intent.Genres.Count == 0)
            {
                var resolvedArtistGenres = await ResolveSpotifyGenresAsync(artistIds, cancellationToken);
                if (resolvedArtistGenres.Count > 0)
                {
                    intent.Genres = resolvedArtistGenres;
                }
                else
                {
                    var normalizedGenres = NormalizeGenres(resolvedGenres);
                    if (normalizedGenres.Count > 0)
                    {
                        intent.Genres = normalizedGenres;
                    }
                }
            }
            ApplyIntentStringValue(overwriteExisting, intent.Url, resolvedSourceUrl, value => intent.Url = value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Spotify metadata lookup failed for intent url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceUrl));
            }
        }
    }

    private static bool IsIntentPodcast(DownloadIntent intent, string sourceUrl)
    {
        return string.Equals(NormalizeContentType(intent.ContentType), DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            || IsPodcastSource(sourceUrl, null);
    }

    private static string? BootstrapIntentDeezerIdentity(DownloadIntent intent, string sourceUrl, bool isPodcastIntent, ref string normalizedSourceUrl)
    {
        var normalizedExistingDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
        intent.DeezerId = ResolveBootstrapDeezerId(normalizedExistingDeezerId, sourceUrl, isPodcastIntent);

        var normalizedDeezerId = NormalizeDeezerTrackId(intent.DeezerId);
        if (string.IsNullOrWhiteSpace(normalizedSourceUrl) && !string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            normalizedSourceUrl = isPodcastIntent
                ? $"https://www.deezer.com/episode/{normalizedDeezerId}"
                : $"https://www.deezer.com/track/{normalizedDeezerId}";
        }

        return normalizedDeezerId;
    }

    private static string ResolveBootstrapDeezerId(string? normalizedExistingDeezerId, string sourceUrl, bool isPodcastIntent)
    {
        if (!string.IsNullOrWhiteSpace(normalizedExistingDeezerId))
        {
            return normalizedExistingDeezerId;
        }

        return isPodcastIntent
            ? TryExtractDeezerEpisodeId(sourceUrl) ?? string.Empty
            : TryExtractDeezerTrackId(sourceUrl) ?? string.Empty;
    }

    private static (string Engine, string? SourceUrl, string Message, string MappingSource)? TryResolveDirectIntentSource(
        string engine,
        string sourceUrl,
        string? normalizedDeezerId,
        bool isPodcastIntent)
    {
        if (string.Equals(engine, DeezerPlatform, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            if (isPodcastIntent && IsUsablePodcastStreamUrl(sourceUrl))
            {
                return (engine, sourceUrl, string.Empty, "direct-episode-stream");
            }

            var deezerUrl = isPodcastIntent
                ? $"https://www.deezer.com/episode/{normalizedDeezerId}"
                : $"https://www.deezer.com/track/{normalizedDeezerId}";
            return (engine, deezerUrl, string.Empty, "deezer-id");
        }

        return !string.IsNullOrWhiteSpace(sourceUrl) && IsServiceUrlMatch(sourceUrl, engine)
            ? (engine, sourceUrl, string.Empty, "direct")
            : null;
    }

    private static (string Engine, string? SourceUrl, string Message, string MappingSource)? TryResolveDirectEngineIdentity(
        DownloadIntent intent,
        string engine,
        string sourceUrl)
    {
        if (string.Equals(engine, SpotifyPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var spotifyId = FirstNonEmpty(intent.SpotifyId, TryExtractSpotifyId(sourceUrl));
            return string.IsNullOrWhiteSpace(spotifyId)
                ? null
                : (engine, $"https://open.spotify.com/track/{Uri.EscapeDataString(spotifyId)}", string.Empty, "spotify-id");
        }

        if (string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var tidalId = FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(sourceUrl));
            return string.IsNullOrWhiteSpace(tidalId)
                ? null
                : (engine, BuildTidalTrackUrl(tidalId), string.Empty, "tidal-id");
        }

        if (string.Equals(engine, QobuzPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var qobuzId = FirstNonEmpty(intent.QobuzId, TryExtractQobuzTrackId(sourceUrl)?.ToString(CultureInfo.InvariantCulture));
            return string.IsNullOrWhiteSpace(qobuzId)
                ? null
                : (engine, BuildQobuzTrackUrl(qobuzId), string.Empty, "qobuz-id");
        }

        if (string.Equals(engine, AmazonPlatform, StringComparison.OrdinalIgnoreCase))
        {
            var amazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
                ?? EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, RegexTimeout);
            return string.IsNullOrWhiteSpace(amazonId)
                ? null
                : (engine, $"https://music.amazon.com/tracks/{amazonId}", string.Empty, "amazon-id");
        }

        return null;
    }

    private async Task<(string Engine, string? SourceUrl, string Message, string MappingSource)?> TryResolveIsrcIntentSourceAsync(
        DownloadIntent intent,
        string engine,
        bool preferIsrcOnly,
        CancellationToken cancellationToken)
    {
        if (preferIsrcOnly && SupportsIsrcResolution(engine) && !string.IsNullOrWhiteSpace(intent.Isrc))
        {
            return (engine, string.Empty, string.Empty, "isrc-fast");
        }

        if (string.IsNullOrWhiteSpace(intent.Isrc) || !SupportsIsrcResolution(engine))
        {
            return null;
        }

        var isrcUrl = await ResolveIsrcUrlAsync(engine, intent, cancellationToken);
        return string.IsNullOrWhiteSpace(isrcUrl)
            ? null
            : (engine, isrcUrl, string.Empty, "isrc");
    }

    private async Task<PlatformLinkResult?> ResolvePlatformLinksForIntentAsync(
        DownloadIntent intent,
        string sourceUrl,
        string? normalizedDeezerId,
        string? userCountry,
        PlatformLinkResult? preResolved,
        CancellationToken cancellationToken)
    {
        PlatformLinkResult? platformLinks = preResolved;
        if (platformLinks == null)
        {
            if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
            {
                intent.DeezerId = normalizedDeezerId;
            }
            if (string.IsNullOrWhiteSpace(intent.SourceUrl) && !string.IsNullOrWhiteSpace(sourceUrl))
            {
                intent.SourceUrl = sourceUrl;
            }

            var settings = _settingsService.LoadSettings();
            var resolution = await ResolveCentralIdentityAsync(intent, settings, AllIdentityEngines, cancellationToken);
            ApplyResolvedIdentity(intent, resolution);
            platformLinks = BuildAvailabilityFromIdentity(resolution);
        }
        if (platformLinks == null && string.IsNullOrWhiteSpace(intent.SpotifyId))
        {
            var spotifyId = TryExtractSpotifyId(sourceUrl)
                ?? await _spotifyIdResolver.ResolveTrackIdAsync(
                    intent.Title ?? string.Empty,
                    intent.Artist ?? string.Empty,
                    intent.Album,
                    intent.Isrc,
                    cancellationToken);
            if (!string.IsNullOrWhiteSpace(spotifyId))
            {
                intent.SpotifyId = spotifyId;
                var settings = _settingsService.LoadSettings();
                var resolution = await ResolveCentralIdentityAsync(intent, settings, AllIdentityEngines, cancellationToken);
                ApplyResolvedIdentity(intent, resolution);
                platformLinks = BuildAvailabilityFromIdentity(resolution);
            }
        }
        return platformLinks;
    }

    private async Task<PlatformLinkResult?> TryResolveFallbackPlatformLinksAsync(
        DownloadIntent intent,
        string engine,
        DeezSpoTagSettings settings,
        bool resolverStrictMode,
        string? userCountry,
        PlatformLinkResult? platformLinks,
        CancellationToken cancellationToken)
    {
        if (platformLinks != null
            || !settings.FallbackSearch
            || (engine != DeezerPlatform && engine != ApplePlatform))
        {
            return platformLinks;
        }

        try
        {
            var normalized = await ResolveFallbackDeezerIdAsync(intent, settings.FallbackSearch, resolverStrictMode, cancellationToken);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return null;
            }

            intent.DeezerId = normalized;
            intent.Isrc = await ResolveDeezerIsrcAsync(normalized) ?? intent.Isrc ?? string.Empty;
            var resolution = await ResolveCentralIdentityAsync(intent, settings, AllIdentityEngines, cancellationToken);
            ApplyResolvedIdentity(intent, resolution);
            return BuildAvailabilityFromIdentity(resolution);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Fallback Deezer search failed for intent.");
            return null;
        }
    }

    private async Task PopulateAppleMetadataAsync(DownloadIntent intent, string sourceUrl, DeezSpoTagSettings settings, CancellationToken cancellationToken)
    {
        var appleId = AppleIdParser.TryExtractFromUrl(sourceUrl);
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(intent.AppleId))
        {
            intent.AppleId = appleId;
        }

        if (IsAppleStationId(appleId) || IsAppleStationUrl(sourceUrl))
        {
            await PopulateAppleStationMetadataAsync(intent, appleId, settings, cancellationToken);
            return;
        }

        var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront) ? "us" : settings.AppleMusic!.Storefront;
        var language = EnglishUsLocale;
        try
        {
            using var doc = await _appleCatalogService.GetSongAsync(
                appleId,
                storefront,
                language,
                cancellationToken,
                settings.AppleMusic?.MediaUserToken);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            {
                return;
            }

            var item = data[0];
            if (item.TryGetProperty("relationships", out var relationships)
                && relationships.TryGetProperty("artists", out var artistsRelationship)
                && artistsRelationship.TryGetProperty("data", out var artistsData)
                && artistsData.ValueKind == JsonValueKind.Array
                && artistsData.GetArrayLength() > 0
                && artistsData[0].TryGetProperty("id", out var artistIdElement)
                && artistIdElement.ValueKind == JsonValueKind.String)
            {
                intent.AppleArtistId = artistIdElement.GetString() ?? intent.AppleArtistId;
            }
            if (!TryResolveAppleSongAttributes(item, out var catalogAppleId, out var attrs))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(intent.AppleId) && !string.IsNullOrWhiteSpace(catalogAppleId))
            {
                intent.AppleId = catalogAppleId;
            }

            ApplyAppleSongCatalogMetadata(intent, attrs, settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple metadata lookup failed for intent url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceUrl));
            }
        }
    }

    private static bool TryResolveAppleSongAttributes(JsonElement item, out string? catalogAppleId, out JsonElement attrs)
    {
        catalogAppleId = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        return item.TryGetProperty(AttributesField, out attrs);
    }

    private static void ApplyAppleSongCatalogMetadata(DownloadIntent intent, JsonElement attrs, DeezSpoTagSettings settings)
    {
        ApplyMissingAppleString(intent.Title, attrs, "name", value => intent.Title = value);
        ApplyMissingAppleString(intent.Artist, attrs, "artistName", value => intent.Artist = value);
        ApplyMissingAppleString(intent.Album, attrs, "albumName", value => intent.Album = value);
        ApplyMissingAppleString(intent.Isrc, attrs, "isrc", value => intent.Isrc = value);
        ApplyMissingAppleInt(intent.DurationMs, attrs, "durationInMillis", value => intent.DurationMs = value);
        ApplyMissingAppleString(intent.ReleaseDate, attrs, "releaseDate", value => intent.ReleaseDate = value);
        ApplyMissingAppleInt(intent.TrackNumber, attrs, "trackNumber", value => intent.TrackNumber = value);
        ApplyMissingAppleInt(intent.DiscNumber, attrs, "discNumber", value => intent.DiscNumber = value);
        ApplyAppleGenres(intent, attrs);
        ApplyMissingAppleString(intent.Label, attrs, "recordLabel", value => intent.Label = value);
        ApplyMissingAppleString(intent.Copyright, attrs, "copyright", value => intent.Copyright = value);
        ApplyMissingAppleString(intent.Composer, attrs, "composerName", value => intent.Composer = value);
        ApplyAppleExplicitMetadata(intent, attrs);
        ApplyMissingAppleString(intent.Url, attrs, "url", value => intent.Url = value);
        ApplyMissingAppleString(intent.Barcode, attrs, "upc", value => intent.Barcode = value);
        ApplyAppleAtmosMetadata(intent, attrs);
        ApplyAppleDigitalMasterMetadata(intent, attrs);
        ApplyAppleArtworkMetadata(intent, attrs, settings);
    }

    private static void ApplyMissingAppleString(string? currentValue, JsonElement attrs, string propertyName, Action<string> assign)
    {
        if (!string.IsNullOrWhiteSpace(currentValue))
        {
            return;
        }

        assign(ReadAppleString(attrs, propertyName));
    }

    private static void ApplyMissingAppleInt(int currentValue, JsonElement attrs, string propertyName, Action<int> assign)
    {
        if (currentValue > 0)
        {
            return;
        }

        assign(ReadAppleInt(attrs, propertyName));
    }

    private static string ReadAppleString(JsonElement attrs, string propertyName)
    {
        return attrs.TryGetProperty(propertyName, out var valueElement)
            ? valueElement.GetString() ?? string.Empty
            : string.Empty;
    }

    private static int ReadAppleInt(JsonElement attrs, string propertyName)
    {
        return attrs.TryGetProperty(propertyName, out var valueElement) && valueElement.TryGetInt32(out var value)
            ? value
            : 0;
    }

    private static void ApplyAppleGenres(DownloadIntent intent, JsonElement attrs)
    {
        if (intent.Genres.Count != 0 || !attrs.TryGetProperty("genreNames", out var genresElement) || genresElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        intent.Genres.AddRange(genresElement.EnumerateArray()
            .Where(static genre => genre.ValueKind == JsonValueKind.String)
            .Select(static genre => genre.GetString())
            .OfType<string>()
            .Where(static value => !string.IsNullOrWhiteSpace(value)));
    }

    private static void ApplyAppleExplicitMetadata(DownloadIntent intent, JsonElement attrs)
    {
        if (intent.Explicit.HasValue || !attrs.TryGetProperty("contentRating", out var ratingElement))
        {
            return;
        }

        var rating = ratingElement.GetString();
        if (!string.IsNullOrWhiteSpace(rating))
        {
            intent.Explicit = string.Equals(rating, "explicit", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void ApplyAppleAtmosMetadata(DownloadIntent intent, JsonElement attrs)
    {
        if (intent.HasAtmos || !attrs.TryGetProperty("audioTraits", out var traits) || traits.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        intent.HasAtmos = traits.EnumerateArray().Any(static trait =>
            trait.ValueKind == JsonValueKind.String
            && trait.GetString()?.IndexOf(AtmosQuality, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static void ApplyAppleDigitalMasterMetadata(DownloadIntent intent, JsonElement attrs)
    {
        if (intent.HasAppleDigitalMaster)
        {
            return;
        }

        intent.HasAppleDigitalMaster = ReadAppleBoolean(attrs, "isAppleDigitalMaster")
            || ReadAppleBoolean(attrs, "isMasteredForItunes");
    }

    private static bool ReadAppleBoolean(JsonElement attrs, string propertyName)
    {
        return attrs.TryGetProperty(propertyName, out var valueElement)
            && valueElement.ValueKind is JsonValueKind.True or JsonValueKind.False
            && valueElement.GetBoolean();
    }

    private static void ApplyAppleArtworkMetadata(DownloadIntent intent, JsonElement attrs, DeezSpoTagSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(intent.Cover)
            || !attrs.TryGetProperty("artwork", out var artwork)
            || !artwork.TryGetProperty("url", out var urlElement))
        {
            return;
        }

        var raw = urlElement.GetString() ?? string.Empty;
        var dims = AppleQueueHelpers.GetAppleArtworkDimensions(settings);
        var format = AppleQueueHelpers.GetAppleArtworkFormat(settings);
        intent.Cover = AppleQueueHelpers.BuildAppleArtworkUrl(raw, dims.SizeText, dims.Width, dims.Height, format);
    }

    private async Task PopulateAppleStationMetadataAsync(
        DownloadIntent intent,
        string stationId,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront) ? "us" : settings.AppleMusic!.Storefront;
        try
        {
            using var doc = await _appleCatalogService.GetStationAsync(stationId, storefront, EnglishUsLocale, cancellationToken);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0)
            {
                return;
            }

            var station = data[0];
            if (!station.TryGetProperty(AttributesField, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var stationName = attrs.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
            var stationUrl = attrs.TryGetProperty("url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;
            ApplyAppleStationDefaults(intent, stationName, stationUrl);

            if (string.IsNullOrWhiteSpace(intent.Cover))
            {
                intent.Cover = AppleCatalogVideoAttributeParser.ResolveArtwork(attrs, 1200);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple station metadata lookup failed for {StationId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(stationId));
            }
        }
    }

    private static void ApplyAppleStationDefaults(DownloadIntent intent, string stationName, string stationUrl)
    {
        if (string.IsNullOrWhiteSpace(intent.Title))
        {
            intent.Title = stationName;
        }

        if (string.IsNullOrWhiteSpace(intent.Album))
        {
            intent.Album = stationName;
        }

        if (string.IsNullOrWhiteSpace(intent.Artist))
        {
            intent.Artist = "Apple Music";
        }

        if (string.IsNullOrWhiteSpace(intent.AlbumArtist))
        {
            intent.AlbumArtist = intent.Artist;
        }

        if (string.IsNullOrWhiteSpace(intent.Url))
        {
            intent.Url = stationUrl;
        }
    }

    private async Task PopulateBoomplayMetadataAsync(
        DownloadIntent intent,
        string sourceUrl,
        CancellationToken cancellationToken,
        bool overwriteExisting = false)
    {
        if (!BoomplayMetadataService.TryParseBoomplayUrl(sourceUrl, out var type, out var id)
            || !string.Equals(type, TrackType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var track = await _boomplayMetadataService.GetSongAsync(id, cancellationToken);
            if (track == null)
            {
                return;
            }

            ApplyIntentStringValue(overwriteExisting, intent.SourceUrl, track.Url, value => { if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null) intent.SourceUrl = value; });
            ApplyIntentStringValue(overwriteExisting, intent.Title, track.Title, value => intent.Title = value);
            ApplyIntentStringValue(overwriteExisting, intent.Artist, track.Artist, value => intent.Artist = value);
            ApplyIntentStringValue(overwriteExisting, intent.Album, track.Album, value => intent.Album = value);
            ApplyIntentStringValue(overwriteExisting, intent.AlbumArtist, ResolveAlbumArtist(track.AlbumArtist, track.Artist), value => intent.AlbumArtist = value);
            ApplyIntentStringValue(overwriteExisting, intent.Cover, track.CoverUrl, value => intent.Cover = value);
            ApplyIntentIntValue(overwriteExisting, intent.DurationMs, track.DurationMs, value => intent.DurationMs = value);
            ApplyIntentStringValue(overwriteExisting, intent.Isrc, track.Isrc, value => intent.Isrc = value);
            ApplyIntentStringValue(overwriteExisting, intent.Label, track.Publisher, value => intent.Label = value);
            ApplyIntentStringValue(overwriteExisting, intent.Composer, track.Composer, value => intent.Composer = value);
            ApplyIntentIntValue(overwriteExisting, intent.TrackNumber, track.TrackNumber, value => intent.TrackNumber = value);
            ApplyIntentStringValue(overwriteExisting, intent.ReleaseDate, track.ReleaseDate, value => intent.ReleaseDate = value);
            if (overwriteExisting || intent.Genres.Count == 0)
            {
                var normalizedGenres = NormalizeGenres(track.Genres);
                if (normalizedGenres.Count > 0)
                {
                    intent.Genres = normalizedGenres;
                }
            }
            ApplyIntentStringValue(overwriteExisting, intent.Url, track.Url, value => intent.Url = value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Boomplay metadata lookup failed for intent url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceUrl));
            }
        }
    }

    private async Task PopulateDeezerMetadataAsync(
        DownloadIntent intent,
        string sourceUrl,
        bool overwriteExisting = false,
        bool forceCoverOverwrite = false)
    {
        var trackId = NormalizeDeezerTrackId(string.IsNullOrWhiteSpace(intent.DeezerId)
            ? TryExtractDeezerTrackId(sourceUrl)
            : intent.DeezerId);
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return;
        }
        intent.DeezerId = trackId;

        try
        {
            var client = await _authenticatedDeezerService.GetAuthenticatedClientAsync();
            if (client == null)
            {
                _logger.LogWarning("Skipping Deezer metadata lookup: user not authenticated.");
                return;
            }

            var track = await client.GetTrackAsync(trackId);
            if (track == null)
            {
                return;
            }

            ApplyDeezerCoreMetadata(intent, track, sourceUrl, overwriteExisting);
            ApplyDeezerReleaseMetadata(intent, track, overwriteExisting);
            ApplyDeezerGenres(intent, track, overwriteExisting);
            ApplyDeezerCommercialMetadata(intent, track, overwriteExisting);
            ApplyDeezerCover(intent, track, overwriteExisting, forceCoverOverwrite);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Deezer metadata lookup failed for intent url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceUrl));
            }
        }
    }

    private static string? TryExtractAppleSongUrl(JsonElement root, string? isrc)
    {
        if (!root.TryGetProperty("results", out var results)
            || !results.TryGetProperty(SongsField, out var songs)
            || !songs.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty(AttributesField, out var attributes))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(isrc)
                && attributes.TryGetProperty("isrc", out var isrcValue)
                && string.Equals(isrcValue.GetString(), isrc, StringComparison.OrdinalIgnoreCase)
                && attributes.TryGetProperty("url", out var urlValue))
            {
                return urlValue.GetString();
            }
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty(AttributesField, out var attributes))
            {
                continue;
            }

            if (attributes.TryGetProperty("url", out var urlValue))
            {
                return urlValue.GetString();
            }
        }

        return null;
    }

    private static bool IsServiceUrlMatch(string url, string engine)
    {
        return engine switch
        {
            DeezerPlatform => url.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase),
            ApplePlatform => url.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase),
            TidalPlatform => url.Contains("tidal.com", StringComparison.OrdinalIgnoreCase),
            AmazonPlatform => url.Contains("amazon.", StringComparison.OrdinalIgnoreCase)
                        || url.Contains("music.amazon", StringComparison.OrdinalIgnoreCase),
            QobuzPlatform => url.Contains(QobuzDomain, StringComparison.OrdinalIgnoreCase),

            // Soulseek has no store URL at all: its resolution is the peer-search sentinel the fallback
            // service hands back. Recognising that sentinel as this engine's own answer is what stops a
            // Soulseek item from being reported as a mapping failure and filed as unavailable, which is
            // what a download that never ran looks like.
            SoulseekPlatform => url.StartsWith(
                SoulseekQueueItem.PeerSearchResolutionSentinel,
                StringComparison.OrdinalIgnoreCase),

            // SoundCloud resolves to a real permalink rather than a sentinel, so its own URL is recognised.
            // A set URL is excluded: it is a collection, not something the engine can download.
            SoundCloudPlatform => SoundCloudHydrationParser.IsSoundCloudTrackUrl(url),
            _ => false
        };
    }

    private static bool IsSpotifyDrivenIntent(string sourceUrl, string? spotifyId)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return !string.IsNullOrWhiteSpace(spotifyId);
        }

        if (sourceUrl.Contains("open.spotify.com", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (sourceUrl.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains("tidal.com", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains("amazon.", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains("music.amazon", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains(QobuzDomain, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(spotifyId);
    }

    private static List<FallbackPlanStep> BuildFallbackPlanFromSources(
        DownloadIntent intent,
        IReadOnlyList<string> planSources,
        bool fallbackSearchEnabled)
    {
        var steps = new List<FallbackPlanStep>();
        var sourceUrl = intent.SourceUrl ?? string.Empty;
        var hasPlatformLinkInputs = !string.IsNullOrWhiteSpace(sourceUrl)
            || !string.IsNullOrWhiteSpace(intent.DeezerId)
            || !string.IsNullOrWhiteSpace(intent.SpotifyId);
        var requiredInputsSnapshot = BuildRequiredInputsSnapshot(intent, sourceUrl);

        AppendFallbackPlanSteps(
            steps,
            planSources,
            sourceUrl,
            intent.Isrc,
            hasPlatformLinkInputs,
            fallbackSearchEnabled,
            requiredInputsSnapshot);

        return steps;
    }

    private static List<string> BuildRequiredInputsSnapshot(DownloadIntent intent, string sourceUrl)
    {
        var requiredInputs = new List<string>();
        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            requiredInputs.Add("URL");
        }
        if (!string.IsNullOrWhiteSpace(intent.DeezerId))
        {
            requiredInputs.Add("DeezerId");
        }
        if (!string.IsNullOrWhiteSpace(intent.SpotifyId))
        {
            requiredInputs.Add("SpotifyId");
        }
        if (!string.IsNullOrWhiteSpace(intent.Isrc))
        {
            requiredInputs.Add("ISRC");
        }
        if (!string.IsNullOrWhiteSpace(intent.Title) || !string.IsNullOrWhiteSpace(intent.Artist))
        {
            requiredInputs.Add("TitleArtist");
        }

        return requiredInputs.Count == 0
            ? new List<string>()
            : requiredInputs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string ResolveFallbackResolutionStrategy(
        string sourceUrl,
        string source,
        string? isrc,
        bool hasPlatformLinkInputs,
        bool fallbackSearchEnabled)
    {
        if (!string.IsNullOrWhiteSpace(sourceUrl) && IsServiceUrlMatch(sourceUrl, source))
        {
            return "direct_url";
        }

        if (SupportsIsrcResolution(source) && !string.IsNullOrWhiteSpace(isrc))
        {
            return "isrc";
        }

        if (hasPlatformLinkInputs)
        {
            return "mapped_url";
        }

        if (fallbackSearchEnabled)
        {
            return "search";
        }

        return "unknown";
    }

    private static void AppendFallbackPlanSteps(
        List<FallbackPlanStep> steps,
        IEnumerable<string> planSources,
        string sourceUrl,
        string? isrc,
        bool hasPlatformLinkInputs,
        bool fallbackSearchEnabled,
        IReadOnlyList<string> requiredInputsSnapshot)
    {
        var index = 0;
        foreach (var decoded in planSources
            .Select(DownloadSourceOrder.DecodeAutoSource)
            .Where(static decoded => !string.IsNullOrWhiteSpace(decoded.Source)))
        {
            var resolutionStrategy = ResolveFallbackResolutionStrategy(
                sourceUrl,
                decoded.Source,
                isrc,
                hasPlatformLinkInputs,
                fallbackSearchEnabled);

            steps.Add(new FallbackPlanStep(
                StepId: $"step-{index++}",
                Engine: decoded.Source,
                Quality: decoded.Quality,
                RequiredInputs: requiredInputsSnapshot.ToList(),
                ResolutionStrategy: resolutionStrategy));
        }
    }

    private List<string> PrioritizeAutoSourcesByHealth(
        IEnumerable<string> sources,
        DeezSpoTagSettings settings,
        bool intentRequestsAuto,
        string? normalizedPreferredEngine)
    {
        if (intentRequestsAuto || settings.DownloadEngineOrder?.Enabled == true)
        {
            return sources
                .Where(source => !string.IsNullOrWhiteSpace(source))
                .ToList();
        }

        var protectedEngine = normalizedPreferredEngine;
        return _apiHealthTracker.PrioritizeSources(sources, protectedEngine).ToList();
    }

    private static List<string> PrioritizeFallbackSourcesByHealth(
        IEnumerable<string> sources,
        DeezSpoTagSettings settings,
        bool allowCrossEngineFallback,
        string engine,
        IDownloadApiHealthTracker apiHealthTracker)
    {
        var sourceList = sources
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .ToList();
        if (allowCrossEngineFallback || IsMultiEngineService(settings.Service))
        {
            return sourceList;
        }

        return apiHealthTracker.PrioritizeSources(
                sourceList,
                engine)
            .ToList();
    }

    private static bool IsAutoService(string? service)
        => string.Equals(service?.Trim(), AutoService, StringComparison.OrdinalIgnoreCase);

    private static bool IsMultiEngineService(string? service)
        => IsAutoService(service)
           || string.Equals(service?.Trim(), DownloadSourceCatalog.Custom, StringComparison.OrdinalIgnoreCase);

    private static void ApplyDeezerCoreMetadata(DownloadIntent intent, DeezSpoTag.Core.Models.Deezer.ApiTrack track, string sourceUrl, bool overwriteExisting)
    {
        ApplyIntentStringValue(overwriteExisting, intent.SourceUrl, track.Link ?? sourceUrl, value => { if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null) intent.SourceUrl = value; });
        ApplyIntentStringValue(overwriteExisting, intent.DeezerId, track.Id, value => intent.DeezerId = value);
        ApplyIntentStringValue(overwriteExisting, intent.Title, track.Title, value => intent.Title = value);
        ApplyIntentStringValue(overwriteExisting, intent.Artist, track.Artist?.Name, value => intent.Artist = value);
        ApplyIntentStringValue(overwriteExisting, intent.Album, track.Album?.Title, value => intent.Album = value);
        ApplyIntentStringValue(overwriteExisting, intent.AlbumArtist, track.Album?.Artist?.Name, value => intent.AlbumArtist = value);
        ApplyIntentStringValue(overwriteExisting, intent.Isrc, track.Isrc, value => intent.Isrc = value);
        ApplyIntentIntValue(overwriteExisting, intent.DurationMs, track.Duration > 0 ? track.Duration * 1000 : 0, value => intent.DurationMs = value);
    }

    private static void ApplyDeezerReleaseMetadata(DownloadIntent intent, DeezSpoTag.Core.Models.Deezer.ApiTrack track, bool overwriteExisting)
    {
        var releaseDate = track.ReleaseDate
            ?? track.Album?.ReleaseDate
            ?? track.Album?.OriginalReleaseDate
            ?? string.Empty;
        ApplyIntentStringValue(overwriteExisting, intent.ReleaseDate, releaseDate, value => intent.ReleaseDate = value);
        ApplyIntentIntValue(overwriteExisting, intent.TrackNumber, track.TrackPosition, value => intent.TrackNumber = value);
        ApplyIntentIntValue(overwriteExisting, intent.DiscNumber, track.DiskNumber, value => intent.DiscNumber = value);
        ApplyIntentIntValue(overwriteExisting, intent.TrackTotal, track.Album?.NbTracks ?? 0, value => intent.TrackTotal = value);
        ApplyIntentIntValue(overwriteExisting, intent.DiscTotal, track.Album?.NbDisk ?? 0, value => intent.DiscTotal = value);
        ApplyIntentNullableValue(overwriteExisting, intent.Explicit, track.ExplicitLyrics || (track.Album?.ExplicitLyrics ?? false), value => intent.Explicit = value);
    }

    private void ApplyDeezerGenres(DownloadIntent intent, DeezSpoTag.Core.Models.Deezer.ApiTrack track, bool overwriteExisting)
    {
        if (!overwriteExisting && intent.Genres.Count > 0)
        {
            return;
        }

        var genres = track.Genres;
        if (genres == null || genres.Count == 0)
        {
            genres = track.Album?.Genres?.Data?
                .Select(g => g.Name ?? string.Empty)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToList();
        }

        var normalizedGenres = NormalizeGenres(genres);
        if (normalizedGenres.Count > 0)
        {
            intent.Genres = normalizedGenres;
        }
    }

    private static void ApplyDeezerCommercialMetadata(DownloadIntent intent, DeezSpoTag.Core.Models.Deezer.ApiTrack track, bool overwriteExisting)
    {
        ApplyIntentStringValue(overwriteExisting, intent.Label, track.Album?.Label, value => intent.Label = value);
        ApplyIntentStringValue(overwriteExisting, intent.Barcode, track.Album?.Upc, value => intent.Barcode = value);
        var copyright = track.Copyright ?? track.Album?.Copyright ?? string.Empty;
        ApplyIntentStringValue(overwriteExisting, intent.Copyright, copyright, value => intent.Copyright = value);
        var deezerUrl = track.Link ?? track.Share ?? string.Empty;
        ApplyIntentStringValue(overwriteExisting, intent.Url, deezerUrl, value => intent.Url = value);
    }

    private static void ApplyDeezerCover(DownloadIntent intent, DeezSpoTag.Core.Models.Deezer.ApiTrack track, bool overwriteExisting, bool forceCoverOverwrite)
    {
        var coverUrl = track.Album?.CoverXl
            ?? track.Album?.CoverBig
            ?? track.Album?.CoverMedium
            ?? string.Empty;
        if (forceCoverOverwrite && !string.IsNullOrWhiteSpace(coverUrl))
        {
            intent.Cover = coverUrl;
            return;
        }

        ApplyIntentStringValue(overwriteExisting, intent.Cover, coverUrl, value => intent.Cover = value);
    }

    private async Task PopulateBoomplayIntentMetadataAsync(DownloadIntent intent, string sourceUrl, CancellationToken cancellationToken)
    {
        await PopulateBoomplayMetadataAsync(intent, sourceUrl, cancellationToken);
        await EnsureDeezerIdentityAsync(intent, sourceUrl);
        if (string.IsNullOrWhiteSpace(intent.DeezerId))
        {
            return;
        }

        var deezerUrl = $"https://www.deezer.com/track/{intent.DeezerId}";
        await PopulateDeezerMetadataAsync(intent, deezerUrl, overwriteExisting: false, forceCoverOverwrite: true);
    }

    private async Task PopulateAppleMetadataWhenNeededAsync(
        DownloadIntent intent,
        string sourceUrl,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (sourceUrl.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase)
            && !intent.HasAppleDigitalMaster)
        {
            await PopulateAppleMetadataAsync(intent, sourceUrl, settings, cancellationToken);
        }
    }

    private async Task PopulateSourceSpecificMetadataAsync(
        DownloadIntent intent,
        string sourceUrl,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (IsSpotifySourceUrl(sourceUrl))
        {
            await PopulateSpotifyMetadataAsync(intent, sourceUrl, cancellationToken);
            return;
        }

        if (sourceUrl.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase))
        {
            await PopulateDeezerMetadataAsync(intent, sourceUrl);
            return;
        }

        if (sourceUrl.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase))
        {
            await PopulateAppleMetadataAsync(intent, sourceUrl, settings, cancellationToken);
            return;
        }

        if (IsTidalSourceUrl(sourceUrl))
        {
            await PopulateTidalMetadataAsync(intent, sourceUrl, cancellationToken);
            return;
        }

        if (sourceUrl.Contains(QobuzDomain, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(intent.QobuzId))
        {
            await PopulateQobuzMetadataAsync(intent, cancellationToken);
            return;
        }

        if (sourceUrl.Contains("amazon.", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(intent.AmazonId))
        {
            await PopulateAmazonMetadataAsync(intent, cancellationToken);
        }
    }

    private async Task PopulateQobuzMetadataAsync(DownloadIntent intent, CancellationToken cancellationToken)
    {
        var resolution = await _qobuzTrackResolver.ResolveTrackAsync(
            intent.Isrc,
            intent.Title,
            intent.Artist,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            cancellationToken);
        var track = resolution?.Track;
        if (track == null)
        {
            return;
        }

        ApplyIntentStringValue(false, intent.QobuzId, track.Id.ToString(CultureInfo.InvariantCulture), value => intent.QobuzId = value);
        ApplyIntentStringValue(false, intent.Title, track.Title, value => intent.Title = value);
        ApplyIntentStringValue(false, intent.Artist, track.Performer?.Name, value => intent.Artist = value);
        ApplyIntentStringValue(false, intent.Album, track.Album?.Title, value => intent.Album = value);
        ApplyIntentStringValue(false, intent.AlbumArtist, track.Album?.Artists.FirstOrDefault()?.Name ?? track.Performer?.Name, value => intent.AlbumArtist = value);
        ApplyIntentStringValue(false, intent.Isrc, track.ISRC, value => intent.Isrc = value);
        ApplyIntentStringValue(false, intent.Cover, ResolveQobuzCover(track.Album?.Image), value => intent.Cover = value);
        ApplyIntentStringValue(false, intent.Label, track.Album?.Label?.Name, value => intent.Label = value);
        ApplyIntentStringValue(false, intent.Composer, track.Composer?.Name, value => intent.Composer = value);
        ApplyIntentStringValue(false, intent.ReleaseDate, track.Album?.ReleaseDateOriginal, value => intent.ReleaseDate = value);
        ApplyIntentStringValue(false, intent.Barcode, FirstNonEmpty(track.Album?.Barcode, track.Album?.UPC), value => intent.Barcode = value);
        ApplyIntentIntValue(false, intent.DurationMs, track.Duration * 1000, value => intent.DurationMs = value);
        ApplyIntentIntValue(false, intent.TrackNumber, track.TrackNumber, value => intent.TrackNumber = value);
        ApplyIntentIntValue(false, intent.DiscNumber, track.MediaNumber, value => intent.DiscNumber = value);
        ApplyIntentIntValue(false, intent.TrackTotal, track.Album?.TracksCount ?? 0, value => intent.TrackTotal = value);
        intent.Explicit ??= track.ParentalWarning;
    }

    private static string ResolveQobuzCover(DeezSpoTag.Core.Models.Qobuz.QobuzImage? image)
        => FirstNonEmpty(image?.Mega, image?.ExtraLarge, image?.Large, image?.Medium, image?.Small) ?? string.Empty;

    private async Task PopulateAmazonMetadataAsync(DownloadIntent intent, CancellationToken cancellationToken)
    {
        var track = await _amazonMusicMetadataService.ResolveTrackAsync(
            intent.Title,
            intent.Artist,
            intent.Album,
            intent.DurationMs > 0 ? intent.DurationMs : null,
            intent.Isrc,
            cancellationToken);
        if (track == null)
        {
            return;
        }

        ApplyIntentStringValue(false, intent.AmazonId, track.Id, value => intent.AmazonId = value);
        ApplyIntentStringValue(false, intent.Title, track.Title, value => intent.Title = value);
        ApplyIntentStringValue(false, intent.Artist, track.Artist, value => intent.Artist = value);
        ApplyIntentStringValue(false, intent.Album, track.Album, value => intent.Album = value);
        ApplyIntentStringValue(false, intent.AlbumArtist, track.Artist, value => intent.AlbumArtist = value);
        ApplyIntentStringValue(false, intent.Isrc, track.Isrc, value => intent.Isrc = value);
        ApplyIntentStringValue(false, intent.Cover, track.CoverUrl, value => intent.Cover = value);
        ApplyIntentStringValue(false, intent.Url, track.Url, value => intent.Url = value);
        ApplyIntentIntValue(false, intent.DurationMs, track.DurationMs ?? 0, value => intent.DurationMs = value);
        ApplyIntentIntValue(false, intent.TrackNumber, track.TrackNumber, value => intent.TrackNumber = value);
        ApplyIntentIntValue(false, intent.DiscNumber, track.DiscNumber, value => intent.DiscNumber = value);
    }

    private static bool IsSpotifySourceUrl(string sourceUrl)
    {
        return sourceUrl.Contains("open.spotify.com", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTidalSourceUrl(string sourceUrl)
    {
        return sourceUrl.Contains("tidal.com", StringComparison.OrdinalIgnoreCase);
    }

    private async Task PopulateTidalMetadataWhenNeededAsync(
        DownloadIntent intent,
        string sourceUrl,
        CancellationToken cancellationToken)
    {
        if (!IsTidalSourceUrl(sourceUrl) && string.IsNullOrWhiteSpace(intent.TidalId))
        {
            return;
        }

        await PopulateTidalMetadataAsync(intent, sourceUrl, cancellationToken);
    }

    private async Task PopulateTidalMetadataAsync(
        DownloadIntent intent,
        string sourceUrl,
        CancellationToken cancellationToken,
        bool overwriteExisting = false)
    {
        var tidalInput = FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(sourceUrl), sourceUrl);
        var track = await _tidalDownloadService.ResolveTrackMetadataAsync(tidalInput, cancellationToken);
        if (track == null)
        {
            return;
        }

        ApplyIntentStringValue(overwriteExisting, intent.SourceUrl, track.Url, value => { if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is null) intent.SourceUrl = value; });
        ApplyIntentStringValue(overwriteExisting, intent.Url, track.Url, value => intent.Url = value);
        ApplyIntentStringValue(overwriteExisting, intent.TidalId, track.Id.ToString(CultureInfo.InvariantCulture), value => intent.TidalId = value);
        ApplyIntentStringValue(overwriteExisting, intent.Title, track.Title, value => intent.Title = value);
        ApplyIntentStringValue(overwriteExisting, intent.Artist, track.Artist, value => intent.Artist = value);
        ApplyIntentStringValue(overwriteExisting, intent.Album, track.Album, value => intent.Album = value);
        ApplyIntentStringValue(overwriteExisting, intent.AlbumArtist, track.Artist, value => intent.AlbumArtist = value);
        ApplyIntentStringValue(overwriteExisting, intent.Isrc, track.Isrc, value => intent.Isrc = value);
        ApplyIntentStringValue(overwriteExisting, intent.Cover, track.CoverUrl, value => intent.Cover = value);
        ApplyIntentIntValue(overwriteExisting, intent.DurationMs, track.DurationSeconds * 1000, value => intent.DurationMs = value);
        ApplyIntentIntValue(overwriteExisting, intent.TrackNumber, track.TrackNumber, value => intent.TrackNumber = value);
        ApplyIntentIntValue(overwriteExisting, intent.DiscNumber, track.DiscNumber, value => intent.DiscNumber = value);
    }

    private static readonly Dictionary<string, int> CanonicalQualityRanks =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [AtmosQualityUpper] = 130,
            [TidalAtmosQuality] = 130,
            ["VIDEO"] = 125,
            ["27"] = 120,
            ["HI_RES_LOSSLESS"] = 115,
            ["ALAC"] = 110,
            ["7"] = 100,
            ["HI_RES"] = 95,
            ["6"] = 90,
            ["LOSSLESS"] = 80,
            ["FLAC"] = 70,
            ["9"] = 60,
            ["AAC"] = 50,
            ["5"] = 45,
            ["HIGH"] = 45,
            ["3"] = 40,
            ["LOW"] = 35,
            ["1"] = 30,

            // Soulseek names the same three lossless bands, so it reuses Tidal's ranks rather than
            // inventing a scale of its own. Without these the codes would carry no rank at all.
            ["FLAC_HI_RES_LOSSLESS"] = 115,
            ["FLAC_HI_RES"] = 95
        };

    private static readonly Dictionary<string, int> LocalQualityRanks =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [AtmosQualityUpper] = 5,
            [TidalAtmosQuality] = 5,
            ["VIDEO"] = 0,
            ["27"] = 4,
            ["HI_RES_LOSSLESS"] = 4,
            ["ALAC"] = 3,
            ["7"] = 4,
            ["HI_RES"] = 4,
            ["6"] = 3,
            ["LOSSLESS"] = 3,
            ["FLAC"] = 3,
            ["9"] = 3,
            ["AAC"] = 2,
            ["5"] = 2,
            ["HIGH"] = 2,
            ["3"] = 2,
            ["LOW"] = 1,
            ["1"] = 1,

            ["FLAC_HI_RES_LOSSLESS"] = 4,
            ["FLAC_HI_RES"] = 4
        };

    private static int? ParseRequestedQualityRank(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
        {
            return null;
        }

        var normalized = quality.Trim();
        var catalogCanonicalRank = QualityCatalog.GetLibraryFolderCanonicalRank(normalized);
        if (catalogCanonicalRank.HasValue)
        {
            return catalogCanonicalRank.Value;
        }

        if (CanonicalQualityRanks.TryGetValue(normalized, out var canonicalRank))
        {
            return canonicalRank;
        }

        if (int.TryParse(normalized, out var parsed))
        {
            return parsed;
        }

        return MediaQualityInference.InferCanonicalQualityRankFromText(normalized, AtmosQuality);
    }

    private static int? ParseRequestedLocalQualityRank(string? quality, int? canonicalRequestedQualityRank)
    {
        if (!string.IsNullOrWhiteSpace(quality))
        {
            var normalized = quality.Trim();
            var catalogLocalRank = QualityCatalog.GetLibraryFolderLocalRank(normalized);
            if (catalogLocalRank.HasValue)
            {
                return catalogLocalRank.Value;
            }

            if (LocalQualityRanks.TryGetValue(normalized, out var mapped))
            {
                return mapped;
            }

            if (int.TryParse(normalized, out var parsed))
            {
                return MediaQualityInference.MapRequestedNumericQualityToLocalRank(parsed);
            }

            var inferredFromText = MediaQualityInference.InferLocalQualityRankFromText(normalized, AtmosQuality, treatPodcastAsVideo: false);
            if (inferredFromText.HasValue)
            {
                return inferredFromText.Value;
            }
        }

        if (!canonicalRequestedQualityRank.HasValue)
        {
            return null;
        }

        return MediaQualityInference.MapCanonicalRankToLocalRank(canonicalRequestedQualityRank.Value);
    }

    private static string? ResolvePreferredQuality(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings, string? engine)
    {
        if (settings == null || string.IsNullOrWhiteSpace(engine))
        {
            return null;
        }

        var normalized = engine.Trim().ToLowerInvariant();
        if (settings.DownloadEngineOrder?.Enabled == true)
        {
            return DownloadSourceOrder.ResolveEngineQualitySources(settings, normalized, requestedQuality: null, strict: false)
                .Select(DownloadSourceOrder.DecodeAutoSource)
                .Where(source => string.Equals(source.Source, normalized, StringComparison.OrdinalIgnoreCase))
                .Select(source => source.Quality)
                .FirstOrDefault(quality => !string.IsNullOrWhiteSpace(quality));
        }

        string? preferred = normalized switch
        {
            ApplePlatform => settings.AppleMusic?.PreferredAudioProfile,
            DeezerPlatform => settings.MaxBitrate > 0 ? settings.MaxBitrate.ToString() : null,
            TidalPlatform => settings.TidalQuality,
            QobuzPlatform => settings.QobuzQuality,
            AmazonPlatform => "ULTRA_HD_FLAC",
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            return preferred;
        }

        var options = QualityCatalog.GetEngineQualityOptions();
        if (!options.TryGetValue(normalized, out var engineOptions) || engineOptions.Count == 0)
        {
            return null;
        }

        return engineOptions[0].Value;
    }

    private static string? ResolveStereoPreferredQuality(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings, string? engine)
    {
        var preferred = ResolvePreferredQuality(settings, engine);
        if (!IsAtmosQuality(preferred))
        {
            return preferred;
        }

        if (string.IsNullOrWhiteSpace(engine))
        {
            return preferred;
        }

        var normalized = engine.Trim().ToLowerInvariant();
        var options = QualityCatalog.GetEngineQualityOptions();
        if (!options.TryGetValue(normalized, out var engineOptions))
        {
            return preferred;
        }

        return engineOptions
            .Select(option => option.Value)
            .FirstOrDefault(value => !IsAtmosQuality(value))
            ?? preferred;
    }

    private async Task<long?> ResolveRoutedDestinationFolderIdAsync(
        DownloadIntent intent,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (intent == null || !_libraryRepository.IsConfigured)
        {
            return null;
        }

        var requestedRole = ResolveRequestedFolderRole(intent);
        if (requestedRole is null)
        {
            return null;
        }

        var folders = await _libraryRepository.GetFoldersAsync(cancellationToken);

        // Video and Podcast are configured by path, so honour the saved path first and let the
        // single-folder rule stand in for it when it is blank or no longer on disk.
        if (requestedRole is FolderContentRole.Video or FolderContentRole.Podcast)
        {
            var configuredPath = requestedRole == FolderContentRole.Video
                ? settings.Video?.VideoDownloadLocation
                : settings.Podcast?.DownloadLocation;
            var byPath = FindFolderByRootPath(
                folders.Where(folder => folder.Enabled),
                configuredPath);
            if (byPath is not null)
            {
                return byPath.Id;
            }

            return FolderContentTypeResolver.ResolveDefaultFolderId(folders, requestedRole.Value);
        }

        // Multi-quality keeps the stereo folder as the primary destination and the Atmos folder as
        // the secondary one, so each role reads its own saved id.
        var configuredFolderId = requestedRole == FolderContentRole.Atmos
            ? settings.MultiQuality?.SecondaryDestinationFolderId
            : settings.MultiQuality?.PrimaryDestinationFolderId;
        return FolderContentTypeResolver.ResolveDefaultFolderId(folders, requestedRole.Value, configuredFolderId);
    }

    private static FolderContentRole? ResolveRequestedFolderRole(DownloadIntent intent)
    {
        var normalizedContentType = NormalizeContentType(intent?.ContentType);
        if (string.Equals(normalizedContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || IsVideoSource(intent?.SourceUrl, null))
        {
            return FolderContentRole.Video;
        }

        if (string.Equals(normalizedContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            || IsPodcastSource(intent?.SourceUrl, null))
        {
            return FolderContentRole.Podcast;
        }

        if (string.Equals(normalizedContentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)
            || IsAtmosQuality(intent?.Quality))
        {
            return FolderContentRole.Atmos;
        }

        // Everything left is a plain music download, which belongs in a stereo folder. Naming it
        // here is what lets the single-folder rule answer for stereo instead of giving up.
        return FolderContentRole.Stereo;
    }

    private static FolderDto? FindFolderByRootPath(IEnumerable<FolderDto> folders, string? rootPath)
    {
        var normalizedTarget = NormalizeRootPath(rootPath);
        if (string.IsNullOrWhiteSpace(normalizedTarget))
        {
            return null;
        }

        return folders.FirstOrDefault(folder =>
            string.Equals(NormalizeRootPath(folder.RootPath), normalizedTarget, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeRootPath(string? path)
    {
        return (path ?? string.Empty)
            .Trim()
            .TrimEnd('/', '\\')
            .ToLowerInvariant();
    }

    private static string ResolveContentType(
        string? explicitContentType,
        string? sourceUrl,
        string? collectionType,
        bool hasAtmos,
        string? quality)
    {
        if (IsVideoSource(sourceUrl, collectionType))
        {
            return DownloadContentTypes.Video;
        }

        if (IsPodcastSource(sourceUrl, collectionType))
        {
            return DownloadContentTypes.Podcast;
        }

        var normalized = NormalizeContentType(explicitContentType);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        if (IsAtmosQuality(quality))
        {
            return DownloadContentTypes.Atmos;
        }

        if (hasAtmos && string.IsNullOrWhiteSpace(quality))
        {
            return DownloadContentTypes.Atmos;
        }

        return DownloadContentTypes.Stereo;
    }

    private static bool IsAtmosQuality(string? quality) =>
        !string.IsNullOrWhiteSpace(quality)
        && quality.Contains(AtmosQuality, StringComparison.OrdinalIgnoreCase);

    private static bool SettingsRequestsAtmosSource(DeezSpoTagSettings settings)
        => string.Equals(settings.DownloadSourceContentType?.Trim(), DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase);

    private static bool IsMultiQualityDualEnabled(MultiQualityDownloadSettings? multiQuality)
    {
        if (multiQuality == null)
        {
            return false;
        }

        // Backward/forward compatibility:
        // some persisted configs only toggle one of these flags.
        return multiQuality.Enabled || multiQuality.SecondaryEnabled;
    }

    private static bool IsAppleAtmosOnlyRequest(string? engine, string? quality)
    {
        return string.Equals(engine, ApplePlatform, StringComparison.OrdinalIgnoreCase)
            && IsAtmosQuality(quality);
    }

    private static bool UseStrictQualityFallback(
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string? engine,
        string? quality)
    {
        // Atmos remains strict within its selected provider: never fall back to stereo qualities.
        if (IsAppleAtmosOnlyRequest(engine, quality))
        {
            return true;
        }

        return !settings.FallbackBitrate;
    }

    private static string? NormalizeContentType(string? contentType)
    {
        var normalized = contentType?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static bool IsVideoSource(string? sourceUrl, string? collectionType)
    {
        return AppleVideoClassifier.IsVideo(sourceUrl, collectionType);
    }

    private static string ResolvePodcastEngine(DownloadIntent intent, string normalizedPreferredEngine)
    {
        if (IsKnownDownloadEngine(normalizedPreferredEngine)
            && !string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedPreferredEngine;
        }

        var sourceServiceEngine = NormalizeEngineName(intent.SourceService);
        if (IsKnownDownloadEngine(sourceServiceEngine))
        {
            return sourceServiceEngine;
        }

        var sourceUrlEngine = ResolveEngineFromUrl(intent.SourceUrl);
        if (IsKnownDownloadEngine(sourceUrlEngine))
        {
            return sourceUrlEngine;
        }

        return string.Empty;
    }

    private static string ResolveVisibleQueueEngine(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        bool isPodcastIntent)
    {
        var normalizedPreferredEngine = NormalizeEngineName(intent.PreferredEngine);
        if (isPodcastIntent)
        {
            return ResolvePodcastEngine(intent, normalizedPreferredEngine);
        }

        if (RequiresAppleOnly(intent, intent.Quality))
        {
            return ApplePlatform;
        }

        if (IsKnownDownloadEngine(normalizedPreferredEngine)
            && !string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedPreferredEngine;
        }

        var targetQuality = string.IsNullOrWhiteSpace(intent.Quality) ? null : intent.Quality;
        var shouldUseConfiguredOrder = string.Equals(normalizedPreferredEngine, AutoService, StringComparison.OrdinalIgnoreCase)
            || settings.DownloadEngineOrder?.Enabled == true
            || IsMultiEngineService(settings.Service);
        if (shouldUseConfiguredOrder)
        {
            var configuredSources = DownloadSourceOrder.ResolveQualityAutoSources(settings, includeDeezer: true, targetQuality: targetQuality);
            if (configuredSources.Count > 0)
            {
                return DownloadSourceOrder.DecodeAutoSource(configuredSources[0]).Source;
            }
        }

        var sourceServiceEngine = NormalizeEngineName(intent.SourceService);
        if (IsKnownDownloadEngine(sourceServiceEngine))
        {
            return sourceServiceEngine;
        }

        var sourceUrlEngine = ResolveEngineFromUrl(intent.SourceUrl);
        if (IsKnownDownloadEngine(sourceUrlEngine))
        {
            return sourceUrlEngine;
        }

        var autoSources = DownloadSourceOrder.ResolveQualityAutoSources(settings, includeDeezer: true, targetQuality: targetQuality);
        return autoSources.Count == 0
            ? string.Empty
            : DownloadSourceOrder.DecodeAutoSource(autoSources[0]).Source;
    }

    private static EngineQueueItemBase BuildVisiblePreResolutionPayload(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        string engine,
        string? selectedQuality,
        string? contentTypeOverride = null,
        long? destinationFolderIdOverride = null)
    {
        // Fold every platform identity the source URL names into the intent before the
        // payload is populated, so a bare Deezer URL admitted under a Qobuz-preferred
        // engine still persists its Deezer ID seed for the queue resolver's matrix.
        // (PopulateEngineIdentityFromSourceUrl only extracts the chosen engine's ID.)
        ApplySourceUrlIdentity(intent);
        var contentType = string.IsNullOrWhiteSpace(contentTypeOverride)
            ? ResolveContentType(
                intent.ContentType,
                intent.SourceUrl,
                string.IsNullOrWhiteSpace(intent.Album) ? TrackType : AlbumType,
                intent.HasAtmos,
                selectedQuality)
            : contentTypeOverride;
        var autoSources = ResolveVisiblePreResolutionSources(intent, settings, engine, selectedQuality, contentType);
        var selectedAutoIndex = DownloadSourceOrder.FindAutoIndex(autoSources, engine, selectedQuality);
        var fallbackPlan = BuildFallbackPlanFromSources(intent, autoSources, settings.FallbackSearch);
        var durationSeconds = intent.DurationMs > 0 ? (int)Math.Round(intent.DurationMs / 1000d) : 0;
        var payload = CreateQueuePayloadForEngine(engine);
        PopulateStandardQueuePayload(payload, intent, new StandardPayloadContext(
            intent.SourceUrl ?? string.Empty,
            string.IsNullOrWhiteSpace(intent.Album) ? TrackType : AlbumType,
            contentType,
            autoSources,
            Math.Max(0, selectedAutoIndex),
            fallbackPlan,
            intent.ReleaseDate ?? string.Empty,
            durationSeconds,
            destinationFolderIdOverride ?? intent.DestinationFolderId,
            string.Equals(contentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)
                ? AtmosQuality
                : string.Empty));
        payload.Engine = engine;
        payload.SourceService = string.IsNullOrWhiteSpace(intent.SourceService) ? engine : intent.SourceService;
        payload.DownloadOrigin = intent.DownloadOrigin ?? string.Empty;
        payload.Quality = selectedQuality ?? ResolvePreferredQuality(settings, engine) ?? string.Empty;
        ApplyIntentMetadataForPayload(payload, intent);
        ApplyVisiblePayloadResolutionState(payload);
        return payload;
    }

    private static void ApplyVisiblePayloadResolutionState(EngineQueueItemBase payload)
    {
        var sourceUrl = payload.SourceUrl ?? string.Empty;
        PopulateEngineIdentityFromSourceUrl(payload, sourceUrl);
        var hasDirectIdentity = payload.Engine switch
        {
            TidalPlatform => !string.IsNullOrWhiteSpace(payload.TidalId),
            QobuzPlatform => !string.IsNullOrWhiteSpace(payload.QobuzId),
            AmazonPlatform => !string.IsNullOrWhiteSpace(payload.AmazonId),
            ApplePlatform => !string.IsNullOrWhiteSpace(payload.AppleId)
                || IsServiceUrlMatch(sourceUrl, ApplePlatform),
            DeezerPlatform => !string.IsNullOrWhiteSpace(payload.DeezerId),

            // A SoundCloud item counts as identified on its permalink alone. The id is not always recoverable
            // from a URL, and the engine resolves the numeric id itself from the hydrated page.
            SoundCloudPlatform => payload is SoundCloudQueueItem { SoundCloudResolvedUrl: { Length: > 0 } },

            // A pinned Soulseek file is already identified: the reader chose the peer and the exact path in the
            // search tab, so there is nothing left to look up. Marking it pending would send the item back out
            // to be resolved, and resolution is what replaces a chosen file with a searched-for one.
            SoulseekPlatform => SoulseekPinnedCandidatePolicy.IsManualSelection(payload),
            _ => false
        };

        // A pinned Soulseek item is complete on its own: the peer, the path and the size are the whole
        // identity, and a peer file legitimately has no ISRC, no catalogue cover and no known duration.
        // Gating it on catalogue metadata would leave every real pinned file pending, and pending is what
        // sends an item back out to be resolved - which is the one thing a manual pick must not do.
        var identityIsSelfContained = payload.Engine == SoulseekPlatform
            && SoulseekPinnedCandidatePolicy.IsManualSelection(payload);

        if (!hasDirectIdentity || (!identityIsSelfContained && !HasCompleteVisibleQueueMetadata(payload)))
        {
            payload.ResolutionStatus = QueuePreResolutionPayload.Pending;
            return;
        }

        payload.ResolutionStatus = QueuePreResolutionPayload.Resolved;
        payload.ResolvedAtUtc = DateTimeOffset.UtcNow;
        payload.ResolvedEngine = payload.Engine;

        // A pinned Soulseek file has no catalogue URL, and a resolved item is defined as one that names what it
        // resolved to. The peer's own path is that identity, and without it the payload reads as unresolved the
        // moment it is serialized - which sends a manually chosen file back out to be searched for.
        payload.ResolvedSourceUrl = identityIsSelfContained && payload is SoulseekQueueItem pinned
            ? pinned.SoulseekRemotePath
            : sourceUrl;
        payload.ResolvedQuality = payload.Quality;
        payload.ResolvedAutoIndex = payload.AutoIndex;
    }

    private static bool HasCompleteVisibleQueueMetadata(EngineQueueItemBase payload)
        => !string.IsNullOrWhiteSpace(payload.Title)
           && !string.IsNullOrWhiteSpace(payload.Artist)
           && !string.IsNullOrWhiteSpace(payload.Album)
           && !string.IsNullOrWhiteSpace(payload.Isrc)
           && !string.IsNullOrWhiteSpace(NormalizeQueueCover(payload.Cover))
           && payload.DurationSeconds > 0
           && (payload.TrackNumber > 0 || payload.SpotifyTrackNumber > 0
               || payload.ContentType is DownloadContentTypes.Podcast or DownloadContentTypes.Video
               || payload.Engine is SoundCloudPlatform or SoulseekPlatform);

    private static void PopulateEngineIdentityFromSourceUrl(EngineQueueItemBase payload, string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return;
        }

        switch (payload.Engine)
        {
            case DeezerPlatform when string.IsNullOrWhiteSpace(payload.DeezerId):
                payload.DeezerId = EngineLinkParser.TryExtractDeezerTrackId(sourceUrl) ?? string.Empty;
                break;
            case QobuzPlatform when string.IsNullOrWhiteSpace(payload.QobuzId):
                payload.QobuzId = EngineLinkParser.TryExtractQobuzTrackId(sourceUrl) ?? string.Empty;
                break;
            case TidalPlatform when string.IsNullOrWhiteSpace(payload.TidalId):
                payload.TidalId = EngineLinkParser.TryExtractTidalTrackId(sourceUrl) ?? string.Empty;
                break;
            case AmazonPlatform when string.IsNullOrWhiteSpace(payload.AmazonId):
                payload.AmazonId = EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, EngineLinkParser.RegexTimeout) ?? string.Empty;
                break;

            // The permalink is the identity here; the id is best-effort because it is not in the path.
            case SoundCloudPlatform when payload is SoundCloudQueueItem soundCloud
                                          && string.IsNullOrWhiteSpace(soundCloud.SoundCloudResolvedUrl)
                                          && SoundCloudHydrationParser.IsSoundCloudTrackUrl(sourceUrl):
                soundCloud.SoundCloudResolvedUrl = sourceUrl;
                soundCloud.SoundCloudId = SoundCloudHydrationParser.TryExtractTrackId(sourceUrl) ?? string.Empty;
                break;
        }
    }

    private static List<string> ResolveVisiblePreResolutionSources(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        string engine,
        string? selectedQuality,
        string? contentType)
    {
        if (IsAtmosSourceRequest(contentType, selectedQuality))
        {
            return ResolveAtmosSources(
                settings,
                engine);
        }

        var useCrossEngineOrder = IsMusicIntent(intent)
            && !IsVideoIntent(intent)
            && IsMultiEngineService(settings.Service);

        // A download queued from the Soulseek tab asked for Soulseek. Its plan therefore stays on Soulseek and
        // on the qualities the reader has enabled - the same subset the search tab shows as its ladder, in
        // ladder order. A miss is a failed attempt on that engine and is retried there, never a silent jump to
        // a source the reader did not choose, and never a walk down eight rungs they never enabled. Every other
        // enqueue - the library, a playlist, another platform - keeps the cross-engine ladder below, where
        // Soulseek is one of the steps.
        if (IsSoulseekQueueRequest(intent))
        {
            // A pinned file is one file, not one rung of a ladder. The reader picked a peer and a path in the
            // search tab, so the plan is that file's own quality and nothing else: asking for FLAC_HI_RES as
            // well would make a failed transfer try to find a better file the reader never chose, from a peer
            // they never chose, and a "manual selection" would quietly become a search.
            if (SoulseekPinnedCandidatePolicy.IsManualSelection(intent))
            {
                var pinnedQuality = intent.Quality?.Trim();
                if (!string.IsNullOrWhiteSpace(pinnedQuality))
                {
                    return [$"{SoulseekPlatform}|{pinnedQuality}"];
                }
            }

            var enabledSoulseekQualities = DownloadSourceOrder.ResolveEnabledSoulseekQualities(settings);
            if (enabledSoulseekQualities.Count > 0)
            {
                return enabledSoulseekQualities
                    .Select(quality => $"{SoulseekPlatform}|{quality}")
                    .ToList();
            }

            // Soulseek is not in the ladder at all - it is off as a source - but the reader asked for it from
            // its own tab, so the engine's own configured qualities are used rather than an empty plan, which
            // would leave the item with nothing to walk.
            return DownloadSourceOrder.ResolveEngineQualitySources(
                settings,
                SoulseekPlatform,
                selectedQuality,
                strict: false);
        }

        if (useCrossEngineOrder)
        {
            var sources = DownloadSourceOrder.ResolveQualityAutoSources(
                settings,
                includeDeezer: true,
                targetQuality: selectedQuality);
            if (sources.Count > 0)
            {
                return sources;
            }
        }

        return DownloadSourceOrder.ResolveEngineQualitySources(
            settings,
            engine,
            selectedQuality,
            strict: UseStrictQualityFallback(settings, engine, selectedQuality));
    }

    /// <summary>
    ///     Whether this intent was queued from the Soulseek tab, rather than arriving from the library or
    ///     another platform.
    /// </summary>
    /// <remarks>
    ///     The Soulseek tab is the only thing that sets the Soulseek service on an intent, so this is the
    ///     signal that the reader chose the engine. It is deliberately not "the ladder reached Soulseek": a
    ///     library download that walks onto Soulseek is still the library's download and still walks on.
    /// </remarks>
    private static bool IsSoulseekQueueRequest(DownloadIntent intent)
        => string.Equals(intent?.SourceService, SoulseekPlatform, StringComparison.OrdinalIgnoreCase)
            || string.Equals(intent?.PreferredEngine, SoulseekPlatform, StringComparison.OrdinalIgnoreCase);

    private static EngineQueueItemBase CreateQueuePayloadForEngine(string engine)
        => engine switch
        {
            ApplePlatform => new AppleQueueItem(),
            TidalPlatform => new TidalQueueItem(),
            AmazonPlatform => new AmazonQueueItem(),
            QobuzPlatform => new QobuzQueueItem(),
            // Soulseek must be named here. Falling through to the Deezer payload would enqueue the item with
            // Engine="deezer" and no Soulseek fields, so the engine would be dispatched but would have nothing
            // to search with.
            SoulseekPlatform => new SoulseekQueueItem(),

            // SoundCloud must be named here for the same reason: falling through to the Deezer payload would
            // enqueue an item with Engine="deezer" and no SoundCloud fields, so the processor would be
            // dispatched with nothing to resolve a track from.
            SoundCloudPlatform => new SoundCloudQueueItem(),
            _ => new DeezerQueueItem()
        };

    private static void ApplyIntentMetadataForPayload(EngineQueueItemBase payload, DownloadIntent intent)
    {
        switch (payload)
        {
            case DeezerQueueItem deezer:
                ApplyIntentMetadata(deezer, intent);
                break;
            case AppleQueueItem apple:
                ApplyIntentMetadataToStereoPayload(apple, intent);
                break;
            case TidalQueueItem tidal:
                ApplyIntentMetadata(tidal, intent);
                break;
            case AmazonQueueItem amazon:
                ApplyIntentMetadata(amazon, intent);
                break;
            case QobuzQueueItem qobuz:
                ApplyIntentMetadata(qobuz, intent);
                break;
            case SoulseekQueueItem soulseek:
                ApplyIntentMetadata(soulseek, intent);
                break;
            case SoundCloudQueueItem soundCloud:
                ApplyIntentMetadata(soundCloud, intent);
                break;
        }
    }

    private static string NormalizeEngineName(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();
    }

    private static string? InferPlatformFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("spotify.com", StringComparison.Ordinal))
        {
            return SpotifyPlatform;
        }

        if (host.Contains(DeezerDomain, StringComparison.Ordinal))
        {
            return DeezerPlatform;
        }

        if (host.Contains("music.apple.", StringComparison.Ordinal)
            || host.Contains("itunes.apple.", StringComparison.Ordinal))
        {
            return ApplePlatform;
        }

        if (host.Contains("tidal.com", StringComparison.Ordinal))
        {
            return TidalPlatform;
        }

        if (host.Contains(QobuzDomain, StringComparison.Ordinal))
        {
            return QobuzPlatform;
        }

        if (host.Contains("amazon.", StringComparison.Ordinal))
        {
            return AmazonPlatform;
        }

        return null;
    }

    private static bool IsKnownDownloadEngine(string? engine)
    {
        var normalized = NormalizeEngineName(engine);
        return DownloadSourceCatalog.GetEngineOptions()
            .Any(option => string.Equals(option.Value, normalized, StringComparison.Ordinal));
    }

    private static string ResolveEngineFromUrl(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains(AppleMusicDomain, StringComparison.Ordinal))
        {
            return ApplePlatform;
        }
        if (host.Contains(DeezerDomain, StringComparison.Ordinal))
        {
            return DeezerPlatform;
        }
        if (host.Contains("tidal.com", StringComparison.Ordinal))
        {
            return TidalPlatform;
        }
        if (host.Contains("amazon.", StringComparison.Ordinal))
        {
            return AmazonPlatform;
        }
        if (host.Contains(QobuzDomain, StringComparison.Ordinal))
        {
            return QobuzPlatform;
        }

        return string.Empty;
    }

    private static bool IsPodcastSource(string? sourceUrl, string? collectionType)
    {
        if (!string.IsNullOrWhiteSpace(collectionType)
            && string.Equals(collectionType, EpisodeType, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(sourceUrl)
               && sourceUrl.Contains("/episode/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUsablePodcastStreamUrl(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isDeezerEpisodePage = uri.Host.Contains(DeezerDomain, StringComparison.OrdinalIgnoreCase)
                                  && uri.AbsolutePath.Contains("/episode", StringComparison.OrdinalIgnoreCase);
        return !isDeezerEpisodePage;
    }

    private static bool IsMusicIntent(DownloadIntent intent)
    {
        if (intent == null)
        {
            return false;
        }

        var normalizedContentType = NormalizeContentType(intent.ContentType);
        if (string.Equals(normalizedContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsVideoSource(intent.SourceUrl, null) || IsPodcastSource(intent.SourceUrl, null))
        {
            return false;
        }

        return true;
    }

    private static bool RequiresAppleOnly(DownloadIntent intent, string? targetQuality)
    {
        if (intent == null)
        {
            return false;
        }

        if (string.Equals(intent.ContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsVideoSource(intent.SourceUrl, null))
        {
            return true;
        }

        return false;
    }

    private static bool RequiresVerifiedAtmosCapability(DownloadIntent intent, string? targetQuality)
    {
        if (intent == null)
        {
            return false;
        }

        var normalizedContentType = NormalizeContentType(intent.ContentType);
        return string.Equals(normalizedContentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)
               || IsAtmosQuality(targetQuality);
    }

    private async Task<bool> ValidateAppleAtmosCapabilityAsync(
        DownloadIntent intent,
        string? resolvedSourceUrl,
        PlatformLinkResult? availability,
        DeezSpoTagSettings settings,
        string queueBranch,
        CancellationToken cancellationToken)
    {
        var appleSourceUrl = ResolveAppleAtmosValidationSourceUrl(intent, resolvedSourceUrl, availability, settings);
        if (string.IsNullOrWhiteSpace(appleSourceUrl))
        {
            _activityLog.Warn($"Skipped {queueBranch} Atmos queue: Apple source URL unavailable for capability check.");
            return false;
        }

        var probeIntent = BuildAppleAtmosProbeIntent(intent);
        await PopulateAppleMetadataAsync(probeIntent, appleSourceUrl, settings, cancellationToken);
        if (probeIntent.HasAtmos)
        {
            intent.HasAtmos = true;
            if (string.IsNullOrWhiteSpace(intent.AppleId))
            {
                intent.AppleId = probeIntent.AppleId;
            }

            return true;
        }

        _activityLog.Warn(
            $"Skipped {queueBranch} Atmos queue: no Atmos variant found for title='{intent.Title ?? string.Empty}' artist='{intent.Artist ?? string.Empty}'.");
        return false;
    }

    private static string? ResolveAppleAtmosValidationSourceUrl(
        DownloadIntent intent,
        string? resolvedSourceUrl,
        PlatformLinkResult? availability,
        DeezSpoTagSettings settings)
    {
        if (ContainsAppleMusicUrl(resolvedSourceUrl))
        {
            return resolvedSourceUrl;
        }

        if (ContainsAppleMusicUrl(intent.SourceUrl))
        {
            return intent.SourceUrl;
        }

        if (ContainsAppleMusicUrl(availability?.AppleMusicUrl))
        {
            return availability!.AppleMusicUrl;
        }

        if (string.IsNullOrWhiteSpace(intent.AppleId))
        {
            return null;
        }

        var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront)
            ? "us"
            : settings.AppleMusic!.Storefront;
        return $"https://music.apple.com/{storefront}/song/{intent.AppleId}";
    }

    private static bool ContainsAppleMusicUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url)
               && url.Contains(AppleMusicDomain, StringComparison.OrdinalIgnoreCase);
    }

    private static DownloadIntent BuildAppleAtmosProbeIntent(DownloadIntent intent)
    {
        return new DownloadIntent
        {
            AppleId = intent.AppleId,
            Isrc = intent.Isrc,
            Title = intent.Title,
            Artist = intent.Artist,
            Album = intent.Album,
            SourceUrl = intent.SourceUrl
        };
    }

    private async Task<long?> ResolveDefaultDestinationFolderIdAsync(
        FolderContentRole role,
        CancellationToken cancellationToken)
    {
        if (!_libraryRepository.IsConfigured)
        {
            return null;
        }

        var folders = await _libraryRepository.GetFoldersAsync(cancellationToken);
        return FolderContentTypeResolver.ResolveDefaultFolderId(folders, role);
    }

    private async Task<string?> TryEnqueueAtmosAsync(AtmosEnqueueRequest request)
    {
        var secondaryDestinationFolderId =
            request.SecondaryDestinationFolderId
            ?? request.Settings.MultiQuality?.SecondaryDestinationFolderId
            ?? request.Intent.SecondaryDestinationFolderId;

        // Nothing configured an Atmos folder, so let the folders answer. One Atmos folder is the
        // only answer there is; several still leave this empty and the skip below stands.
        secondaryDestinationFolderId ??= await ResolveDefaultDestinationFolderIdAsync(
            FolderContentRole.Atmos,
            request.CancellationToken);

        if (secondaryDestinationFolderId is null)
        {
            _logger.LogWarning(
                "Multi-quality secondary skipped: secondary destination folder is required for Atmos.");
            return null;
        }
        if (request.PrimaryDestinationFolderId.HasValue
            && request.PrimaryDestinationFolderId.Value == secondaryDestinationFolderId.Value)
        {
            _logger.LogWarning(
                "Multi-quality secondary skipped: Atmos destination {DestinationFolderId} matches primary destination.",
                secondaryDestinationFolderId.Value);
            return null;
        }
        var distinctRootCheck = await DownloadDestinationGuard.ValidateDistinctRootsAsync(
            request.PrimaryDestinationFolderId,
            secondaryDestinationFolderId,
            _libraryRepository,
            request.CancellationToken);
        if (!distinctRootCheck.Ok)
        {
            _logger.LogWarning(
                "Multi-quality secondary skipped: {Reason}",
                distinctRootCheck.Error ?? "Stereo and Atmos destinations must resolve to different folder roots.");
            return null;
        }

        var requestedEngine = NormalizeEngineName(request.Intent.PreferredEngine);
        var preferredAtmosEngine = requestedEngine is ApplePlatform or TidalPlatform or AmazonPlatform
            ? requestedEngine
            : null;
        var atmosSources = request.IsMultiQualitySecondary
            ? DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(
                request.Settings,
                NormalizeAtmosEngine(request.Settings.MultiQuality?.AtmosEngine))
            : ResolveAtmosSources(request.Settings, preferredAtmosEngine);
        foreach (var atmosSource in atmosSources)
        {
            var atmosEngine = DownloadSourceOrder.DecodeAutoSource(atmosSource).Source;
            var queued = atmosEngine switch
            {
                var engine when string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase)
                    => await TryEnqueueTidalAtmosAsync(request, secondaryDestinationFolderId.Value),
                var engine when string.Equals(engine, AmazonPlatform, StringComparison.OrdinalIgnoreCase)
                    => await TryEnqueueAmazonAtmosAsync(request, secondaryDestinationFolderId.Value),
                _ => await TryEnqueueAppleAtmosAsync(request, secondaryDestinationFolderId.Value)
            };
            if (queued)
            {
                return atmosEngine;
            }
        }

        return null;
    }

    private async Task<bool> TryEnqueueAppleAtmosAsync(
        AtmosEnqueueRequest request,
        long secondaryDestinationFolderId)
    {
        const string secondaryQuality = AtmosQualityUpper;
        await ResolveTrackIdentityMatrixAsync(
            request.Intent,
            request.Settings,
            BuildIdentityTargetsForDownload(request.Settings, new[] { ApplePlatform }),
            request.CancellationToken);
        var candidate = await ResolveIntentAsync(
            request.Intent,
            ApplePlatform,
            request.PreferIsrcOnly,
            request.Availability,
            request.Settings,
            request.CancellationToken);
        if (!string.IsNullOrWhiteSpace(candidate.Message) && candidate.Engine == string.Empty)
        {
            _activityLog.Warn($"Atmos mapping skipped: {candidate.Message}");
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidate.SourceUrl))
        {
            _activityLog.Warn("Atmos mapping skipped: Apple URL unavailable.");
            return false;
        }

        if (!await ValidateAppleAtmosCapabilityAsync(
                request.Intent,
                candidate.SourceUrl,
                request.Availability,
                request.Settings,
                "secondary",
                request.CancellationToken))
        {
            return false;
        }

        var (payload, isVideo) = await BuildApplePayloadBaseAsync(
            request.Intent,
            candidate.SourceUrl,
            secondaryQuality,
            request.Settings,
            request.CancellationToken);
        if (isVideo)
        {
            _activityLog.Warn("Atmos mapping skipped: Apple video detected.");
            return false;
        }

        // Secondary branch in dual routing is Atmos-only by design.
        payload.ContentType = DownloadContentTypes.Atmos;
        payload.Id = Guid.NewGuid().ToString("N");
        payload.DestinationFolderId = secondaryDestinationFolderId;
        payload.QualityBucket = AtmosQuality;
        payload.MultiQualityAtmosSecondary = request.IsMultiQualitySecondary;
        var autoSources = request.IsMultiQualitySecondary
            ? DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(request.Settings, NormalizeAtmosEngine(request.Settings.MultiQuality?.AtmosEngine))
            : ResolveAtmosSources(request.Settings, ApplePlatform);
        var fallbackInfo = BuildEnqueueFallbackInfo(new EnqueueFallbackRequest(
            request.Intent,
            request.Settings,
            ApplePlatform,
            secondaryQuality,
            MusicIntent: IsMusicIntent(request.Intent),
            AllowCrossEngineFallback: request.Settings.MultiQuality?.AtmosFallbackEnabled == true,
            UseAtmosStereoDual: false,
            AutoSources: autoSources,
            Availability: request.Availability,
            SoulseekEligible: true));
        payload.FallbackPlan = fallbackInfo.FallbackPlan;
        payload.AutoIndex = fallbackInfo.AutoIndex;

        var enqueueDecision = await EnqueueItemAsync(
            payload,
            request.BlockRules,
            request.AllowQualityUpgrade,
            ParseRequestedQualityRank(secondaryQuality),
            request.InitialStatus,
            request.CancellationToken,
            effectiveSettings: request.Settings);
        if (enqueueDecision.Success)
        {
            request.Queued.Add(enqueueDecision.QueueUuid ?? payload.Id);
            _deezspotagListener.SendAddedToQueue(payload.ToQueuePayload());
            return true;
        }

        return false;
    }

    private async Task<bool> TryEnqueueTidalAtmosAsync(
        AtmosEnqueueRequest request,
        long secondaryDestinationFolderId)
    {
        const string secondaryQuality = TidalAtmosQuality;
        var durationSeconds = request.Intent.DurationMs > 0 ? (int)Math.Round(request.Intent.DurationMs / 1000d) : 0;
        await ResolveTrackIdentityMatrixAsync(
            request.Intent,
            request.Settings,
            BuildIdentityTargetsForDownload(request.Settings, new[] { TidalPlatform }),
            request.CancellationToken);
        var resolvedAtmosTrack = await _tidalDownloadService.ResolveAtmosTrackAsync(
            request.Intent.Title ?? string.Empty,
            request.Intent.Artist ?? string.Empty,
            request.Intent.Album ?? string.Empty,
            FirstNonEmpty(request.Intent.TidalId, TryExtractTidalTrackId(request.Intent.SourceUrl)) ?? string.Empty,
            request.Intent.Isrc ?? string.Empty,
            durationSeconds,
            request.CancellationToken);
        var tidalAtmosUrl = resolvedAtmosTrack?.Url;
        if (string.IsNullOrWhiteSpace(tidalAtmosUrl))
        {
            _activityLog.Warn("Atmos mapping skipped: Tidal URL unavailable.");
            return false;
        }

        var autoSources = request.IsMultiQualitySecondary
            ? DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(request.Settings, NormalizeAtmosEngine(request.Settings.MultiQuality?.AtmosEngine))
            : ResolveAtmosSources(request.Settings, TidalPlatform);
        var fallbackInfo = BuildEnqueueFallbackInfo(new EnqueueFallbackRequest(
            request.Intent,
            request.Settings,
            TidalPlatform,
            secondaryQuality,
            MusicIntent: IsMusicIntent(request.Intent),
            AllowCrossEngineFallback: request.Settings.MultiQuality?.AtmosFallbackEnabled == true,
            UseAtmosStereoDual: false,
            AutoSources: autoSources,
            Availability: request.Availability,
            SoulseekEligible: true));
        var payload = new TidalQueueItem();
        PopulateStandardQueuePayload(payload, request.Intent, new StandardPayloadContext(
            tidalAtmosUrl,
            string.IsNullOrWhiteSpace(request.Intent.Album) ? TrackType : AlbumType,
            DownloadContentTypes.Atmos,
            fallbackInfo.AutoSources,
            fallbackInfo.AutoIndex,
            fallbackInfo.FallbackPlan,
            string.Empty,
            durationSeconds,
            secondaryDestinationFolderId,
            AtmosQuality));
        payload.Quality = secondaryQuality;
        var resolvedTidalAtmosId = TryExtractTidalTrackId(tidalAtmosUrl) ?? string.Empty;
        payload.TidalId = resolvedTidalAtmosId;
        payload.Id = Guid.NewGuid().ToString("N");
        payload.QualityBucket = AtmosQuality;
        payload.MultiQualityAtmosSecondary = request.IsMultiQualitySecondary;
        ApplyIntentMetadata(payload, request.Intent);
        payload.TidalId = resolvedTidalAtmosId;
        if (resolvedAtmosTrack!.TrackNumber > 0)
            payload.TrackNumber = payload.SpotifyTrackNumber = resolvedAtmosTrack.TrackNumber;
        if (resolvedAtmosTrack.DiscNumber > 0)
            payload.DiscNumber = payload.SpotifyDiscNumber = resolvedAtmosTrack.DiscNumber;
        payload.Isrc = FirstNonEmpty(resolvedAtmosTrack?.Isrc, request.Intent.Isrc) ?? string.Empty;
        payload.Album = ResolveResolvedAlbumForAtmos(request.Intent.Album, resolvedAtmosTrack?.Album) ?? string.Empty;
        payload.AlbumArtist = FirstNonEmpty(
            request.Intent.AlbumArtist,
            resolvedAtmosTrack!.Artist,
            request.Intent.Artist) ?? string.Empty;

        var enqueueDecision = await EnqueueItemAsync(
            payload,
            request.BlockRules,
            request.AllowQualityUpgrade,
            ParseRequestedQualityRank(secondaryQuality),
            request.InitialStatus,
            request.CancellationToken,
            effectiveSettings: request.Settings);
        if (enqueueDecision.Success)
        {
            request.Queued.Add(enqueueDecision.QueueUuid ?? payload.Id);
            _deezspotagListener.SendAddedToQueue(payload.ToQueuePayload());
            return true;
        }

        return false;
    }

    private async Task<bool> TryEnqueueAmazonAtmosAsync(
        AtmosEnqueueRequest request,
        long secondaryDestinationFolderId)
    {
        const string secondaryQuality = TidalAtmosQuality;
        await ResolveTrackIdentityMatrixAsync(
            request.Intent,
            request.Settings,
            BuildIdentityTargetsForDownload(request.Settings, new[] { AmazonPlatform }),
            request.CancellationToken);
        var amazonTrack = await ResolveAmazonAtmosAvailabilityAsync(request.Intent, request.CancellationToken);
        if (amazonTrack is null)
        {
            _activityLog.Warn("Atmos mapping skipped: Amazon Music Atmos unavailable.");
            return false;
        }

        var durationSeconds = request.Intent.DurationMs > 0 ? (int)Math.Round(request.Intent.DurationMs / 1000d) : 0;
        var autoSources = request.IsMultiQualitySecondary
            ? DownloadSourceOrder.ResolveMultiQualitySecondaryAtmosSources(request.Settings, NormalizeAtmosEngine(request.Settings.MultiQuality?.AtmosEngine))
            : ResolveAtmosSources(request.Settings, AmazonPlatform);
        var fallbackInfo = BuildEnqueueFallbackInfo(new EnqueueFallbackRequest(
            request.Intent,
            request.Settings,
            AmazonPlatform,
            secondaryQuality,
            MusicIntent: IsMusicIntent(request.Intent),
            AllowCrossEngineFallback: request.Settings.MultiQuality?.AtmosFallbackEnabled == true,
            UseAtmosStereoDual: false,
            AutoSources: autoSources,
            Availability: request.Availability,
            SoulseekEligible: true));
        var payload = new AmazonQueueItem();
        PopulateStandardQueuePayload(payload, request.Intent, new StandardPayloadContext(
            amazonTrack.Url,
            string.IsNullOrWhiteSpace(request.Intent.Album) ? TrackType : AlbumType,
            DownloadContentTypes.Atmos,
            fallbackInfo.AutoSources,
            fallbackInfo.AutoIndex,
            fallbackInfo.FallbackPlan,
            string.Empty,
            durationSeconds,
            secondaryDestinationFolderId,
            AtmosQuality));
        payload.Quality = secondaryQuality;
        payload.AmazonId = amazonTrack.Id;
        payload.Id = Guid.NewGuid().ToString("N");
        payload.QualityBucket = AtmosQuality;
        payload.MultiQualityAtmosSecondary = request.IsMultiQualitySecondary;
        ApplyIntentMetadata(payload, request.Intent);
        payload.AmazonId = amazonTrack.Id;
        if (amazonTrack.TrackNumber > 0)
            payload.TrackNumber = payload.SpotifyTrackNumber = amazonTrack.TrackNumber;
        if (amazonTrack.DiscNumber > 0)
            payload.DiscNumber = payload.SpotifyDiscNumber = amazonTrack.DiscNumber;

        var enqueueDecision = await EnqueueItemAsync(
            payload,
            request.BlockRules,
            request.AllowQualityUpgrade,
            ParseRequestedQualityRank(secondaryQuality),
            request.InitialStatus,
            request.CancellationToken,
            effectiveSettings: request.Settings);
        if (enqueueDecision.Success)
        {
            request.Queued.Add(enqueueDecision.QueueUuid ?? payload.Id);
            _deezspotagListener.SendAddedToQueue(payload.ToQueuePayload());
            return true;
        }

        return false;
    }

    private static List<string> ResolveAtmosSources(
        DeezSpoTagSettings settings,
        string? preferredEngine)
    {
        var primary = string.IsNullOrWhiteSpace(preferredEngine)
            ? NormalizeAtmosEngine(settings.MultiQuality?.AtmosEngine)
            : NormalizeAtmosEngine(preferredEngine);
        return DownloadSourceOrder.ResolveAtmosSources(settings, primary);
    }

    private static string NormalizeAtmosEngine(string? engine)
    {
        var normalized = engine?.Trim();
        if (string.Equals(normalized, TidalPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return TidalPlatform;
        }

        if (string.Equals(normalized, AmazonPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return AmazonPlatform;
        }

        return ApplePlatform;
    }

    private static string ResolveAtmosQualityForEngine(string engine)
        => string.Equals(engine, TidalPlatform, StringComparison.OrdinalIgnoreCase)
           || string.Equals(engine, AmazonPlatform, StringComparison.OrdinalIgnoreCase)
            ? TidalAtmosQuality
            : AtmosQualityUpper;

    private static string? TryExtractTidalTrackId(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsed)
            || !parsed.Host.Contains("tidal.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = parsed.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("track", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(segments[i + 1], out var trackId)
                && trackId > 0)
            {
                return trackId.ToString(CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private async Task<(AppleQueueItem Payload, bool IsVideo)> BuildApplePayloadBaseAsync(
        DownloadIntent intent,
        string sourceUrl,
        string? selectedQuality,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var isVideo = IsVideoSource(sourceUrl, null)
            || string.Equals(intent.ContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase);
        var isStation = IsAppleStationUrl(sourceUrl);
        var appleId = AppleIdParser.TryExtractFromUrl(sourceUrl);
        var preferSourceAppleId = IsAtmosQuality(selectedQuality) || intent.HasAtmos;
        appleId = await ResolveAppleIdForStorefrontAsync(
            appleId,
            sourceUrl,
            intent.Isrc,
            isVideo,
            preferSourceAppleId,
            settings,
            cancellationToken);
        var videoMeta = await TryGetAppleVideoMetadataAsync(sourceUrl, appleId, settings, cancellationToken);
        var effectiveQuality = ResolveAppleEffectiveQuality(intent, selectedQuality, settings, videoMeta, isVideo);
        var collectionType = ResolveAppleCollectionType(intent, isVideo, isStation, videoMeta);
        var contentType = ResolveContentType(
            intent.ContentType,
            sourceUrl,
            collectionType,
            videoMeta?.HasAtmos == true || intent.HasAtmos,
            effectiveQuality);
        var durationSeconds = ResolveDurationSeconds(intent, videoMeta);
        var resolvedTitle = ResolvePreferredValue(videoMeta?.Title, intent.Title);
        var resolvedArtist = ResolvePreferredValue(videoMeta?.Artist, intent.Artist);
        var resolvedAlbum = ResolvePreferredValue(videoMeta?.AlbumName, intent.Album);
        var resolvedAlbumArtist = ResolvePreferredValue(videoMeta?.Artist, intent.AlbumArtist);
        var resolvedIsrc = ResolvePreferredValue(videoMeta?.Isrc, intent.Isrc);
        var resolvedCover = ResolvePreferredValue(videoMeta?.Cover, intent.Cover);
        var resolvedReleaseDate = ResolvePreferredValue(videoMeta?.ReleaseDate, intent.ReleaseDate);

        var payload = new AppleQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Engine = ApplePlatform,
            QueueOrigin = "intent",
            SourceService = ApplePlatform,
            SourceUrl = sourceUrl,
            AppleId = appleId ?? string.Empty,
            AppleArtistId = intent.AppleArtistId ?? string.Empty,
            AppleAlbumId = intent.AppleAlbumId ?? string.Empty,
            AppleAlbumName = FirstNonEmpty(intent.AppleAlbumName, intent.Album) ?? string.Empty,
            AppleArtistName = FirstNonEmpty(intent.AppleArtistName, intent.Artist) ?? string.Empty,
            AppleIsrc = FirstNonEmpty(intent.AppleIsrc, intent.Isrc) ?? string.Empty,
            AppleDurationMs = intent.AppleDurationMs ?? (intent.DurationMs > 0 ? intent.DurationMs : null),
            DeezerArtistId = intent.DeezerArtistId ?? string.Empty,
            SpotifyArtistId = intent.SpotifyArtistId ?? string.Empty,
            WatchlistSource = intent.WatchlistSource ?? string.Empty,
            WatchlistPlaylistId = intent.WatchlistPlaylistId ?? string.Empty,
            WatchlistTrackId = intent.WatchlistTrackId ?? string.Empty,
            WatchlistOrigin = intent.WatchlistOrigin ?? string.Empty,
            WatchlistUnavailableSettingsFingerprint = intent.WatchlistUnavailableSettingsFingerprint ?? string.Empty,
            CollectionName = resolvedAlbum,
            CollectionType = collectionType,
            ContentType = contentType,
            Title = resolvedTitle,
            Artist = resolvedArtist,
            Album = resolvedAlbum,
            AlbumArtist = ResolveEffectiveAlbumArtist(
                resolvedAlbumArtist,
                resolvedArtist,
                settings.Tags?.SingleAlbumArtist != false),
            Isrc = resolvedIsrc,
            Genres = intent.Genres.ToList(),
            Label = intent.Label ?? string.Empty,
            Copyright = intent.Copyright ?? string.Empty,
            Explicit = intent.Explicit,
            Composer = intent.Composer ?? string.Empty,
            Url = intent.Url ?? string.Empty,
            Barcode = intent.Barcode ?? string.Empty,
            DeezerId = intent.DeezerId ?? string.Empty,
            QobuzId = intent.QobuzId ?? string.Empty,
            TidalId = intent.TidalId ?? string.Empty,
            AmazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId) ?? string.Empty,
            Cover = resolvedCover,
            ReleaseDate = resolvedReleaseDate,
            DurationSeconds = durationSeconds,
            Position = intent.Position,
            TrackNumber = intent.TrackNumber,
            DiscNumber = intent.DiscNumber,
            TrackTotal = intent.TrackTotal,
            DiscTotal = intent.DiscTotal,
            Danceability = intent.Danceability,
            Energy = intent.Energy,
            Valence = intent.Valence,
            Acousticness = intent.Acousticness,
            Instrumentalness = intent.Instrumentalness,
            Speechiness = intent.Speechiness,
            Loudness = intent.Loudness,
            Tempo = intent.Tempo,
            TimeSignature = intent.TimeSignature,
            Liveness = intent.Liveness,
            MusicKey = intent.MusicKey ?? string.Empty,
            Quality = effectiveQuality,
            HasAppleDigitalMaster = intent.HasAppleDigitalMaster,
            SpotifyId = intent.SpotifyId ?? string.Empty,
            Size = 1
        };

        PopulateLookupIdentitySnapshot(payload, intent, durationSeconds);

        return (payload, isVideo);
    }

    private static string ResolveAppleEffectiveQuality(
        DownloadIntent intent,
        string? selectedQuality,
        DeezSpoTagSettings settings,
        AppleVideoMetadata? videoMeta,
        bool isVideo)
    {
        var normalizedRequestedContentType = NormalizeContentType(intent.ContentType);
        var prefersStereoVariant = string.Equals(
            normalizedRequestedContentType,
            DownloadContentTypes.Stereo,
            StringComparison.OrdinalIgnoreCase);
        var prefersAtmosVariant = string.Equals(
            normalizedRequestedContentType,
            DownloadContentTypes.Atmos,
            StringComparison.OrdinalIgnoreCase);
        var preferredAppleProfile = settings.AppleMusic.PreferredAudioProfile ?? AtmosQuality;
        var videoHasAtmosCapability = videoMeta?.HasAtmos == true || intent.HasAtmos || prefersAtmosVariant || IsAtmosQuality(selectedQuality);
        var requestedVideoQuality = selectedQuality;
        if (string.IsNullOrWhiteSpace(requestedVideoQuality)
            || string.Equals(requestedVideoQuality, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase))
        {
            requestedVideoQuality = videoHasAtmosCapability ? AtmosQuality : DownloadContentTypes.Video;
        }

        if (isVideo)
        {
            return requestedVideoQuality;
        }

        if (!string.IsNullOrWhiteSpace(selectedQuality))
        {
            return selectedQuality;
        }

        if (prefersStereoVariant)
        {
            return ResolveStereoPreferredQuality(settings, ApplePlatform) ?? preferredAppleProfile;
        }

        if (prefersAtmosVariant || videoMeta?.HasAtmos == true)
        {
            return AtmosQuality;
        }

        return preferredAppleProfile;
    }

    private static string ResolveAppleCollectionType(
        DownloadIntent intent,
        bool isVideo,
        bool isStation,
        AppleVideoMetadata? videoMeta)
    {
        if (isVideo)
        {
            return "music-video";
        }

        if (isStation)
        {
            return "station";
        }

        if (!string.IsNullOrWhiteSpace(videoMeta?.AlbumName))
        {
            return "music-video";
        }

        return string.IsNullOrWhiteSpace(intent.Album) ? TrackType : AlbumType;
    }

    private static int ResolveDurationSeconds(DownloadIntent intent, AppleVideoMetadata? videoMeta)
    {
        return videoMeta?.DurationSeconds ?? (intent.DurationMs > 0 ? (int)Math.Round(intent.DurationMs / 1000d) : 0);
    }

    private static string ResolvePreferredValue(string? preferredValue, string? fallbackValue)
    {
        return string.IsNullOrWhiteSpace(preferredValue)
            ? fallbackValue ?? string.Empty
            : preferredValue;
    }

    private static string ResolveEffectiveAlbumArtist(string? albumArtist, string? artist, bool singleAlbumArtist)
    {
        var fallbackArtist = artist ?? string.Empty;
        var candidate = string.IsNullOrWhiteSpace(albumArtist) ? fallbackArtist : albumArtist!;
        if (!singleAlbumArtist)
        {
            return candidate;
        }

        var primary = DeezSpoTag.Core.Utils.ArtistNameNormalizer.ExtractPrimaryArtist(
            string.IsNullOrWhiteSpace(fallbackArtist) ? candidate : fallbackArtist);
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        var normalizedCandidate = DeezSpoTag.Core.Utils.ArtistNameNormalizer.ExtractPrimaryArtist(candidate);
        return string.IsNullOrWhiteSpace(normalizedCandidate) ? candidate : normalizedCandidate;
    }

    private static void ApplyIntentMetadata(DeezerQueueItem payload, DownloadIntent intent)
    {
        if (!string.Equals(payload.ContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase))
        {
            ApplyIntentMetadataToStereoPayload(payload, intent);
        }

        payload.DeezerAlbumId = ResolveIntentString(intent.DeezerAlbumId, payload.DeezerAlbumId);
        payload.DeezerArtistId = ResolveIntentString(intent.DeezerArtistId, payload.DeezerArtistId);
        if (string.Equals(payload.ContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(payload.DeezerArtistId)
            && !string.IsNullOrWhiteSpace(payload.DeezerAlbumId))
        {
            payload.DeezerArtistId = payload.DeezerAlbumId;
        }

        ApplyWatchlistMetadata(payload, intent);
    }

    private static void ApplyIntentMetadata(TidalQueueItem payload, DownloadIntent intent)
    {
        ApplyIntentMetadataToStereoPayload(payload, intent);
    }

    private static void ApplyIntentMetadata(QobuzQueueItem payload, DownloadIntent intent)
    {
        ApplyIntentMetadataToStereoPayload(payload, intent);
    }

    private static void ApplyIntentMetadata(AmazonQueueItem payload, DownloadIntent intent)
    {
        ApplyIntentMetadataToStereoPayload(payload, intent);
    }

    private static void ApplyIntentMetadata(SoundCloudQueueItem payload, DownloadIntent intent)
    {
        // SoundCloud carries no podcast or video path, so the shared stereo metadata copy is the whole of it.
        ApplyIntentMetadataToStereoPayload(payload, intent);

        // The exact permalink is what makes the engine download the track the reader picked rather than
        // searching for something else. The id is recorded beside it for the queue display; the engine
        // resolves the real numeric id from the hydrated page, because a permalink path does not carry it.
        payload.SoundCloudId = intent.SoundCloudId?.Trim() ?? string.Empty;
        payload.SoundCloudResolvedUrl = SoundCloudHydrationParser.IsSoundCloudTrackUrl(intent.SoundCloudUrl)
            ? intent.SoundCloudUrl.Trim()
            : SoundCloudHydrationParser.IsSoundCloudTrackUrl(payload.SourceUrl)
                ? payload.SourceUrl
                : string.Empty;
    }

    private static void ApplyIntentMetadata(SoulseekQueueItem payload, DownloadIntent intent)
    {
        // Soulseek carries no podcast or video path, so the shared stereo metadata copy is the whole of it.
        ApplyIntentMetadataToStereoPayload(payload, intent);

        // Display artwork only. This is deliberately not written to the base Cover: that field is the
        // post-download pipeline's prefetched-artwork source, so a URL chosen for the queue thumbnail would
        // otherwise become the artwork embedded in the file and override the profile's artwork preference.
        // The shared call above does not touch Cover either, so the base field stays empty for Soulseek and
        // the file's artwork is decided solely by the profile-driven fallback.
        payload.SoulseekDisplayCoverUrl = intent.DisplayCoverUrl?.Trim() ?? string.Empty;

        // The candidate the reader picked in the search tab, carried onto the item so the engine downloads
        // that exact peer file instead of running a second search for the same track. Both values are empty
        // for a track request from the library, which is what tells the engine to search for itself.
        //
        // Only a Soulseek request may carry a pin. A DownloadIntent is reused across engines, so an intent
        // that already holds a peer and path from an earlier step would otherwise hand them to an item queued
        // for another source - and a Deezer item carrying a Soulseek pin makes its engine fetch a Soulseek
        // file under a Deezer request. SoulseekPinnedCandidatePolicy.IsManualSelection is the rule for what a
        // pin is, so the same rule decides whether it may be written here.
        if (SoulseekPinnedCandidatePolicy.IsManualSelection(intent))
        {
            payload.SoulseekUsername = intent.SoulseekUsername?.Trim() ?? string.Empty;
            payload.SoulseekRemotePath = intent.SoulseekRemotePath?.Trim() ?? string.Empty;
            if (intent.SoulseekRemoteSizeBytes > 0)
            {
                payload.SoulseekRemoteSizeBytes = intent.SoulseekRemoteSizeBytes;
            }

            // The quality the chosen file actually is, which is what tells the request builder not to walk the
            // ladder for a "better" file the reader never picked. Without it the pin names a peer and a path but
            // not a format, and the engine falls back to every enabled Soulseek quality - downloading a
            // different file, from a different peer, at a different bit depth, for a manual pick.
            payload.SoulseekQualityCode = intent.Quality?.Trim() ?? string.Empty;
        }
    }

    private static void ApplyIntentMetadataToStereoPayload<TPayload>(TPayload payload, DownloadIntent intent)
        where TPayload : class
    {
        dynamic p = payload;
        var trackNumber = ResolveIntentTrackNumber(intent, p.SpotifyTrackNumber);
        var discNumber = ResolveIntentDiscNumber(intent, p.SpotifyDiscNumber);
        var trackTotal = ResolveIntentTrackTotal(intent, p.SpotifyTotalTracks);

        p.ReleaseDate = ResolveIntentReleaseDate(intent, p.ReleaseDate);
        p.TrackNumber = trackNumber;
        p.DiscNumber = discNumber;
        p.TrackTotal = trackTotal;
        p.DiscTotal = intent.DiscTotal > 0 ? intent.DiscTotal : p.DiscTotal;
        p.SpotifyTrackNumber = trackNumber;
        p.SpotifyDiscNumber = discNumber;
        p.SpotifyTotalTracks = trackTotal;
        p.Genres = ResolveIntentGenres(intent, p.Genres);
        p.Label = ResolveIntentString(intent.Label, p.Label);
        p.Copyright = ResolveIntentString(intent.Copyright, p.Copyright);
        p.Explicit = intent.Explicit ?? p.Explicit;
        p.Composer = ResolveIntentString(intent.Composer, p.Composer);
        p.Url = ResolveIntentString(intent.Url, p.Url);
        p.Barcode = ResolveIntentString(intent.Barcode, p.Barcode);
        p.AppleId = ResolveIntentString(intent.AppleId, p.AppleId);
        p.AppleArtistId = ResolveIntentString(intent.AppleArtistId, p.AppleArtistId);
        p.SpotifyArtistId = ResolveIntentString(intent.SpotifyArtistId, p.SpotifyArtistId);
        p.DeezerArtistId = ResolveIntentString(intent.DeezerArtistId, p.DeezerArtistId);
        p.QobuzId = ResolveIntentString(intent.QobuzId, p.QobuzId);
        p.EnhancementBatchId = intent.EnhancementBatchId;
        p.EnhancementOperation = intent.EnhancementOperation;
        p.EnhancementSourceTrackId = intent.EnhancementSourceTrackId;
        p.EnhancementSourceAlbumId = intent.EnhancementSourceAlbumId;
        p.EnhancementSourceAudioFileId = intent.EnhancementSourceAudioFileId;
        p.EnhancementSourceAudioPath = intent.EnhancementSourceAudioPath;
        p.EnhancementDuplicatesFolderName = intent.EnhancementDuplicatesFolderName;
        p.TidalId = ResolveIntentString(intent.TidalId, p.TidalId);
        p.AmazonId = ResolveIntentString(intent.AmazonId, p.AmazonId);
        ApplyWatchlistMetadata(payload, intent);
        ApplyIntentAudioFeaturesToStereoPayload(payload, intent);
    }

    private static void ApplyIntentAudioFeaturesToStereoPayload<TPayload>(TPayload payload, DownloadIntent intent)
        where TPayload : class
    {
        dynamic p = payload;
        p.Danceability = ResolveIntentDouble(intent.Danceability, p.Danceability);
        p.Energy = ResolveIntentDouble(intent.Energy, p.Energy);
        p.Valence = ResolveIntentDouble(intent.Valence, p.Valence);
        p.Acousticness = ResolveIntentDouble(intent.Acousticness, p.Acousticness);
        p.Instrumentalness = ResolveIntentDouble(intent.Instrumentalness, p.Instrumentalness);
        p.Speechiness = ResolveIntentDouble(intent.Speechiness, p.Speechiness);
        p.Loudness = ResolveIntentDouble(intent.Loudness, p.Loudness);
        p.Tempo = ResolveIntentDouble(intent.Tempo, p.Tempo);
        p.TimeSignature = ResolveIntentInt(intent.TimeSignature, p.TimeSignature);
        p.Liveness = ResolveIntentDouble(intent.Liveness, p.Liveness);
        p.MusicKey = ResolveIntentString(intent.MusicKey, p.MusicKey);
    }

    private static void ApplyWatchlistMetadata<TPayload>(TPayload payload, DownloadIntent intent)
        where TPayload : class
    {
        dynamic p = payload;
        p.WatchlistSource = ResolveIntentString(intent.WatchlistSource, p.WatchlistSource);
        p.WatchlistPlaylistId = ResolveIntentString(intent.WatchlistPlaylistId, p.WatchlistPlaylistId);
        p.WatchlistTrackId = ResolveIntentString(intent.WatchlistTrackId, p.WatchlistTrackId);
        p.WatchlistOrigin = ResolveIntentString(intent.WatchlistOrigin, p.WatchlistOrigin);
        p.WatchlistUnavailableSettingsFingerprint = ResolveIntentString(
            intent.WatchlistUnavailableSettingsFingerprint,
            p.WatchlistUnavailableSettingsFingerprint);
    }

    private static int ResolveIntentTrackNumber(DownloadIntent intent, int existingTrackNumber)
    {
        if (intent.TrackNumber > 0)
        {
            return intent.TrackNumber;
        }

        if (existingTrackNumber > 0)
        {
            return existingTrackNumber;
        }

        // Playlist order is not release metadata. Leave an unknown album number unset
        // so catalog resolution can supply it instead of persisting a fabricated number.
        return 0;
    }

    private static double? ResolveIntentDouble(double? value, double? existing)
    {
        return value ?? existing;
    }

    private static int? ResolveIntentInt(int? value, int? existing)
    {
        return value ?? existing;
    }

    private static int ResolveIntentDiscNumber(DownloadIntent intent, int existingDiscNumber)
    {
        if (intent.DiscNumber > 0)
        {
            return intent.DiscNumber;
        }

        if (existingDiscNumber > 0)
        {
            return existingDiscNumber;
        }

        return 1;
    }

    private static int ResolveIntentTrackTotal(DownloadIntent intent, int existingTrackTotal)
    {
        if (intent.TrackTotal > 0)
        {
            return intent.TrackTotal;
        }

        return existingTrackTotal > 0 ? existingTrackTotal : 0;
    }

    private static string ResolveIntentReleaseDate(DownloadIntent intent, string existingReleaseDate)
    {
        if (!string.IsNullOrWhiteSpace(intent.ReleaseDate))
        {
            return intent.ReleaseDate;
        }

        return existingReleaseDate ?? string.Empty;
    }

    private static List<string> ResolveIntentGenres(DownloadIntent intent, List<string>? existingGenres)
    {
        if (intent.Genres.Count > 0)
        {
            return intent.Genres
                .Where(static genre => !string.IsNullOrWhiteSpace(genre))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return existingGenres?.ToList() ?? new List<string>();
    }

    private static string ResolveIntentString(string? intentValue, string? existingValue)
    {
        return !string.IsNullOrWhiteSpace(intentValue)
            ? intentValue
            : existingValue ?? string.Empty;
    }

    private static string? ResolveResolvedAlbumForAtmos(string? intentAlbum, string? resolvedAlbum)
    {
        string? selectedAlbum = !string.IsNullOrWhiteSpace(resolvedAlbum)
            && IsPlaceholderAlbum(intentAlbum)
            ? resolvedAlbum.Trim()
            : FirstNonEmpty(intentAlbum, resolvedAlbum);

        var normalized = TrackTitleMatcher.RemoveAtmosVersionMarker(selectedAlbum);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static bool IsPlaceholderAlbum(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return value.Trim().Equals("Unknown Album", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<EnqueueItemDecision> EnqueueItemAsync<TPayload>(
        TPayload payload,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        bool allowQualityUpgrade,
        int? requestedQualityRank,
        string initialStatus,
        CancellationToken cancellationToken,
        DeezSpoTagSettings? effectiveSettings = null)
        where TPayload : class
    {
        if (payload == null)
        {
            return EnqueueItemDecision.Fail("invalid_payload", "Queue payload is missing.");
        }

        var context = BuildEnqueueItemContext(payload, blockRules, allowQualityUpgrade, requestedQualityRank, effectiveSettings);
        var payloadFailure = TryValidateResolvedQueuePayload(payload, context);
        if (payloadFailure != null)
        {
            return payloadFailure;
        }

        var destinationFailure = await TryValidateEnqueueDestinationAsync(payload, context, cancellationToken);
        if (destinationFailure != null)
        {
            return destinationFailure;
        }

        var finalOutputPath = await ResolveExpectedFinalOutputPathAsync(payload, context, cancellationToken);
        if (payload is EngineQueueItemBase enginePayloadForDestination)
        {
            enginePayloadForDestination.ExpectedFinalOutputPath = finalOutputPath ?? string.Empty;
        }
        var dedupeDecision = await _dedupeService.CheckAsync(BuildDedupeRequest(context, finalOutputPath), cancellationToken);
        if (!dedupeDecision.Allowed)
        {
            return EnqueueItemDecision.Fail(
                dedupeDecision.ReasonCode ?? "duplicate",
                dedupeDecision.Message ?? "Skipped: matching track is already managed by DeezSpoTag.",
                dedupeDecision.QueueUuid);
        }

        return await InsertQueueItemAsync(payload, context, initialStatus, cancellationToken);
    }

    private Task<EnqueueItemDecision> EnqueueItemAsync<TPayload>(
        TPayload payload,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        bool allowQualityUpgrade,
        int? requestedQualityRank,
        CancellationToken cancellationToken,
        DeezSpoTagSettings? effectiveSettings = null)
        where TPayload : class
        => EnqueueItemAsync(payload, blockRules, allowQualityUpgrade, requestedQualityRank, "queued", cancellationToken, effectiveSettings);

    private static bool IsPreResolutionPayload<TPayload>(TPayload payload)
        where TPayload : class
    {
        var value = TryGetPayloadString(payload, "ResolutionStatus");
        return string.Equals(value, QueuePreResolutionPayload.Pending, StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, QueuePreResolutionPayload.Resolving, StringComparison.OrdinalIgnoreCase);
    }

    private EnqueueItemContext BuildEnqueueItemContext<TPayload>(
        TPayload payload,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        bool allowQualityUpgrade,
        int? requestedQualityRank,
        DeezSpoTagSettings? effectiveSettings = null)
        where TPayload : class
    {
        var identity = BuildPayloadIdentity(payload);
        // Use the settings that produced this request's saved plan. Reloading globals here is
        // what let a request-specific engine/quality selection be persisted with a snapshot of
        // the (differing) global selection, so retries rejected the item as source_disabled.
        var settings = effectiveSettings ?? _settingsService.LoadSettings();
        var requestedLocalQualityRank = ParseRequestedLocalQualityRank(identity.PayloadQuality, requestedQualityRank);
        return new EnqueueItemContext(
            identity,
            settings,
            blockRules,
            allowQualityUpgrade,
            requestedQualityRank,
            allowQualityUpgrade && requestedQualityRank.HasValue,
            requestedQualityRank ?? int.MinValue,
            requestedLocalQualityRank,
            allowQualityUpgrade && requestedLocalQualityRank.HasValue);
    }

    private static EnqueueItemDecision? TryValidateResolvedQueuePayload<TPayload>(
        TPayload payload,
        EnqueueItemContext context)
        where TPayload : class
    {
        var identity = context.Identity;
        var isPreResolution = IsPreResolutionPayload(payload);
        // A pre-resolution payload is admitted before the recording match runs, so it
        // legitimately carries no title/artist yet: the queue resolver populates them
        // (and the engine identity below) from the saved IDs/URL seeds before dispatch.
        // Requiring metadata here rejects every URL-only admission (e.g. a Deezer
        // smarttracklist's Download Selected, which sends bare track URLs).
        if (!isPreResolution
            && RequiresResolvedMusicMetadata(identity)
            && (string.IsNullOrWhiteSpace(identity.TrackTitle) || string.IsNullOrWhiteSpace(identity.TrackArtist)))
        {
            return EnqueueItemDecision.Fail(
                "unresolved_metadata",
                "Skipped: track metadata could not be resolved for this download.");
        }

        var sourceUrl = TryGetPayloadString(payload, "SourceUrl");
        if (!isPreResolution && !HasRequiredEngineIdentity(identity, sourceUrl))
        {
            return EnqueueItemDecision.Fail(
                "unresolved_engine_identity",
                $"Skipped: {identity.Engine} download could not be matched to a valid source.");
        }

        return null;
    }

    private static bool RequiresResolvedMusicMetadata(PayloadIdentity identity)
    {
        var contentType = NormalizeContentType(identity.ContentType);
        return !string.Equals(contentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(contentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasRequiredEngineIdentity(PayloadIdentity identity, string? sourceUrl)
    {
        // Soulseek reaches the default branch on purpose: it has no catalogue identity to require.
        return identity.Engine switch
        {
            DeezerPlatform => !string.IsNullOrWhiteSpace(identity.DeezerTrackId)
                || IsServiceUrlMatch(sourceUrl ?? string.Empty, DeezerPlatform),
            ApplePlatform => !string.IsNullOrWhiteSpace(identity.AppleTrackId)
                || IsServiceUrlMatch(sourceUrl ?? string.Empty, ApplePlatform),
            TidalPlatform => !string.IsNullOrWhiteSpace(identity.TidalTrackId)
                || IsServiceUrlMatch(sourceUrl ?? string.Empty, TidalPlatform),
            AmazonPlatform => !string.IsNullOrWhiteSpace(identity.AmazonTrackId)
                || IsServiceUrlMatch(sourceUrl ?? string.Empty, AmazonPlatform),
            QobuzPlatform => !string.IsNullOrWhiteSpace(identity.QobuzTrackId)
                || IsServiceUrlMatch(sourceUrl ?? string.Empty, QobuzPlatform),
            _ => true
        };
    }

    private async Task<EnqueueItemDecision?> TryValidateEnqueueDestinationAsync<TPayload>(
        TPayload payload,
        EnqueueItemContext context,
        CancellationToken cancellationToken)
        where TPayload : class
    {
        if (IsDirectDestinationPayload(payload))
        {
            return null;
        }

        var destinationCheck = await DownloadDestinationGuard.ValidateAsync(
            context.Identity.DestinationFolderId,
            context.Settings.DownloadLocation,
            _libraryRepository,
            cancellationToken,
            context.Identity.ContentType);
        if (destinationCheck.Ok)
        {
            return null;
        }

        _activityLog.Warn($"Queue blocked: {destinationCheck.Error}");
        return EnqueueItemDecision.Fail("destination_invalid", destinationCheck.Error ?? "Destination folder is invalid.");
    }

    private async Task<EnqueueItemDecision> InsertQueueItemAsync<TPayload>(
        TPayload payload,
        EnqueueItemContext context,
        string initialStatus,
        CancellationToken cancellationToken)
        where TPayload : class
    {
        ApplySourceSettingsSnapshot(payload, context.Settings);
        var json = JsonSerializer.Serialize(payload, payload.GetType());
        var item = new DownloadQueueItem(
            Id: 0,
            QueueUuid: (string)payload!.GetType().GetProperty("Id")!.GetValue(payload)!,
            Engine: context.Identity.Engine,
            ArtistName: (string)payload.GetType().GetProperty("Artist")!.GetValue(payload)!,
            TrackTitle: (string)payload.GetType().GetProperty("Title")!.GetValue(payload)!,
            Isrc: context.Identity.Isrc,
            DeezerTrackId: context.Identity.DeezerTrackId,
            DeezerAlbumId: context.Identity.DeezerAlbumId,
            DeezerArtistId: context.Identity.DeezerArtistId,
            SpotifyTrackId: context.Identity.SpotifyTrackId,
            SpotifyAlbumId: context.Identity.SpotifyAlbumId,
            SpotifyArtistId: context.Identity.SpotifyArtistId,
            AppleTrackId: context.Identity.AppleTrackId,
            AppleAlbumId: context.Identity.AppleAlbumId,
            AppleArtistId: context.Identity.AppleArtistId,
            DurationMs: context.Identity.DurationMs,
            DestinationFolderId: context.Identity.DestinationFolderId,
            QualityRank: context.RequestedQualityRank,
            QueueOrder: null,
            ContentType: context.Identity.ContentType,
            Status: string.IsNullOrWhiteSpace(initialStatus) ? "queued" : initialStatus,
            PayloadJson: json,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

        var insertId = await _queueRepository.EnqueueAsync(item, skipDuplicateCheck: false, cancellationToken: cancellationToken);
        if (!insertId.HasValue)
        {
            return EnqueueItemDecision.Fail("queue_insert_ignored", "Skipped: item was not added to queue because a duplicate already exists.");
        }

        return EnqueueItemDecision.Ok(item.QueueUuid);
    }

    private async Task<string?> ResolveExpectedFinalOutputPathAsync<TPayload>(
        TPayload payload,
        EnqueueItemContext context,
        CancellationToken cancellationToken)
        where TPayload : class
    {
        if (payload is not EngineQueueItemBase enginePayload
            || IsDirectDestinationPayload(payload)
            || context.Identity.DestinationFolderId == null)
        {
            return null;
        }

        var settings = CloneSettings(context.Settings);
        await DownloadEngineSettingsHelper.ResolveAndApplyProfileAsync(
            _downloadTagSettingsResolver,
            settings,
            context.Identity.DestinationFolderId,
            _logger,
            cancellationToken,
            new DownloadEngineSettingsHelper.ProfileResolutionOptions(CurrentEngine: context.Identity.Engine));

        using var scope = _serviceProvider.CreateScope();
        var pathProcessor = scope.ServiceProvider.GetRequiredService<EnhancedPathTemplateProcessor>();
        var trackContext = EngineAudioPostDownloadHelper.BuildTrackContext(
            enginePayload,
            settings,
            pathProcessor,
            context.Identity.Engine,
            ResolvePayloadSourceIdForEngine(context.Identity));

        return !string.IsNullOrWhiteSpace(trackContext.PathResult.WritePath)
            ? DownloadPathResolver.ResolveIoPath(trackContext.PathResult.WritePath)
            : Path.Join(
                DownloadPathResolver.ResolveIoPath(trackContext.PathResult.FilePath),
                trackContext.PathResult.Filename);
    }

    private static DeezSpoTagSettings CloneSettings(DeezSpoTagSettings settings)
        => JsonSerializer.Deserialize<DeezSpoTagSettings>(JsonSerializer.Serialize(settings)) ?? settings;

    private static string? ResolvePayloadSourceIdForEngine(PayloadIdentity identity)
        => identity.Engine switch
        {
            DeezerPlatform => identity.DeezerTrackId,
            SpotifyPlatform => identity.SpotifyTrackId,
            ApplePlatform => identity.AppleTrackId,
            QobuzPlatform => identity.QobuzTrackId,
            TidalPlatform => identity.TidalTrackId,
            AmazonPlatform => identity.AmazonTrackId,
            _ => null
        };

    private static DownloadDedupeRequest BuildDedupeRequest(EnqueueItemContext context, string? finalOutputPath)
        => new()
        {
            Isrc = context.Identity.Isrc,
            DeezerTrackId = context.Identity.DeezerTrackId,
            DeezerAlbumId = context.Identity.DeezerAlbumId,
            DeezerArtistId = context.Identity.DeezerArtistId,
            SpotifyTrackId = context.Identity.SpotifyTrackId,
            SpotifyAlbumId = context.Identity.SpotifyAlbumId,
            SpotifyArtistId = context.Identity.SpotifyArtistId,
            AppleTrackId = context.Identity.AppleTrackId,
            AppleAlbumId = context.Identity.AppleAlbumId,
            AppleArtistId = context.Identity.AppleArtistId,
            QobuzTrackId = context.Identity.QobuzTrackId,
            TidalTrackId = context.Identity.TidalTrackId,
            AmazonTrackId = context.Identity.AmazonTrackId,
            TrackTitle = context.Identity.TrackTitle,
            TrackArtist = context.Identity.TrackArtist,
            TrackPrimaryArtist = context.Identity.TrackPrimaryArtist,
            Album = context.Identity.Album,
            Genres = context.Identity.Genres,
            Explicit = context.Identity.Explicit,
            ReleaseDate = context.Identity.ReleaseDate,
            DurationMs = context.Identity.DurationMs,
            DestinationFolderId = context.Identity.DestinationFolderId,
            ContentType = context.Identity.ContentType,
            RequestedAudioVariant = context.Identity.RequestedAudioVariant,
            RequestedLocalQualityRank = context.LocalQualityUpgradeRequested ? context.RequestedLocalQualityRank : null,
            FinalOutputPath = finalOutputPath,
            BlockRules = context.BlockRules
        };

    private static void PopulateStandardQueuePayload(
        EngineQueueItemBase payload,
        DownloadIntent intent,
        StandardPayloadContext context)
    {
        payload.Id = Guid.NewGuid().ToString("N");
        payload.QueueOrigin = "intent";
        payload.DownloadOrigin = intent.DownloadOrigin ?? string.Empty;
        payload.SourceUrl = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is not null ? intent.SourceUrl : context.SourceUrl;
        if (DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.SourceUrl) is not null) payload.ResolvedSourceUrl = context.SourceUrl;
        payload.CollectionName = intent.Album ?? string.Empty;
        payload.CollectionType = context.CollectionType;
        payload.Title = intent.Title ?? string.Empty;
        payload.Artist = intent.Artist ?? string.Empty;
        payload.Album = intent.Album ?? string.Empty;
        payload.AlbumArtist = string.IsNullOrWhiteSpace(intent.AlbumArtist) ? intent.Artist ?? string.Empty : intent.AlbumArtist;
        payload.Isrc = intent.Isrc ?? string.Empty;
        payload.DeezerId = !string.IsNullOrWhiteSpace(payload.DeezerId)
            ? payload.DeezerId
            : intent.DeezerId ?? string.Empty;
        payload.DeezerArtistId = intent.DeezerArtistId ?? string.Empty;
        payload.AppleId = intent.AppleId ?? string.Empty;
        payload.AppleArtistId = intent.AppleArtistId ?? string.Empty;
        payload.AppleAlbumId = intent.AppleAlbumId ?? string.Empty;
        payload.AppleAlbumName = intent.AppleAlbumName ?? string.Empty;
        payload.AppleArtistName = intent.AppleArtistName ?? string.Empty;
        payload.AppleIsrc = intent.AppleIsrc ?? string.Empty;
        payload.AppleDurationMs = intent.AppleDurationMs;
        payload.QobuzId = FirstNonEmpty(intent.QobuzId, TryExtractQobuzTrackId(context.SourceUrl)?.ToString(CultureInfo.InvariantCulture)) ?? string.Empty;
        payload.TidalId = FirstNonEmpty(intent.TidalId, TryExtractTidalTrackId(context.SourceUrl)) ?? string.Empty;
        payload.TidalAudioQuality = intent.TidalAudioQuality ?? string.Empty;
        payload.TidalMediaTags = intent.TidalMediaTags is { Count: > 0 }
            ? new List<string>(intent.TidalMediaTags)
            : new List<string>();
        payload.TidalAudioModes = intent.TidalAudioModes is { Count: > 0 }
            ? new List<string>(intent.TidalAudioModes)
            : new List<string>();
        payload.AmazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.TryExtractAmazonTrackId(context.SourceUrl, RegexTimeout)
            ?? string.Empty;
        PopulateLookupIdentitySnapshot(payload, intent, context.DurationSeconds);
        payload.ContentType = context.ContentType;
        payload.Cover = intent.Cover ?? string.Empty;
        payload.DisplayCoverUrl = NormalizeQueueCover(intent.DisplayCoverUrl);
        payload.DisplayCoverIdentityKey = intent.DisplayCoverIdentityKey?.Trim() ?? string.Empty;
        payload.AutoIndex = Math.Max(0, context.SelectedAutoIndex);
        payload.FallbackPlan = context.FallbackPlan;
        payload.ReleaseDate = context.ReleaseDate;
        payload.DurationSeconds = ResolveTrustedQueueDurationSeconds(intent, context.ContentType, context.DurationSeconds);
        payload.Position = intent.Position;
        payload.SpotifyId = intent.SpotifyId ?? string.Empty;
        payload.SpotifyArtistId = intent.SpotifyArtistId ?? string.Empty;
        // The matrix identity is the resolved song; the exact selected video is provenance.
        var originalVideoId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(intent.OriginalYouTubeMusicUrl)
            ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId($"https://music.youtube.com/watch?v={intent.OriginalYouTubeMusicId}")
            ?? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(payload.SourceUrl);
        payload.OriginalYouTubeMusicId = originalVideoId ?? string.Empty;
        payload.OriginalYouTubeMusicUrl = originalVideoId is null ? string.Empty : $"https://music.youtube.com/watch?v={originalVideoId}";
        payload.YouTubeMusicId = intent.YouTubeMusicId ?? string.Empty;
        payload.YouTubeMusicUrl = intent.YouTubeMusicUrl ?? string.Empty;
        payload.ResolvedYouTubeSongId = intent.ResolvedYouTubeSongId ?? string.Empty;
        payload.ResolvedYouTubeSongUrl = intent.ResolvedYouTubeSongUrl ?? string.Empty;
        payload.ResolvedYouTubeSongDurationMs = intent.ResolvedYouTubeSongDurationMs;
        payload.DestinationFolderId = context.DestinationFolderId;
        payload.QualityBucket = context.QualityBucket;
        payload.Size = 1;
    }

    private static void PopulateLookupIdentitySnapshot(
        EngineQueueItemBase payload,
        DownloadIntent intent,
        int fallbackDurationSeconds)
    {
        payload.LyricsIdentityTitle = intent.Title ?? string.Empty;
        payload.LyricsIdentityArtist = intent.Artist ?? string.Empty;
        payload.LyricsIdentityAlbum = intent.Album ?? string.Empty;
        payload.LyricsIdentityIsrc = intent.Isrc ?? string.Empty;
        payload.LyricsIdentityDurationSeconds = intent.DurationMs > 0
            ? (int)Math.Round(intent.DurationMs / 1000d)
            : Math.Max(0, fallbackDurationSeconds);
        payload.LyricsIdentitySpotifyId = intent.SpotifyId ?? string.Empty;
        payload.LyricsIdentityDeezerId = FirstNonEmpty(intent.DeezerId, payload.DeezerId) ?? string.Empty;
        payload.LyricsIdentityAppleId = payload is AppleQueueItem
            ? intent.AppleId ?? string.Empty
            : FirstNonEmpty(intent.AppleId, payload.AppleId) ?? string.Empty;
        payload.LyricsIdentityQobuzId = FirstNonEmpty(intent.QobuzId, payload.QobuzId) ?? string.Empty;
        payload.LyricsIdentityTidalId = FirstNonEmpty(intent.TidalId, payload.TidalId) ?? string.Empty;
        payload.LyricsIdentityAmazonId = EngineLinkParser.NormalizeAmazonTrackId(intent.AmazonId)
            ?? EngineLinkParser.NormalizeAmazonTrackId(payload.AmazonId)
            ?? string.Empty;
    }

    private static int ResolveTrustedQueueDurationSeconds(
        DownloadIntent intent,
        string? contentType,
        int durationSeconds)
    {
        if (durationSeconds <= 0)
        {
            return 0;
        }

        return IsMusicContentTypeForPreviewGuard(contentType)
               && IsPreviewLikeAppleDurationSeconds(intent, durationSeconds)
            ? 0
            : durationSeconds;
    }

    private static bool IsPreviewLikeAppleDurationSeconds(DownloadIntent intent, int durationSeconds)
    {
        if (durationSeconds <= 0
            || !AudioDurationGuard.IsCommonPreviewLength(durationSeconds))
        {
            return false;
        }

        return intent.AppleDurationMs is > 0
            && Math.Abs(intent.AppleDurationMs.Value - (durationSeconds * 1000)) <= 2000;
    }

    private static bool IsPreviewLikeAppleDurationMs(int durationMs, int? appleDurationMs)
    {
        if (durationMs <= 0 || appleDurationMs is not > 0
            || !AudioDurationGuard.IsCommonPreviewLength(durationMs / 1000d))
        {
            return false;
        }

        // A common preview length is never the full recording duration when a trusted Apple
        // duration exists. Either it agrees with that duration (both are the preview) or it
        // contradicts a materially longer full recording (a preview of the same work). Reject
        // both so a conflicting preview cannot overwrite a trusted duration or be copied as
        // the recording duration.
        return Math.Abs(durationMs - appleDurationMs.Value) <= 2000
               || appleDurationMs.Value - durationMs > 2000;
    }

    private static bool IsMusicContentTypeForPreviewGuard(string? contentType)
    {
        var normalized = (contentType ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.Length == 0
            || normalized is "track" or "music" or "stereo" or "lossless" or "hires" or "atmos";
    }

    private async Task TryEnqueueVisibleAtmosSecondaryAsync(
        DownloadIntent intent,
        DeezSpoTagSettings settings,
        DestinationRoutingResult destinationRouting,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        List<string> queued,
        CancellationToken cancellationToken)
    {
        if (!IsMultiQualityDualEnabled(settings.MultiQuality)
            || !IsMusicIntent(intent)
            || IsVideoIntent(intent)
            || !destinationRouting.SecondaryDestinationFolderId.HasValue)
        {
            return;
        }

        await TryEnqueueAtmosAsync(
            new AtmosEnqueueRequest(
                intent,
                settings,
                destinationRouting.PrimaryDestinationFolderId,
                destinationRouting.SecondaryDestinationFolderId,
                intent.AllowQualityUpgrade,
                queued,
                Availability: null,
                PreferIsrcOnly: false,
                blockRules,
                InitialStatus: "queued",
                cancellationToken,
                IsMultiQualitySecondary: true));
    }

    private void NotifyQueueAdded(EngineQueueItemBase payload)
    {
        switch (payload)
        {
            case DeezerQueueItem deezer:
                _deezspotagListener.SendAddedToQueue(deezer.ToQueuePayload());
                break;
            case AppleQueueItem apple:
                _deezspotagListener.SendAddedToQueue(apple.ToQueuePayload());
                break;
            case TidalQueueItem tidal:
                _deezspotagListener.SendAddedToQueue(tidal.ToQueuePayload());
                break;
            case AmazonQueueItem amazon:
                _deezspotagListener.SendAddedToQueue(amazon.ToQueuePayload());
                break;
            case QobuzQueueItem qobuz:
                _deezspotagListener.SendAddedToQueue(qobuz.ToQueuePayload());
                break;
            case SoulseekQueueItem soulseek:
                _deezspotagListener.SendAddedToQueue(soulseek.ToQueuePayload());
                break;
        }
    }

    private static string? TryGetPayloadQuality<TPayload>(TPayload payload) =>
        payload switch
        {
            AppleQueueItem apple => apple.Quality,
            QobuzQueueItem qobuz => qobuz.Quality,
            TidalQueueItem tidal => tidal.Quality,
            SoulseekQueueItem soulseek => soulseek.Quality,
            _ => null
        };

    private static string? TryGetPayloadContentType<TPayload>(TPayload payload) =>
        payload switch
        {
            AppleQueueItem apple => apple.ContentType,
            QobuzQueueItem qobuz => qobuz.ContentType,
            TidalQueueItem tidal => tidal.ContentType,
            AmazonQueueItem amazon => amazon.ContentType,
            SoulseekQueueItem soulseek => soulseek.ContentType,
            _ => null
        };

    private static void RecordSkipReason(
        List<string> reasonCodes,
        List<string> reasons,
        List<string>? relatedQueueUuids,
        EnqueueItemDecision decision)
    {
        if (!string.IsNullOrWhiteSpace(decision.ReasonCode))
        {
            reasonCodes.Add(decision.ReasonCode);
        }

        if (!string.IsNullOrWhiteSpace(decision.Message))
        {
            reasons.Add(decision.Message);
        }

        if (relatedQueueUuids != null && !string.IsNullOrWhiteSpace(decision.QueueUuid))
        {
            relatedQueueUuids.Add(decision.QueueUuid);
        }
    }

    private static bool ShouldContinueWithSecondaryAfterPrimarySkip(EnqueueItemDecision decision)
    {
        if (decision == null)
        {
            return false;
        }

        // Atmos secondary should still be attempted even when stereo primary
        // fails/skips, because the variants are independent routes.
        return !decision.Success;
    }

    private static void ApplySourceSettingsSnapshot<TPayload>(TPayload payload, DeezSpoTagSettings settings)
    {
        if (payload is not EngineQueueItemBase queuePayload)
        {
            return;
        }

        // A carried-over/copied item can already hold the snapshot captured from its request.
        // Never replace that with freshly loaded global settings: the saved plan and the
        // snapshot must describe the same selection or retries reject it as source_disabled.
        if (queuePayload.SourceSettingsSnapshot?.HasValues == true)
        {
            return;
        }

        queuePayload.SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(settings);
    }

    private sealed record EnqueueItemDecision(
        bool Success,
        string? QueueUuid,
        string ReasonCode,
        string Message)
    {
        public static EnqueueItemDecision Ok(string queueUuid) =>
            new(true, queueUuid, string.Empty, string.Empty);

        public static EnqueueItemDecision Fail(string reasonCode, string message) =>
            new(false, null, reasonCode ?? string.Empty, message ?? string.Empty);

        public static EnqueueItemDecision Fail(string reasonCode, string message, string? queueUuid) =>
            new(false, string.IsNullOrWhiteSpace(queueUuid) ? null : queueUuid, reasonCode ?? string.Empty, message ?? string.Empty);
    }

    private static string? TryGetPayloadIsrc<TPayload>(TPayload payload)
    {
        if (EqualityComparer<TPayload>.Default.Equals(payload, default!))
        {
            return null;
        }

        var payloadObject = (object)payload!;
        var type = payloadObject.GetType();
        var property = type.GetProperty("Isrc") ?? type.GetProperty("ISRC");
        if (property == null)
        {
            return null;
        }

        var value = property.GetValue(payloadObject);
        return value?.ToString();
    }

    private static bool IsDirectDestinationPayload<TPayload>(TPayload payload)
    {
        var normalizedContentType = NormalizeContentType(TryGetPayloadContentType(payload) ?? TryGetPayloadString(payload, "ContentType"));
        if (string.Equals(normalizedContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (payload is AppleQueueItem apple
            && AppleVideoClassifier.IsVideo(apple.SourceUrl, apple.CollectionType, apple.ContentType))
        {
            return true;
        }

        return false;
    }

    private static string? TryGetPayloadString<TPayload>(TPayload payload, string propertyName)
    {
        if (EqualityComparer<TPayload>.Default.Equals(payload, default!) || string.IsNullOrWhiteSpace(propertyName))
        {
            return null;
        }

        var payloadObject = (object)payload!;
        var property = payloadObject.GetType().GetProperty(propertyName);
        if (property == null)
        {
            return null;
        }

        return property.GetValue(payloadObject)?.ToString();
    }

    private static string? NormalizePrimaryArtistForDedupe(string? artistName)
    {
        if (string.IsNullOrWhiteSpace(artistName))
        {
            return null;
        }

        var primary = ArtistNameNormalizer.ExtractPrimaryArtist(artistName);
        if (string.IsNullOrWhiteSpace(primary))
        {
            return null;
        }

        return string.Equals(primary, artistName.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : primary;
    }

    private static PayloadIdentity BuildPayloadIdentity<TPayload>(TPayload payload)
        where TPayload : class
    {
        var engine = payload.GetType().GetProperty("Engine")?.GetValue(payload) as string ?? string.Empty;
        var contentType = TryGetPayloadContentType(payload) ?? TryGetPayloadString(payload, "ContentType");
        var genericArtistId = TryGetPayloadString(payload, "ArtistId");
        var deezerArtistId = ResolvePayloadArtistId(engine, genericArtistId, TryGetPayloadString(payload, "DeezerArtistId"), DeezerPlatform);
        var spotifyArtistId = ResolvePayloadArtistId(engine, genericArtistId, TryGetPayloadString(payload, "SpotifyArtistId"), SpotifyPlatform);
        var appleArtistId = ResolvePayloadArtistId(engine, genericArtistId, TryGetPayloadString(payload, "AppleArtistId"), ApplePlatform);
        var trackArtist = (string)payload.GetType().GetProperty("Artist")!.GetValue(payload)!;
        var payloadQuality = TryGetPayloadQuality(payload);
        var payloadQualityBucket = TryGetPayloadString(payload, "QualityBucket");
        IReadOnlyList<string> genres = payload is EngineQueueItemBase queuePayload
            ? queuePayload.Genres
            : Array.Empty<string>();
        return new PayloadIdentity(
            TryGetPayloadIsrc(payload),
            TryGetPayloadString(payload, "DeezerId"),
            TryGetPayloadString(payload, "DeezerAlbumId") ?? TryGetPayloadString(payload, "AlbumId"),
            deezerArtistId,
            TryGetPayloadString(payload, "SpotifyId"),
            TryGetPayloadString(payload, "SpotifyAlbumId"),
            spotifyArtistId,
            TryGetPayloadString(payload, "AppleId"),
            TryGetPayloadString(payload, "AppleAlbumId"),
            appleArtistId,
            TryGetPayloadString(payload, "QobuzId") ?? TryGetPayloadString(payload, "QobuzTrackId"),
            TryGetPayloadString(payload, "TidalId") ?? TryGetPayloadString(payload, "TidalTrackId"),
            TryGetPayloadString(payload, "AmazonId") ?? TryGetPayloadString(payload, "AmazonTrackId"),
            engine,
            contentType,
            payload.GetType().GetProperty("DurationSeconds")!.GetValue(payload) is int duration && duration > 0 ? duration * 1000 : (int?)null,
            (string)payload.GetType().GetProperty("Title")!.GetValue(payload)!,
            trackArtist,
            NormalizePrimaryArtistForDedupe(trackArtist),
            TryGetPayloadString(payload, "Album"),
            genres,
            payload is EngineQueueItemBase basePayload ? basePayload.Explicit : null,
            TryGetPayloadString(payload, "ReleaseDate"),
            payloadQuality,
            payloadQualityBucket,
            ResolveRequestedAudioVariant(contentType, payloadQuality, payloadQualityBucket),
            payload.GetType().GetProperty("DestinationFolderId")?.GetValue(payload) as long?);
    }

    private static string? ResolvePayloadArtistId(string engine, string? genericArtistId, string? explicitArtistId, string platform)
    {
        if (!string.IsNullOrWhiteSpace(explicitArtistId))
        {
            return explicitArtistId;
        }

        return string.Equals(engine, platform, StringComparison.OrdinalIgnoreCase)
            ? genericArtistId
            : explicitArtistId;
    }

    private static string? ResolveRequestedAudioVariant(
        string? contentType,
        string? quality,
        string? qualityBucket)
    {
        var normalizedContentType = NormalizeContentType(contentType);
        if (string.Equals(normalizedContentType, DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedContentType, DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(normalizedContentType, DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)
            || IsAtmosQuality(quality)
            || IsAtmosQuality(qualityBucket))
        {
            return AtmosQuality;
        }

        return StereoType;
    }

    private sealed record AppleVideoMetadata(
        string Title,
        string Artist,
        string AlbumName,
        string Isrc,
        string ReleaseDate,
        string Cover,
        int DurationSeconds,
        bool HasAtmos);

}
