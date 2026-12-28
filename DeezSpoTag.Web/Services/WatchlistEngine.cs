using System.Text.Json;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Matching;
using HtmlAgilityPack;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using ApiPlaylist = DeezSpoTag.Core.Models.Deezer.ApiPlaylist;
using ApiTrack = DeezSpoTag.Core.Models.Deezer.ApiTrack;
using GwTrack = DeezSpoTag.Core.Models.Deezer.GwTrack;

namespace DeezSpoTag.Web.Services;

public sealed class ArtistWatchQueueOptions
{
    /// <summary>
    /// Position stride separating one release from the next inside an artist container's
    /// ledger ordering: releaseIndex * ReleasePositionStride + track position, so newer
    /// releases (processed first by discovery) sort before older ones.
    /// </summary>
    public const int ReleasePositionStride = 10000;

    public required string CollectionName { get; init; }
    public required string CollectionType { get; init; }
    public long? DestinationFolderId { get; init; }
    public string? PreferredEngine { get; init; }
    public DownloadEngineOrderSettings? DownloadEngineOrder { get; init; }
    public IReadOnlyList<PlaylistTrackRoutingRule>? RoutingRules { get; init; }
    public string? DownloadVariantMode { get; init; }
    public long? AtmosDestinationFolderId { get; init; }
    public IReadOnlyList<PlaylistTrackBlockRule>? BlockRules { get; init; }
}

public sealed record ArtistWatchQueueOutcome(
    int Requested,
    int Queued,
    int AlreadyHandled,
    int Unavailable,
    int Deferred,
    int Failed)
{
    public int Settled => Queued + AlreadyHandled + Unavailable;
    public bool IsSettled => Settled >= Requested && Deferred == 0 && Failed == 0;
}

public sealed record PlaylistTrackCandidate(
    string TrackSourceId,
    string? Isrc,
    string Title,
    string Artist,
    string Album,
    int? ReleaseYear,
    int? DurationMs,
    bool? Explicit,
    IReadOnlyList<string> Genres,
    string? CoverUrl = null,
    string? DeezerId = null,
    string? MappingStatus = null,
    string? MappingError = null,
    string? SourceUrl = null,
    int? SourcePosition = null,
    string? ReleaseIdentity = null);

// Diagnostic-only state: never used to decide reconciliation or scheduling.
internal sealed class WatchlistPerformanceMeasurement : IDisposable
{
    private static readonly AsyncLocal<WatchlistPerformanceMeasurement?> Ambient = new();
    private readonly WatchlistPerformanceMeasurement? _previous;
    private readonly ILogger _logger;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly ConcurrentDictionary<string, long> _values = new(StringComparer.Ordinal);
    private readonly string _source;
    private readonly string _sourceId;
    private readonly IDisposable? _logScope;
    private readonly string? _runId;
    private string _outcome = "incomplete";
    private string? _failureCategory;
    private int _disposed;
    public string OperationId { get; } = Guid.NewGuid().ToString("N");
    public static WatchlistPerformanceMeasurement? Current => Ambient.Value;

    private WatchlistPerformanceMeasurement(ILogger logger, string source, string sourceId)
    {
        _logger = logger;
        _source = LogSanitizer.OneLine(source, maxLength: 40);
        _sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)))[..16];
        _previous = Ambient.Value;
        _runId = source == "run" ? OperationId : _previous?._runId;
        foreach (var counter in new[] { "snapshot_pages_attempted", "snapshot_pages_succeeded", "ambiguous_track_count", "shazam_recognition_count", "shazam_cache_lookup_count", "shazam_cache_write_count", "quarantine_attempt_count", "quarantine_move_count" })
            _values[counter] = 0;
        Ambient.Value = this;
        try { _logScope = logger.BeginScope(new Dictionary<string, object?> { ["OperationId"] = OperationId, ["RunId"] = _runId }); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
    }

    public static WatchlistPerformanceMeasurement Start(ILogger logger, string source, string sourceId)
        => new(logger, source, sourceId);
    public IDisposable Measure(string stage) => new Stage(this, stage + "_ms");
    private readonly List<(string Label, string Detail)> _summaryItems = [];
    public IReadOnlyDictionary<string, long> Values => _values;
    public IReadOnlyList<(string Label, string Detail)> SummaryItems => _summaryItems;

    public void RecordSummaryItem(string label, string detail)
    {
        var safeLabel = DeezSpoTag.Core.Security.LogSanitizer.OneLine(label, 120);
        var safeDetail = DeezSpoTag.Core.Security.LogSanitizer.OneLine(detail, 200);
        if (safeLabel.Length == 0) return;
        lock (_summaryItems) _summaryItems.Add((safeLabel, safeDetail));
    }

    public void Increment(string counter, long amount = 1)
    {
        _values.AddOrUpdate(counter, amount, (_, value) => value + amount);
        // Nested playlist/artist scopes share their run's accounting with the run measurement.
        if (_previous is not null && _runId is not null && _previous._runId == _runId)
            _previous.Increment(counter, amount);
    }
    public void RecordFirst(string milestone)
    {
        _values.TryAdd(milestone + "_ms", _elapsed.ElapsedMilliseconds);
        // Nested playlist scopes share their run's monotonic origin for end-to-end milestones.
        if (_previous is not null && _runId is not null && _previous._runId == _runId)
            _previous.RecordFirst(milestone);
    }
    public static Task<T> TimeAsync<T>(string stage, Func<Task<T>> action)
    {
        var current = Current;
        CountDatabaseCall(current, stage);
        return current is null ? action() : Timed();
        async Task<T> Timed()
        {
            using var timing = current.Measure(stage);
            return await action();
        }
    }
    public static Task TimeAsync(string stage, Func<Task> action)
    {
        var current = Current;
        CountDatabaseCall(current, stage);
        return current is null ? action() : Timed();
        async Task Timed()
        {
            using var timing = current.Measure(stage);
            await action();
        }
    }
    private static void CountDatabaseCall(WatchlistPerformanceMeasurement? current, string stage)
    {
        if (stage is "ledger_read" or "cache_lookup" or "batch_identity_lookup") current?.Increment("instrumented_db_read_calls");
        if (stage == "ledger_mutation") current?.Increment("instrumented_db_write_calls");
    }
    public void SetOutcome(string outcome) => _outcome = outcome;
    public void SetFailure(Exception error) => _failureCategory = error switch
    {
        OperationCanceledException => "cancelled",
        HttpRequestException => "provider_io",
        JsonException => "invalid_provider_data",
        _ => "operation_failed"
    };
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _elapsed.Stop();
        Ambient.Value = _previous;
        try
        {
            var fields = _values.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
            fields["OperationId"] = OperationId;
            if (_runId is not null) fields["RunId"] = _runId;
            fields["source"] = _source;
            fields["source_key"] = _sourceId;
            fields["outcome"] = _outcome;
            if (_failureCategory is not null) fields["failure_category"] = _failureCategory;
            fields["total_elapsed_ms"] = _elapsed.ElapsedMilliseconds;
            fields["{OriginalFormat}"] = "Watchlist performance summary";
            _logger.Log(LogLevel.Information, new EventId(0), fields, null,
                static (state, _) => "Watchlist performance summary " + JsonSerializer.Serialize(state));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
        finally
        {
            try { _logScope?.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
        }
    }
    private sealed class Stage(WatchlistPerformanceMeasurement owner, string name) : IDisposable
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer.Stop();
            owner.Increment(name, _timer.ElapsedMilliseconds);
        }
    }
}

public sealed record PlaylistReconciliationResult(
    bool Success,
    string Message,
    int SourceTracks,
    int MissingTracks,
    int IgnoredTracks,
    int LocalTracks,
    int QueuedTracks,
    int CompletedTracks,
    int FailedTracks,
    PlaylistSyncResult? SyncResult,
    bool Deferred = false,
    int AttemptedTracks = 0,
    int SystemicFailures = 0,
    string? FailureFingerprint = null,
    string? FailureMessage = null,
    string? QueueStopReason = null,
    int RemainingQueueableTracks = 0,
    bool SnapshotExpanded = false,
    bool FailureIsIncidentOrigin = true,
    bool SnapshotComplete = false,
    // Missing tracks currently selected for admission in the ledger when this check
    // settled. Unlike MissingTracks (only this pass's delta), this stays positive while
    // the tracks await download, matching the queued counts shown on playlist cards.
    int SelectedForAdmissionTracks = 0);

[SuppressMessage("Major Code Smell", "S1192", Justification = "Watch state/status literals are shared with persisted runtime values and external diagnostics.")]
internal sealed class WatchlistEngine : IWatchlistTrackCandidateSource
{
    private const string NoTargetServerSelectedMessage = "No target server selected.";
    private const string PlaylistSyncDisabledDownloadMonitoringMessage =
        "Playlist sync disabled; continuing with download monitoring.";

    private sealed record QueueWatchRuleSet(
        IReadOnlyList<PlaylistTrackRoutingRule>? RoutingRules,
        IReadOnlyList<PlaylistTrackBlockRule>? BlockRules);

    private readonly record struct AtmosQueueRequest(string SourceLabel, string TrackId, bool AfterPrimarySkip);
    private readonly record struct QueueWatchResult(
        int QueuedCount,
        int CompletedCount,
        int FailedCount,
        bool Deferred,
        int AttemptedCount,
        string? FirstFailureMessage,
        WatchQueueStopReason StopReason,
        int RemainingQueueableCount,
        int UnavailableCount);

    private readonly record struct QueueWatchTrackResult(int QueuedCount, bool Completed, bool Failed, bool Unavailable);
    private readonly record struct PlaylistTrackSelection(
        List<WatchIntentTrack> MissingTracks,
        int IgnoredCount,
        int LocalCount,
        int ClaimedCount,
        int BlockedCount,
        int RecoveredClaimCount,
        int UnavailableCount);
    private readonly record struct QueuedWatchIntentContext(
        DownloadIntentService IntentService,
        QueueWatchOptions Options,
        string NormalizedDownloadVariantMode);

    private const string SpotifySource = "spotify";
    private const string DeezerSource = "deezer";
    private const string SmartTracklistSource = "smarttracklist";

    /// <summary>
    /// The self-hosted servers the Library Playlists tab lists. Named here because the sync engine
    /// keys its source adapters by source name, and without these a playlist on one of them could
    /// not be read for a sync at all.
    /// </summary>
    private const string LibraryServerPlexSource = MediaServerTargetServices.Plex;
    private const string LibraryServerJellyfinSource = MediaServerTargetServices.Jellyfin;
    private const string LibraryServerNavidromeSource = MediaServerTargetServices.Navidrome;
    private const string AppleSource = "apple";
    private const string BoomplaySource = "boomplay";
    private const string AudiomackSource = AudiomackApiClient.SourceName;
    private const string RecommendationsSource = "recommendations";
    private const string QobuzSource = "qobuz";
    private const string YouTubeMusicSource = "ytmusic";
    private const string TidalSource = "tidal";
    private const string PlaylistWatchType = "playlist";
    private const string QueuedStatus = "queued";
    private const string IncompleteStatus = "incomplete";
    private const string CompletedStatus = "completed";
    private const string FailedStatus = "failed";
    private const string UnavailableStatus = "unavailable";
    private const int UnavailableRecheckDays = 7;
    private const string PlaylistWatchOrigin = "playlist";
    private const string AlbumField = "album";
    private const string ArtistField = "artist";
    private const string JsonTitleProperty = "title";
    private const string JsonItemsProperty = "items";
    private const string JsonAlbumProperty = "album";
    private const string JsonArtistProperty = "artist";
    private const string SpotifyLabel = "Spotify";
    private const string DeezerLabel = "Deezer";
    private const string SpotifyHomeTrendingSourceId = "home-trending-songs";

    /// <summary>
    /// The home-trending sentinel is shared by every provider tab on the Tracklist page
    /// (Spotify, Apple, YouTube Music, Audiomack). Each provider's watchlist adapter resolves
    /// it against its own trending feed, and the (source, source_id) watchlist key keeps the
    /// four feeds monitored independently.
    /// </summary>
    private const string HomeTrendingSourceId = SpotifyHomeTrendingSourceId;
    private const string SpotifyTrendingSongsSectionUri = "spotify:section:0JQ5DB5E8N831KzFzsBBQ2";
    private const int AudiomackHomeTrendingLimit = 20;
    private const int SpotifyVirtualPlaylistCandidateLimit = 1000;
    private const int MaximumProviderPlaylistPages = 10000;
    private static readonly string[] JsonStringObjectPropertyNames = ["standard", "short", "text"];
    private readonly LibraryRepository _libraryRepository;
    private readonly SpotifyMetadataService _spotifyMetadataService;
    private readonly SpotifyPathfinderMetadataClient _spotifyPathfinderMetadataClient;
    private readonly SpotifyArtistService _spotifyArtistService;
    private readonly DeezerClient _deezerClient;
    private readonly DeezerGatewayService _deezerGatewayService;
    private readonly AppleMusicCatalogService _appleCatalogService;
    private readonly BoomplayMetadataService _boomplayMetadataService;
    private readonly DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient? _youtubeMusicClient;
    private readonly BoomplayWatchlistMappingService _boomplayWatchlistMappingService;
    private readonly AudiomackApiClient? _audiomackClient;
    private readonly ITrackIdentityResolver? _audiomackIdentityResolver;
    private readonly PlatformAuthService? _platformAuthService;
    private readonly LibraryRecommendationService _libraryRecommendationService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITidalAccessTokenProvider _tidalAccessTokenProvider;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IServiceProvider _serviceProvider;
    private readonly PlaylistVisualService _playlistVisualService;
    private readonly WatchlistQueueAdmissionService _queueAdmission;
    private readonly WatchlistStateService _watchlistState;
    private readonly WatchlistHistoryService _watchlistHistory;
    private readonly AsyncLocal<PlaylistWatchCheckRunDto?> _activePlaylistCheckRun = new();
    private readonly ILocalTrackAmbiguityResolver _localIdentityResolver;
    private readonly IReadOnlyDictionary<string, IPlaylistSourceAdapter> _sourceAdapters;
    private readonly ILogger<WatchlistEngine> _logger;

    private sealed class QueueWatchOptionsInput
    {
        public required string SourceLabel { get; init; }
        public string? WatchlistSource { get; init; }
        public string? WatchlistPlaylistId { get; init; }
        public string? PreferredEngine { get; init; }
        public DownloadEngineOrderSettings? DownloadEngineOrder { get; init; }
        public string? DownloadVariantMode { get; init; }
        public long? AtmosDestinationFolderId { get; init; }
        public QueueWatchRuleSet? RuleSet { get; init; }
        public string? WatchlistOrigin { get; init; }
        public string? CandidateIdentityRevision { get; init; }
        public string? ProviderReadinessRevision { get; init; }
        public string? AdmissionReleaseKey { get; init; }
        public string? AdmissionRecordingKey { get; init; }
    }

    public sealed class PlaylistWatchPlatformServices
    {
        public required SpotifyMetadataService SpotifyMetadataService { get; init; }
        public required SpotifyPathfinderMetadataClient SpotifyPathfinderMetadataClient { get; init; }
        public required SpotifyArtistService SpotifyArtistService { get; init; }
        public required DeezerClient DeezerClient { get; init; }
        public required DeezerGatewayService DeezerGatewayService { get; init; }
        public required AppleMusicCatalogService AppleCatalogService { get; init; }
        public required BoomplayMetadataService BoomplayMetadataService { get; init; }
        internal required BoomplayWatchlistMappingService BoomplayWatchlistMappingService { get; init; }
        internal AudiomackApiClient? AudiomackClient { get; init; }
        internal ITrackIdentityResolver? AudiomackIdentityResolver { get; init; }
        internal PlatformAuthService? PlatformAuthService { get; init; }
        public required LibraryRecommendationService LibraryRecommendationService { get; init; }
        public required IHttpClientFactory HttpClientFactory { get; init; }
        public DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient? YouTubeMusicClient { get; init; }
        public required ITidalAccessTokenProvider TidalAccessTokenProvider { get; init; }
    }

    public sealed class PlaylistWatchRuntimeServices
    {
        public required PlaylistVisualService PlaylistVisualService { get; init; }
        public required WatchlistQueueAdmissionService? WatchlistQueueAdmissionService { get; init; }
        public required ActivitiesRealtimeService ActivitiesRealtimeService { get; init; }
        public WatchlistStateService? WatchlistStateService { get; init; }
        public WatchlistHistoryService? WatchlistHistoryService { get; init; }
    }

    public WatchlistEngine(
        LibraryRepository libraryRepository,
        PlaylistWatchPlatformServices platformServices,
        PlaylistWatchRuntimeServices runtimeServices,
        DeezSpoTagSettingsService settingsService,
        IServiceProvider serviceProvider,
        ILocalTrackAmbiguityResolver localIdentityResolver,
        ILogger<WatchlistEngine> logger,
        DeezSpoTag.Services.Download.Shared.Models.INotificationSink? notifications = null)
    {
        _notifications = notifications ?? DeezSpoTag.Services.Download.Shared.Models.NullNotificationSink.Instance;
        _libraryRepository = libraryRepository;
        _spotifyMetadataService = platformServices.SpotifyMetadataService;
        _spotifyPathfinderMetadataClient = platformServices.SpotifyPathfinderMetadataClient;
        _spotifyArtistService = platformServices.SpotifyArtistService;
        _deezerClient = platformServices.DeezerClient;
        _deezerGatewayService = platformServices.DeezerGatewayService;
        _appleCatalogService = platformServices.AppleCatalogService;
        _boomplayMetadataService = platformServices.BoomplayMetadataService;
        _youtubeMusicClient = platformServices.YouTubeMusicClient;
        _boomplayWatchlistMappingService = platformServices.BoomplayWatchlistMappingService;
        _audiomackClient = platformServices.AudiomackClient;
        _audiomackIdentityResolver = platformServices.AudiomackIdentityResolver;
        _platformAuthService = platformServices.PlatformAuthService;
        _libraryRecommendationService = platformServices.LibraryRecommendationService;
        _httpClientFactory = platformServices.HttpClientFactory;
        _tidalAccessTokenProvider = platformServices.TidalAccessTokenProvider;
        _settingsService = settingsService;
        _serviceProvider = serviceProvider;
        _playlistVisualService = runtimeServices.PlaylistVisualService;
        _queueAdmission = runtimeServices.WatchlistQueueAdmissionService ?? new WatchlistQueueAdmissionService();
        _watchlistState = runtimeServices.WatchlistStateService ?? new WatchlistStateService(libraryRepository);
        _watchlistHistory = runtimeServices.WatchlistHistoryService
            ?? new WatchlistHistoryService(libraryRepository, runtimeServices.ActivitiesRealtimeService);
        _localIdentityResolver = localIdentityResolver;
        _sourceAdapters = CreateSourceAdapters();
        _logger = logger;
    }

    private sealed record LivePlaylistSnapshot(
        IReadOnlyList<PlaylistTrackCandidate> Candidates,
        string? SnapshotId,
        string? Name,
        string? Description,
        string? ImageUrl,
        int? TrackCount,
        bool IsComplete,
        bool IsAuthoritativeEmpty,
        bool CanClearImageUrl,
        string? OwnerName,
        string? FailureCode,
        string? FailureIncidentId,
        bool FailureIsIncidentOrigin,
        /// <summary>
        /// How many source items the provider returned before this engine deduplicated them. Used
        /// by the completeness check so a duplicated playlist entry is not mistaken for a short read.
        /// </summary>
        int? SourceItemsObserved = null,
        int? FailureHttpStatusCode = null, DateTimeOffset? RetryAfterUtc = null)
    {
        /// <summary>
        /// True when the snapshot stopped early because it reached the configured track ceiling
        /// rather than because the provider failed or misbehaved. This is an intentional, bounded
        /// result: the provider reported more tracks than were collected, so the snapshot describes
        /// only the first N. It must never be treated as a source failure, and it must never
        /// authorise removing anything outside the collected window.
        /// </summary>
        public bool SnapshotTruncated =>
            !IsComplete
            && FailureCode is null
            && TrackCount is { } reported
            && Candidates.Count < reported;
    }

    private sealed record LivePlaylistSnapshotMetadata(
        string? SnapshotId = null,
        string? Name = null,
        string? Description = null,
        string? ImageUrl = null,
        int? TrackCount = null,
        bool IsComplete = true,
        bool IsAuthoritativeEmpty = false,
        bool CanClearImageUrl = false,
        string? OwnerName = null,
        string? FailureCode = null,
        string? FailureIncidentId = null,
        bool FailureIsIncidentOrigin = true,
        /// <summary>
        /// How many source items the provider actually returned, before this engine deduplicated
        /// them. This is the value the completeness check must compare against the provider's
        /// declared total: comparing the declared total against the deduplicated candidate count
        /// would treat a playlist that merely lists the same track twice as a corrupt snapshot and
        /// retry it forever.
        /// </summary>
        int? SourceItemsObserved = null,
        int? FailureHttpStatusCode = null, DateTimeOffset? RetryAfterUtc = null);

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Playlist reconciliation intentionally preserves a linear execution flow for state persistence and queue/sync ordering.")]
    internal Task InvalidatePreparedPlaylistRequestAsync(string source, string sourceId, CancellationToken cancellationToken)
        => _libraryRepository.InvalidatePreparedPlaylistRequestAsync(source, sourceId, cancellationToken);

    internal async Task<PreparedPlaylistSnapshot> PreparePlaylistSnapshotAsync(
        PlaylistWatchlistDto playlist, PlaylistHeadSnapshot? prefetchedHead, CancellationToken cancellationToken,
        bool forceMediaServerSync = false)
    {
        var source = NormalizeWatchSource(playlist.Source);
        var sourceId = playlist.SourceId.Trim();
        var maxCandidates = ResolveSnapshotTrackLimit();
        var providerRevision = await BuildProviderReadinessRevisionAsync(source);
        var head = prefetchedHead is not null
            && string.Equals(prefetchedHead.Source, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(prefetchedHead.SourceId, sourceId, StringComparison.Ordinal)
            ? ToLiveHeadSnapshot(prefetchedHead)
            : await FetchLivePlaylistHeadAsync(source, sourceId, cancellationToken);
        if (head.FailureHttpStatusCode == 429) return Prepared(head, wasExpanded: false);
        LivePlaylistSnapshot? fullSnapshotForArtwork = null;
        if (_playlistVisualService != null && IsStreamingPlaylistArtworkSource(source)
            && string.IsNullOrWhiteSpace(head.ImageUrl))
        {
            fullSnapshotForArtwork = await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(source, sourceId, maxCandidates, cancellationToken));
            head = head with
            {
                Name = string.IsNullOrWhiteSpace(head.Name) ? fullSnapshotForArtwork.Name : head.Name,
                Description = string.IsNullOrWhiteSpace(head.Description) ? fullSnapshotForArtwork.Description : head.Description,
                ImageUrl = fullSnapshotForArtwork.ImageUrl,
                TrackCount = head.TrackCount ?? fullSnapshotForArtwork.TrackCount,
                OwnerName = string.IsNullOrWhiteSpace(head.OwnerName) ? fullSnapshotForArtwork.OwnerName : head.OwnerName
            };
        }
        // A Watchlist run verifies the playlist itself. A matching head marker is
        // useful metadata, but it is not evidence that the stored candidates still
        // match the source, so it never substitutes for fetching current tracks.
        LivePlaylistSnapshot snapshot = fullSnapshotForArtwork?.IsComplete == true
            ? fullSnapshotForArtwork
            : await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(source, sourceId, maxCandidates, cancellationToken));
        // Some track-page APIs omit playlist metadata. Carry the independently fetched head
        // through the handoff without changing completeness or authoritative-empty evidence.
        snapshot = snapshot with
        {
            SnapshotId = snapshot.SnapshotId ?? head.SnapshotId,
            Name = snapshot.Name ?? head.Name,
            Description = snapshot.Description ?? head.Description,
            ImageUrl = snapshot.ImageUrl ?? head.ImageUrl,
            OwnerName = snapshot.OwnerName ?? head.OwnerName,
            CanClearImageUrl = snapshot.CanClearImageUrl || head.CanClearImageUrl
        };
        WatchlistPerformanceMeasurement.Current?.Increment("candidate_cache_misses");
        return Prepared(snapshot, wasExpanded: true);

        PreparedPlaylistSnapshot Prepared(LivePlaylistSnapshot snapshot, bool wasExpanded) => new(source, sourceId, snapshot.Candidates, snapshot.SnapshotId,
            snapshot.Name, snapshot.Description, snapshot.ImageUrl, snapshot.TrackCount, snapshot.IsComplete,
            snapshot.IsAuthoritativeEmpty, snapshot.CanClearImageUrl, snapshot.OwnerName, snapshot.FailureCode,
            snapshot.FailureIncidentId, snapshot.FailureIsIncidentOrigin, snapshot.SourceItemsObserved,
            PlaylistCandidateContract.BuildIdentityRevision(source, snapshot.Candidates), providerRevision,
            DateTimeOffset.UtcNow, WasExpanded: wasExpanded, SnapshotTrackLimit: maxCandidates,
            FailureHttpStatusCode: snapshot.FailureHttpStatusCode, RetryAfterUtc: snapshot.RetryAfterUtc);
    }

    public async Task<PlaylistReconciliationResult> ReconcilePlaylistAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken,
        bool forceMediaServerSync = false,
        PlaylistHeadSnapshot? prefetchedHead = null,
        PreparedPlaylistSnapshot? preparedSnapshot = null)
    {
        using var measurement = WatchlistPerformanceMeasurement.Start(_logger, playlist?.Source ?? "unknown", playlist?.SourceId ?? "");
        PlaylistWatchCheckRunDto? checkRun = null;
        var previousCheckRun = _activePlaylistCheckRun.Value;
        try
        {
            if (playlist is not null
                && !string.IsNullOrWhiteSpace(playlist.Source)
                && !string.IsNullOrWhiteSpace(playlist.SourceId))
            {
                checkRun = await _watchlistHistory.StartPlaylistCheckAsync(
                    NormalizeWatchSource(playlist.Source),
                    playlist.SourceId.Trim(),
                    playlist.Name,
                    snapshotId: playlist.SnapshotId,
                    cancellationToken: cancellationToken);
                _activePlaylistCheckRun.Value = checkRun;
            }

            var result = await ReconcilePlaylistCoreAsync(playlist!, cancellationToken, forceMediaServerSync, prefetchedHead, preparedSnapshot);
            if (checkRun is not null)
            {
                var selectedForAdmission = await CompletePlaylistWatchCheckRunAsync(checkRun, result, cancellationToken);
                result = result with { SelectedForAdmissionTracks = selectedForAdmission };
            }

            measurement.Increment("source_track_count", result.SourceTracks);
            measurement.Increment("queued_tracks", result.QueuedTracks);
            measurement.Increment("attempted_tracks", result.AttemptedTracks);
            measurement.Increment("queue_deferred_tracks", result.RemainingQueueableTracks);
            measurement.Increment("deferred_playlist_count", result.Deferred ? 1 : 0);
            measurement.Increment("missing_tracks", result.MissingTracks);
            measurement.Increment("snapshot_expanded", result.SnapshotExpanded ? 1 : 0);
            measurement.SetOutcome(!result.Success ? "failed" : result.Deferred ? "deferred"
                : string.Equals(result.QueueStopReason, WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase) ? "incomplete" : "completed");
            return result;
        }
        catch (OperationCanceledException ex)
        {
            measurement.SetOutcome("cancelled");
            measurement.SetFailure(ex);
            if (checkRun is not null)
            {
                await _watchlistHistory.CompletePlaylistCheckAsync(
                    checkRun.Id,
                    new PlaylistWatchCheckRunCompletion(
                        "failed",
                        TruncateHistoryText(ex.Message, 1000),
                        playlist?.TrackCount ?? 0, 0, 0, 0, 0, 0, 0, 1, 0),
                    CancellationToken.None);
            }
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            measurement.SetOutcome("failed");
            measurement.SetFailure(ex);
            if (checkRun is not null)
            {
                await _watchlistHistory.CompletePlaylistCheckAsync(
                    checkRun.Id,
                    new PlaylistWatchCheckRunCompletion(
                        "failed",
                        TruncateHistoryText(ex.Message, 1000),
                        playlist?.TrackCount ?? 0, 0, 0, 0, 0, 0, 0, 1, 0),
                    CancellationToken.None);
            }
            throw;
        }
        finally
        {
            _activePlaylistCheckRun.Value = previousCheckRun;
        }
    }

    private async Task<int> CompletePlaylistWatchCheckRunAsync(
        PlaylistWatchCheckRunDto checkRun,
        PlaylistReconciliationResult result,
        CancellationToken cancellationToken)
    {
        var status = !result.Success
            ? "failed"
            : result.Deferred
                ? "deferred"
                : string.Equals(result.QueueStopReason, WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase)
                    || !result.SnapshotComplete && result.AttemptedTracks == 0 && result.SourceTracks > 0 && string.Equals(result.QueueStopReason, WatchQueueStopReason.Completed.ToString(), StringComparison.OrdinalIgnoreCase)
                ? "completed"
                : string.Equals(result.QueueStopReason, WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase)
                    ? "incomplete"
                    : "completed";
        // The core returns Incomplete for outstanding work even though Success is true. Prefer that
        // explicit result over generic snapshot flags.
        if (result.Success
            && string.Equals(result.QueueStopReason, WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            status = "incomplete";
        }
        else if (result.Success && !result.Deferred)
        {
            status = "completed";
        }

        var alreadyLocalCount = 0;
        var selectedForAdmissionCount = 0;
        var blockedCount = 0;
        var unavailableCount = 0;
        var unmappedCount = 0;
        var failedCount = 0;
        var deferredCount = 0;
        var observedTrackCount = 0;
        string? snapshotId = null;
        string? candidateRevision = null;
        var events = new List<PlaylistWatchCheckTrackEventInsert>();

        try
        {
            var cache = await _libraryRepository.GetPlaylistTrackCandidateCacheAsync(
                checkRun.Source, checkRun.SourceId, cancellationToken);
            var candidates = cache is null
                ? []
                : TryDeserializePlaylistTrackCandidates(cache.CandidatesJson) ?? [];
            var useCandidates = candidates.Count > 0
                && (result.Success || result.SnapshotComplete
                    || string.Equals(result.QueueStopReason, WatchQueueStopReason.Incomplete.ToString(), StringComparison.OrdinalIgnoreCase));
            if (useCandidates)
            {
                snapshotId = cache!.SnapshotId;
                candidateRevision = cache.IdentityRevision;
                observedTrackCount = candidates.Count;
                var statuses = await _libraryRepository.GetPlaylistWatchTrackStatusesAsync(
                    checkRun.Source, checkRun.SourceId, cancellationToken);
                var missingRows = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(
                    checkRun.Source, checkRun.SourceId, cancellationToken);
                var ignoredTrackIds = await _libraryRepository.GetPlaylistWatchIgnoredTrackIdsAsync(
                    checkRun.Source, checkRun.SourceId, cancellationToken);
                var statusByTrackId = statuses
                    .Where(static status => !string.IsNullOrWhiteSpace(status.TrackSourceId))
                    .GroupBy(static status => status.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
                var missingByTrackId = missingRows
                    .Where(static row => !string.IsNullOrWhiteSpace(row.TrackSourceId))
                    .GroupBy(static row => row.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
                var ignoredSet = new HashSet<string>(ignoredTrackIds, StringComparer.OrdinalIgnoreCase);

                foreach (var candidate in candidates)
                {
                    statusByTrackId.TryGetValue(candidate.TrackSourceId, out var trackStatus);
                    missingByTrackId.TryGetValue(candidate.TrackSourceId, out var missing);
                    string? category = null;
                    string? reason = null;
                    if (ignoredSet.Contains(candidate.TrackSourceId)
                        || string.Equals(trackStatus?.Status, "blocked", StringComparison.OrdinalIgnoreCase))
                    {
                        blockedCount++;
                        category = "blocked";
                        reason = trackStatus?.UnavailableReason ?? trackStatus?.IdentityReason ?? "Ignored by playlist rules.";
                    }
                    else if (trackStatus is not null
                             && trackStatus.LocalTrackId is > 0
                             && string.Equals(trackStatus.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase))
                    {
                        alreadyLocalCount++;
                    }
                    else if (string.Equals(missing?.Status, "unmapped", StringComparison.OrdinalIgnoreCase))
                    {
                        unmappedCount++;
                        category = "unmapped";
                        reason = missing!.LastError;
                    }
                    else if (string.Equals(missing?.Status, FailedStatus, StringComparison.OrdinalIgnoreCase))
                    {
                        failedCount++;
                        category = "failed";
                        reason = missing!.LastError;
                    }
                    else if (string.Equals(trackStatus?.Status, UnavailableStatus, StringComparison.OrdinalIgnoreCase))
                    {
                        unavailableCount++;
                        category = "unavailable";
                        reason = trackStatus!.UnavailableReason ?? missing?.LastError;
                    }
                    else if (string.Equals(trackStatus?.IdentityStatus, "review", StringComparison.OrdinalIgnoreCase))
                    {
                        deferredCount++;
                        category = "deferred";
                        reason = trackStatus!.IdentityReason ?? "Identity needs review.";
                    }
                    else if (missing is not null)
                    {
                        selectedForAdmissionCount++;
                        // Record the bucket as a per-track event so a later queue outcome
                        // for this track supersedes it instead of counting the track as
                        // both selected for admission and queued/linked.
                        category = "selected_for_admission";
                        reason = null;
                    }

                    if (!string.IsNullOrWhiteSpace(category))
                    {
                        events.Add(new PlaylistWatchCheckTrackEventInsert(
                            candidate.TrackSourceId,
                            candidate.Title,
                            candidate.Artist,
                            category,
                            TruncateHistoryText(reason, 500),
                            candidate.SourcePosition));
                    }
                }
            }
            else if (result.Success)
            {
                alreadyLocalCount = result.LocalTracks;
                selectedForAdmissionCount = result.MissingTracks;
                blockedCount = result.IgnoredTracks;
                observedTrackCount = result.SourceTracks;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Watchlist check-run derivation failed for {Source}:{SourceId}.", checkRun.Source, checkRun.SourceId);
        }

        if (events.Count > 0)
        {
            await _watchlistHistory.RecordPlaylistCheckTrackEventsAsync(checkRun.Id, events, cancellationToken);
        }

        await _watchlistHistory.CompletePlaylistCheckAsync(
            checkRun.Id,
            new PlaylistWatchCheckRunCompletion(
                status,
                TruncateHistoryText(result.Message, 1000),
                result.SourceTracks,
                observedTrackCount,
                alreadyLocalCount,
                selectedForAdmissionCount,
                blockedCount,
                unavailableCount,
                unmappedCount,
                failedCount,
                deferredCount,
                snapshotId,
                candidateRevision),
            cancellationToken);
        return selectedForAdmissionCount;
    }

    private static string? TruncateHistoryText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maximumLength ? trimmed : trimmed[..maximumLength];
    }

    private async Task<PlaylistReconciliationResult> ReconcilePlaylistCoreAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken,
        bool forceMediaServerSync = false,
        PlaylistHeadSnapshot? prefetchedHead = null,
        PreparedPlaylistSnapshot? preparedSnapshot = null)
    {
        if (playlist == null)
        {
            return new PlaylistReconciliationResult(false, "Playlist not available.", 0, 0, 0, 0, 0, 0, 0, null);
        }

        var source = NormalizeWatchSource(playlist.Source);
        var sourceId = (playlist.SourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return new PlaylistReconciliationResult(false, "Playlist source is not available.", 0, 0, 0, 0, 0, 0, 0, null);
        }
        await UpdatePlaylistStateAsync(
            source,
            sourceId,
            playlist.TrackCount ?? 0,
            playlist.SnapshotId,
            WatchlistPlaylistState.HeadFetching,
            "Fetching source snapshot head.",
            nextAttemptUtc: null,
            consecutiveFailures: 0,
            cancellationToken);

        var preference = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchPreferenceAsync(source, sourceId, cancellationToken));
        var existingCandidateCache = await WatchlistPerformanceMeasurement.TimeAsync("cache_lookup", () => _libraryRepository.GetPlaylistTrackCandidateCacheAsync(source, sourceId, cancellationToken));
        if (existingCandidateCache is null) WatchlistPerformanceMeasurement.Current?.Increment("candidate_cache_misses");
        var providerReadinessRevision = await BuildProviderReadinessRevisionAsync(source);
        var settings = _settingsService.LoadSettings();
        var hasConfiguredPlaylistSyncTargets = HasConfiguredPlaylistSyncTargets(preference);

        preparedSnapshot ??= await PreparePlaylistSnapshotAsync(playlist, prefetchedHead, cancellationToken, forceMediaServerSync);
        if (preparedSnapshot.ContractVersion != 1
            || preparedSnapshot.SnapshotTrackLimit != ResolveSnapshotTrackLimit()
            || preparedSnapshot.Candidates is null
            || preparedSnapshot.SourceItemsObserved < preparedSnapshot.Candidates.Count
            || !string.Equals(preparedSnapshot.Source, source, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(preparedSnapshot.SourceId, sourceId, StringComparison.Ordinal)
            || !string.Equals(preparedSnapshot.ProviderReadinessRevision, providerReadinessRevision, StringComparison.Ordinal)
            || preparedSnapshot.IdentityRevision != PlaylistCandidateContract.BuildIdentityRevision(source, preparedSnapshot.Candidates))
        {
            return new PlaylistReconciliationResult(false, "Prepared snapshot is obsolete; source preparation must retry.",
                playlist.TrackCount ?? 0, 0, 0, 0, 0, 0, 1, null, FailureFingerprint: "prepared_snapshot_obsolete");
        }
        var liveSnapshot = new LivePlaylistSnapshot(preparedSnapshot.Candidates, preparedSnapshot.SnapshotId,
            preparedSnapshot.Name, preparedSnapshot.Description, preparedSnapshot.ImageUrl, preparedSnapshot.TrackCount,
            preparedSnapshot.IsComplete, preparedSnapshot.IsAuthoritativeEmpty, preparedSnapshot.CanClearImageUrl,
            preparedSnapshot.OwnerName, preparedSnapshot.FailureCode, preparedSnapshot.FailureIncidentId,
            preparedSnapshot.FailureIsIncidentOrigin, preparedSnapshot.SourceItemsObserved,
            preparedSnapshot.FailureHttpStatusCode, preparedSnapshot.RetryAfterUtc);
        var liveTrackCount = liveSnapshot.TrackCount ?? playlist.TrackCount ?? 0;
        if (!preparedSnapshot.WasExpanded)
        {
            await UpdatePlaylistStateAsync(source, sourceId, liveTrackCount, liveSnapshot.SnapshotId,
                WatchlistPlaylistState.Unchanged, "Snapshot unchanged. Reusing cached candidates.",
                nextAttemptUtc: null, consecutiveFailures: 0, cancellationToken);
        }

        var currentPlaylist = BuildCurrentPlaylistDto(playlist, source, sourceId, liveSnapshot, liveTrackCount);
        PlaylistVisualService.PlaylistArtworkInspectionResult? artworkInspection = null;
        if (_playlistVisualService != null)
        {
            artworkInspection = await _playlistVisualService.InspectSourceArtworkAsync(
                source,
                sourceId,
                currentPlaylist.Name,
                currentPlaylist.ImageUrl,
                activateChangedArtwork: preference?.ReuseSavedArtwork != true,
                authoritativeRemoval: liveSnapshot.CanClearImageUrl
                    && HasTrustedLivePlaylistMetadata(source, liveSnapshot)
                    && string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl),
                cancellationToken);

            currentPlaylist = await ApplyArtworkInspectionAsync(currentPlaylist, source, sourceId, artworkInspection, cancellationToken);

        }

        var snapshotPhaseTimer = Stopwatch.StartNew();
        var snapshotExpanded = preparedSnapshot.WasExpanded;
        IReadOnlyList<PlaylistTrackCandidate> candidates = liveSnapshot.Candidates;

        if (_playlistVisualService != null
            && IsStreamingPlaylistArtworkSource(source)
            && string.IsNullOrWhiteSpace(currentPlaylist.ImageUrl)
            && !string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl))
        {
            currentPlaylist = BuildCurrentPlaylistDto(playlist, source, sourceId, liveSnapshot, liveTrackCount);
            artworkInspection = await _playlistVisualService.InspectSourceArtworkAsync(
                source,
                sourceId,
                currentPlaylist.Name,
                currentPlaylist.ImageUrl,
                activateChangedArtwork: preference?.ReuseSavedArtwork != true,
                authoritativeRemoval: false,
                cancellationToken);
            currentPlaylist = await ApplyArtworkInspectionAsync(currentPlaylist, source, sourceId, artworkInspection, cancellationToken);
        }

        // A snapshot truncated at the configured ceiling is an intentional, bounded result rather
        // than a provider problem, so it continues into reconciliation with a reduced authoritative
        // window. A genuine provider error, or an empty snapshot that was never verified as
        // authoritative, still fails closed and preserves the previous good snapshot.
        var snapshotTruncated = liveSnapshot.SnapshotTruncated;
        if (!snapshotTruncated
            && (!liveSnapshot.IsComplete || (candidates.Count == 0 && !liveSnapshot.IsAuthoritativeEmpty)))
        {
            var playlistScopedFailure = IsPlaylistScopedSourceFailure(liveSnapshot.FailureCode);
            var sourceFailureMessage = !string.IsNullOrWhiteSpace(liveSnapshot.FailureCode)
                ? $"Playlist source failed ({liveSnapshot.FailureCode}); the previous valid snapshot was preserved and reconciliation will retry."
                : candidates.Count == 0
                    ? "Playlist source returned an unverified empty snapshot; the previous valid snapshot was preserved and reconciliation will retry."
                    : "Playlist source returned a partial snapshot; the previous valid snapshot was preserved and reconciliation will retry.";
            await UpdatePlaylistStateAsync(
                source,
                sourceId,
                playlist.TrackCount ?? liveTrackCount,
                existingCandidateCache?.SnapshotId ?? liveSnapshot.SnapshotId,
                WatchlistPlaylistState.SourceFailure,
                sourceFailureMessage,
                nextAttemptUtc: null,
                consecutiveFailures: null,
                cancellationToken);
            return new PlaylistReconciliationResult(
                false,
                sourceFailureMessage,
                liveTrackCount,
                0,
                0,
                0,
                0,
                0,
                1,
                null,
                SystemicFailures: playlistScopedFailure ? 0 : 1,
                FailureFingerprint: !string.IsNullOrWhiteSpace(liveSnapshot.FailureCode)
                    ? BuildSourceFailureFingerprint(liveSnapshot.FailureCode, liveSnapshot.FailureIncidentId)
                    : candidates.Count == 0
                        ? "source_unverified_empty"
                        : "source_partial_snapshot",
                FailureMessage: sourceFailureMessage,
                QueueStopReason: WatchQueueStopReason.SystemicFailure.ToString(),
                RemainingQueueableTracks: playlist.TrackCount ?? liveTrackCount,
                FailureIsIncidentOrigin: liveSnapshot.FailureIsIncidentOrigin);
        }

        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchlistMetadataAsync(
            source,
            sourceId,
            new PlaylistWatchlistMetadataInput(
                currentPlaylist.Name,
                currentPlaylist.ImageUrl,
                currentPlaylist.Description,
                liveTrackCount,
                liveSnapshot.CanClearImageUrl,
                currentPlaylist.OwnerName),
            cancellationToken));

        WatchlistPerformanceMeasurement.Current?.Increment("tracks_examined", candidates.Count);
        WatchlistPerformanceMeasurement.Current?.Increment("snapshot_complete", liveSnapshot.IsComplete ? 1 : 0);
        WatchlistPerformanceMeasurement.Current?.Increment("snapshot_truncated", snapshotTruncated ? 1 : 0);
        var candidatesJson = JsonSerializer.Serialize(candidates);
        var candidateIdentityRevision = PlaylistCandidateContract.BuildIdentityRevision(source, candidates);
        var candidateCacheComplete = liveSnapshot.IsComplete;
        if (artworkInspection?.Changed == true)
        {
            WatchlistPerformanceMeasurement.Current?.Increment("artwork_changes");
        }

        var sourceChanged = HasPlaylistSourceChanged(
            existingCandidateCache,
            liveSnapshot,
            candidatesJson,
            artworkInspection?.Changed == true);
        await UpdatePlaylistStateAsync(
            source,
            sourceId,
            liveTrackCount,
            liveSnapshot.SnapshotId,
            WatchlistPlaylistState.Reconciling,
            "Reconciling source snapshot.",
            nextAttemptUtc: null,
            consecutiveFailures: 0,
            cancellationToken);
        if (sourceChanged)
        {
            await AddPlaylistWatchHistoryStageAsync(
                source,
                sourceId,
                currentPlaylist.Name,
                liveTrackCount,
                WatchlistHistoryStatus.MetadataRefreshed,
                cancellationToken);
            await AddPlaylistWatchHistoryStageAsync(
                source,
                sourceId,
                currentPlaylist.Name,
                liveTrackCount,
                WatchlistHistoryStatus.SourceUpdated,
                cancellationToken);
        }
        // A truncated snapshot is expected to disagree with the provider's reported count -- that
        // disagreement is the truncation, not a data problem -- so it must not be treated as a
        // source failure. Failing here would strand any playlist larger than the snapshot ceiling in
        // a retry loop that never backs off and never trips the circuit breaker.
        // Completeness is about whether the whole playlist was READ, so it compares the provider's
        // declared total against how many source items were actually observed. Comparing against the
        // deduplicated candidate count instead would classify a playlist that simply lists the same
        // track twice as a corrupt snapshot, and that failure never trips the circuit breaker, so it
        // would retry silently forever. Providers that do not report an observed count fall back to
        // the candidate count, which is all they can offer.
        var observedSourceCount = liveSnapshot.SourceItemsObserved ?? candidates.Count;
        if (!snapshotTruncated
            && HasAuthoritativeCandidateCountDisagreement(liveTrackCount, observedSourceCount))
        {
            const string candidateCountMismatchMessage = "Playlist source track count does not match the complete candidate snapshot; reconciliation will retry.";
            await UpdatePlaylistStateAsync(
                source,
                sourceId,
                liveTrackCount,
                liveSnapshot.SnapshotId,
                WatchlistPlaylistState.SourceFailure,
                candidateCountMismatchMessage,
                nextAttemptUtc: null,
                consecutiveFailures: null,
                cancellationToken);
            return new PlaylistReconciliationResult(
                false,
                candidateCountMismatchMessage,
                liveTrackCount,
                0, 0, 0, 0, 0, 1, null,
                SystemicFailures: 1,
                FailureFingerprint: "source_candidate_count_mismatch",
                FailureMessage: candidateCountMismatchMessage,
                QueueStopReason: WatchQueueStopReason.SystemicFailure.ToString(),
                RemainingQueueableTracks: liveTrackCount,
                // A count disagreement is a data quirk on the source side, not a transport/auth
                // incident: it must retry without ever opening the source circuit breaker.
                FailureIsIncidentOrigin: false);
        }

        if (candidates.Count == 0)
        {
            if (!liveSnapshot.IsComplete)
            {
                const string sourceIncompleteMessage = "Playlist source did not return a complete snapshot; reconciliation will retry.";
                await UpdatePlaylistStateAsync(
                    source,
                    sourceId,
                    liveTrackCount,
                    liveSnapshot.SnapshotId,
                    WatchlistPlaylistState.SourceFailure,
                    sourceIncompleteMessage,
                    nextAttemptUtc: null,
                    consecutiveFailures: null,
                    cancellationToken);
                return new PlaylistReconciliationResult(
                    false,
                    sourceIncompleteMessage,
                    liveTrackCount,
                    0,
                    0,
                    0,
                    0,
                    0,
                    1,
                    null,
                    SystemicFailures: 1,
                    FailureFingerprint: "source_incomplete",
                    FailureMessage: sourceIncompleteMessage,
                    QueueStopReason: WatchQueueStopReason.SystemicFailure.ToString(),
                    RemainingQueueableTracks: liveTrackCount);
            }
            await UpdatePlaylistStateAsync(
                source,
                sourceId,
                liveTrackCount,
                liveSnapshot.SnapshotId,
                WatchlistPlaylistState.Completed,
                "No playlist tracks were available to reconcile.",
                nextAttemptUtc: null,
                consecutiveFailures: null,
                cancellationToken);
            return new PlaylistReconciliationResult(
                true,
                "No playlist tracks were available to reconcile.",
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                null,
                QueueStopReason: WatchQueueStopReason.Completed.ToString(),
                RemainingQueueableTracks: 0,
                SnapshotComplete: true);
        }

        var globalBlockRules = await GetGlobalPlaylistBlockRulesAsync(cancellationToken);
        var effectiveBlockRules = PlaylistTrackBlockRuleHelper.MergeRules(preference?.IgnoreRules, globalBlockRules);
        var playlistNotificationLabel = string.IsNullOrWhiteSpace(currentPlaylist.Name)
            ? ResolveSourceLabel(source)
            : currentPlaylist.Name.Trim();
        var queueOptions = BuildQueueWatchOptions(new QueueWatchOptionsInput
        {
            SourceLabel = playlistNotificationLabel,
            WatchlistSource = source,
            WatchlistPlaylistId = sourceId,
            PreferredEngine = preference?.PreferredEngine,
            DownloadEngineOrder = preference?.DownloadEngineOrder,
            DownloadVariantMode = preference?.DownloadVariantMode,
            AtmosDestinationFolderId = preference?.AtmosDestinationFolderId,
            RuleSet = new QueueWatchRuleSet(preference?.RoutingRules, effectiveBlockRules),
            WatchlistOrigin = PlaylistWatchOrigin,
            CandidateIdentityRevision = candidateIdentityRevision,
            ProviderReadinessRevision = providerReadinessRevision
        });
        var libraryWatermark = await WatchlistPerformanceMeasurement.TimeAsync(
            "library_watermark",
            () => _libraryRepository.GetLibraryIdentityWatermarkAsync(cancellationToken));
        var storedLibraryWatermark = PlaylistReconcileDelta.ReadLibraryWatermark(existingCandidateCache?.IdentityRevision);
        if (sourceChanged || existingCandidateCache is null)
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistTrackCandidateCacheAsync(
                source,
                sourceId,
                liveSnapshot.SnapshotId,
                candidatesJson,
                PlaylistCandidateContract.CurrentCacheSchemaVersion,
                candidateIdentityRevision,
                providerReadinessRevision,
                candidateCacheComplete,
                cancellationToken,
                sourceItemsObserved: liveSnapshot.SourceItemsObserved ?? candidates.Count));
        }
        else
        {
            await _libraryRepository.UpdatePlaylistCandidateLibraryWatermarkAsync(
                source,
                sourceId,
                candidateIdentityRevision,
                cancellationToken);
        }

        // Snapshot pipeline timing. Structured and free of credentials so the real distribution of
        // head vs full-fetch cost per provider can be measured rather than estimated.
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Playlist snapshot phase completed. Source={Source} PlaylistId={PlaylistId} TrackCount={TrackCount} FetchedTrackCount={FetchedTrackCount} SnapshotComplete={SnapshotComplete} SnapshotReused={SnapshotReused} SnapshotChanged={SnapshotChanged} Truncated={Truncated} TotalSnapshotMs={TotalSnapshotMs}",
                source,
                sourceId,
                liveTrackCount,
                candidates.Count,
                liveSnapshot.IsComplete,
                !snapshotExpanded,
                sourceChanged,
                snapshotTruncated,
                snapshotPhaseTimer.ElapsedMilliseconds);
        }

        var storedStatuses = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchTrackStatusesAsync(
            source,
            sourceId,
            cancellationToken));
        var storedByTrackId = storedStatuses
            .Where(static status => !string.IsNullOrWhiteSpace(status.TrackSourceId))
            .GroupBy(static status => status.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var sameTrackSet = PlaylistReconcileDelta.SameTrackSet(
            storedByTrackId.Keys,
            candidates.Select(static candidate => candidate.TrackSourceId));
        var libraryWatermarkMatches = PlaylistReconcileDelta.LibraryWatermarkMatches(storedLibraryWatermark, libraryWatermark);
        var libraryChangedCandidates = storedByTrackId.Count == 0
            ? candidates
            : sameTrackSet && !sourceChanged && libraryWatermarkMatches
                ? Array.Empty<PlaylistTrackCandidate>()
                : await LibraryIdentityChangesAsync(source, candidates, storedByTrackId, cancellationToken);
        WatchlistPerformanceMeasurement.Current?.Increment("library_identity_resolved", libraryWatermarkMatches && sameTrackSet && !sourceChanged ? 0 : libraryChangedCandidates.Count);
        var availabilityFingerprint = BuildUnavailableSettingsFingerprint(queueOptions);
        var recheckCandidates = candidates.Where(candidate => storedByTrackId.TryGetValue(candidate.TrackSourceId, out var status)
            && string.Equals(status.Status, UnavailableStatus, StringComparison.OrdinalIgnoreCase)
            && !IsAvailabilityRecheckWindowActive(status, availabilityFingerprint, DateTimeOffset.UtcNow)).ToList();
        var recoveryRequired = existingCandidateCache is not null && string.IsNullOrEmpty(storedLibraryWatermark);
        var sourceChanges = sourceChanged
            ? PlaylistReconcileDelta.Changed(candidates,
                existingCandidateCache is null ? [] : TryDeserializePlaylistTrackCandidates(existingCandidateCache.CandidatesJson) ?? [])
            : Array.Empty<PlaylistTrackCandidate>();
        var workCandidates = recoveryRequired || storedByTrackId.Count == 0
            ? candidates
            : PlaylistReconcileDelta.Combine(
                PlaylistReconcileDelta.Combine(PlaylistReconcileDelta.Added(candidates, storedByTrackId.Keys), sourceChanges),
                libraryChangedCandidates);
        var selectionCandidates = PlaylistReconcileDelta.Combine(workCandidates, recheckCandidates);
        var reuseStoredSelection = !recoveryRequired && selectionCandidates.Count == 0
            && PlaylistReconcileDelta.CanReuseUnchangedSelection(
                sourceChanged, liveSnapshot.IsComplete, snapshotTruncated, sameTrackSet,
                libraryChangedCandidates.Count > 0);
        WatchlistPerformanceMeasurement.Current?.Increment("tracks_reconciled", workCandidates.Count);
        WatchlistPerformanceMeasurement.Current?.Increment("unchanged_selection_reused", reuseStoredSelection ? 1 : 0);

        if (liveSnapshot.IsComplete)
        {
            if (!reuseStoredSelection)
            {
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.RemovePlaylistWatchTracksNotInAsync(
                    source,
                    sourceId,
                    candidates.Select(candidate => candidate.TrackSourceId).ToList(),
                    cancellationToken));
            }
        }

        var tracksToPersist = workCandidates;
        WatchlistPerformanceMeasurement.Current?.Increment("tracks_persisted", tracksToPersist.Count);
        if (!reuseStoredSelection && tracksToPersist.Count > 0)
        {
            var positionByTrackId = candidates
                .Select((candidate, index) => (candidate.TrackSourceId, Position: candidate.SourcePosition ?? index + 1))
                .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.First().Position, StringComparer.OrdinalIgnoreCase);
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.AddPlaylistWatchTracksAsync(
                source,
                sourceId,
                tracksToPersist
                    .Select(candidate => new PlaylistWatchTrackInsert(
                        candidate.TrackSourceId,
                        candidate.Isrc,
                        positionByTrackId.GetValueOrDefault(candidate.TrackSourceId, 0),
                        candidate.Title,
                        candidate.Artist,
                        candidate.Album,
                        candidate.DurationMs,
                        candidate.CoverUrl,
                        candidateIdentityRevision,
                        liveSnapshot.SnapshotId,
                        candidate.MappingStatus))
                    .ToList(),
                cancellationToken));
        }
        if (workCandidates.Count > 0)
        {
            await ResolveAndPersistLocalTrackIdentitiesAsync(source, sourceId, workCandidates, cancellationToken);
        }
        var localTrackCount = (await _libraryRepository.GetPlaylistWatchTrackStatusesAsync(source, sourceId, cancellationToken))
            .Count(static status => status.LocalTrackId is > 0
                && string.Equals(status.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase));
        var selection = reuseStoredSelection || selectionCandidates.Count == 0
            ? new PlaylistTrackSelection(new List<WatchIntentTrack>(), 0, localTrackCount, 0, 0, 0, 0)
            : await SelectMissingPlaylistTracksAsync(
                source,
                sourceId,
                selectionCandidates,
                preference?.DestinationFolderId,
                queueOptions,
                cancellationToken);
        var existingMissingBeforeUpsert = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(
            source, sourceId, cancellationToken);
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistWatchMissingTracksAsync(
            source,
            sourceId,
            selection.MissingTracks.Select(track => ToMissingTrackUpsert(track, liveSnapshot.SnapshotId, candidateIdentityRevision, providerReadinessRevision)).ToList(),
            cancellationToken));
        if (selection.MissingTracks.Count > 0) WatchlistPerformanceMeasurement.Current?.RecordFirst("first_missing_persisted");

        // Resolve the identity matrix now, while the track enters the missing table,
        // so admission can transfer it to the download queue with all IDs ready.
        await WatchlistPerformanceMeasurement.TimeAsync("identity_resolution", () => ResolveMissingTrackIdentitiesAsync(
            source,
            sourceId,
            selection.MissingTracks,
            candidateIdentityRevision,
            existingMissingBeforeUpsert.ToDictionary(
                static row => row.TrackSourceId,
                static row => row,
                StringComparer.OrdinalIgnoreCase),
            cancellationToken));

        // Pre-existing rows this cycle did not select (unchanged playlist, rows from
        // before insert-time resolution) get the same treatment, so their stored
        // identities — or their unmapped state — are settled before admission runs.
        await WatchlistPerformanceMeasurement.TimeAsync("identity_resolution", () => SweepUnresolvedMissingTrackIdentitiesAsync(
            source,
            sourceId,
            candidateIdentityRevision,
            cancellationToken));
        await RecordPlaylistSelectionHistoryAsync(source, sourceId, currentPlaylist.Name, selection, cancellationToken);

        var localTrackStatuses = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchTrackStatusesAsync(
            source,
            sourceId,
            cancellationToken));
        var ignoredTrackIds = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchIgnoredTrackIdsAsync(
            source,
            sourceId,
            cancellationToken));
        var remainingQueueableTracks = CountRemainingQueueableTracks(
            source,
            candidates,
            localTrackStatuses,
            ignoredTrackIds);

        // No target sync is scheduled here: automatic sync is requested by the Watchlist run
        // coordinator only after every snapshot is saved and the library contents are
        // reconciled, or by target-id ingest when ids are stored. Scheduling mid-snapshot
        // acted on library state this run had not finished determining.

        var forcedSyncWithoutTargets = forceMediaServerSync && !hasConfiguredPlaylistSyncTargets;
        var syncRequestAccepted = !forcedSyncWithoutTargets;
        var hasOutstandingOperationalWork = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.HasOutstandingPlaylistWatchOperationalWorkAsync(
            source,
            sourceId,
            cancellationToken));
        // A truncated snapshot is always reported as incomplete, even when the collected window
        // happened to reconcile cleanly, so the UI never implies the whole playlist was covered.
        var hasOutstandingPlaylistWork = snapshotTruncated
            || selection.MissingTracks.Count > 0
            || remainingQueueableTracks > 0
            || hasOutstandingOperationalWork;
        var reconciliationMessage = (forcedSyncWithoutTargets
                ? NoTargetServerSelectedMessage
                : null)
            ?? (snapshotTruncated
                ? $"Playlist snapshot was truncated at {candidates.Count} of {liveTrackCount} track(s) by the configured snapshot limit; the collected window was reconciled and tracks beyond it were left untouched."
                : null)
            ?? (hasConfiguredPlaylistSyncTargets
                ? "Playlist snapshot reconciled. Target sync is requested after this run reconciles the library, once server track ids are available."
                : PlaylistSyncDisabledDownloadMonitoringMessage);
        await UpdatePlaylistStateAsync(
            source,
            sourceId,
            liveTrackCount,
            liveSnapshot.SnapshotId,
            syncRequestAccepted
                ? hasOutstandingPlaylistWork
                    ? WatchlistPlaylistState.Incomplete
                    : WatchlistPlaylistState.Completed
                : WatchlistPlaylistState.Failed,
            reconciliationMessage,
            nextAttemptUtc: null,
            consecutiveFailures: syncRequestAccepted ? 0 : 1,
            cancellationToken);
        if (syncRequestAccepted)
        {
            // Publish the completion marker last. A failure or cancellation before
            // this write leaves a pending cache that the next pass must reconcile.
            await _libraryRepository.UpdatePlaylistCandidateLibraryWatermarkAsync(
                source, sourceId,
                PlaylistReconcileDelta.WithLibraryWatermark(candidateIdentityRevision, libraryWatermark),
                cancellationToken);
        }
        return new PlaylistReconciliationResult(
            syncRequestAccepted,
            reconciliationMessage,
            liveTrackCount,
            MissingTracks: selection.MissingTracks.Count,
            IgnoredTracks: selection.IgnoredCount,
            LocalTracks: localTrackCount,
            QueuedTracks: 0,
            CompletedTracks: localTrackCount,
            FailedTracks: syncRequestAccepted ? 0 : 1,
            SyncResult: null,
            Deferred: false,
            AttemptedTracks: 0,
            QueueStopReason: (hasOutstandingPlaylistWork
                ? WatchQueueStopReason.Incomplete
                : WatchQueueStopReason.Completed).ToString(),
            RemainingQueueableTracks: remainingQueueableTracks,
            SnapshotExpanded: snapshotExpanded,
            SnapshotComplete: liveSnapshot.IsComplete && !snapshotTruncated);
    }

    /// <summary>
    /// The single Watchlist admission gate. Every trigger — quota reached while
    /// snapshots are still running, snapshot coverage complete below quota, or a
    /// destination move releasing the previous batch — funnels through this one
    /// method, which reads only the missing-tracks table. It refuses to dispatch
    /// while any queue file owned by a Watchlist claim is unsettled (see
    /// <see cref="DownloadQueueRecoveryPolicy.IsWatchlistBatchQueueItemUnsettled"/>),
    /// so a batch is never topped up: the next batch starts only after the previous
    /// batch's files have moved to their destination folders (or settled terminally).
    /// Below-quota admission is a final/release-pass exception only: callers pass
    /// <paramref name="allowBelowQuota"/> solely on those passes, and the exception is
    /// granted only when fewer eligible due files remain than the remaining quota.
    /// Parked unmapped rows do not count toward that decision. Early quota-ready
    /// passes during a cycle pass false,
    /// so a table that is still being populated cannot trigger a partial batch.
    /// </summary>
    public async Task<IReadOnlyList<PlaylistReconciliationResult>> AdmitDueMissingTracksFromLedgerAsync(
        IReadOnlyList<PlaylistWatchlistDto> playlists,
        CancellationToken cancellationToken,
        bool allowBelowQuota = false)
    {
        var remainingQuota = _queueAdmission.GetRemaining();
        if (remainingQuota <= 0)
        {
            return [];
        }

        if (await HasUnsettledWatchlistBatchAsync(cancellationToken))
        {
            return [];
        }

        await ResolveAllUnresolvedMissingTrackIdentitiesAsync(cancellationToken);
        await ReconcileLedgerOwnershipWithLiveQueueAsync(cancellationToken);
        var dueRows = await ExcludeRowsWithPendingClaimsAsync(
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(cancellationToken)),
            cancellationToken);
        if (dueRows.Count == 0)
        {
            return [];
        }

        var artistsById = await LoadArtistWatchByIdAsync(cancellationToken);
        var destinationKeys = await CollectAdmissionDestinationKeysAsync(
            dueRows,
            artistsById,
            cancellationToken);
        var eligibleRows = SelectEarlyAdmissionEligibleRows(
            dueRows,
            destinationKeys,
            _queueAdmission.HasAnyAttemptedIdentity);
        if (eligibleRows.Count == 0)
        {
            return [];
        }

        var belowQuotaAllowed = allowBelowQuota
            && ShouldAllowBelowQuotaFromEligibleRows(eligibleRows.Count, remainingQuota);

        if (SelectAdmissionBatch(eligibleRows, remainingQuota, belowQuotaAllowed).Count == 0)
        {
            return [];
        }

        // Dispatch walks every eligible row in verified-release grouped order (not
        // only the preselected batch) so rows that queue nothing release their slot
        // to later rows; the admission service enforces the hard cap and the single
        // confirmed boundary-release exemption.
        return await DispatchAdmissionRowsAsync(eligibleRows, remainingQuota, playlists, artistsById, cancellationToken);
    }

    /// <summary>
    /// True while any queue row linked to a Watchlist claim has not yet settled:
    /// still downloading, paused, waiting for its short retry, or downloaded but not
    /// yet moved to its destination folder. This is the persisted form of the batch
    /// gate — it survives restarts because it is derived from claims and queue rows,
    /// not from in-memory run state.
    /// </summary>
    internal async Task<bool> HasUnsettledWatchlistBatchAsync(CancellationToken cancellationToken)
    {
        var claims = await _libraryRepository.GetAllPlaylistWatchDownloadClaimsAsync(
            status: null,
            cancellationToken);
        if (claims.Count == 0)
        {
            return false;
        }

        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var queueItems = await queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        var queueByUuid = queueItems.ToDictionary(static item => item.QueueUuid, StringComparer.OrdinalIgnoreCase);
        return claims
            .Select(static claim => claim.QueueUuid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Any(uuid => queueByUuid.TryGetValue(uuid, out var item)
                && DownloadQueueRecoveryPolicy.IsWatchlistBatchQueueItemUnsettled(item));
    }

    private DateTimeOffset _lastLedgerOwnershipReconcileUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// Validates every queue-owned ledger row ('queued' or 'failed') against the live
    /// download queue before ordered admission runs; this is the continuous form of the
    /// startup removed-queue recovery, so a clear whose direct Watchlist update failed
    /// or was interrupted still reconciles at the next admission:
    /// - queue row gone: ownership was removed, so claims are abandoned and still-absent
    ///   tracks return to 'missing' (never a stale 'failed' badge), unless finalization
    ///   is still pending for that uuid, whose claims the outbox sweep owns.
    /// - queue row present but terminally failed/canceled while the ledger still says
    ///   'queued': reopened to 'missing' without an event.
    /// - queue row present and 'failed' in the ledger: a genuine current failure,
    ///   left exactly as recorded.
    /// </summary>
    private async Task<int> ReconcileLedgerOwnershipWithLiveQueueAsync(CancellationToken cancellationToken)
    {
        using var performanceStage = WatchlistPerformanceMeasurement.Current?.Measure("queue_ownership");
        if ((DateTimeOffset.UtcNow - _lastLedgerOwnershipReconcileUtc) < TimeSpan.FromSeconds(30))
        {
            return 0;
        }

        _lastLedgerOwnershipReconcileUtc = DateTimeOffset.UtcNow;
        var ownedUuids = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetStaleOwnershipPlaylistWatchMissingTrackQueueUuidsAsync(cancellationToken));
        if (ownedUuids.Count == 0)
        {
            return 0;
        }

        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var liveStatuses = await queueRepository.GetLiveQueueUuidStatusesAsync(ownedUuids, cancellationToken);
        var removedUuids = new List<string>();
        var terminalLiveUuids = new List<string>();
        foreach (var uuid in ownedUuids)
        {
            if (!liveStatuses.TryGetValue(uuid, out var liveStatus))
            {
                removedUuids.Add(uuid);
                continue;
            }

            var normalized = liveStatus.Trim().ToLowerInvariant();
            if (normalized is "failed" or "canceled" or "cancelled")
            {
                terminalLiveUuids.Add(uuid);
            }
        }

        var reopened = 0;
        if (removedUuids.Count > 0)
        {
            var activeFinalizationUuids = await WatchlistPerformanceMeasurement.TimeAsync(
                "ledger_read",
                () => _libraryRepository.GetActiveFinalizationQueueUuidsAsync(removedUuids, cancellationToken));
            var abandonedUuids = removedUuids
                .Except(activeFinalizationUuids, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (abandonedUuids.Count > 0)
            {
                reopened += await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
                    abandonedUuids,
                    abandonPendingClaims: true,
                    cancellationToken));
            }
        }

        if (terminalLiveUuids.Count > 0)
        {
            // Only 'queued' ledger rows reopen here; 'failed' rows backed by a live
            // failed queue item are genuine failures and keep their presentation.
            reopened += await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.ReopenPlaylistWatchMissingTracksByQueueUuidsAsync(
                terminalLiveUuids,
                "Queued download no longer owns a live queue item; returned to missing for ordered admission.",
                cancellationToken));
        }

        if (reopened > 0 && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Reopened {ReopenedCount} Watchlist ledger row(s) whose queue ownership was stale.",
                reopened);
        }

        return reopened;
    }

    /// <summary>
    /// Rows whose track still has a pending download claim are already in flight
    /// (downloading, enriching, or awaiting finalization/matching). They are excluded
    /// from admission so an unresolved file is never downloaded twice; every other due
    /// row proceeds, so one problem file blocks only itself.
    /// </summary>
    /// <summary>
    /// Resolves the identity matrix for newly missing tracks and stores the result on
    /// their missing-table rows, so admission can transfer them to the download queue
    /// with all platform IDs already resolved. Only rows that are new, never resolved,
    /// or whose candidate snapshot changed are resolved; failures leave the row
    /// unresolved and dispatch falls back to live resolution exactly as before.
    /// </summary>
    private async Task ResolveMissingTrackIdentitiesAsync(
        string source,
        string sourceId,
        IReadOnlyList<WatchIntentTrack> tracks,
        string? candidateRevision,
        IReadOnlyDictionary<string, PlaylistWatchMissingTrackDto> existingByTrackId,
        CancellationToken cancellationToken)
    {
        var toResolve = tracks
            .Where(track => MissingTrackNeedsIdentityResolution(track, candidateRevision,
                existingByTrackId.TryGetValue(track.TrackId, out var existing) ? existing : null))
            .ToList();
        if (toResolve.Count == 0)
        {
            return;
        }

        DownloadIntentService intentService;
        try
        {
            intentService = _serviceProvider.GetRequiredService<DownloadIntentService>();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(
                ex,
                "Identity matrix unavailable for missing-table insert resolution in {Source}:{SourceId}; dispatch will resolve live.",
                source,
                sourceId);
            return;
        }

        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(toResolve.Select(async track =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var resolution = await intentService.ResolveIdentityForWatchlistTrackAsync(track.Intent, cancellationToken);
                var resolutionJson = JsonSerializer.Serialize(resolution);
                if (IsYouTubeMusicSource(source) && !HasCatalogPlatformIdentity(resolution))
                {
                    // Strictly for YouTube Music: the conversion ran, but the recording is
                    // not available on any other platform. Like a Boomplay no-match, the
                    // track is unmapped and is never admitted to the download queue;
                    // it is re-attempted after the 24h remap delay (Boomplay cadence, retained).
                    await _libraryRepository.MarkPlaylistWatchMissingTrackUnmappedAsync(
                        source,
                        sourceId,
                        track.TrackId,
                        resolutionJson,
                        DateTimeOffset.UtcNow,
                        YouTubeMusicUnmappedReason,
                        DateTimeOffset.UtcNow.Add(YouTubeMusicUnmappedRecheckDelay),
                        cancellationToken);
                }
                else
                {
                    var mappingStatus = HasAnyPlatformIdentity(resolution) ? "resolved" : "unresolved";
                    var releaseIdentity = track.ReleaseIdentity
                        ?? BuildReleaseIdentity("deezer", resolution.DeezerAlbumId)
                        ?? BuildReleaseIdentity("apple", resolution.AppleAlbumId)
                        ?? DeriveReleaseIdentityFromIntent(track.Intent);
                    await _libraryRepository.MarkPlaylistWatchMissingTrackIdentityAsync(
                        source,
                        sourceId,
                        track.TrackId,
                        resolutionJson,
                        DateTimeOffset.UtcNow,
                        mappingStatus,
                        releaseIdentity,
                        cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (IsYouTubeMusicSource(source) && IsDeterministicYouTubeMusicUnmappedFailure(ex))
                {
                    // The central conversion deterministically refused this YouTube item
                    // (no validated song entry, unverifiable recording facts, or
                    // conflicting catalog identities): it cannot be converted to another
                    // platform, so it is unmapped rather than retried at every admission.
                    // Transient failures below keep the row unresolved for a later cycle.
                    try
                    {
                        await _libraryRepository.MarkPlaylistWatchMissingTrackUnmappedAsync(
                            source,
                            sourceId,
                            track.TrackId,
                            identityResolutionJson: null,
                            resolvedAtUtc: null,
                            ex.Message,
                            DateTimeOffset.UtcNow.Add(YouTubeMusicUnmappedRecheckDelay),
                            cancellationToken);
                    }
                    catch (Exception markEx) when (markEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogDebug(
                            markEx,
                            "Could not mark YouTube Music track {TrackId} unmapped in {Source}:{SourceId}.",
                            track.TrackId,
                            source,
                            sourceId);
                    }

                    return;
                }

                // Pre-resolution is best-effort by design: any failure here (including a
                // resolver-internal timeout cancellation) leaves the row unresolved and
                // dispatch falls back to live resolution, exactly as before this step
                // existed. It must never fail the playlist item.
                _logger.LogDebug(
                    ex,
                    "Identity matrix resolution at missing-table insert failed for {Source}:{SourceId} track {TrackId}; dispatch will resolve live.",
                    source,
                    sourceId,
                    track.TrackId);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    /// <summary>
    /// Re-resolves pre-existing missing-table rows of one playlist that this cycle's
    /// selection did not touch: rows never resolved (including rows written before
    /// insert-time resolution existed) and unmapped rows whose 24h remap time has passed.
    /// Without this sweep an unchanged playlist would never convert its old missing
    /// rows, and YouTube Music rows would be retried at admission forever instead of
    /// being marked unmapped.
    /// </summary>
    private async Task SweepUnresolvedMissingTrackIdentitiesAsync(
        string source,
        string sourceId,
        string? candidateRevision,
        CancellationToken cancellationToken)
    {
        var rows = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(
            source, sourceId, cancellationToken);
        var sweepTracks = SelectMissingTrackIdentitySweepRows(rows, DateTimeOffset.UtcNow)
            .Select(BuildWatchIntentTrackFromMissingTrack)
            .Where(static track => track is not null)
            .Select(static track => track!)
            .ToList();
        if (sweepTracks.Count == 0)
        {
            return;
        }

        await ResolveMissingTrackIdentitiesAsync(
            source,
            sourceId,
            sweepTracks,
            candidateRevision,
            rows.ToDictionary(
                static row => row.TrackSourceId,
                static row => row,
                StringComparer.OrdinalIgnoreCase),
            cancellationToken);
    }

    /// <summary>
    /// Automatic identity fetch for enabled monitored playlists: every unresolved
    /// row of an enabled monitor — any source, playlist or artist container,
    /// however it entered the table — runs through the identity matrix and stores
    /// the result on its row. Called at every admission entry point, so a newly
    /// added row starts fetching immediately instead of waiting for its cycle.
    /// </summary>
    internal async Task ResolveAllUnresolvedMissingTrackIdentitiesAsync(CancellationToken cancellationToken)
    {
        var rows = await _libraryRepository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return;
        }

        // Only enabled monitored playlists populate the missing table: destination
        // keys are the existing enabled definition (folder-selected playlist, or
        // watched artist with a destination). Disabled playlists' frozen rows are
        // never resolved.
        var artistsById = await LoadArtistWatchByIdAsync(cancellationToken);
        var destinationKeys = await CollectAdmissionDestinationKeysAsync(rows, artistsById, cancellationToken);
        rows = SelectEnabledResolutionRows(rows, destinationKeys);
        if (rows.Count == 0)
        {
            return;
        }

        foreach (var group in rows.GroupBy(
                     static row => $"{NormalizeWatchSource(row.Source)}|{row.SourceId}",
                     StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var groupRows = group.ToList();
            var firstRow = groupRows[0];
            var tracks = groupRows
                .Select(BuildWatchIntentTrackFromMissingTrack)
                .Where(static track => track is not null)
                .Select(static track => track!)
                .ToList();
            if (tracks.Count == 0)
            {
                continue;
            }

            await ResolveMissingTrackIdentitiesAsync(
                NormalizeWatchSource(firstRow.Source),
                firstRow.SourceId,
                tracks,
                candidateRevision: null,
                groupRows.ToDictionary(
                    static row => row.TrackSourceId,
                    static row => row,
                    StringComparer.OrdinalIgnoreCase),
                cancellationToken);
        }
    }

    internal static List<PlaylistWatchMissingTrackDto> SelectEnabledResolutionRows(
        IReadOnlyList<PlaylistWatchMissingTrackDto> rows,
        IReadOnlySet<string> destinationKeys)
        => rows
            .Where(row => destinationKeys.Contains(BuildPlaylistWatchKey(row.Source, row.SourceId ?? string.Empty)))
            .ToList();

    private static bool MissingTrackNeedsIdentityResolution(
        WatchIntentTrack track,
        string? candidateRevision,
        PlaylistWatchMissingTrackDto? existing)
    {
        if (existing is null)
        {
            return true;
        }

        if (string.Equals(existing.Status, "unmapped", StringComparison.OrdinalIgnoreCase))
        {
            // Failed mapping attempts park as unmapped and are re-attempted after
            // the 24-hour remap delay (the Boomplay mapping-retry cadence).
            return existing.RetryAfterUtc is null || existing.RetryAfterUtc.Value <= DateTimeOffset.UtcNow;
        }

        if (existing.IdentityResolvedAtUtc is null
            || string.IsNullOrWhiteSpace(existing.IdentityResolutionJson))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(candidateRevision)
            && !string.Equals(existing.CandidateRevision, candidateRevision, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(existing.ReleaseIdentity)
            && !string.IsNullOrWhiteSpace(track.ReleaseIdentity))
        {
            return true;
        }

        var intent = track.Intent;
        return !string.Equals(existing.Title, intent.Title, StringComparison.Ordinal)
            || !string.Equals(existing.Artist, intent.Artist, StringComparison.Ordinal)
            || !string.Equals(existing.Isrc, intent.Isrc, StringComparison.OrdinalIgnoreCase)
            || existing.DurationMs != (intent.DurationMs > 0 ? intent.DurationMs : null)
            || !string.Equals(existing.DeezerId, intent.DeezerId, StringComparison.Ordinal);
    }

    private static bool HasAnyPlatformIdentity(TrackIdentityResolution resolution)
        => !string.IsNullOrWhiteSpace(resolution.SpotifyId)
            || !string.IsNullOrWhiteSpace(resolution.DeezerId)
            || !string.IsNullOrWhiteSpace(resolution.AppleId)
            || !string.IsNullOrWhiteSpace(resolution.QobuzId)
            || !string.IsNullOrWhiteSpace(resolution.TidalId)
            || !string.IsNullOrWhiteSpace(resolution.AmazonId)
            || !string.IsNullOrWhiteSpace(resolution.YouTubeMusicId)
            || !string.IsNullOrWhiteSpace(resolution.ResolvedYouTubeSongId);

    /// <summary>
    /// A downloadable identity on another music platform. A validated YouTube Music song
    /// entry alone is not one: watchlist admission converts YouTube Music tracks to other
    /// platforms and never downloads the video itself.
    /// </summary>
    internal static bool HasCatalogPlatformIdentity(TrackIdentityResolution resolution)
        => !string.IsNullOrWhiteSpace(resolution.SpotifyId)
            || !string.IsNullOrWhiteSpace(resolution.DeezerId)
            || !string.IsNullOrWhiteSpace(resolution.AppleId)
            || !string.IsNullOrWhiteSpace(resolution.QobuzId)
            || !string.IsNullOrWhiteSpace(resolution.TidalId)
            || !string.IsNullOrWhiteSpace(resolution.AmazonId);

    // Failed mapping attempts become unmapped and are re-attempted after this
    // delay — the Boomplay mapping-retry cadence (24h), retained by design.
    private static readonly TimeSpan YouTubeMusicUnmappedRecheckDelay = TimeSpan.FromHours(24);

    private const string YouTubeMusicUnmappedReason =
        "No matching recording found on Spotify, Deezer, Apple Music, Qobuz, Tidal or Amazon.";

    private static bool IsYouTubeMusicSource(string? source)
        => string.Equals(NormalizeWatchSource(source), YouTubeMusicSource, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deterministic conversion refusals from the central resolver: the selected YouTube
    /// item has no validated song entry, its recording facts cannot be verified, or the
    /// catalogs disagree on the recording. These mean the track cannot be converted to
    /// another platform, so it is unmapped. Transport failures, timeouts and unavailable
    /// clients stay retryable and never mark a row unmapped.
    /// </summary>
    internal static bool IsDeterministicYouTubeMusicUnmappedFailure(Exception exception)
    {
        if (exception is not InvalidOperationException)
        {
            return false;
        }

        var message = exception.Message;
        return message.Contains("could not be resolved", StringComparison.OrdinalIgnoreCase)
            || message.Contains("artist/duration could not be verified", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Conflicting recording identities", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rows a playlist cycle should (re)resolve identity for even when they were not part
    /// of this cycle's selection: still-missing/failed rows that were never resolved, and
    /// unmapped rows whose 24h remap time has passed.
    /// </summary>
    internal static List<PlaylistWatchMissingTrackDto> SelectMissingTrackIdentitySweepRows(
        IReadOnlyList<PlaylistWatchMissingTrackDto> rows,
        DateTimeOffset nowUtc)
        => rows
            .Where(row =>
            {
                var status = (row.Status ?? string.Empty).Trim().ToLowerInvariant();
                return status switch
                {
                    "missing" or "failed" => row.IdentityResolvedAtUtc is null
                        || string.IsNullOrWhiteSpace(row.IdentityResolutionJson),
                    "unmapped" => row.RetryAfterUtc is null || row.RetryAfterUtc.Value <= nowUtc,
                    _ => false
                };
            })
            .ToList();

    /// <summary>
    /// A YouTube Music row whose stored matrix resolution contains no other-platform
    /// identity. Such rows are unmapped: they must never be admitted to the download
    /// queue, even in the window before a cycle sweep marks them.
    /// </summary>
    private static bool IsYouTubeMusicRowWithoutCatalogIdentity(PlaylistWatchMissingTrackDto row)
    {
        if (!IsYouTubeMusicSource(row.Source)
            || row.IdentityResolvedAtUtc is null
            || string.IsNullOrWhiteSpace(row.IdentityResolutionJson))
        {
            return false;
        }

        try
        {
            var resolution = JsonSerializer.Deserialize<TrackIdentityResolution>(row.IdentityResolutionJson);
            return resolution is not null && !HasCatalogPlatformIdentity(resolution);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static List<PlaylistWatchMissingTrackDto> ExcludeRowsWithPendingClaims(
        IReadOnlyList<PlaylistWatchMissingTrackDto> rows,
        IReadOnlyList<PlaylistWatchDownloadClaimDto> pendingClaims)
    {
        if (rows.Count == 0 || pendingClaims.Count == 0)
        {
            return rows.ToList();
        }

        var pendingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in pendingClaims)
        {
            pendingKeys.Add($"{NormalizeWatchSource(claim.Source)}|{claim.SourceId.Trim()}|{claim.TrackSourceId}");
        }

        return rows
            .Where(row => !pendingKeys.Contains($"{NormalizeWatchSource(row.Source)}|{row.SourceId.Trim()}|{row.TrackSourceId}"))
            .ToList();
    }

    private async Task<List<PlaylistWatchMissingTrackDto>> ExcludeRowsWithPendingClaimsAsync(
        IReadOnlyList<PlaylistWatchMissingTrackDto> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var pendingClaims = await _libraryRepository.GetAllPlaylistWatchDownloadClaimsAsync(
            status: "pending",
            cancellationToken);
        return ExcludeRowsWithPendingClaims(rows, pendingClaims);
    }

    internal static IReadOnlyList<PlaylistWatchMissingTrackDto> SelectEarlyAdmissionEligibleRows(
        IReadOnlyList<PlaylistWatchMissingTrackDto> dueRows,
        IReadOnlySet<string> playlistKeysWithDownloadDestination,
        Func<IReadOnlyList<string>, bool> hasAlreadyAttemptedIdentity)
    {
        var eligibleIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var eligibleRows = new List<PlaylistWatchMissingTrackDto>();
        foreach (var row in dueRows)
        {
            if (!playlistKeysWithDownloadDestination.Contains(BuildPlaylistWatchKey(row.Source, row.SourceId ?? string.Empty)))
            {
                continue;
            }

            if (IsYouTubeMusicRowWithoutCatalogIdentity(row))
            {
                continue;
            }

            var track = BuildWatchIntentTrackFromMissingTrack(row);
            if (track is null)
            {
                continue;
            }

            var identityKeys = BuildWatchIdentityKeys(track.TrackId, track.Isrc, track.Intent);
            if (hasAlreadyAttemptedIdentity(identityKeys)
                || identityKeys.Any(eligibleIdentityKeys.Contains))
            {
                continue;
            }

            eligibleRows.Add(row);
            eligibleIdentityKeys.UnionWith(identityKeys);
        }

        return eligibleRows;
    }

    internal static string? NormalizeReleaseIdentity(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var separator = trimmed.IndexOf(':');
        if (separator <= 0 || separator == trimmed.Length - 1)
        {
            return null;
        }

        var provider = trimmed[..separator].Trim().ToLowerInvariant();
        var id = trimmed[(separator + 1)..].Trim();
        return provider.Length == 0 || id.Length == 0 || string.Equals(id, "0", StringComparison.Ordinal)
            ? null
            : $"{provider}:{id}";
    }

    internal static string? BuildReleaseIdentity(string provider, string? id)
    {
        var trimmedId = id?.Trim();
        return string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(trimmedId)
            ? null
            : NormalizeReleaseIdentity($"{provider.Trim()}:{trimmedId}");
    }

    internal static string? DeriveReleaseIdentityFromIntent(DownloadIntent? intent, string? fallback = null)
        => BuildReleaseIdentity("deezer", intent?.DeezerAlbumId)
           ?? BuildReleaseIdentity("apple", intent?.AppleAlbumId)
           ?? NormalizeReleaseIdentity(fallback);

    /// <summary>
    /// The only release identities trusted for quota continuation. Album text is
    /// deliberately not consulted: different releases can share a title and a
    /// playlist title is not an album at all.
    /// </summary>
    internal static string? ResolveVerifiedReleaseIdentity(PlaylistWatchMissingTrackDto row)
    {
        var direct = NormalizeReleaseIdentity(row.ReleaseIdentity);
        if (direct is not null)
        {
            return direct;
        }

        if (string.IsNullOrWhiteSpace(row.IdentityResolutionJson))
        {
            return null;
        }

        try
        {
            var resolution = JsonSerializer.Deserialize<TrackIdentityResolution>(row.IdentityResolutionJson);
            return BuildReleaseIdentity("deezer", resolution?.DeezerAlbumId)
                ?? BuildReleaseIdentity("apple", resolution?.AppleAlbumId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The provider-scoped verified release identity used for quota continuation.
    /// Playlist and ledger container are deliberately excluded, so the same genuine
    /// release discovered through more than one playlist can finish once its file
    /// crosses the quota. Rows without a verified release identity return null:
    /// album text and artist-watch ledger positions are not release identities.
    /// </summary>
    internal static string? BuildAdmissionReleaseKey(PlaylistWatchMissingTrackDto row)
        => ResolveVerifiedReleaseIdentity(row);

    internal static string BuildAdmissionRecordingKey(string? source, string? sourceId, string? trackSourceId)
        => $"{NormalizeWatchSource(source)}:{(sourceId ?? string.Empty).Trim()}:track:{(trackSourceId ?? string.Empty).Trim()}";

    internal static string BuildAdmissionRecordingKey(PlaylistWatchMissingTrackDto row)
        => BuildAdmissionRecordingKey(
            row.Source,
            row.SourceId,
            string.IsNullOrWhiteSpace(row.TrackSourceId) ? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : row.TrackSourceId);

    /// <summary>
    /// Playlist-local grouping key used only to make a verified release contiguous
    /// within its own playlist while preserving repository playlist priority.
    /// Unverified rows are singleton recordings. This key is not the continuation
    /// key: continuation uses <see cref="BuildAdmissionReleaseKey"/>, which is
    /// provider-scoped across playlists.
    /// </summary>
    internal static string BuildAdmissionAlbumGroupKey(PlaylistWatchMissingTrackDto row)
    {
        var verifiedRelease = ResolveVerifiedReleaseIdentity(row);
        return verifiedRelease is null
            ? BuildAdmissionRecordingKey(row)
            : $"{NormalizeWatchSource(row.Source)}:{(row.SourceId ?? string.Empty).Trim()}:release:{verifiedRelease}";
    }

    /// <summary>
    /// Makes each verified release contiguous at its first appearance within its
    /// own playlist, preserving the repository's playlist-priority order. Rows
    /// without a verified release stay singleton recordings, so shared album text
    /// can never group them.
    /// </summary>
    internal static IReadOnlyList<PlaylistWatchMissingTrackDto> OrderAdmissionRowsByVerifiedRelease(
        IReadOnlyList<PlaylistWatchMissingTrackDto> orderedRows)
    {
        var groups = new List<List<PlaylistWatchMissingTrackDto>>();
        var groupsByKey = new Dictionary<string, List<PlaylistWatchMissingTrackDto>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in orderedRows)
        {
            var key = BuildAdmissionAlbumGroupKey(row);
            if (!groupsByKey.TryGetValue(key, out var group))
            {
                group = [];
                groupsByKey[key] = group;
                groups.Add(group);
            }

            group.Add(row);
        }

        return groups.SelectMany(static group => group).ToList();
    }

    /// <summary>
    /// Builds the ordered admission batch assuming one queued file per row. The
    /// missing table must reach <paramref name="remainingQuota"/> before anything is
    /// queued, except that the verified release containing the boundary row is
    /// taken whole, and when <paramref name="allowBelowQuota"/> is true (fewer
    /// eligible due rows remain than the quota), the remaining tracks are queued.
    /// Live dispatch re-checks this rule against successfully
    /// queued files, so failed attempts can be replaced by later rows.
    /// </summary>
    internal static IReadOnlyList<PlaylistWatchMissingTrackDto> SelectAdmissionBatch(
        IReadOnlyList<PlaylistWatchMissingTrackDto> orderedRows,
        int remainingQuota,
        bool allowBelowQuota)
    {
        if (orderedRows.Count == 0 || remainingQuota <= 0)
        {
            return [];
        }

        var groupedRows = OrderAdmissionRowsByVerifiedRelease(orderedRows);
        if (groupedRows.Count < remainingQuota)
        {
            return allowBelowQuota ? groupedRows : [];
        }

        var selected = new List<PlaylistWatchMissingTrackDto>();
        foreach (var group in GroupAdmissionAlbumRows(groupedRows))
        {
            if (selected.Count >= remainingQuota)
            {
                break;
            }

            selected.AddRange(group);
        }

        return selected;
    }

    internal static bool ShouldAllowBelowQuotaFromEligibleRows(int eligibleRows, int remainingQuota)
        => eligibleRows < remainingQuota;

    internal static bool ShouldDispatchNextAdmissionRow(
        int queuedFiles,
        int originalQuota,
        string? boundaryReleaseKey,
        string? rowReleaseKey)
        => queuedFiles < originalQuota
           || (boundaryReleaseKey is not null
               && rowReleaseKey is not null
               && string.Equals(boundaryReleaseKey, rowReleaseKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Establishes the single boundary release only after a row actually queues the
    /// file that reaches the quota. Dispatch attempts that queue nothing, and
    /// albums started earlier, never establish it.
    /// </summary>
    internal static string? RecordSuccessfulAdmissionBoundary(
        string? boundaryReleaseKey,
        int queuedFilesBeforeRow,
        int queuedFilesAfterRow,
        int originalQuota,
        string? rowReleaseKey)
    {
        if (boundaryReleaseKey is not null)
        {
            return boundaryReleaseKey;
        }

        return rowReleaseKey is not null
               && queuedFilesBeforeRow < originalQuota
               && queuedFilesAfterRow >= originalQuota
            ? rowReleaseKey
            : null;
    }

    private static IEnumerable<IReadOnlyList<PlaylistWatchMissingTrackDto>> GroupAdmissionAlbumRows(
        IReadOnlyList<PlaylistWatchMissingTrackDto> orderedRows)
    {
        var groups = new List<List<PlaylistWatchMissingTrackDto>>();
        var groupsByKey = new Dictionary<string, List<PlaylistWatchMissingTrackDto>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in orderedRows)
        {
            var key = BuildAdmissionAlbumGroupKey(row);
            if (!groupsByKey.TryGetValue(key, out var group))
            {
                group = [];
                groupsByKey[key] = group;
                groups.Add(group);
            }

            group.Add(row);
        }

        foreach (var group in groups)
        {
            yield return group;
        }
    }

    private async Task<PlaylistWatchlistDto> ApplyArtworkInspectionAsync(
        PlaylistWatchlistDto currentPlaylist,
        string source,
        string sourceId,
        PlaylistVisualService.PlaylistArtworkInspectionResult inspection,
        CancellationToken cancellationToken)
    {
        var activeVisual = _playlistVisualService!.GetStoredVisual(source, sourceId);
        if (activeVisual?.Url is { Length: > 0 })
        {
            currentPlaylist = currentPlaylist with { ImageUrl = activeVisual.Url };
        }
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistWatchArtworkStateAsync(
            new PlaylistWatchArtworkStateDto(
                source,
                sourceId,
                inspection.RemoteIdentity,
                inspection.StillContentHash,
                inspection.Still?.FilePath,
                inspection.AnimatedContentHash,
                inspection.Animated?.FilePath,
                inspection.Status.ToString().ToLowerInvariant(),
                inspection.Error,
                DateTimeOffset.UtcNow,
                inspection.Revision,
                ArtworkChangedUtc: inspection.Changed ? DateTimeOffset.UtcNow : null),
            cancellationToken));
        return currentPlaylist;
    }

    private async Task<List<PlaylistReconciliationResult>> DispatchAdmissionRowsAsync(
        IReadOnlyList<PlaylistWatchMissingTrackDto> eligibleRows,
        int originalQuota,
        IReadOnlyList<PlaylistWatchlistDto> playlists,
        Dictionary<long, WatchlistArtistDto> artistsById,
        CancellationToken cancellationToken)
    {
        // One batch = one pass over eligible rows in playlist-priority order with
        // verified releases made contiguous. Attempts that queue nothing release
        // their reservation, so dispatch keeps taking later eligible rows until the
        // quota holds that many actual queued files; only the confirmed boundary
        // file's verified release may then finish, via the admission service's
        // boundary-continuation reservation.
        return await DispatchSelectedRowsGloballyAsync(
            eligibleRows,
            originalQuota,
            playlists,
            artistsById,
            cancellationToken);
    }

    private async Task<List<PlaylistReconciliationResult>> DispatchSelectedRowsGloballyAsync(
        IReadOnlyList<PlaylistWatchMissingTrackDto> candidateRows,
        int originalQuota,
        IReadOnlyList<PlaylistWatchlistDto> playlists,
        Dictionary<long, WatchlistArtistDto> artistsById,
        CancellationToken cancellationToken)
    {
        var results = new List<PlaylistReconciliationResult>();
        if (candidateRows.Count == 0)
        {
            return results;
        }

        var folders = await GetLibraryFoldersAsync(cancellationToken);
        var globalBlockRules = await GetGlobalPlaylistBlockRulesAsync(cancellationToken);
        var playlistByKey = playlists
            .GroupBy(playlist => BuildPlaylistWatchKey(playlist.Source, playlist.SourceId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var optionsByKey = new Dictionary<string, (QueueWatchOptions Options, long? DestinationFolderId, string PlaylistName)>(StringComparer.OrdinalIgnoreCase);

        async Task<(QueueWatchOptions, long?)> ResolveOptionsAsync(PlaylistWatchMissingTrackDto row)
        {
            var key = BuildPlaylistWatchKey(row.Source, row.SourceId);
            if (optionsByKey.TryGetValue(key, out var cached))
            {
                return (cached.Options, cached.DestinationFolderId);
            }

            PlaylistWatchlistDto? playlist = playlistByKey.TryGetValue(key, out var found) ? found : null;
            QueueWatchOptions options;
            long? destinationFolderId;
            string playlistName;
            if (IsArtistWatchContainerKey(row.SourceId))
            {
                if (!TryParseArtistWatchContainerId(row.SourceId, out var artistId)
                    || !artistsById.TryGetValue(artistId, out var artist))
                {
                    options = BuildQueueWatchOptions(new QueueWatchOptionsInput
                    {
                        SourceLabel = ResolveSourceLabel(NormalizeWatchSource(row.Source)),
                        WatchlistSource = NormalizeWatchSource(row.Source),
                        WatchlistPlaylistId = row.SourceId
                    });
                    destinationFolderId = null;
                    playlistName = options.SourceLabel;
                }
                else
                {
                    destinationFolderId = ResolveArtistDestinationFolderId(artist, folders);
                    playlistName = string.IsNullOrWhiteSpace(artist.ArtistName)
                        ? ResolveSourceLabel(NormalizeWatchSource(row.Source))
                        : artist.ArtistName;
                    options = BuildQueueWatchOptions(new QueueWatchOptionsInput
                    {
                        SourceLabel = playlistName,
                        WatchlistSource = NormalizeWatchSource(row.Source),
                        WatchlistPlaylistId = row.SourceId,
                        PreferredEngine = artist.PreferredEngine,
                        DownloadEngineOrder = artist.DownloadEngineOrder,
                        DownloadVariantMode = artist.DownloadVariantMode ?? ResolveGlobalArtistDownloadVariantMode(),
                        AtmosDestinationFolderId = artist.AtmosDestinationFolderOverride == true
                            ? artist.AtmosDestinationFolderId
                            : ResolveDefaultAtmosDestinationFolderId(folders),
                        RuleSet = new QueueWatchRuleSet(artist.RoutingRules, artist.IgnoreRules),
                        WatchlistOrigin = PlaylistWatchOrigin,
                        CandidateIdentityRevision = row.CandidateRevision,
                        ProviderReadinessRevision = row.ProviderReadinessRevision
                    });
                }
            }
            else
            {
                var source = NormalizeWatchSource(playlist?.Source ?? row.Source);
                var sourceId = (playlist?.SourceId ?? row.SourceId ?? string.Empty).Trim();
                var preference = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchPreferenceAsync(source, sourceId, cancellationToken));
                destinationFolderId = ResolvePlaylistDestinationFolderId(preference, folders);
                var savedPlaylist = playlist
                    ?? await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchlistEntryAsync(source, sourceId, cancellationToken));
                playlistName = !string.IsNullOrWhiteSpace(savedPlaylist?.Name)
                    && !string.Equals(savedPlaylist.Name.Trim(), sourceId, StringComparison.Ordinal)
                    ? savedPlaylist!.Name.Trim()
                    : "Unknown playlist";
                var effectiveBlockRules = PlaylistTrackBlockRuleHelper.MergeRules(preference?.IgnoreRules, globalBlockRules);
                options = BuildQueueWatchOptions(new QueueWatchOptionsInput
                {
                    SourceLabel = playlistName,
                    WatchlistSource = source,
                    WatchlistPlaylistId = sourceId,
                    PreferredEngine = preference?.PreferredEngine,
                    DownloadEngineOrder = preference?.DownloadEngineOrder,
                    DownloadVariantMode = preference?.DownloadVariantMode,
                    AtmosDestinationFolderId = preference?.AtmosDestinationFolderId
                        ?? ResolveDefaultAtmosDestinationFolderId(folders),
                    RuleSet = new QueueWatchRuleSet(preference?.RoutingRules, effectiveBlockRules),
                    WatchlistOrigin = PlaylistWatchOrigin,
                    CandidateIdentityRevision = row.CandidateRevision,
                    ProviderReadinessRevision = row.ProviderReadinessRevision
                });
            }

            optionsByKey[key] = (options, destinationFolderId, playlistName);
            return (options, destinationFolderId);
        }

        var deferredResultsByKey = new Dictionary<string, PlaylistReconciliationResult>(StringComparer.OrdinalIgnoreCase);
        var queuedFiles = 0;
        string? boundaryReleaseKey = null;
        foreach (var row in OrderAdmissionRowsByVerifiedRelease(candidateRows))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Continuation is provider-scoped: the same verified release may finish
            // through a later playlist, in repository priority order. Grouping for
            // ordering stays playlist-local inside OrderAdmissionRowsByVerifiedRelease.
            var releaseKey = BuildAdmissionReleaseKey(row);
            if (!ShouldDispatchNextAdmissionRow(queuedFiles, originalQuota, boundaryReleaseKey, releaseKey))
            {
                continue;
            }

            var track = BuildWatchIntentTrackFromMissingTrack(row);
            if (track is null)
            {
                continue;
            }

            var (options, destinationFolderId) = await ResolveOptionsAsync(row);
            if (!destinationFolderId.HasValue)
            {
                var key = BuildPlaylistWatchKey(row.Source, row.SourceId);
                if (!deferredResultsByKey.ContainsKey(key))
                {
                    var playlistName = optionsByKey.TryGetValue(key, out var cached) ? cached.PlaylistName : options.SourceLabel;
                    deferredResultsByKey[key] = new PlaylistReconciliationResult(
                        false,
                        "Select a destination folder before Watchlist can plan downloads.",
                        0,
                        0, 0, 0, 0, 0, 0, null,
                        Deferred: true,
                        QueueStopReason: WatchQueueStopReason.TrackDeferred.ToString(),
                        RemainingQueueableTracks: 1);
                    results.Add(deferredResultsByKey[key]);
                }
                continue;
            }

            var queuedFilesBeforeRow = queuedFiles;
            var queueResult = await QueueWatchIntentTracksAsync(
                [track],
                destinationFolderId,
                options with
                {
                    AdmissionReleaseKey = releaseKey,
                    AdmissionRecordingKey = BuildAdmissionRecordingKey(row)
                },
                cancellationToken);
            queuedFiles += queueResult.QueuedCount;
            boundaryReleaseKey = RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey,
                queuedFilesBeforeRow,
                queuedFiles,
                originalQuota,
                releaseKey);
            results.Add(new PlaylistReconciliationResult(
                queueResult.FailedCount == 0,
                ResolveReconciliationMessage(queueResult),
                0,
                1, 0, 0,
                queueResult.QueuedCount,
                queueResult.CompletedCount,
                queueResult.FailedCount,
                null,
                queueResult.Deferred,
                queueResult.AttemptedCount,
                QueueStopReason: queueResult.StopReason.ToString(),
                RemainingQueueableTracks: queueResult.RemainingQueueableCount));
        }

        return results;
    }

    private async Task<Dictionary<long, WatchlistArtistDto>> LoadArtistWatchByIdAsync(
        CancellationToken cancellationToken)
    {
        var artists = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetWatchlistAsync(cancellationToken));
        return artists
            .Where(static artist => artist != null)
            .GroupBy(static artist => artist.ArtistId)
            .ToDictionary(static group => group.Key, static group => group.First());
    }

    private async Task<HashSet<string>> CollectAdmissionDestinationKeysAsync(
        IReadOnlyList<PlaylistWatchMissingTrackDto> dueRows,
        IReadOnlyDictionary<long, WatchlistArtistDto> artistsById,
        CancellationToken cancellationToken)
    {
        var destinationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inspectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = await GetLibraryFoldersAsync(cancellationToken);
        foreach (var row in dueRows)
        {
            var key = BuildPlaylistWatchKey(row.Source, row.SourceId ?? string.Empty);
            if (!inspectedKeys.Add(key))
            {
                continue;
            }

            if (IsArtistWatchContainerKey(row.SourceId))
            {
                if (TryParseArtistWatchContainerId(row.SourceId, out var artistId)
                    && artistsById.TryGetValue(artistId, out var artist)
                    && ResolveArtistDestinationFolderId(artist, folders).HasValue)
                {
                    destinationKeys.Add(key);
                }

                continue;
            }

            var preference = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchPreferenceAsync(
                NormalizeWatchSource(row.Source),
                (row.SourceId ?? string.Empty).Trim(),
                cancellationToken));
            if (ResolvePlaylistDestinationFolderId(preference, folders).HasValue)
            {
                destinationKeys.Add(key);
            }
        }

        return destinationKeys;
    }

    private static string BuildPlaylistWatchKey(string source, string sourceId)
        => $"{NormalizeWatchSource(source)}:{(sourceId ?? string.Empty).Trim()}";

    private async Task RecordPlaylistSelectionHistoryAsync(
        string source,
        string sourceId,
        string playlistName,
        PlaylistTrackSelection selection,
        CancellationToken cancellationToken)
    {
        var stages = new (int Count, WatchlistHistoryStatus Status)[]
        {
            (selection.LocalCount, WatchlistHistoryStatus.SkippedAlreadyAvailable),
            (selection.ClaimedCount, WatchlistHistoryStatus.SkippedAlreadyQueued),
            (selection.RecoveredClaimCount, WatchlistHistoryStatus.StaleClaimRecovered),
            (selection.BlockedCount, WatchlistHistoryStatus.SkippedBlocked),
            (selection.UnavailableCount, WatchlistHistoryStatus.SkippedUnavailableRecheckWindow)
        };
        foreach (var (count, stage) in stages)
        {
            if (count > 0)
            {
                await AddPlaylistWatchHistoryStageAsync(
                    source,
                    sourceId,
                    playlistName,
                    count,
                    stage,
                    cancellationToken);
            }
        }
    }

    private static int CountReroutedTracks(
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        IReadOnlyList<PlaylistTrackRoutingRule>? routingRules)
    {
        if (routingRules is not { Count: > 0 })
        {
            return 0;
        }

        return candidates.Count(candidate => routingRules.Any(rule =>
            PlaylistTrackBlockRuleMatcher.RuleMatches(
                new PlaylistTrackBlockRuleMatcher.TrackRuleMatchInput(
                    candidate.Title,
                    candidate.Artist,
                    candidate.Album,
                    candidate.Genres,
                    candidate.Explicit,
                    candidate.ReleaseYear?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                rule.ConditionField,
                rule.ConditionOperator,
                rule.ConditionValue)));
    }

    private static bool HasConfiguredPlaylistSyncTargets(PlaylistWatchPreferenceDto? preference)
        => ResolveConfiguredPlaylistSyncTargets(preference).Count > 0;

    private static IReadOnlyList<string> ResolveConfiguredPlaylistSyncTargets(PlaylistWatchPreferenceDto? preference)
    {
        // An explicitly saved target list is authoritative, including an empty list
        // (sync off). Only a missing list falls back to the legacy single Service.
        var targets = preference?.SyncTargets is not null
            ? preference.SyncTargets
            : [preference?.Service ?? string.Empty];
        return targets
            .Select(static target => (target ?? string.Empty).Trim().ToLowerInvariant())
            .Where(static target => target is "plex" or "jellyfin" or "navidrome")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<PlaylistWatchlistDto> RefreshPlaylistMetadataOnlyAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken,
        bool forceArtworkRefresh = false)
    {
        ArgumentNullException.ThrowIfNull(playlist);

        var source = NormalizeWatchSource(playlist.Source);
        var sourceId = (playlist.SourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            throw new InvalidOperationException("Playlist source is not available.");
        }

        var liveSnapshot = await FetchPlaylistMetadataSnapshotAsync(source, sourceId, cancellationToken);
        if (!HasUsableMetadataRefresh(playlist, liveSnapshot))
        {
            throw new InvalidOperationException($"Playlist source refresh returned no usable data for {source}:{sourceId}.");
        }

        var liveTrackCount = liveSnapshot.TrackCount ?? liveSnapshot.Candidates.Count;
        var currentPlaylist = BuildCurrentPlaylistDto(playlist, source, sourceId, liveSnapshot, liveTrackCount);
        var preference = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchPreferenceAsync(source, sourceId, cancellationToken));
        if (_playlistVisualService != null)
        {
            var inspection = await _playlistVisualService.InspectSourceArtworkAsync(
                source,
                sourceId,
                currentPlaylist.Name,
                currentPlaylist.ImageUrl,
                activateChangedArtwork: preference?.ReuseSavedArtwork != true,
                authoritativeRemoval: liveSnapshot.CanClearImageUrl
                    && HasTrustedLivePlaylistMetadata(source, liveSnapshot)
                    && string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl),
                cancellationToken);
            currentPlaylist = await ApplyArtworkInspectionAsync(currentPlaylist, source, sourceId, inspection, cancellationToken);

        }

        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchlistMetadataAsync(
            source,
            sourceId,
            new PlaylistWatchlistMetadataInput(
                currentPlaylist.Name,
                currentPlaylist.ImageUrl,
                currentPlaylist.Description,
                liveTrackCount,
                liveSnapshot.CanClearImageUrl,
                currentPlaylist.OwnerName),
            cancellationToken));

        // Metadata/artwork refresh never requests target sync: artwork reaches targets as
        // part of the playlist sync requested by the two automatic triggers (or manual Sync).

        return currentPlaylist;
    }

    private async Task<LivePlaylistSnapshot> FetchPlaylistMetadataSnapshotAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(source, AudiomackSource, StringComparison.OrdinalIgnoreCase)
            && IsHomeTrendingSourceId(sourceId))
        {
            // The home-trending sentinel is a chart feed, not a playlist object; refresh its
            // metadata from the chart head instead of a playlist fetch by id.
            var headMetadata = await GetAudiomackSnapshotHeadAsync(sourceId, cancellationToken);
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(), headMetadata);
        }

        if (string.Equals(source, AudiomackSource, StringComparison.OrdinalIgnoreCase) && _audiomackClient is not null)
        {
            // Metadata-only refresh mirrors Boomplay: the collection details already carry
            // name/image/track count, so there is no need to re-run identity resolution.
            AudiomackCollectionDetails? audiomackPlaylist;
            try
            {
                audiomackPlaylist = await _audiomackClient.GetPlaylistByIdAsync(sourceId, cancellationToken);
            }
            catch (HttpRequestException)
            {
                return BuildLivePlaylistSnapshot(
                    Array.Empty<PlaylistTrackCandidate>(),
                    new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_playlist_unavailable"));
            }

            return BuildLivePlaylistSnapshot(
                Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(
                    SnapshotId: audiomackPlaylist is null ? null : BuildAudiomackSnapshotId(audiomackPlaylist),
                    Name: audiomackPlaylist?.Title,
                    ImageUrl: audiomackPlaylist?.Image,
                    TrackCount: audiomackPlaylist?.Tracks.Count,
                    IsComplete: audiomackPlaylist is not null,
                    CanClearImageUrl: true,
                    OwnerName: audiomackPlaylist?.ArtistName,
                    FailureCode: audiomackPlaylist is null ? "audiomack_playlist_unavailable" : null));
        }

        if (!string.Equals(source, BoomplaySource, StringComparison.OrdinalIgnoreCase))
        {
            return await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(
                source,
                sourceId,
                ResolveSnapshotTrackLimit(),
                cancellationToken));
        }

        BoomplayPlaylistWatchData? playlist;
        try
        {
            playlist = await GetBoomplayPlaylistWatchDataAsync(sourceId, cancellationToken);
        }
        catch (BoomplaySourceException ex)
        {
            return BuildLivePlaylistSnapshot(
                Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: ex.FailureCode));
        }

        return BuildLivePlaylistSnapshot(
            Array.Empty<PlaylistTrackCandidate>(),
            new LivePlaylistSnapshotMetadata(
                Name: playlist?.Name,
                Description: playlist?.Description,
                ImageUrl: playlist?.ImageUrl,
                TrackCount: playlist?.TrackCount,
                IsComplete: playlist != null,
                CanClearImageUrl: true));
    }

    private static bool HasUsableMetadataRefresh(PlaylistWatchlistDto playlist, LivePlaylistSnapshot liveSnapshot)
    {
        if (liveSnapshot.Candidates.Count > 0)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(liveSnapshot.Name)
            || !string.IsNullOrWhiteSpace(liveSnapshot.Description)
            || !string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl)
            || !string.IsNullOrWhiteSpace(liveSnapshot.SnapshotId))
        {
            return true;
        }

        return playlist.TrackCount.GetValueOrDefault() == 0;
    }

    internal static bool HasDownloadDestination(PlaylistWatchPreferenceDto? preference)
        => preference?.DestinationFolderId is > 0;

    private static PlaylistWatchlistDto BuildCurrentPlaylistDto(
        PlaylistWatchlistDto playlist,
        string source,
        string sourceId,
        LivePlaylistSnapshot liveSnapshot,
        int liveTrackCount)
    {
        var trustedMetadata = HasTrustedLivePlaylistMetadata(source, liveSnapshot);
        return playlist with
        {
            Source = source,
            SourceId = sourceId,
            Name = trustedMetadata && !string.IsNullOrWhiteSpace(liveSnapshot.Name) ? liveSnapshot.Name! : playlist.Name,
            ImageUrl = ResolveCurrentPlaylistImageUrl(playlist, liveSnapshot, trustedMetadata),
            Description = trustedMetadata && !string.IsNullOrWhiteSpace(liveSnapshot.Description) ? liveSnapshot.Description : playlist.Description,
            TrackCount = liveTrackCount,
            OwnerName = trustedMetadata && !string.IsNullOrWhiteSpace(liveSnapshot.OwnerName) ? liveSnapshot.OwnerName : playlist.OwnerName
        };
    }

    private static string? ResolveCurrentPlaylistImageUrl(
        PlaylistWatchlistDto playlist,
        LivePlaylistSnapshot liveSnapshot,
        bool trustedMetadata)
    {
        if (!trustedMetadata)
        {
            return playlist.ImageUrl;
        }

        if (liveSnapshot.CanClearImageUrl)
        {
            return EmptyToNull(liveSnapshot.ImageUrl);
        }

        return string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl) ? playlist.ImageUrl : liveSnapshot.ImageUrl;
    }

    private static bool HasTrustedLivePlaylistMetadata(string source, LivePlaylistSnapshot liveSnapshot)
    {
        if (!string.Equals(source, SpotifySource, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (SpotifyMetadataService.IsGenericSpotifyPlaylistName(liveSnapshot.Name))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(liveSnapshot.ImageUrl)
            || !string.IsNullOrWhiteSpace(liveSnapshot.Description)
            || liveSnapshot.TrackCount is > 0
            || !string.IsNullOrWhiteSpace(liveSnapshot.SnapshotId);
    }

    private static bool HasPlaylistSourceChanged(
        PlaylistTrackCandidateCacheDto? existingCandidateCache,
        LivePlaylistSnapshot liveSnapshot,
        string candidatesJson,
        bool artworkChanged)
    {
        if (artworkChanged)
        {
            return true;
        }
        if (existingCandidateCache is null)
        {
            return true;
        }

        var previousSnapshotId = NormalizeSnapshotId(existingCandidateCache.SnapshotId);
        var currentSnapshotId = NormalizeSnapshotId(liveSnapshot.SnapshotId);
        if (!string.IsNullOrWhiteSpace(currentSnapshotId)
            && !string.Equals(previousSnapshotId, currentSnapshotId, StringComparison.Ordinal))
        {
            return true;
        }

        return !string.Equals(existingCandidateCache.CandidatesJson, candidatesJson, StringComparison.Ordinal);
    }

    private async Task<PlaylistTrackSelection> SelectMissingPlaylistTracksAsync(
        string source,
        string sourceId,
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        long? destinationFolderId,
        QueueWatchOptions queueOptions,
        CancellationToken cancellationToken)
    {
        using var performanceStage = WatchlistPerformanceMeasurement.Current?.Measure("delta_processing");
        var recoveredClaimCount = await RecoverInvalidPendingWatchClaimsAsync(source, sourceId, cancellationToken);
        var ignored = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchIgnoredTrackIdsAsync(source, sourceId, cancellationToken));
        var unavailableSettingsFingerprint = BuildUnavailableSettingsFingerprint(queueOptions);
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.ClearPlaylistWatchUnavailableStatusesWithDifferentFingerprintAsync(
            source,
            sourceId,
            unavailableSettingsFingerprint,
            cancellationToken));
        var statusByTrackId = (await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchTrackStatusesAsync(source, sourceId, cancellationToken)))
            .Where(static item => !string.IsNullOrWhiteSpace(item.TrackSourceId))
            .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var orderedCandidates = candidates
            .Select((candidate, index) => new
            {
                Candidate = candidate,
                OriginalIndex = index,
                Position = statusByTrackId.TryGetValue(candidate.TrackSourceId, out var status)
                    ? status.SourcePosition
                    : candidate.SourcePosition
            })
            .OrderBy(static item => item.Position ?? int.MaxValue)
            .ThenBy(static item => item.OriginalIndex)
            .Select(static item => item.Candidate)
            .ToList();
        var dedupeService = _serviceProvider.GetRequiredService<DownloadDedupeService>();
        var normalizedPreferredEngine = NormalizePreferredEngine(queueOptions.PreferredEngine);
        var normalizedDownloadVariantMode = NormalizeDownloadVariantMode(queueOptions.DownloadVariantMode);
        var globalUnavailableStatuses = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetGlobalPlaylistWatchTrackUnavailableStatusesAsync(
            source,
            candidates.Select(static candidate => new PlaylistWatchTrackInsert(candidate.TrackSourceId, candidate.Isrc)).ToList(),
            unavailableSettingsFingerprint,
            cancellationToken));
        var globalUnavailableByTrackId = globalUnavailableStatuses
            .Where(static item => !string.IsNullOrWhiteSpace(item.TrackSourceId))
            .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var globalUnavailableByIsrc = globalUnavailableStatuses
            .Where(static item => !string.IsNullOrWhiteSpace(item.Isrc))
            .GroupBy(static item => item.Isrc!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        await _libraryRepository.UpdatePlaylistWatchProgressAsync(
            source,
            sourceId,
            "selecting_tracks",
            0,
            orderedCandidates.Count,
            cancellationToken);
        var nowUtc = DateTimeOffset.UtcNow;
        var missingTracks = new List<WatchIntentTrack>();
        var ignoredCount = 0;
        var localCount = 0;
        var claimedCount = 0;
        var blockedCount = 0;
        var unavailableCount = 0;
        var candidateIndex = 0;
        foreach (var candidate in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidateIndex++;
            if (!PlaylistCandidateContract.IsResolvable(source, candidate))
            {
                continue;
            }
            if (ignored.Contains(candidate.TrackSourceId))
            {
                await TryMarkWatchTrackStatusAsync(source, sourceId, candidate.TrackSourceId, "blocked", cancellationToken);
                ignoredCount++;
                continue;
            }

            if (statusByTrackId.TryGetValue(candidate.TrackSourceId, out var reviewedStatus)
                && string.Equals(reviewedStatus.IdentityStatus, "review", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (statusByTrackId.TryGetValue(candidate.TrackSourceId, out var verifiedLocal)
                && verifiedLocal.LocalTrackId is > 0
                && string.Equals(verifiedLocal.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase))
            {
                localCount++;
                continue;
            }

            if ((string.Equals(source, BoomplaySource, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(source, AudiomackSource, StringComparison.OrdinalIgnoreCase))
                && string.IsNullOrWhiteSpace(candidate.DeezerId))
            {
                // Provider membership is not a downloadable Deezer identity. Leave it pending
                // for the next mapping pass instead of recording a false source-unavailable result.
                continue;
            }

            if (statusByTrackId.TryGetValue(candidate.TrackSourceId, out var persistedStatus)
                && IsAvailabilityRecheckWindowActive(persistedStatus, unavailableSettingsFingerprint, nowUtc))
            {
                unavailableCount++;
                continue;
            }

            var candidateIsrc = candidate.Isrc ?? string.Empty;
            if ((globalUnavailableByTrackId.TryGetValue(candidate.TrackSourceId, out var globalUnavailableStatus)
                    || (!string.IsNullOrWhiteSpace(candidateIsrc)
                        && globalUnavailableByIsrc.TryGetValue(candidateIsrc, out globalUnavailableStatus)))
                && IsAvailabilityRecheckWindowActive(globalUnavailableStatus, unavailableSettingsFingerprint, nowUtc))
            {
                await TryMarkWatchTrackUnavailableAsync(
                    queueOptions,
                    candidate.TrackSourceId,
                    candidate.Isrc,
                    globalUnavailableStatus.UnavailableReason,
                    globalUnavailableStatus.UnavailableNextRecheckUtc,
                    cancellationToken);
                unavailableCount++;
                continue;
            }

            var watchTrack = BuildWatchIntentTrackFromCandidate(source, candidate);
            if (watchTrack != null)
            {
                var preparedIntent = PrepareWatchIntent(
                    watchTrack.Intent,
                    watchTrack.TrackId,
                    queueOptions,
                    destinationFolderId,
                    normalizedDownloadVariantMode,
                    normalizedPreferredEngine);
                var dedupeDecision = await dedupeService.CheckAsync(
                    DownloadDedupeService.FromDownloadIntent(
                        preparedIntent,
                        requestedLocalQualityRank: ResolveWatchRequestedLocalQualityRank(preparedIntent),
                        blockRules: queueOptions.BlockRules),
                    cancellationToken);
                if (!dedupeDecision.Allowed)
                {
                    var handled = await HandlePreQueueDedupeDecisionAsync(
                        source,
                        sourceId,
                        watchTrack,
                        preparedIntent,
                        queueOptions,
                        dedupeDecision,
                        cancellationToken);
                    localCount += handled.LocalCount;
                    claimedCount += handled.ClaimedCount;
                    blockedCount += handled.BlockedCount;
                    ignoredCount += handled.IgnoredCount;
                    if (handled.Handled)
                    {
                        continue;
                    }
                }

                missingTracks.Add(watchTrack);
            }
            else
            {
                await TryMarkWatchTrackUnavailableAsync(
                    queueOptions,
                    candidate.TrackSourceId,
                    candidate.Isrc,
                    "The source candidate did not contain a resolvable download identity.",
                    DateTimeOffset.UtcNow.AddDays(1),
                    cancellationToken);
                unavailableCount++;
            }
        }

        await _libraryRepository.UpdatePlaylistWatchProgressAsync(
            source,
            sourceId,
            "selecting_tracks",
            orderedCandidates.Count,
            orderedCandidates.Count,
            cancellationToken);
        return new PlaylistTrackSelection(missingTracks, ignoredCount, localCount, claimedCount, blockedCount, recoveredClaimCount, unavailableCount);
    }

    internal static class PlaylistReconcileDelta
    {
        public static bool SameTrackSet(IEnumerable<string> storedTrackIds, IEnumerable<string> incomingTrackIds)
        {
            var stored = new HashSet<string>(storedTrackIds.Where(static id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
            var incoming = new HashSet<string>(incomingTrackIds.Where(static id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
            return stored.SetEquals(incoming);
        }

        public static IReadOnlyList<PlaylistTrackCandidate> Added(
            IReadOnlyList<PlaylistTrackCandidate> incoming,
            IEnumerable<string> storedTrackIds)
        {
            var stored = new HashSet<string>(storedTrackIds.Where(static id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
            return incoming
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.TrackSourceId) && !stored.Contains(candidate.TrackSourceId))
                .ToList();
        }

        public static IReadOnlyList<PlaylistTrackCandidate> Changed(
            IReadOnlyList<PlaylistTrackCandidate> incoming,
            IReadOnlyList<PlaylistTrackCandidate> previous)
        {
            var old = previous.Select((candidate, index) => candidate with { SourcePosition = candidate.SourcePosition ?? index + 1 })
                .GroupBy(candidate => candidate.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => JsonSerializer.Serialize(group.First()), StringComparer.OrdinalIgnoreCase);
            return incoming.Where((candidate, index) => !old.TryGetValue(candidate.TrackSourceId, out var prior)
                || !string.Equals(prior, JsonSerializer.Serialize(candidate with
                    { SourcePosition = candidate.SourcePosition ?? index + 1 }), StringComparison.Ordinal)).ToList();
        }

        public static IReadOnlyList<PlaylistTrackCandidate> Combine(
            IReadOnlyList<PlaylistTrackCandidate> added,
            IReadOnlyList<PlaylistTrackCandidate> changed)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var combined = new List<PlaylistTrackCandidate>(added.Count + changed.Count);
            foreach (var candidate in added.Concat(changed))
            {
                if (!string.IsNullOrWhiteSpace(candidate.TrackSourceId) && seen.Add(candidate.TrackSourceId))
                {
                    combined.Add(candidate);
                }
            }

            return combined;
        }

        public const string LibraryWatermarkMarker = "\nlib:";

        public static string WithLibraryWatermark(string candidateIdentityRevision, string watermark)
            => candidateIdentityRevision + LibraryWatermarkMarker + watermark;

        public static string ReadLibraryWatermark(string? storedIdentityRevision)
        {
            if (string.IsNullOrEmpty(storedIdentityRevision))
            {
                return string.Empty;
            }

            var index = storedIdentityRevision.LastIndexOf(LibraryWatermarkMarker, StringComparison.Ordinal);
            return index < 0
                ? string.Empty
                : storedIdentityRevision[(index + LibraryWatermarkMarker.Length)..];
        }

        public static bool LibraryWatermarkMatches(string storedWatermark, string currentWatermark)
            => !string.IsNullOrEmpty(storedWatermark)
                && string.Equals(storedWatermark, currentWatermark, StringComparison.Ordinal);

        public static bool CanReuseUnchangedSelection(
            bool sourceChanged,
            bool snapshotComplete,
            bool snapshotTruncated,
            bool sameTrackSet,
            bool libraryIdentityChanged)
            => !sourceChanged
                && snapshotComplete
                && !snapshotTruncated
                && sameTrackSet
                && !libraryIdentityChanged;
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> LibraryIdentityChangesAsync(
        string source,
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        IReadOnlyDictionary<string, PlaylistWatchTrackStatusDto> storedByTrackId,
        CancellationToken cancellationToken)
    {
        if (storedByTrackId.Count == 0)
        {
            return candidates;
        }

        var changed = new List<PlaylistTrackCandidate>();
        var verifiedIds = storedByTrackId.Values
            .Where(static status => status.LocalTrackId is > 0
                && string.Equals(status.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase))
            .Select(static status => status.LocalTrackId!.Value)
            .Distinct()
            .ToList();
        var missingVerifiedFiles = new HashSet<long>();
        if (verifiedIds.Count > 0)
        {
            var paths = await _libraryRepository.GetTrackPrimaryFilePathsAsync(verifiedIds, cancellationToken);
            foreach (var id in verifiedIds)
            {
                if (!paths.TryGetValue(id, out var path) || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    missingVerifiedFiles.Add(id);
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (storedByTrackId.TryGetValue(candidate.TrackSourceId, out var status)
                && status.LocalTrackId is > 0
                && missingVerifiedFiles.Contains(status.LocalTrackId.Value))
            {
                changed.Add(candidate);
            }
        }

        var unresolved = candidates
            .Where(candidate => !storedByTrackId.TryGetValue(candidate.TrackSourceId, out var status)
                || status.LocalTrackId is not > 0
                || !string.Equals(status.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (unresolved.Count == 0)
        {
            return changed;
        }

        var inputs = unresolved.Select(candidate =>
        {
            var identitySource = !string.IsNullOrWhiteSpace(candidate.DeezerId) ? DeezerSource : source;
            var identityTrackId = !string.IsNullOrWhiteSpace(candidate.DeezerId) ? candidate.DeezerId : candidate.TrackSourceId;
            return new LibraryRepository.LibraryExistenceInput(
                candidate.Isrc,
                candidate.Title,
                candidate.Artist,
                candidate.DurationMs,
                identitySource,
                identityTrackId!,
                candidate.Album,
                candidate.Explicit);
        }).ToList();
        var identities = await _libraryRepository.ResolveLocalTrackIdentitiesAsync(
            inputs,
            cancellationToken,
            audioVariant: "stereo_preferred");
        for (var index = 0; index < unresolved.Count && index < identities.Count; index++)
        {
            if (identities[index].LocalTrackId is > 0 && !identities[index].IsAmbiguous)
            {
                changed.Add(unresolved[index]);
            }
        }

        return changed;
    }

    private async Task<int> ResolveAndPersistLocalTrackIdentitiesAsync(
        string source,
        string sourceId,
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        CancellationToken cancellationToken)
    {
        var inputs = candidates
            .Select(candidate =>
            {
                var identitySource = !string.IsNullOrWhiteSpace(candidate.DeezerId)
                    ? DeezerSource
                    : source;
                var identityTrackId = !string.IsNullOrWhiteSpace(candidate.DeezerId)
                    ? candidate.DeezerId
                    : candidate.TrackSourceId;
                return new LibraryRepository.LibraryExistenceInput(
                    candidate.Isrc,
                    candidate.Title,
                    candidate.Artist,
                    candidate.DurationMs,
                    identitySource,
                    identityTrackId,
                    candidate.Album,
                    candidate.Explicit);
            })
            .ToList();
        var identities = await WatchlistPerformanceMeasurement.TimeAsync("batch_identity_lookup", () => _libraryRepository.ResolveLocalTrackIdentitiesAsync(
            inputs,
            cancellationToken,
            audioVariant: "stereo_preferred"));
        var existingByTrackId = (await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchTrackStatusesAsync(
                source,
                sourceId,
                cancellationToken)))
            .Where(static status => !string.IsNullOrWhiteSpace(status.TrackSourceId))
            .GroupBy(static status => status.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var existingLocalIds = existingByTrackId.Values
            .Where(static status => status.LocalTrackId is > 0)
            .Select(static status => status.LocalTrackId!.Value)
            .Distinct()
            .ToList();
        var existingPaths = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetTrackPrimaryFilePathsAsync(existingLocalIds, cancellationToken));
        var localTrackCount = 0;
        var verifications = new List<PlaylistWatchTrackVerification>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            var identity = await WatchlistPerformanceMeasurement.TimeAsync("ambiguity_resolution", () => _localIdentityResolver.ResolveAsync(
                inputs[index],
                identities[index],
                cancellationToken));
            existingByTrackId.TryGetValue(candidates[index].TrackSourceId, out var existing);
            var existingFileExists = existing?.LocalTrackId is > 0
                && existingPaths.TryGetValue(existing.LocalTrackId.Value, out var existingPath)
                && File.Exists(existingPath);
            if (ShouldPreserveVerifiedLocalIdentity(existing, identity, existingFileExists, out var preservationReason))
            {
                identity = new LibraryRepository.LocalTrackIdentityResult(
                    existing!.LocalTrackId,
                    "preserved_verified_identity",
                    preservationReason,
                    [existing.LocalTrackId!.Value]);
            }
            var identityStatus = identity.IsAmbiguous
                ? "review"
                : identity.LocalTrackId.HasValue
                    ? "identity_verified"
                    : "missing";
            verifications.Add(new PlaylistWatchTrackVerification(
                    candidates[index].TrackSourceId,
                    identity.LocalTrackId,
                    identityStatus,
                    identity.Reason));
            if (identity.LocalTrackId.HasValue && !identity.IsAmbiguous)
            {
                localTrackCount++;
            }
        }

        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackVerificationsAsync(
            source, sourceId, verifications, cancellationToken));
        return localTrackCount;
    }

    internal static bool ShouldPreserveVerifiedLocalIdentity(
        PlaylistWatchTrackStatusDto? existing,
        LibraryRepository.LocalTrackIdentityResult latest,
        bool existingFileExists,
        out string preservationReason)
    {
        preservationReason = string.Empty;
        if (!existingFileExists
            || existing?.LocalTrackId is not > 0
            || !string.Equals(existing.IdentityStatus, "identity_verified", StringComparison.OrdinalIgnoreCase)
            || latest.IsAmbiguous)
        {
            return false;
        }

        if (!latest.LocalTrackId.HasValue)
        {
            preservationReason =
                "Retained the verified local identity because the indexed audio file still exists and the latest source candidate supplied no stronger contradictory identity.";
            return true;
        }

        if (latest.LocalTrackId.Value == existing.LocalTrackId!.Value)
        {
            return false;
        }

        // A verified identity backed by an existing file may only be replaced when affirmative
        // evidence proves the replacement: the file is gone, the identity is contradictory, or a
        // provably stronger exact identity points elsewhere. A bare different-track rematch is
        // none of those, so the verified fact stands and the conflicting observation is recorded
        // for manual review instead of silently overwriting it.
        preservationReason =
            $"Retained the verified local identity because the indexed audio file still exists; the latest rematch pointed at local track {latest.LocalTrackId.Value} without affirmative evidence of a stronger identity.";
        return true;
    }

    private readonly record struct PreQueueDedupeHandledResult(
        bool Handled,
        int LocalCount,
        int ClaimedCount,
        int BlockedCount,
        int IgnoredCount);

    private static bool IsAvailabilityRecheckWindowActive(
        PlaylistWatchTrackStatusDto status,
        string currentSettingsFingerprint,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(status.Status, UnavailableStatus, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(
                status.UnavailableSettingsFingerprint ?? string.Empty,
                currentSettingsFingerprint,
                StringComparison.Ordinal))
        {
            return false;
        }

        return status.UnavailableNextRecheckUtc.HasValue
            && status.UnavailableNextRecheckUtc.Value > nowUtc;
    }

    private static string BuildUnavailableSettingsFingerprint(QueueWatchOptions options)
    {
        var sourceOrder = options.DownloadEngineOrder?.Engines?
            .Select(static engine => new
            {
                key = engine.Engine?.Trim().ToLowerInvariant() ?? string.Empty,
                enabled = engine.Enabled,
                qualities = engine.Qualities?
                    .Select(static quality => new
                    {
                        key = quality.Quality?.Trim().ToLowerInvariant() ?? string.Empty,
                        enabled = quality.Enabled
                    })
                    .ToList()
            })
            .ToList();
        var payload = JsonSerializer.Serialize(new
        {
            preferredEngine = NormalizePreferredEngine(options.PreferredEngine),
            downloadVariantMode = NormalizeDownloadVariantMode(options.DownloadVariantMode),
            atmosDestinationFolderId = options.AtmosDestinationFolderId,
            candidateIdentityRevision = options.CandidateIdentityRevision ?? PlaylistCandidateContract.ValidationRevision,
            providerReadinessRevision = options.ProviderReadinessRevision ?? string.Empty,
            sourceOrder
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private async Task<string> BuildProviderReadinessRevisionAsync(string source)
    {
        PlatformAuthState? auth = null;
        if (_platformAuthService != null)
        {
            try
            {
                auth = await _platformAuthService.LoadAsync();
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                // A failed readiness read is itself a revision. It must not reuse an unavailable
                // decision produced under a known-good provider state.
            }
        }

        var normalizedSource = NormalizeWatchSource(source);
        var readiness = normalizedSource switch
        {
            SpotifySource => new
            {
                configured = auth?.Spotify != null,
                active = auth?.Spotify?.ActiveAccount ?? string.Empty,
                accountRevision = auth?.Spotify?.Accounts
                    .Where(account => string.Equals(account.Name, auth.Spotify.ActiveAccount, StringComparison.OrdinalIgnoreCase))
                    .Select(account => account.UpdatedAt.ToString("O"))
                    .FirstOrDefault() ?? string.Empty
            },
            BoomplaySource => new
            {
                configured = auth?.Boomplay != null,
                active = auth?.Boomplay?.SessionValid == true ? "valid" : "not_valid",
                accountRevision = auth?.Boomplay?.SavedAt?.ToString("O") ?? BoomplayWatchlistMappingService.MatcherVersion
            },
            AppleSource => new
            {
                configured = auth?.AppleMusic != null,
                active = auth?.AppleMusic?.SessionReady == true ? "ready" : "not_ready",
                accountRevision = auth?.AppleMusic?.SessionLoggedInAt?.ToString("O") ?? string.Empty
            },
            QobuzSource => new
            {
                configured = auth?.Qobuz != null,
                active = auth?.Qobuz?.AuthTokenValid == true ? "valid" : "not_valid",
                accountRevision = auth?.Qobuz?.AccountRefreshedAt?.ToString("O") ?? string.Empty
            },
            TidalSource => new
            {
                configured = auth?.Tidal != null,
                active = auth?.Tidal?.CredentialsValid == true ? "valid" : "not_valid",
                accountRevision = auth?.Tidal?.ValidatedAt?.ToString("O") ?? string.Empty
            },
            DeezerSource or SmartTracklistSource or RecommendationsSource => new
            {
                configured = _deezerClient.LoggedIn,
                active = _deezerClient.LoggedIn ? "logged_in" : "logged_out",
                accountRevision = string.Empty
            },
            _ => new { configured = true, active = "static", accountRevision = string.Empty }
        };
        var payload = JsonSerializer.Serialize(new { source = normalizedSource, readiness });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private async Task<PreQueueDedupeHandledResult> HandlePreQueueDedupeDecisionAsync(
        string source,
        string sourceId,
        WatchIntentTrack track,
        DownloadIntent intent,
        QueueWatchOptions queueOptions,
        DownloadDedupeDecision decision,
        CancellationToken cancellationToken)
    {
        var reasonCode = NormalizeReasonCode(decision.ReasonCode);
        switch (reasonCode)
        {
            case "queue_duplicate":
            case "queue_insert_ignored":
                return await TryHandleQueueDuplicateForWatchlistAsync(
                    source,
                    sourceId,
                    track,
                    intent,
                    queueOptions,
                    decision,
                    cancellationToken);

            case "library_quality_not_higher":
            case "library_duplicate":
                if (!decision.LocalTrackId.HasValue)
                {
                    return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
                }
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                    source,
                    sourceId,
                    new PlaylistWatchTrackVerification(
                        track.TrackId,
                        decision.LocalTrackId,
                        "identity_verified",
                        decision.Message),
                    cancellationToken));
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.ResolvePlaylistWatchMissingTrackAsync(
                    source,
                    sourceId,
                    track.TrackId,
                    cancellationToken));
                return new PreQueueDedupeHandledResult(true, 1, 0, 0, 0);

            case "blocklist_match":
                await TryPersistWatchTrackIgnoreAsync(source, sourceId, track, cancellationToken);
                await TryMarkWatchTrackStatusAsync(source, sourceId, track.TrackId, "blocked", cancellationToken);
                return new PreQueueDedupeHandledResult(true, 0, 0, 1, 1);

            default:
                return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
        }
    }

    private async Task<int> RecoverInvalidPendingWatchClaimsAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var pendingClaims = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchDownloadClaimsForPlaylistAsync(
            source,
            sourceId,
            status: "pending",
            cancellationToken));
        return await RecoverInvalidPendingWatchClaimsAsync(pendingClaims, cancellationToken);
    }

    public async Task<int> RecoverInvalidPendingWatchClaimsAsync(CancellationToken cancellationToken = default)
    {
        var pendingClaims = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetAllPlaylistWatchDownloadClaimsAsync("pending", cancellationToken));
        var recovered = await RecoverInvalidPendingWatchClaimsAsync(pendingClaims, cancellationToken);
        recovered += await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.ReopenOrphanedQueuedPlaylistWatchMissingTracksAsync(cancellationToken));
        recovered += await RecoverRemovedQueueOwnershipAsync(cancellationToken);
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.DeleteTerminalPlaylistWatchDownloadClaimsOlderThanAsync(
            DateTimeOffset.UtcNow.AddDays(-30),
            cancellationToken));
        return recovered;
    }

    /// <summary>
    /// Startup form of removed-queue reconciliation: every queue-owned ledger row
    /// ('queued' or 'failed', any recorded error) whose queue row no longer exists
    /// has had its ownership removed — by a clear route, by a clear interrupted by
    /// process exit, or before clear coordination existed. Those uuids are removed
    /// from Watchlist ownership and their still-absent tracks return to 'missing',
    /// except uuids with live finalization, whose pending claims belong to the
    /// finalization outbox sweep. Rows backed by a live queue item are untouched,
    /// so genuine current failures keep their 'failed' presentation.
    /// </summary>
    private async Task<int> RecoverRemovedQueueOwnershipAsync(CancellationToken cancellationToken)
    {
        var candidateUuids = await WatchlistPerformanceMeasurement.TimeAsync(
            "ledger_read",
            () => _libraryRepository.GetStaleOwnershipPlaylistWatchMissingTrackQueueUuidsAsync(cancellationToken));
        if (candidateUuids.Count == 0)
        {
            return 0;
        }

        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var liveStatuses = await queueRepository.GetLiveQueueUuidStatusesAsync(candidateUuids, cancellationToken);
        var removedUuids = candidateUuids
            .Where(uuid => !liveStatuses.ContainsKey(uuid))
            .ToList();
        if (removedUuids.Count == 0)
        {
            return 0;
        }

        var activeFinalizationUuids = await WatchlistPerformanceMeasurement.TimeAsync(
            "ledger_read",
            () => _libraryRepository.GetActiveFinalizationQueueUuidsAsync(removedUuids, cancellationToken));
        var abandonedUuids = removedUuids
            .Except(activeFinalizationUuids, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (abandonedUuids.Count == 0)
        {
            return 0;
        }

        return await WatchlistPerformanceMeasurement.TimeAsync(
            "ledger_mutation",
            () => _libraryRepository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
                abandonedUuids,
                abandonPendingClaims: true,
                cancellationToken));
    }

    private async Task<int> RecoverInvalidPendingWatchClaimsAsync(
        IReadOnlyList<PlaylistWatchDownloadClaimDto> pendingClaims,
        CancellationToken cancellationToken)
    {
        if (pendingClaims.Count == 0)
        {
            return 0;
        }

        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var activeFinalizationUuids = new HashSet<string>(
            await WatchlistPerformanceMeasurement.TimeAsync(
                "ledger_read",
                () => _libraryRepository.GetActiveFinalizationQueueUuidsAsync(
                    pendingClaims.Select(static claim => claim.QueueUuid).ToList(),
                    cancellationToken)),
            StringComparer.OrdinalIgnoreCase);
        var recoveredTrackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in pendingClaims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activeFinalizationUuids.Contains(claim.QueueUuid))
            {
                // Finalization is still pending for this download (its queue row may
                // already have been cleared): the outbox sweep owns the claim and
                // resolves it, so recovery must not abandon it here.
                continue;
            }

            var queueItem = await queueRepository.GetByUuidAsync(claim.QueueUuid, cancellationToken);
            if (queueItem is null)
            {
                // The queue row is gone (cleared, or cleared before an interrupted
                // process stopped): abandon its Watchlist ownership instead of
                // recording a fresh failure for a download the user removed.
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
                    [claim.QueueUuid],
                    abandonPendingClaims: true,
                    cancellationToken));
                recoveredTrackIds.Add(claim.TrackSourceId);
                continue;
            }

            if (IsPendingWatchClaimStillOwnedByQueue(queueItem))
            {
                continue;
            }

            if (IsCompletedQueueStatus(queueItem?.Status))
            {
                var dedupeService = _serviceProvider.GetRequiredService<DownloadDedupeService>();
                var libraryDecision = await dedupeService.CheckLibraryPresenceAsync(
                    BuildDedupeRequest(queueItem!),
                    cancellationToken);
                if (!libraryDecision.Allowed)
                {
                    if (!libraryDecision.LocalTrackId.HasValue)
                    {
                        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                            claim.QueueUuid,
                            claim.Source,
                            claim.SourceId,
                            claim.TrackSourceId,
                            FailedStatus,
                            cancellationToken));
                        await TryMarkWatchTrackStatusAsync(
                            claim.Source,
                            claim.SourceId,
                            claim.TrackSourceId,
                            "missing",
                            cancellationToken);
                        recoveredTrackIds.Add(claim.TrackSourceId);
                        continue;
                    }
                    await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                        claim.QueueUuid,
                        claim.Source,
                        claim.SourceId,
                        claim.TrackSourceId,
                        CompletedStatus,
                        cancellationToken));
                    await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                        claim.Source,
                        claim.SourceId,
                        new PlaylistWatchTrackVerification(
                            claim.TrackSourceId,
                            libraryDecision.LocalTrackId,
                            "identity_verified",
                            libraryDecision.Message),
                        cancellationToken));
                    recoveredTrackIds.Add(claim.TrackSourceId);
                    continue;
                }
            }

            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                claim.QueueUuid,
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                FailedStatus,
                cancellationToken));
            await TryMarkWatchTrackStatusAsync(
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                FailedStatus,
                cancellationToken);
            recoveredTrackIds.Add(claim.TrackSourceId);
        }

        if (recoveredTrackIds.Count > 0 && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Recovered {Count} stale pending watchlist download claim(s).",
                recoveredTrackIds.Count);
        }

        return recoveredTrackIds.Count;
    }

    private static DownloadDedupeRequest BuildDedupeRequest(DownloadQueueItem item)
        => new()
        {
            Isrc = item.Isrc,
            DeezerTrackId = item.DeezerTrackId,
            DeezerAlbumId = item.DeezerAlbumId,
            DeezerArtistId = item.DeezerArtistId,
            SpotifyTrackId = item.SpotifyTrackId,
            SpotifyAlbumId = item.SpotifyAlbumId,
            SpotifyArtistId = item.SpotifyArtistId,
            AppleTrackId = item.AppleTrackId,
            AppleAlbumId = item.AppleAlbumId,
            AppleArtistId = item.AppleArtistId,
            QobuzTrackId = item.QobuzTrackId,
            TidalTrackId = item.TidalTrackId,
            AmazonTrackId = item.AmazonTrackId,
            TrackTitle = item.TrackTitle,
            TrackArtist = item.ArtistName,
            Album = null,
            DurationMs = item.DurationMs,
            DestinationFolderId = item.DestinationFolderId,
            ContentType = item.ContentType
        };

    private async Task<PreQueueDedupeHandledResult> TryHandleQueueDuplicateForWatchlistAsync(
        string source,
        string sourceId,
        WatchIntentTrack track,
        DownloadIntent intent,
        QueueWatchOptions queueOptions,
        DownloadDedupeDecision decision,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(decision.QueueUuid))
        {
            return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
        }

        var queueRepository = _serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var queueItem = await queueRepository.GetByUuidAsync(decision.QueueUuid, cancellationToken);
        if (IsPendingWatchClaimStillOwnedByQueue(queueItem))
        {
            // Claims come only from the missing table: linking an existing queue
            // item as this playlist's claim is allowed only when the track
            // actually holds a missing-table row for this playlist. Without a
            // row there is nothing to claim — the file queues via admission.
            var missingRows = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(
                queueOptions.WatchlistSource ?? string.Empty,
                queueOptions.WatchlistPlaylistId ?? string.Empty,
                cancellationToken);
            if (!missingRows.Any(row => string.Equals(row.TrackSourceId, track.TrackId, StringComparison.OrdinalIgnoreCase)))
            {
                return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
            }

            await TryRecordWatchDownloadClaimsAsync(
                queueOptions,
                track.TrackId,
                new[] { decision.QueueUuid },
                intent.DestinationFolderId,
                cancellationToken);
            return new PreQueueDedupeHandledResult(true, 0, 1, 0, 0);
        }

        if (IsCompletedQueueStatus(queueItem?.Status))
        {
            var dedupeService = _serviceProvider.GetRequiredService<DownloadDedupeService>();
            var libraryDecision = await dedupeService.CheckLibraryPresenceAsync(
                DownloadDedupeService.FromDownloadIntent(
                    intent,
                    blockRules: queueOptions.BlockRules),
                cancellationToken);
            if (!libraryDecision.Allowed)
            {
                if (!libraryDecision.LocalTrackId.HasValue)
                {
                    return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
                }
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                    source,
                    sourceId,
                    new PlaylistWatchTrackVerification(
                        track.TrackId,
                        libraryDecision.LocalTrackId,
                        "identity_verified",
                        libraryDecision.Message),
                    cancellationToken));
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                    decision.QueueUuid,
                    source,
                    sourceId,
                    track.TrackId,
                    CompletedStatus,
                    cancellationToken));
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.ResolvePlaylistWatchMissingTrackAsync(
                    source,
                    sourceId,
                    track.TrackId,
                    cancellationToken));
                return new PreQueueDedupeHandledResult(true, 1, 0, 0, 0);
            }
        }

        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
            decision.QueueUuid,
            source,
            sourceId,
            track.TrackId,
            FailedStatus,
            cancellationToken));
        await TryMarkWatchTrackStatusAsync(source, sourceId, track.TrackId, FailedStatus, cancellationToken);
        return new PreQueueDedupeHandledResult(false, 0, 0, 0, 0);
    }

    internal static bool IsPendingWatchClaimStillOwnedByQueue(
        DownloadQueueItem? queueItem,
        DateTimeOffset? nowUtc = null)
        => DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(
            queueItem,
            nowUtc ?? DateTimeOffset.UtcNow);

    private static bool IsCompletedQueueStatus(string? status)
    {
        var normalized = NormalizeReasonCode(status);
        return normalized is "completed" or "complete";
    }

    private static string NormalizeReasonCode(string? reasonCode)
        => string.IsNullOrWhiteSpace(reasonCode) ? string.Empty : reasonCode.Trim().ToLowerInvariant();

    private static string ResolveReconciliationMessage(QueueWatchResult queueResult)
    {
        if (queueResult.QueuedCount > 0)
        {
            return queueResult.StopReason switch
            {
                WatchQueueStopReason.RunBudget => $"Queued {queueResult.QueuedCount} track(s); run budget reached.",
                _ => $"Queued {queueResult.QueuedCount} missing track(s)."
            };
        }

        if (queueResult.FailedCount > 0)
        {
            return ResolveQueueFailureMessage(queueResult);
        }

        if (queueResult.Deferred)
        {
            return queueResult.StopReason switch
            {
                WatchQueueStopReason.WatchlistDisabled => "Watchlist is disabled.",
                WatchQueueStopReason.DownloadGate => "Waiting for download/enrichment gate to clear.",
                WatchQueueStopReason.RunBudget => "Watchlist run budget reached.",
                WatchQueueStopReason.TrackDeferred => "Track queueing deferred by download gate.",
                _ => "Playlist queue deferred."
            };
        }

        if (queueResult.CompletedCount > 0 && queueResult.FailedCount == 0)
        {
            return "Playlist reconciled; missing tracks were already available, blocked, or claimed.";
        }

        if (queueResult.UnavailableCount > 0 && queueResult.FailedCount == 0)
        {
            return $"{queueResult.UnavailableCount} track(s) unavailable from enabled sources; availability recheck scheduled.";
        }

        return "Playlist reconciled.";
    }

    private static string ResolveQueueFailureMessage(QueueWatchResult queueResult)
    {
        if (!string.IsNullOrWhiteSpace(queueResult.FirstFailureMessage))
        {
            return queueResult.FirstFailureMessage!;
        }

        return queueResult.StopReason switch
        {
            WatchQueueStopReason.SystemicFailure => "Playlist queue stopped because the source returned a systemic failure.",
            WatchQueueStopReason.TrackFailures => "Playlist queue stopped because tracks could not be queued.",
            _ => $"Playlist queue stopped with reason: {queueResult.StopReason}."
        };
    }

    private async Task AddPlaylistWatchHistoryAsync(
        string source,
        string sourceId,
        string? playlistName,
        QueueWatchResult queueResult,
        CancellationToken cancellationToken)
    {
        var status = ResolveWatchHistoryStatus(queueResult);
        var trackCount = queueResult.QueuedCount > 0
            ? queueResult.QueuedCount
            : queueResult.CompletedCount + queueResult.FailedCount + queueResult.UnavailableCount;
        if (trackCount <= 0 && !queueResult.Deferred)
        {
            return;
        }

        await _watchlistHistory.RecordAsync(
            new WatchlistHistoryWrite(
                source,
                PlaylistWatchType,
                sourceId,
                WatchlistHistoryService.PlaylistItemKey(source, sourceId),
                string.IsNullOrWhiteSpace(playlistName) ? "Playlist" : playlistName,
                PlaylistWatchType,
                Math.Max(0, trackCount),
                status,
                ArtistName: null,
                _activePlaylistCheckRun.Value?.Id),
            cancellationToken);
    }

    private async Task AddPlaylistWatchHistoryStageAsync(
        string source,
        string sourceId,
        string? playlistName,
        int trackCount,
        WatchlistHistoryStatus status,
        CancellationToken cancellationToken,
        long? runId = null)
    {
        // A playlist check run is the durable aggregate for events raised while that
        // check is in flight. Writing the same stage again as a legacy row would
        // recreate the repeated, context-free rows this history surface replaces.
        if (_activePlaylistCheckRun.Value is not null)
        {
            return;
        }

        await _watchlistHistory.RecordAsync(
            new WatchlistHistoryWrite(
                source,
                PlaylistWatchType,
                sourceId,
                WatchlistHistoryService.PlaylistItemKey(source, sourceId),
                string.IsNullOrWhiteSpace(playlistName) ? "Playlist" : playlistName,
                PlaylistWatchType,
                Math.Max(0, trackCount),
                status,
                ArtistName: null,
                runId),
            cancellationToken);
    }

    private static WatchlistHistoryStatus ResolveWatchHistoryStatus(QueueWatchResult queueResult)
    {
        if (queueResult.Deferred)
        {
            return ResolveQueueStopHistoryStatus(queueResult.StopReason);
        }

        if (queueResult.FailedCount > 0)
        {
            return ResolveQueueStopHistoryStatus(queueResult.StopReason);
        }

        if (queueResult.UnavailableCount > 0)
        {
            return WatchlistHistoryStatus.Unavailable;
        }

        if (queueResult.QueuedCount > 0)
        {
            return WatchlistHistoryStatus.Queued;
        }

        return WatchlistHistoryStatus.Completed;
    }

    private static WatchlistHistoryStatus ResolveQueueStopHistoryStatus(WatchQueueStopReason stopReason)
        => stopReason switch
        {
            WatchQueueStopReason.WatchlistDisabled => WatchlistHistoryStatus.WatchlistDisabled,
            WatchQueueStopReason.DownloadGate => WatchlistHistoryStatus.TrackQueueDeferred,
            WatchQueueStopReason.RunBudget => WatchlistHistoryStatus.QueueBudgetReached,
            WatchQueueStopReason.TrackDeferred => WatchlistHistoryStatus.TrackQueueDeferred,
            WatchQueueStopReason.SystemicFailure => WatchlistHistoryStatus.SourceFailure,
            WatchQueueStopReason.TrackFailures => WatchlistHistoryStatus.Failed,
            _ => WatchlistHistoryStatus.Deferred
        };

    private static string ResolveQueueStopStatus(WatchQueueStopReason stopReason)
        => stopReason switch
        {
            WatchQueueStopReason.WatchlistDisabled => "watchlist_disabled",
            WatchQueueStopReason.DownloadGate => "media_sync_deferred_queue_active",
            WatchQueueStopReason.RunBudget => "queue_budget_reached",
            WatchQueueStopReason.TrackDeferred => "track_queue_deferred",
            WatchQueueStopReason.SystemicFailure => "source_failure",
            WatchQueueStopReason.TrackFailures => FailedStatus,
            _ => "deferred"
        };

    [SuppressMessage("Major Code Smell", "S107", Justification = "State touch requires explicit persisted fields to avoid accidental partial updates.")]
    public async Task UpdatePlaylistStateAsync(
        string source,
        string sourceId,
        int? trackCount,
        string? snapshotId,
        WatchlistPlaylistState state,
        string? lastRunMessage,
        DateTimeOffset? nextAttemptUtc,
        int? consecutiveFailures,
        CancellationToken cancellationToken,
        bool touchLastChecked = true)
    {
        await _watchlistState.TransitionPlaylistAsync(
            new WatchlistPlaylistStateTransition(
                source,
                sourceId,
                state,
                lastRunMessage,
                trackCount,
                snapshotId,
                nextAttemptUtc,
                consecutiveFailures,
                touchLastChecked),
            cancellationToken);
    }

    public async Task<IReadOnlyList<PlaylistTrackCandidate>> GetPlaylistTrackCandidatesAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedSource = NormalizeWatchSource(source);
        var normalizedSourceId = (sourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSource) || string.IsNullOrWhiteSpace(normalizedSourceId))
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        if (!_libraryRepository.IsConfigured)
        {
            return (await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(normalizedSource, normalizedSourceId, ResolveSnapshotTrackLimit(), cancellationToken))).Candidates;
        }

        var isMonitored = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.IsPlaylistWatchlistedAsync(normalizedSource, normalizedSourceId, cancellationToken));
        if (!isMonitored)
        {
            return (await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(normalizedSource, normalizedSourceId, ResolveSnapshotTrackLimit(), cancellationToken))).Candidates;
        }

        var settings = _settingsService.LoadSettings();
        if (!settings.WatchUseSnapshotIdChecking)
        {
            return (await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(normalizedSource, normalizedSourceId, ResolveSnapshotTrackLimit(), cancellationToken))).Candidates;
        }

        var watchState = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchStateAsync(normalizedSource, normalizedSourceId, cancellationToken));
        var currentSnapshotId = NormalizeSnapshotId(watchState?.SnapshotId);
        if (string.IsNullOrWhiteSpace(currentSnapshotId)
            && (string.Equals(normalizedSource, QobuzSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedSource, TidalSource, StringComparison.OrdinalIgnoreCase)))
        {
            return (await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(normalizedSource, normalizedSourceId, ResolveSnapshotTrackLimit(), cancellationToken))).Candidates;
        }

        var cached = await WatchlistPerformanceMeasurement.TimeAsync("cache_lookup", () => _libraryRepository.GetPlaylistTrackCandidateCacheAsync(normalizedSource, normalizedSourceId, cancellationToken));
        if (cached is not null)
        {
            var cachedSnapshotId = NormalizeSnapshotId(cached.SnapshotId);
            if (string.Equals(cachedSnapshotId, currentSnapshotId, StringComparison.Ordinal))
            {
                var cachedCandidates = TryDeserializePlaylistTrackCandidates(cached.CandidatesJson);
                var providerReadinessRevision = await BuildProviderReadinessRevisionAsync(normalizedSource);
                if (PlaylistCandidateContract.IsReusableCache(
                        normalizedSource,
                        cached.SchemaVersion,
                        cachedCandidates,
                        watchState?.TrackCount,
                        cached.IsComplete,
                        cached.SourceItemsObserved)
                    && string.Equals(cached.ProviderReadinessRevision, providerReadinessRevision, StringComparison.Ordinal))
                {
                    return cachedCandidates!;
                }

                _logger.LogWarning("Playlist candidate cache is incomplete or invalid. Regenerating for Source:SourceId.");
            }
        }

        var freshSnapshot = await WatchlistPerformanceMeasurement.TimeAsync("snapshot_expand", () => FetchLivePlaylistSnapshotAsync(normalizedSource, normalizedSourceId, ResolveSnapshotTrackLimit(), cancellationToken));
        var freshCandidates = freshSnapshot.Candidates;
        var freshComplete = freshSnapshot.IsComplete
                            && freshCandidates.All(candidate => PlaylistCandidateContract.IsResolvable(normalizedSource, candidate));
        if (!freshComplete)
        {
            return [];
        }
        var providerRevision = await BuildProviderReadinessRevisionAsync(normalizedSource);
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistTrackCandidateCacheAsync(
            normalizedSource,
            normalizedSourceId,
            freshSnapshot.SnapshotId ?? currentSnapshotId,
            JsonSerializer.Serialize(freshCandidates),
            PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision(normalizedSource, freshCandidates),
            providerRevision,
            isComplete: true,
            cancellationToken,
            sourceItemsObserved: freshSnapshot.SourceItemsObserved ?? freshCandidates.Count));
        return freshCandidates;
    }

    /// <summary>
    /// Resolves a single Spotify track ID to its name/artwork directly. Used for
    /// blocked-track display when neither the playlist candidate cache nor the
    /// watch-track ledger still knows the track (e.g. it rotated out of a daily
    /// playlist after being ignored).
    /// </summary>
    public async Task<PlaylistTrackCandidate?> ResolveSpotifyTrackCandidateByIdAsync(
        string trackSourceId,
        CancellationToken cancellationToken)
    {
        var trackId = trackSourceId?.Trim() ?? string.Empty;
        if (trackId.Length == 0 || _spotifyMetadataService is null)
        {
            return null;
        }

        try
        {
            var metadata = await _spotifyMetadataService.FetchByUrlAsync(
                $"https://open.spotify.com/track/{Uri.EscapeDataString(trackId)}",
                cancellationToken);
            if (metadata is null || string.IsNullOrWhiteSpace(metadata.Name))
            {
                return null;
            }

            return new PlaylistTrackCandidate(
                trackId,
                null,
                metadata.Name,
                metadata.Subtitle ?? string.Empty,
                string.Empty,
                null,
                metadata.DurationMs,
                null,
                [],
                CoverUrl: metadata.ImageUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Spotify track resolution by ID failed for blocked-track display.");
            return null;
        }
    }

    public async Task<IReadOnlyList<PlaylistTrackCandidate>> GetCachedPlaylistTrackCandidatesAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedSource = NormalizeWatchSource(source);
        var normalizedSourceId = (sourceId ?? string.Empty).Trim();
        if (!_libraryRepository.IsConfigured
            || string.IsNullOrWhiteSpace(normalizedSource)
            || string.IsNullOrWhiteSpace(normalizedSourceId))
        {
            return [];
        }

        var cached = await WatchlistPerformanceMeasurement.TimeAsync("cache_lookup", () => _libraryRepository.GetPlaylistTrackCandidateCacheAsync(
            normalizedSource,
            normalizedSourceId,
            cancellationToken));
        if (cached == null)
        {
            return [];
        }
        var candidates = TryDeserializePlaylistTrackCandidates(cached.CandidatesJson);
        var providerReadinessRevision = await BuildProviderReadinessRevisionAsync(normalizedSource);
        return PlaylistCandidateContract.IsReusableCache(
                   normalizedSource,
                   cached.SchemaVersion,
                   candidates,
                   expectedTrackCount: null,
                   cached.IsComplete,
                   cached.SourceItemsObserved)
               && string.Equals(cached.ProviderReadinessRevision, providerReadinessRevision, StringComparison.Ordinal)
            ? candidates!
            : [];
    }

    private async Task<LivePlaylistSnapshot> FetchLivePlaylistSnapshotAsync(
        string normalizedSource,
        string normalizedSourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        if (!_sourceAdapters.TryGetValue(normalizedSource, out var adapter))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        return await adapter.FetchAsync(normalizedSourceId, maxCandidates, cancellationToken);
    }

    private async Task<LivePlaylistSnapshot> FetchLivePlaylistHeadAsync(
        string normalizedSource,
        string normalizedSourceId,
        CancellationToken cancellationToken)
    {
        if (!_sourceAdapters.TryGetValue(normalizedSource, out var adapter))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(), new LivePlaylistSnapshotMetadata(IsComplete: false));
        }

        var metadata = await adapter.FetchHeadAsync(normalizedSourceId, cancellationToken);

        return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(), metadata with { IsComplete = false });
    }

    /// <summary>
    /// Read-only, side-effect-free playlist head fetch. This is the only part of reconciliation that
    /// is safe to run concurrently, so the platform snapshot phase fans out over this method while
    /// everything that mutates state stays strictly serial. It performs no database writes, no state
    /// transitions, and no queue work.
    /// </summary>
    public async Task<PlaylistHeadSnapshot> FetchPlaylistHeadAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedSource = NormalizeWatchSource(source);
        var normalizedSourceId = (sourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSource) || string.IsNullOrWhiteSpace(normalizedSourceId))
        {
            return new PlaylistHeadSnapshot(
                normalizedSource,
                normalizedSourceId,
                FailureCode: "playlist_source_unavailable");
        }

        var head = await FetchLivePlaylistHeadAsync(normalizedSource, normalizedSourceId, cancellationToken);
        return new PlaylistHeadSnapshot(
            normalizedSource,
            normalizedSourceId,
            head.SnapshotId,
            head.Name,
            head.Description,
            head.ImageUrl,
            head.TrackCount,
            head.IsAuthoritativeEmpty,
            head.CanClearImageUrl,
            head.OwnerName,
            head.FailureCode,
            head.FailureIncidentId,
            head.FailureIsIncidentOrigin, FailureHttpStatusCode: head.FailureHttpStatusCode, RetryAfterUtc: head.RetryAfterUtc);
    }

    private static LivePlaylistSnapshot ToLiveHeadSnapshot(PlaylistHeadSnapshot head)
        => new(
            Array.Empty<PlaylistTrackCandidate>(),
            head.SnapshotId,
            head.Name,
            head.Description,
            head.ImageUrl,
            head.TrackCount,
            IsComplete: false,
            head.IsAuthoritativeEmpty,
            head.CanClearImageUrl,
            head.OwnerName,
            head.FailureCode,
            head.FailureIncidentId,
            head.FailureIsIncidentOrigin, FailureHttpStatusCode: head.FailureHttpStatusCode, RetryAfterUtc: head.RetryAfterUtc);

    /// <summary>
    /// Reads a self-hosted server's playlist for a sync.
    /// <para>
    /// The Library Playlists tab lists playlists that live on Plex, Jellyfin and Navidrome, and
    /// offers a Sync action on each. This is what makes that action able to say anything at all:
    /// the sync engine reads candidates through the source adapter registry, and these three had no
    /// entry, so every attempt reported "no tracks to sync" - indistinguishable from a playlist
    /// that genuinely has none.
    /// </para>
    /// <para>
    /// A server that is not connected yields an empty snapshot rather than throwing, so a sync aimed
    /// at one destination is not failed by an unrelated server being offline.
    /// </para>
    /// </summary>
    private async Task<LivePlaylistSnapshot> GetLibraryServerSnapshotAsync(
        string source,
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveLibraryServerAsync(source);
        if (resolved is null)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        var (serverUrl, serverCredential, serverUser) = resolved.Value;
        var kind = source;

        try
        {
            var candidates = kind switch
            {
                LibraryServerJellyfinSource => await GetJellyfinServerCandidatesAsync(
                    (Url: serverUrl, ApiKey: serverCredential, UserId: serverUser),
                    sourceId,
                    maxCandidates,
                    cancellationToken),
                LibraryServerNavidromeSource => await GetNavidromeServerCandidatesAsync(
                    (Url: serverUrl, Username: serverCredential, Password: serverUser),
                    sourceId,
                    maxCandidates,
                    cancellationToken),
                _ => await GetPlexServerCandidatesAsync(
                    (Url: serverUrl, Token: serverCredential),
                    sourceId,
                    maxCandidates,
                    cancellationToken),
            };

            return BuildLivePlaylistSnapshot(candidates);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Reading a {Source} playlist for a sync failed.", source);
            // An unreadable playlist is not an empty one. Reporting empty would make a mirror pass
            // treat the destination as holding nothing and delete it.
            return BuildLivePlaylistSnapshot(
                Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false));
        }
    }

    /// <summary>
    /// The head read used to decide whether a monitored playlist has changed. There is no cheap
    /// equivalent for a self-hosted server, so this reports no snapshot id and the caller falls back
    /// to comparing the full membership, which is correct if less efficient.
    /// </summary>
    private Task<LivePlaylistSnapshotMetadata> GetLibraryServerSnapshotHeadAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
        => Task.FromResult(new LivePlaylistSnapshotMetadata(SnapshotId: null, IsComplete: false));

    /// <summary>
    /// The credentials for one self-hosted server, or null when it is not connected. Returned as a
    /// tuple because the three servers need different credential triples.
    /// </summary>
    private async Task<(string, string, string)?> ResolveLibraryServerAsync(string source)
    {
        if (_platformAuthService is null)
        {
            return null;
        }

        var state = await _platformAuthService.LoadAsync();
        return source.ToLowerInvariant() switch
        {
            LibraryServerJellyfinSource when !string.IsNullOrWhiteSpace(state.Jellyfin?.Url)
                                                && !string.IsNullOrWhiteSpace(state.Jellyfin.ApiKey)
                => (state.Jellyfin.Url, state.Jellyfin.ApiKey, state.Jellyfin.UserId ?? string.Empty),
            LibraryServerNavidromeSource when !string.IsNullOrWhiteSpace(state.Navidrome?.Url)
                                                && !string.IsNullOrWhiteSpace(state.Navidrome.Username)
                                                && !string.IsNullOrWhiteSpace(state.Navidrome.Password)
                => (state.Navidrome.Url, state.Navidrome.Username, state.Navidrome.Password),
            LibraryServerPlexSource when !string.IsNullOrWhiteSpace(state.Plex?.Url)
                                              && !string.IsNullOrWhiteSpace(state.Plex.Token)
                => (state.Plex.Url, state.Plex.Token, string.Empty),
            _ => null,
        };
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> GetPlexServerCandidatesAsync(
        (string Url, string Token) connection,
        string playlistId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var client = new PlexApiClient(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PlexApiClient>.Instance,
            _httpClientFactory.CreateClient("PlexApiClient"));
        var playlist = await client.GetPlaylistAsync(connection.Url, connection.Token, playlistId, cancellationToken);
        if (playlist is null)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        var items = await client.GetPlaylistItemsDetailedAsync(connection.Url, connection.Token, playlist, cancellationToken);
        return items.Tracks
            .Where(track => !string.IsNullOrWhiteSpace(track.Id))
            .Take(maxCandidates > 0 ? maxCandidates : int.MaxValue)
            .Select(track => new PlaylistTrackCandidate(
                track.Id!,
                null,
                track.Title ?? "Unknown",
                track.Artist ?? "Unknown",
                track.Album ?? "Unknown",
                null,
                (int?)track.DurationMs,
                null,
                Array.Empty<string>()))
            .ToList();
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> GetJellyfinServerCandidatesAsync(
        (string Url, string ApiKey, string UserId) connection,
        string playlistId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var client = new JellyfinApiClient(_httpClientFactory.CreateClient("JellyfinApiClient"));
        var items = await client.GetPlaylistItemsAsync(
            connection.Url, connection.ApiKey, connection.UserId, playlistId, cancellationToken);
        return items
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .Take(maxCandidates > 0 ? maxCandidates : int.MaxValue)
            .Select(item => new PlaylistTrackCandidate(
                item.Id!,
                null,
                item.Name ?? "Unknown",
                item.Artists is { Count: > 0 } ? string.Join(", ", item.Artists) : "Unknown",
                item.Album ?? "Unknown",
                null,
                item.RunTimeTicks is null ? null : (int)(item.RunTimeTicks.Value / 10_000),
                null,
                Array.Empty<string>()))
            .ToList();
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> GetNavidromeServerCandidatesAsync(
        (string Url, string Username, string Password) connection,
        string playlistId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var client = new NavidromeApiClient(
            _httpClientFactory.CreateClient("NavidromeApiClient"));
        var (playlist, tracks) = await client.GetPlaylistWithTracksAsync(
            connection.Url, connection.Username, connection.Password, playlistId, cancellationToken);
        if (playlist is null)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        return tracks
            .Take(maxCandidates > 0 ? maxCandidates : int.MaxValue)
            .Select(track => new PlaylistTrackCandidate(
                track.Id,
                // Navidrome's playlist row carries no ISRC, so the track is matched on title and
                // artist rather than on recording identity. Recorded as absent rather than guessed.
                null,
                track.Title ?? "Unknown",
                string.IsNullOrWhiteSpace(track.Artist) ? "Unknown" : track.Artist,
                string.IsNullOrWhiteSpace(playlist.Name) ? "Unknown" : playlist.Name,
                null,
                track.DurationMs,
                null,
                Array.Empty<string>()))
            .ToList();
    }

    private IReadOnlyDictionary<string, IPlaylistSourceAdapter> CreateSourceAdapters()
        => new Dictionary<string, IPlaylistSourceAdapter>(StringComparer.OrdinalIgnoreCase)
        {
            // The three self-hosted servers. The Library Playlists tab lists THEIR playlists and
            // offers a Sync action on each, but without an adapter here the candidate lookup had
            // nothing to read and every sync reported "the playlist has no tracks to sync" - which
            // is indistinguishable from a playlist that really is empty.
            [LibraryServerPlexSource] = new PlaylistSourceAdapter(
                LibraryServerPlexSource,
                (id, max, token) => GetLibraryServerSnapshotAsync(LibraryServerPlexSource, id, max, token),
                (id, token) => GetLibraryServerSnapshotHeadAsync(LibraryServerPlexSource, id, token)),
            [LibraryServerJellyfinSource] = new PlaylistSourceAdapter(
                LibraryServerJellyfinSource,
                (id, max, token) => GetLibraryServerSnapshotAsync(LibraryServerJellyfinSource, id, max, token),
                (id, token) => GetLibraryServerSnapshotHeadAsync(LibraryServerJellyfinSource, id, token)),
            [LibraryServerNavidromeSource] = new PlaylistSourceAdapter(
                LibraryServerNavidromeSource,
                (id, max, token) => GetLibraryServerSnapshotAsync(LibraryServerNavidromeSource, id, max, token),
                (id, token) => GetLibraryServerSnapshotHeadAsync(LibraryServerNavidromeSource, id, token)),
            [SpotifySource] = new PlaylistSourceAdapter(
                SpotifySource,
                GetSpotifyPlaylistSnapshotAsync,
                GetSpotifySnapshotHeadAsync),
            [DeezerSource] = new PlaylistSourceAdapter(
                DeezerSource,
                GetDeezerSnapshotAsync,
                GetDeezerSnapshotHeadAsync),
            [SmartTracklistSource] = new PlaylistSourceAdapter(
                SmartTracklistSource,
                async (id, _, token) => await GetSmartTracklistSnapshotAsync(id, token),
                GetSmartTracklistSnapshotHeadAsync),
            [AppleSource] = new PlaylistSourceAdapter(
                AppleSource,
                GetAppleSnapshotAsync,
                GetAppleSnapshotHeadAsync),
            [BoomplaySource] = new PlaylistSourceAdapter(
                BoomplaySource,
                GetBoomplaySnapshotAsync,
                GetBoomplaySnapshotHeadAsync),
            [AudiomackSource] = new PlaylistSourceAdapter(
                AudiomackSource,
                GetAudiomackSnapshotAsync,
                GetAudiomackSnapshotHeadAsync),
            [RecommendationsSource] = new PlaylistSourceAdapter(
                RecommendationsSource,
                async (id, _, token) => BuildLivePlaylistSnapshot(await GetRecommendationTrackCandidatesAsync(id, token)),
                static (_, _) => Task.FromResult(new LivePlaylistSnapshotMetadata())),
            [YouTubeMusicSource] = new PlaylistSourceAdapter(
                YouTubeMusicSource, GetYouTubeMusicSnapshotAsync, GetYouTubeMusicSnapshotHeadAsync),
            [QobuzSource] = new PlaylistSourceAdapter(
                QobuzSource,
                GetQobuzSnapshotAsync,
                GetQobuzSnapshotHeadAsync),
            [TidalSource] = new PlaylistSourceAdapter(
                TidalSource,
                GetTidalSnapshotAsync,
                GetTidalSnapshotHeadAsync)
        };

    private async Task<LivePlaylistSnapshotMetadata> GetSpotifySnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (IsSpotifyHomeTrendingSourceId(sourceId))
        {
            // Virtual browse feed, not a playlist object: the playlist metadata endpoint
            // cannot answer for it, but snapshot expansion reads the trending section
            // directly (TryGetSpotifyVirtualPlaylistSnapshotAsync). Report usable feed
            // metadata so head discovery classifies it for expansion instead of failing it.
            return new LivePlaylistSnapshotMetadata(Name: "Trending songs", OwnerName: SpotifyLabel);
        }

        var metadata = await _spotifyMetadataService.FetchPlaylistMetadataAsync(sourceId, cancellationToken);
        if (metadata == null)
        {
            return new LivePlaylistSnapshotMetadata();
        }

        return new LivePlaylistSnapshotMetadata(
            SnapshotId: NormalizeSnapshotId(metadata.SnapshotId),
            Name: EmptyToNull(metadata.Name),
            Description: EmptyToNull(metadata.Subtitle),
            ImageUrl: EmptyToNull(metadata.ImageUrl),
            TrackCount: metadata.TotalTracks,
            CanClearImageUrl: true,
            OwnerName: EmptyToNull(metadata.OwnerName));
    }

    private async Task<LivePlaylistSnapshotMetadata> GetDeezerSnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_deezerClient.LoggedIn)
        {
            return new LivePlaylistSnapshotMetadata();
        }

        var playlist = await _deezerClient.GetPlaylistAsync(sourceId);
        return new LivePlaylistSnapshotMetadata(
            SnapshotId: NormalizeSnapshotId(playlist?.Checksum),
            Name: EmptyToNull(playlist?.Title),
            Description: EmptyToNull(playlist?.Description),
            ImageUrl: EmptyToNull(playlist?.PictureXl ?? playlist?.PictureBig ?? playlist?.PictureMedium ?? playlist?.PictureSmall ?? playlist?.Picture),
            TrackCount: playlist?.NbTracks,
            CanClearImageUrl: true);
    }

    private static Task<LivePlaylistSnapshotMetadata> GetSmartTracklistSnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        _ = sourceId;
        _ = cancellationToken;
        // Strict correctness: no trustworthy native snapshot token exposed.
        // Force candidate expansion path every run for this provider.
        return Task.FromResult(new LivePlaylistSnapshotMetadata());
    }

    private async Task<LivePlaylistSnapshotMetadata> GetAppleSnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return new LivePlaylistSnapshotMetadata();
        }

        if (IsHomeTrendingSourceId(sourceId))
        {
            return await GetAppleHomeTrendingHeadAsync(cancellationToken);
        }

        var storefront = await GetPersistedAppleStorefrontAsync(sourceId, cancellationToken);
        if (string.IsNullOrWhiteSpace(storefront))
        {
            return new LivePlaylistSnapshotMetadata(
                IsComplete: false,
                FailureCode: "apple_storefront_not_persisted");
        }

        using var doc = await _appleCatalogService.GetPlaylistAsync(
            sourceId,
            storefront,
            language: "en-US",
            cancellationToken,
            includeTracks: false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
        {
            return new LivePlaylistSnapshotMetadata();
        }

        var playlist = dataArr[0];
        if (!playlist.TryGetProperty("attributes", out var attributes)
            || attributes.ValueKind != JsonValueKind.Object)
        {
            return new LivePlaylistSnapshotMetadata();
        }

        var versionHash = GetJsonString(attributes, "versionHash");
        var lastModified = GetJsonString(attributes, "lastModifiedDate");
        var trackCount = GetJsonInt(attributes, "trackCount");
        var snapshotId = NormalizeSnapshotId(
            !string.IsNullOrWhiteSpace(versionHash)
                ? versionHash
                : $"{lastModified}|{trackCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "0"}");

        return new LivePlaylistSnapshotMetadata(
            SnapshotId: snapshotId,
            Name: EmptyToNull(GetJsonString(attributes, "name")),
            Description: EmptyToNull(GetJsonString(attributes, "description")),
            ImageUrl: EmptyToNull(ResolveAppleArtworkUrl(attributes)),
            TrackCount: trackCount,
            CanClearImageUrl: true);
    }

    private async Task<LivePlaylistSnapshotMetadata> GetAppleHomeTrendingHeadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (storefront, items) = await LoadAppleHomeTrendingItemsAsync(refresh: false, cancellationToken);
            return new LivePlaylistSnapshotMetadata(
                SnapshotId: BuildAppleHomeTrendingSnapshotId(storefront, items),
                Name: "Trending songs",
                ImageUrl: EmptyToNull(items[0].CoverUrl),
                TrackCount: items.Count,
                IsComplete: true,
                CanClearImageUrl: true,
                OwnerName: "Apple Music");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Apple home trending head fetch failed.");
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "apple_home_trending_unavailable");
        }
    }

    private async Task<string> ResolveAppleHomeTrendingStorefrontAsync(CancellationToken cancellationToken)
    {
        var persisted = await GetPersistedAppleStorefrontAsync(HomeTrendingSourceId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(persisted))
        {
            return persisted;
        }

        var settings = _settingsService.LoadSettings();
        return await _appleCatalogService.ResolveBrowseStorefrontAsync(
            settings.AppleMusic?.Storefront,
            settings.DeezerCountry,
            settings.AppleMusic?.MediaUserToken,
            cancellationToken);
    }

    private async Task<(string Storefront, IReadOnlyList<AppleHomeTrendingItem> Items)> LoadAppleHomeTrendingItemsAsync(
        bool refresh,
        CancellationToken cancellationToken)
    {
        var storefront = await ResolveAppleHomeTrendingStorefrontAsync(cancellationToken);
        try
        {
            return (storefront, await LoadAppleHomeTrendingItemsForStorefrontAsync(storefront, refresh, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (storefront.Equals("us", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }

            // Mirror the browse surface: an unusable market feed falls back to US
            // rather than failing the monitored row outright.
            _logger.LogWarning(ex, "Apple home trending feed unavailable for storefront {Storefront}; falling back to US.", storefront);
            return ("us", await LoadAppleHomeTrendingItemsForStorefrontAsync("us", refresh, cancellationToken));
        }
    }

    private async Task<IReadOnlyList<AppleHomeTrendingItem>> LoadAppleHomeTrendingItemsForStorefrontAsync(
        string storefront,
        bool refresh,
        CancellationToken cancellationToken)
    {
        using var document = await _appleCatalogService.GetBrowsePageAsync(
            "new",
            storefront,
            "en-US",
            cancellationToken,
            refresh,
            static candidate =>
            {
                try
                {
                    return AppleCatalogJsonHelper.MapBrowseSections(candidate.RootElement, categoriesOnly: false)
                        .Any(section => string.Equals(section?["role"]?.GetValue<string>(), "trending", StringComparison.Ordinal)
                            && (section["items"] as System.Text.Json.Nodes.JsonArray)?.Count > 0);
                }
                catch (JsonException)
                {
                    return false;
                }
            });

        var sections = AppleCatalogJsonHelper.MapBrowseSections(document.RootElement, categoriesOnly: false);
        var section = sections
            .OfType<System.Text.Json.Nodes.JsonObject>()
            .FirstOrDefault(candidate => string.Equals(candidate["role"]?.GetValue<string>(), "trending", StringComparison.Ordinal));
        var items = section?["items"] as System.Text.Json.Nodes.JsonArray;
        if (items is null)
        {
            throw new JsonException("Apple Music trending section is unavailable.");
        }

        var mapped = items
            .OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(item => new AppleHomeTrendingItem(
                item["appleId"]?.GetValue<string>() ?? item["id"]?.GetValue<string>() ?? string.Empty,
                item["title"]?.GetValue<string>() ?? string.Empty,
                item["artist"]?.GetValue<string>() ?? item["subtitle"]?.GetValue<string>() ?? string.Empty,
                item["albumName"]?.GetValue<string>() ?? string.Empty,
                EmptyToNull(item["coverUrl"]?.GetValue<string>()),
                EmptyToNull(item["appleUrl"]?.GetValue<string>()),
                item["durationSeconds"]?.GetValue<int?>() ?? 0))
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .ToList();
        if (mapped.Count == 0)
        {
            throw new JsonException("Apple Music trending section is unavailable.");
        }

        return mapped;
    }

    private static string BuildAppleHomeTrendingSnapshotId(string storefront, IReadOnlyList<AppleHomeTrendingItem> items)
    {
        var joinedTrackIds = string.Join('|', items.Select(static item => item.Id.Trim()));
        var payload = $"apple|{HomeTrendingSourceId}|{storefront}|{items.Count}|{joinedTrackIds}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private async Task<LivePlaylistSnapshotMetadata> GetBoomplaySnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return new LivePlaylistSnapshotMetadata();
        }

        BoomplayPlaylistMetadata? playlist;
        try
        {
            playlist = string.Equals(sourceId, "trending-songs", StringComparison.OrdinalIgnoreCase)
                ? await _boomplayMetadataService.GetTrendingSongsAsync(includeTracks: false, cancellationToken)
                : await _boomplayMetadataService.GetPlaylistAsync(sourceId, cancellationToken);
        }
        catch (BoomplaySourceException ex)
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: ex.FailureCode);
        }
        if (playlist == null)
        {
            return new LivePlaylistSnapshotMetadata();
        }

        var joinedTrackIds = playlist.TrackIds.Count == 0
            ? string.Empty
            : string.Join('|', playlist.TrackIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Select(static id => id.Trim()));
        var hashPayload = $"{playlist.Id}|{playlist.TrackIds.Count}|{joinedTrackIds}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashPayload)));

        return new LivePlaylistSnapshotMetadata(
            SnapshotId: NormalizeSnapshotId(hash),
            Name: EmptyToNull(playlist.Title),
            Description: EmptyToNull(playlist.Description),
            ImageUrl: EmptyToNull(playlist.ImageUrl),
            TrackCount: playlist.TrackIds.Count > 0 ? playlist.TrackIds.Count : (int?)null,
            CanClearImageUrl: true);
    }

    /// <summary>
    /// Builds a provider snapshot while enforcing the shared snapshot ceiling. Providers keep
    /// their own page size and simply stop collecting once <paramref name="maxCandidates"/> is
    /// reached; the provider's real total is preserved so the result is recognisably truncated
    /// rather than silently short, and truncation is never reported as a provider failure.
    /// </summary>
    private static LivePlaylistSnapshot BuildPlaylistSnapshot(
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        int? providerTrackCount,
        LivePlaylistSnapshotMetadata? metadata = null,
        int? SourceItemsObserved = null)
    {
        var reported = providerTrackCount ?? candidates.Count;
        var wasTruncated = reported > candidates.Count;
        var baseMetadata = metadata ?? new LivePlaylistSnapshotMetadata();
        return BuildLivePlaylistSnapshot(
            candidates,
            baseMetadata with
            {
                TrackCount = reported,
                IsComplete = baseMetadata.IsComplete && !wasTruncated,
                SourceItemsObserved = SourceItemsObserved
            });
    }

    private static LivePlaylistSnapshot BuildLivePlaylistSnapshot(
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        LivePlaylistSnapshotMetadata? metadata = null)
    {
        metadata ??= new LivePlaylistSnapshotMetadata();
        return new(
            candidates,
            NormalizeSnapshotId(metadata.SnapshotId),
            EmptyToNull(metadata.Name),
            EmptyToNull(metadata.Description),
            EmptyToNull(metadata.ImageUrl),
            metadata.TrackCount ?? candidates.Count,
            metadata.IsComplete,
            metadata.IsAuthoritativeEmpty,
            metadata.CanClearImageUrl,
            EmptyToNull(metadata.OwnerName),
            EmptyToNull(metadata.FailureCode),
            EmptyToNull(metadata.FailureIncidentId),
            metadata.FailureIsIncidentOrigin,
            metadata.SourceItemsObserved, metadata.FailureHttpStatusCode, metadata.RetryAfterUtc);
    }

    private static IReadOnlyList<PlaylistTrackCandidate>? TryDeserializePlaylistTrackCandidates(string candidatesJson)
    {
        using var parseTiming = WatchlistPerformanceMeasurement.Current?.Measure("cache_deserialize");
        WatchlistPerformanceMeasurement.Current?.Increment("candidate_cache_parses");
        if (string.IsNullOrWhiteSpace(candidatesJson))
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        try
        {
            var candidates = JsonSerializer.Deserialize<List<PlaylistTrackCandidate>>(candidatesJson);
            return candidates is null
                ? Array.Empty<PlaylistTrackCandidate>()
                : (IReadOnlyList<PlaylistTrackCandidate>)candidates;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? NormalizeSnapshotId(string? snapshotId)
    {
        return string.IsNullOrWhiteSpace(snapshotId) ? null : snapshotId.Trim();
    }

    /// <summary>
    /// The single source of the maximum snapshot size, shared by every supported platform. Provider
    /// page sizes stay independent of this value: providers keep requesting their own valid page
    /// size and simply stop paging once this many candidates are held. A playlist larger than the
    /// limit is snapshotted partially and reconciled as incomplete rather than as a source failure.
    /// </summary>
    private int ResolveSnapshotTrackLimit()
    {
        try
        {
            var configured = _settingsService.LoadSettings().PlaylistSnapshotTrackLimit;
            return configured > 0
                ? configured
                : DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings.DefaultPlaylistSnapshotTrackLimit;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Falling back to the default playlist snapshot track limit.");
            return DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings.DefaultPlaylistSnapshotTrackLimit;
        }
    }

    private static bool IsStreamingPlaylistArtworkSource(string source)
    {
        return string.Equals(source, SpotifySource, StringComparison.OrdinalIgnoreCase)
               || string.Equals(source, DeezerSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, AppleSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, BoomplaySource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, AudiomackSource, StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, TidalSource, StringComparison.OrdinalIgnoreCase)
               || string.Equals(source, QobuzSource, StringComparison.OrdinalIgnoreCase);
    }

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Pagination and partial-failure handling are intentionally explicit for deterministic snapshot behavior.")]
    private async Task<LivePlaylistSnapshot> GetSpotifyPlaylistSnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PlaylistTrackCandidate>();

        var virtualSnapshot = await TryGetSpotifyVirtualPlaylistSnapshotAsync(
            sourceId,
            candidates,
            seen,
            maxCandidates,
            cancellationToken);
        if (virtualSnapshot is not null)
        {
            return virtualSnapshot;
        }

        var metadata = new SpotifyPlaylistPageMetadata(
            null,
            null,
            null,
            null,
            null,
            null);
        var pageSize = Math.Min(100, maxCandidates);
        var offset = 0;
        var sourceItemsConsumed = 0;
        var isComplete = true;
        string? failureCode = null;
        string? failureIncidentId = null;
        var failureIsIncidentOrigin = true;
        var isAuthoritativeEmpty = false;
        var pageCount = 0;
        var seenPageFingerprints = new HashSet<string>(StringComparer.Ordinal);
        var safeSourceId = LogSanitizer.OneLine(sourceId, maxLength: 128);
        var spotifyTrackSource = _settingsService.LoadSettings().SpotifyPlaylistTrackSource;

        while (candidates.Count < maxCandidates)
        {
            if (++pageCount > MaximumProviderPlaylistPages)
            {
                isComplete = false;
                failureCode = "spotify_page_limit_exceeded";
                break;
            }
            SpotifyPlaylistPage? page;
            try
            {
                WatchlistPerformanceMeasurement.Current?.Increment("snapshot_pages_attempted");
                page = await _spotifyMetadataService.FetchPlaylistTrackPageAsync(
                    sourceId,
                    offset,
                    pageSize,
                    spotifyTrackSource,
                    hydrate: false,
                    cancellationToken,
                    forceRefresh: true);
                if (page is { IsComplete: true }) WatchlistPerformanceMeasurement.Current?.Increment("snapshot_pages_succeeded");
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(
                        ex,
                        "Spotify playlist page fetch timed out for playlist {PlaylistId} at offset {Offset}; returning partial snapshot.",
                        safeSourceId,
                        offset);
                }
                isComplete = false;
                failureCode = "spotify_page_timeout";
                break;
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(
                        ex,
                        "Spotify playlist page fetch failed for playlist {PlaylistId} at offset {Offset}; returning partial snapshot.",
                        safeSourceId,
                        offset);
                }
                isComplete = false;
                failureCode = "spotify_page_failed";
                break;
            }

            if (page == null || !page.IsComplete)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(
                        "Spotify playlist page unavailable for playlist {PlaylistId} at offset {Offset}; failure={FailureCode}.",
                        safeSourceId,
                        offset,
                        page?.FailureCode ?? "spotify_page_failed");
                }
                isComplete = false;
                failureCode = page?.FailureCode ?? "spotify_page_failed";
                failureIncidentId = page?.FailureIncidentId;
                failureIsIncidentOrigin = page?.FailureIsIncidentOrigin ?? true;
                break;
            }

            metadata = ApplySpotifyPlaylistPageMetadata(page, metadata);
            sourceItemsConsumed += page.SourceItemCount;

            if (page.SourceItemCount == 0)
            {
                isAuthoritativeEmpty = IsAuthoritativeEmptySpotifyPage(
                    offset,
                    page.SourceItemCount,
                    page.TotalTracks,
                    metadata.TotalTracks);
                if (!isAuthoritativeEmpty)
                {
                    isComplete = false;
                    failureCode = "spotify_page_incomplete";
                }
                break;
            }
            var pageFingerprint = string.Join('|',
                offset,
                page.SourceItemCount,
                page.Tracks.FirstOrDefault()?.Id,
                page.Tracks.LastOrDefault()?.Id);
            if (!seenPageFingerprints.Add(pageFingerprint))
            {
                isComplete = false;
                failureCode = "spotify_repeated_page";
                break;
            }

            isComplete = AddSpotifyPlaylistPageCandidates(page, candidates, seen, maxCandidates, isComplete);

            if (!page.HasMore)
            {
                break;
            }

            if (page.NextOffset <= offset)
            {
                isComplete = false;
                failureCode = "spotify_invalid_next_offset";
                break;
            }
            offset = page.NextOffset;
            if (page.TotalTracks.HasValue && offset >= page.TotalTracks.Value)
            {
                break;
            }
        }

        // The loop also exits when the candidate ceiling is reached. That is an intentional
        // truncation, not the provider falling short, so it must not be reported as an incomplete
        // source and must not carry a failure code.
        var hitSnapshotCeiling = candidates.Count >= maxCandidates;
        if (!hitSnapshotCeiling
            && metadata.TotalTracks.HasValue
            && sourceItemsConsumed < metadata.TotalTracks.Value)
        {
            isComplete = false;
            failureCode = "spotify_source_count_incomplete";
        }
        if (hitSnapshotCeiling)
        {
            isComplete = false;
        }

        return BuildLivePlaylistSnapshot(
            candidates,
            new LivePlaylistSnapshotMetadata(
                SnapshotId: metadata.SnapshotId,
                Name: metadata.Name,
                Description: metadata.Description,
                ImageUrl: metadata.ImageUrl,
                // The provider's own total is preserved so a truncated snapshot is visibly
                // distinguishable from a complete one.
                TrackCount: metadata.TotalTracks ?? candidates.Count,
                // Raw source items, before deduplication, so a playlist that lists the same track
                // twice is not mistaken for a short read.
                SourceItemsObserved: sourceItemsConsumed > 0 ? sourceItemsConsumed : null,
                IsComplete: isComplete,
                IsAuthoritativeEmpty: isAuthoritativeEmpty,
                CanClearImageUrl: true,
                OwnerName: metadata.OwnerName,
                FailureCode: failureCode,
                FailureIncidentId: failureIncidentId,
                FailureIsIncidentOrigin: failureIsIncidentOrigin));
    }

    internal static bool IsAuthoritativeEmptySpotifyPage(
        int offset,
        int pageTrackCount,
        int? pageTotalTracks,
        int? metadataTotalTracks)
        => offset == 0
           && pageTrackCount == 0
           && pageTotalTracks == 0
           && metadataTotalTracks == 0;

    private async Task<LivePlaylistSnapshot?> TryGetSpotifyVirtualPlaylistSnapshotAsync(
        string sourceId,
        List<PlaylistTrackCandidate> candidates,
        HashSet<string> seen,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        if (IsSpotifyHomeTrendingSourceId(sourceId))
        {
            await AddSpotifyHomeTrendingCandidatesAsync(
                candidates,
                seen,
                Math.Min(maxCandidates, SpotifyVirtualPlaylistCandidateLimit),
                cancellationToken);
            return BuildLivePlaylistSnapshot(candidates);
        }

        if (TryGetSpotifyArtistTopTracksSourceId(sourceId, out var artistId))
        {
            await AddSpotifyArtistTopTrackCandidatesAsync(candidates, seen, artistId, cancellationToken);
            return BuildLivePlaylistSnapshot(candidates);
        }

        return null;
    }

    private static SpotifyPlaylistPageMetadata ApplySpotifyPlaylistPageMetadata(
        SpotifyPlaylistPage page,
        SpotifyPlaylistPageMetadata metadata)
    {
        return new SpotifyPlaylistPageMetadata(
            PreferSpotifyPlaylistMetadataValue(metadata.SnapshotId, page.SnapshotId, static value => !string.IsNullOrWhiteSpace(value)),
            PreferSpotifyPlaylistMetadataValue(metadata.Name, page.Name, static value => !SpotifyMetadataService.IsGenericSpotifyPlaylistName(value)),
            PreferSpotifyPlaylistMetadataValue(metadata.Description, page.Description, static value => !string.IsNullOrWhiteSpace(value)),
            PreferSpotifyPlaylistMetadataValue(metadata.ImageUrl, page.ImageUrl, static value => !string.IsNullOrWhiteSpace(value)),
            metadata.TotalTracks is > 0 ? metadata.TotalTracks : page.TotalTracks,
            PreferSpotifyPlaylistMetadataValue(metadata.OwnerName, page.OwnerName, static value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string? PreferSpotifyPlaylistMetadataValue(
        string? current,
        string? candidate,
        Func<string?, bool> isTrusted)
    {
        if (isTrusted(current))
        {
            return current;
        }

        return isTrusted(candidate) ? candidate : current;
    }

    private readonly record struct SpotifyPlaylistPageMetadata(
        string? SnapshotId,
        string? Name,
        string? Description,
        string? ImageUrl,
        int? TotalTracks,
        string? OwnerName);

    private static bool AddSpotifyPlaylistPageCandidates(
        SpotifyPlaylistPage page,
        List<PlaylistTrackCandidate> candidates,
        HashSet<string> seen,
        int maxCandidates,
        bool isComplete)
    {
        foreach (var track in page.Tracks)
        {
            AddSpotifyTrackCandidate(
                seen,
                candidates,
                new SpotifyTrackSeed(
                    track.Id,
                    track.Isrc,
                    track.Name,
                    track.Artists,
                    track.Album,
                    track.ReleaseDate,
                    track.DurationMs,
                    track.Explicit,
                    track.Genres,
                    track.ImageUrl,
                    track.AlbumId));
            if (candidates.Count >= maxCandidates)
            {
                return !page.HasMore
                    && (!page.TotalTracks.HasValue || candidates.Count >= page.TotalTracks.Value);
            }
        }

        return isComplete;
    }

    private async Task AddSpotifyHomeTrendingCandidatesAsync(
        List<PlaylistTrackCandidate> candidates,
        HashSet<string> seen,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var tracks = await _spotifyPathfinderMetadataClient.FetchBrowseSectionTrackSummariesWithBlobAsync(
            SpotifyTrendingSongsSectionUri,
            0,
            maxCandidates,
            cancellationToken);

        foreach (var track in tracks)
        {
            AddSpotifyTrackCandidate(
                seen,
                candidates,
                new SpotifyTrackSeed(
                    track.Id,
                    track.Isrc,
                    track.Name,
                    track.Artists,
                    track.Album,
                    track.ReleaseDate,
                    track.DurationMs,
                    track.Explicit,
                    track.Genres,
                    track.ImageUrl,
                    track.AlbumId));
        }
    }

    private async Task AddSpotifyArtistTopTrackCandidatesAsync(
        List<PlaylistTrackCandidate> candidates,
        HashSet<string> seen,
        string artistId,
        CancellationToken cancellationToken)
    {
        var artistPage = await _spotifyArtistService.GetArtistPageBySpotifyIdAsync(
            artistId,
            artistId,
            forceRefresh: true,
            cancellationToken);

        var topTracks = artistPage?.TopTracks;
        if (topTracks == null)
        {
            return;
        }

        for (var i = 0; i < topTracks.Count; i++)
        {
            var track = topTracks[i];
            AddSpotifyTrackCandidate(
                seen,
                candidates,
                new SpotifyTrackSeed(
                    track.Id,
                    track.Isrc,
                    track.Name,
                    artistPage!.Artist?.Name,
                    track.AlbumName,
                    track.ReleaseDate,
                    track.DurationMs,
                    ExplicitFlag: null,
                    Genres: null,
                    AlbumId: track.AlbumId));
        }
    }

    private static void AddSpotifyTrackCandidate(
        HashSet<string> seen,
        List<PlaylistTrackCandidate> candidates,
        SpotifyTrackSeed seed)
    {
        var normalizedId = (seed.TrackId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedId) || !seen.Add(normalizedId))
        {
            return;
        }

        int? releaseYear = null;
        if (TryParseReleaseYear(seed.ReleaseDate, out var parsedYear))
        {
            releaseYear = parsedYear;
        }

        candidates.Add(new PlaylistTrackCandidate(
            normalizedId,
            string.IsNullOrWhiteSpace(seed.Isrc) ? null : seed.Isrc.Trim(),
            seed.Title?.Trim() ?? string.Empty,
            seed.Artist?.Trim() ?? string.Empty,
            seed.Album?.Trim() ?? string.Empty,
            releaseYear,
            seed.DurationMs,
            seed.ExplicitFlag,
            NormalizeGenres(seed.Genres),
            EmptyToNull(seed.CoverUrl),
            ReleaseIdentity: BuildReleaseIdentity("spotify", seed.AlbumId)));
    }

    private async Task<LivePlaylistSnapshot> GetDeezerSnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_deezerClient.LoggedIn)
        {
            throw new InvalidOperationException("Deezer login is required to read the monitored playlist.");
        }

        var tracks = await _deezerClient.GetPlaylistTracksAsync(sourceId);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PlaylistTrackCandidate>(Math.Min(tracks.Count, maxCandidates));

        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidates.Count >= maxCandidates)
            {
                break;
            }

            if (track.SngId <= 0)
            {
                continue;
            }

            var trackId = track.SngId.ToString();
            if (!seen.Add(trackId))
            {
                continue;
            }

            candidates.Add(new PlaylistTrackCandidate(
                trackId,
                string.IsNullOrWhiteSpace(track.Isrc) ? null : track.Isrc.Trim(),
                track.SngTitle?.Trim() ?? string.Empty,
                track.ArtName?.Trim() ?? string.Empty,
                track.AlbTitle?.Trim() ?? string.Empty,
                ParseFirstYear(track.PhysicalReleaseDate, track.DigitalReleaseDate),
                track.Duration > 0 ? track.Duration * 1000 : null,
                track.ExplicitLyrics,
                Array.Empty<string>(),
                EmptyToNull(BuildDeezerCoverUrl(track.AlbPicture)),
                ReleaseIdentity: BuildReleaseIdentity("deezer", track.AlbId)));
        }

        return BuildPlaylistSnapshot(candidates, tracks.Count, SourceItemsObserved: tracks.Count);
    }

    private sealed record SpotifyTrackSeed(
        string? TrackId,
        string? Isrc,
        string? Title,
        string? Artist,
        string? Album,
        string? ReleaseDate,
        int? DurationMs,
        bool? ExplicitFlag,
        IReadOnlyList<string>? Genres,
        string? CoverUrl = null,
        string? AlbumId = null);

    private async Task<LivePlaylistSnapshot> GetSmartTracklistSnapshotAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (!_deezerClient.LoggedIn)
        {
            throw new InvalidOperationException("Deezer login is required to read the monitored smart tracklist.");
        }

        var playlistData = await GetSmartTracklistWatchDataAsync(sourceId, cancellationToken);
        var candidates = MapWatchIntentTrackCandidates(playlistData?.Tracks);
        return BuildLivePlaylistSnapshot(
            candidates,
            new LivePlaylistSnapshotMetadata(
                Name: playlistData?.Name,
                Description: playlistData?.Description,
                ImageUrl: playlistData?.ImageUrl,
                TrackCount: playlistData?.TrackCount,
                IsComplete: playlistData != null,
                CanClearImageUrl: true));
    }

    private async Task<ApplePlaylistWatchData> GetAppleHomeTrendingWatchDataAsync(
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var (storefront, items) = await LoadAppleHomeTrendingItemsAsync(refresh: true, cancellationToken);
        var tracks = new List<WatchIntentTrack>();
        var position = 0;
        foreach (var item in items.Take(maxCandidates))
        {
            position++;
            var watchTrack = await BuildAppleHomeTrendingWatchTrackAsync(item, storefront, position, cancellationToken);
            if (watchTrack is not null)
            {
                tracks.Add(watchTrack);
            }
        }

        return new ApplePlaylistWatchData(
            "Trending songs",
            null,
            EmptyToNull(items[0].CoverUrl),
            items.Count,
            tracks,
            IsComplete: true);
    }

    private async Task<WatchIntentTrack?> BuildAppleHomeTrendingWatchTrackAsync(
        AppleHomeTrendingItem item,
        string storefront,
        int sourcePosition,
        CancellationToken cancellationToken)
    {
        try
        {
            var settings = _settingsService.LoadSettings();
            using var doc = await _appleCatalogService.GetSongAsync(
                item.Id,
                storefront,
                "en-US",
                cancellationToken,
                settings.AppleMusic?.MediaUserToken);
            if (AppleCatalogJsonHelper.TryGetDataArray(doc.RootElement, out var dataArr)
                && dataArr.GetArrayLength() > 0)
            {
                var hydrated = BuildApplePlaylistWatchTrack(dataArr[0], storefront, item.CoverUrl, sourcePosition);
                if (hydrated is not null
                    && string.Equals(hydrated.TrackId, item.Id, StringComparison.Ordinal))
                {
                    return hydrated;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Apple home trending song hydration failed; using browse metadata.");
        }

        // Browse-item fallback: the chart section itself carries the song identity.
        var intent = new DownloadIntent
        {
            SourceService = AppleSource,
            SourceUrl = !string.IsNullOrWhiteSpace(item.Url)
                ? item.Url
                : $"https://music.apple.com/{storefront}/song/{item.Id}?i={item.Id}",
            AppleId = item.Id,
            Title = item.Title,
            Artist = item.Artist,
            Album = item.AlbumName,
            AlbumArtist = item.Artist,
            Cover = item.CoverUrl ?? string.Empty,
            DurationMs = item.DurationSeconds > 0 ? item.DurationSeconds * 1000 : 0
        };
        return new WatchIntentTrack(item.Id, null, intent, sourcePosition, null);
    }

    private async Task<LivePlaylistSnapshot> GetAppleSnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        ApplePlaylistWatchData? playlistData;
        if (IsHomeTrendingSourceId(sourceId))
        {
            try
            {
                playlistData = await GetAppleHomeTrendingWatchDataAsync(maxCandidates, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Apple home trending snapshot fetch failed.");
                return BuildLivePlaylistSnapshot(
                    Array.Empty<PlaylistTrackCandidate>(),
                    new LivePlaylistSnapshotMetadata(
                        IsComplete: false,
                        FailureCode: "apple_home_trending_unavailable"));
            }
        }
        else
        {
            var storefront = await GetPersistedAppleStorefrontAsync(sourceId, cancellationToken);
            if (string.IsNullOrWhiteSpace(storefront))
            {
                return BuildLivePlaylistSnapshot(
                    Array.Empty<PlaylistTrackCandidate>(),
                    new LivePlaylistSnapshotMetadata(
                        IsComplete: false,
                        FailureCode: "apple_storefront_not_persisted"));
            }

            playlistData = await GetApplePlaylistWatchDataAsync(sourceId, storefront, maxCandidates, cancellationToken);
            if (playlistData is null)
            {
                return BuildLivePlaylistSnapshot(
                    Array.Empty<PlaylistTrackCandidate>(),
                    new LivePlaylistSnapshotMetadata(
                        IsComplete: false,
                        FailureCode: "apple_playlist_unavailable"));
            }
        }

        var candidates = MapWatchIntentTrackCandidates(playlistData.Tracks);
        var declaredTrackCount = playlistData.TrackCount;
        // Stopping at the shared ceiling is an intentional bounded result, so it is separated from
        // a genuinely short or mis-paged read: the former is truncation, the latter a failure.
        var wasTruncated = declaredTrackCount is { } declared
                           && declared > candidates.Count
                           && candidates.Count >= maxCandidates;
        var positionsComplete = candidates
            .Select(static candidate => candidate.SourcePosition)
            .Where(static position => position.HasValue)
            .Select(static position => position!.Value)
            .SequenceEqual(Enumerable.Range(1, candidates.Count));
        var countComplete = wasTruncated
                            || !declaredTrackCount.HasValue
                            || declaredTrackCount.Value <= 0
                            || declaredTrackCount.Value == candidates.Count;
        var isComplete = playlistData.IsComplete
                         && positionsComplete
                         && countComplete;
        return BuildLivePlaylistSnapshot(
            candidates,
            new LivePlaylistSnapshotMetadata(
                Name: playlistData.Name,
                Description: playlistData.Description,
                ImageUrl: playlistData.ImageUrl,
                TrackCount: declaredTrackCount,
                IsComplete: isComplete,
                CanClearImageUrl: true,
                // Apple reports the playlist's own total; candidates may be fewer purely because
                // duplicate entries were collapsed.
                SourceItemsObserved: declaredTrackCount,
                // Truncation must not be reported as a provider failure, so it carries no code.
                FailureCode: isComplete || wasTruncated
                    ? null
                    : "apple_playlist_incomplete"));
    }

    private async Task<LivePlaylistSnapshotMetadata> GetAudiomackSnapshotHeadAsync(
        string sourceId, CancellationToken cancellationToken)
    {
        if (IsHomeTrendingSourceId(sourceId))
        {
            return await GetAudiomackHomeTrendingHeadAsync(cancellationToken);
        }

        AudiomackCollectionDetails? playlist;
        try
        {
            playlist = _audiomackClient is null
                ? null : await _audiomackClient.GetPlaylistByIdAsync(sourceId, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_playlist_unavailable");
        }
        return new LivePlaylistSnapshotMetadata(
            SnapshotId: playlist is null ? null : BuildAudiomackSnapshotId(playlist),
            Name: EmptyToNull(playlist?.Title),
            ImageUrl: EmptyToNull(playlist?.Image),
            TrackCount: playlist?.Tracks.Count,
            IsComplete: playlist is not null,
            OwnerName: EmptyToNull(playlist?.ArtistName),
            FailureCode: playlist is null ? "audiomack_playlist_unavailable" : null);
    }

    private async Task<LivePlaylistSnapshotMetadata> GetAudiomackHomeTrendingHeadAsync(CancellationToken cancellationToken)
    {
        var chart = await FetchAudiomackHomeTrendingSongsAsync(cancellationToken);
        if (chart is null || chart.Value.Songs.Count == 0)
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_home_trending_unavailable");
        }

        var (countryCode, songs) = chart.Value;
        return new LivePlaylistSnapshotMetadata(
            SnapshotId: BuildAudiomackHomeTrendingSnapshotId(countryCode, songs),
            Name: "Trending songs",
            ImageUrl: EmptyToNull(songs[0].ArtworkUrl),
            TrackCount: songs.Count,
            IsComplete: true,
            CanClearImageUrl: true,
            OwnerName: "Audiomack");
    }

    private async Task<(string CountryCode, IReadOnlyList<AudiomackSongCandidate> Songs)?> FetchAudiomackHomeTrendingSongsAsync(
        CancellationToken cancellationToken)
    {
        if (_audiomackClient is null)
        {
            return null;
        }

        var countryCode = await ResolveAudiomackHomeTrendingCountryAsync(cancellationToken);
        try
        {
            var songs = await _audiomackClient.GetChartSongsAsync(null, countryCode, AudiomackHomeTrendingLimit, cancellationToken);
            return (countryCode, songs);
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private async Task<string> ResolveAudiomackHomeTrendingCountryAsync(CancellationToken cancellationToken)
    {
        var entry = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchlistEntryAsync(
            AudiomackSource,
            HomeTrendingSourceId,
            cancellationToken));
        var persisted = AudiomackMarketResolver.NormalizeConfiguredCountry(entry?.SourceStorefront);
        return persisted ?? AudiomackMarketResolver.Resolve(null, _settingsService.LoadSettings().DeezerCountry).CountryCode;
    }

    private static string BuildAudiomackHomeTrendingSnapshotId(
        string countryCode,
        IReadOnlyList<AudiomackSongCandidate> songs)
    {
        var joinedTrackIds = string.Join('|', songs
            .Where(static track => !string.IsNullOrWhiteSpace(track.Id))
            .Select(static track => track.Id!.Trim()));
        var payload = $"{HomeTrendingSourceId}|{countryCode}|{songs.Count}|{joinedTrackIds}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private async Task<LivePlaylistSnapshot> GetAudiomackHomeTrendingSnapshotAsync(
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        if (_audiomackIdentityResolver is null)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_home_trending_unavailable"));
        }

        var chart = await FetchAudiomackHomeTrendingSongsAsync(cancellationToken);
        if (chart is null || chart.Value.Songs.Count == 0)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_home_trending_unavailable"));
        }

        var (countryCode, songs) = chart.Value;
        // A malformed or missing provider identity cannot authoritatively remove earlier members.
        if (songs.Any(static track => string.IsNullOrWhiteSpace(track.Id)))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_home_trending_incomplete"));
        }

        var candidates = await MapAudiomackTracksToCandidatesAsync(songs.Take(maxCandidates).ToArray(), cancellationToken);
        return BuildPlaylistSnapshot(candidates, songs.Count,
            new LivePlaylistSnapshotMetadata(
                SnapshotId: BuildAudiomackHomeTrendingSnapshotId(countryCode, songs),
                Name: "Trending songs", ImageUrl: EmptyToNull(songs[0].ArtworkUrl), OwnerName: "Audiomack",
                CanClearImageUrl: true, IsComplete: songs.Count <= maxCandidates),
            SourceItemsObserved: songs.Count);
    }

    private async Task<LivePlaylistSnapshot> GetAudiomackSnapshotAsync(
        string sourceId, int maxCandidates, CancellationToken cancellationToken)
    {
        if (IsHomeTrendingSourceId(sourceId))
        {
            return await GetAudiomackHomeTrendingSnapshotAsync(maxCandidates, cancellationToken);
        }

        AudiomackCollectionDetails? playlist;
        try
        {
            playlist = _audiomackClient is null
                ? null : await _audiomackClient.GetPlaylistByIdAsync(sourceId, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_playlist_unavailable"));
        }
        if (playlist is null || _audiomackIdentityResolver is null)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_playlist_unavailable"));
        }

        var tracks = playlist.Tracks;
        // A malformed or missing provider identity cannot authoritatively remove earlier members.
        if (tracks.Any(static track => string.IsNullOrWhiteSpace(track.Id)))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "audiomack_playlist_incomplete"));
        }

        var candidates = await MapAudiomackTracksToCandidatesAsync(tracks.Take(maxCandidates).ToArray(), cancellationToken);

        return BuildPlaylistSnapshot(candidates, tracks.Count,
            new LivePlaylistSnapshotMetadata(
                SnapshotId: BuildAudiomackSnapshotId(playlist),
                Name: playlist.Title, ImageUrl: playlist.Image, OwnerName: playlist.ArtistName,
                CanClearImageUrl: true, IsComplete: tracks.Count <= maxCandidates),
            SourceItemsObserved: tracks.Count);
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> MapAudiomackTracksToCandidatesAsync(
        IReadOnlyList<AudiomackSongCandidate> selected,
        CancellationToken cancellationToken)
    {
        using var mappingLimit = new SemaphoreSlim(4);
        var candidates = await Task.WhenAll(selected.Select(async (track, index) =>
        {
            await mappingLimit.WaitAsync(cancellationToken);
            try
            {
                var url = AudiomackApiClient.BuildCanonicalSongUrl(track);
                var artist = track.Artist ?? track.UploaderName ?? string.Empty;
                var durationMs = track.DurationSeconds is > 0 ? track.DurationSeconds * 1000 : null;
                var resolution = await _audiomackIdentityResolver.ResolveAsync(
                    new TrackIdentityResolutionRequest(
                        SourcePlatform: AudiomackSource, SourceUrl: url, Title: track.Title,
                        Artist: artist, Album: track.Album, Isrc: track.Isrc,
                        DurationMs: durationMs, TargetPlatforms: ["deezer"]),
                    cancellationToken);
                var deezerId = resolution.DeezerId?.Trim();
                if (string.IsNullOrEmpty(deezerId) || !deezerId.All(char.IsAsciiDigit))
                    deezerId = null;
                var deezerAlbumTitle = resolution.DeezerAlbumTitle?.Trim();
                return new PlaylistTrackCandidate(
                    track.Id!.Trim(), track.Isrc, track.Title ?? string.Empty, artist,
                    // Playlist titles are not album identities: using one here turns unrelated
                    // songs into a single album-continuation group past the 50-file quota.
                    // The resolved Deezer album (title + release identity) is a real album,
                    // so it wins over the Audiomack carrier text when present.
                    string.IsNullOrWhiteSpace(deezerAlbumTitle) ? track.Album ?? string.Empty : deezerAlbumTitle,
                    ReleaseYear: null,
                    durationMs, null,
                    string.IsNullOrWhiteSpace(track.Genre) ? [] : [track.Genre],
                    track.ArtworkUrl, deezerId, SourceUrl: url, SourcePosition: index + 1,
                    ReleaseIdentity: BuildReleaseIdentity("deezer", resolution.DeezerAlbumId));
            }
            finally
            {
                mappingLimit.Release();
            }
        }));
        // Audiomack payloads often omit the album (and occasionally the ISRC). The resolved
        // Deezer recording is the identity that will actually be downloaded, so enrich each
        // matched candidate from it: real Deezer album/ISRC instead of a blank or guessed one.
        // Enrichment is best-effort — a Deezer read failure keeps the Audiomack metadata.
        if (_deezerClient?.LoggedIn == true)
        {
            try
            {
                var deezerIds = candidates
                    .Where(static candidate => !string.IsNullOrWhiteSpace(candidate.DeezerId))
                    .Select(static candidate => candidate.DeezerId!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (deezerIds.Count > 0)
                {
                    var deezerTracks = await _deezerClient.GetTracksAsync(deezerIds);
                    var deezerById = deezerTracks
                        .Where(static track => track.SngId > 0)
                        .ToDictionary(static track => track.SngId.ToString(), StringComparer.OrdinalIgnoreCase);
                    candidates = candidates
                        .Select(candidate => candidate.DeezerId is not null
                                             && deezerById.TryGetValue(candidate.DeezerId, out var deezerTrack)
                            ? ApplyDeezerMetadata(candidate, deezerTrack)
                            : candidate)
                        .ToArray();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Audiomack Deezer metadata enrichment failed; keeping Audiomack metadata.");
            }
        }

        return candidates;
    }

    /// <summary>
    /// Audiomack exposes no change token, so derive one from the ordered track ids — the same
    /// trust basis as Boomplay's head hash. This lets strict snapshot reuse skip re-expansion
    /// (identity resolves + Deezer enrichment) when the playlist is unchanged.
    /// </summary>
    private static string BuildAudiomackSnapshotId(AudiomackCollectionDetails playlist)
    {
        var joinedTrackIds = string.Join('|', playlist.Tracks
            .Where(static track => !string.IsNullOrWhiteSpace(track.Id))
            .Select(static track => track.Id!.Trim()));
        var payload = $"{playlist.Id}|{playlist.Tracks.Count}|{joinedTrackIds}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>
    /// Maps a resolved Deezer recording onto an Audiomack candidate. Deezer album, ISRC,
    /// duration, explicit flag, cover and release year win when present; Audiomack title and
    /// artist are kept (they are the playlist membership identity) and only fill gaps.
    /// A placeholder track (SngId 0) leaves the candidate untouched.
    /// </summary>
    internal static PlaylistTrackCandidate ApplyDeezerMetadata(PlaylistTrackCandidate candidate, GwTrack deezerTrack)
    {
        if (deezerTrack.SngId <= 0)
        {
            return candidate;
        }

        return candidate with
        {
            Isrc = EmptyToNull(deezerTrack.Isrc) ?? candidate.Isrc,
            Title = string.IsNullOrWhiteSpace(candidate.Title) ? deezerTrack.SngTitle ?? candidate.Title : candidate.Title,
            Artist = string.IsNullOrWhiteSpace(candidate.Artist) ? deezerTrack.ArtName ?? candidate.Artist : candidate.Artist,
            Album = EmptyToNull(deezerTrack.AlbTitle) ?? candidate.Album,
            ReleaseYear = ParseFirstYear(deezerTrack.PhysicalReleaseDate, deezerTrack.DigitalReleaseDate) ?? candidate.ReleaseYear,
            DurationMs = deezerTrack.Duration > 0 ? deezerTrack.Duration * 1000 : candidate.DurationMs,
            Explicit = deezerTrack.ExplicitLyrics,
            CoverUrl = EmptyToNull(BuildDeezerCoverUrl(deezerTrack.AlbPicture)) ?? candidate.CoverUrl,
            ReleaseIdentity = BuildReleaseIdentity("deezer", deezerTrack.AlbId) ?? candidate.ReleaseIdentity
        };
    }

    private async Task<LivePlaylistSnapshot> GetBoomplaySnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        BoomplayPlaylistWatchData? playlistData;
        try
        {
            playlistData = await GetBoomplayPlaylistWatchDataAsync(sourceId, cancellationToken);
        }
        catch (BoomplaySourceException ex)
        {
            return BuildLivePlaylistSnapshot(
                Array.Empty<PlaylistTrackCandidate>(),
                new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: ex.FailureCode));
        }
        // Cap before the expensive Deezer identity mapping so an oversized playlist cannot multiply
        // mapping work, and report the provider's real total so truncation stays visible.
        var sourceTrackCount = playlistData?.TrackCount;
        var sourceTracks = playlistData?.Tracks;
        var wasTruncated = sourceTrackCount is { } declared
                           && declared > 0
                           && sourceTracks is { } availableTracks
                           && availableTracks.Count > maxCandidates;
        var tracksToMap = wasTruncated
            ? sourceTracks!.Take(maxCandidates).ToList()
            : sourceTracks;
        var candidates = await MapBoomplayWatchIntentTrackCandidatesAsync(tracksToMap, cancellationToken);
        return BuildLivePlaylistSnapshot(
            candidates,
            new LivePlaylistSnapshotMetadata(
                Name: playlistData?.Name,
                Description: playlistData?.Description,
                ImageUrl: playlistData?.ImageUrl,
                TrackCount: sourceTrackCount,
                // Snapshot completeness describes the Boomplay source fetch only. Deezer
                // mapping is per-track state and must not invalidate a complete playlist.
                IsComplete: playlistData != null && !wasTruncated,
                CanClearImageUrl: true,
                SourceItemsObserved: sourceTrackCount));
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> MapBoomplayWatchIntentTrackCandidatesAsync(
        IReadOnlyCollection<WatchIntentTrack>? tracks,
        CancellationToken cancellationToken)
    {
        if (tracks == null || tracks.Count == 0)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        var uniqueTracks = tracks
            .Where(static track => !string.IsNullOrWhiteSpace(track.TrackId))
            .GroupBy(static track => track.TrackId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToList();
        var mapped = await _boomplayWatchlistMappingService.ResolveTracksAsync(
            uniqueTracks.Select(static track => new BoomplayWatchlistTrackInput(
                track.TrackId.Trim(),
                EmptyToNull(track.Intent.SourceUrl),
                EmptyToNull(track.Intent.Title),
                EmptyToNull(track.Intent.Artist),
                EmptyToNull(track.Intent.Album),
                EmptyToNull(track.Isrc),
                track.Intent.DurationMs > 0 ? track.Intent.DurationMs : null,
                EmptyToNull(track.Intent.Cover))).ToList(),
            cancellationToken);

        return mapped.Select((track, index) => new PlaylistTrackCandidate(
                track.BoomplayTrackId,
                EmptyToNull(track.Isrc),
                track.Title,
                track.Artist,
                track.Album,
                ReleaseYear: null,
                track.DurationMs,
                Explicit: null,
                Genres: Array.Empty<string>(),
                track.CoverUrl,
                track.DeezerTrackId,
                track.MappingStatus,
                track.MappingError,
                EmptyToNull(uniqueTracks[index].Intent.SourceUrl),
                ReleaseIdentity: uniqueTracks[index].ReleaseIdentity
                    ?? DeriveReleaseIdentityFromIntent(uniqueTracks[index].Intent)))
            .ToList();
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> GetRecommendationTrackCandidatesAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        var resolvedLibraryId = 0L;
        if (!TryParseRecommendationLibraryId(sourceId, out resolvedLibraryId))
        {
            if (sourceId.StartsWith("library:", StringComparison.Ordinal)
                || sourceId.StartsWith("weekly-rotation:", StringComparison.Ordinal)) return Array.Empty<PlaylistTrackCandidate>();
            var libraries = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetLibrariesAsync(cancellationToken));
            resolvedLibraryId = libraries.Count > 0 ? libraries[0].Id : 0;
        }

        if (resolvedLibraryId <= 0)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        var detail = await _libraryRecommendationService.GetRecommendationsAsync(
            resolvedLibraryId,
            stationId: sourceId,
            limit: 200,
            cancellationToken: cancellationToken);
        if (detail == null || detail.Tracks.Count == 0)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PlaylistTrackCandidate>(detail.Tracks.Count);
        foreach (var track in detail.Tracks)
        {
            var trackId = (track.Id ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trackId) || !seen.Add(trackId))
            {
                continue;
            }

            candidates.Add(new PlaylistTrackCandidate(
                track.Source == "spotify" ? $"spotify:track:{trackId}" : trackId,
                string.IsNullOrWhiteSpace(track.Isrc) ? null : track.Isrc.Trim(),
                track.Title?.Trim() ?? string.Empty,
                track.Artist?.Name?.Trim() ?? string.Empty,
                track.Album?.Title?.Trim() ?? string.Empty,
                null,
                track.Duration > 0 ? track.Duration * 1000 : null,
                null,
                Array.Empty<string>(), DeezerId: track.DeezerId, MappingStatus: track.MappingStatus, SourceUrl: track.SourceUrl,
                ReleaseIdentity: BuildReleaseIdentity(track.Source ?? string.Empty, track.Album?.Id)));
        }

        return candidates;
    }

    private async Task<LivePlaylistSnapshot> GetTidalSnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var playlistId = ResolveTidalPlaylistId(sourceId);
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        var token = await _tidalAccessTokenProvider.GetAccessTokenAsync(cancellationToken);
        var client = _httpClientFactory.CreateClient();
        var candidates = new List<PlaylistTrackCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        var total = int.MaxValue;
        var pageCount = 0;
        var isComplete = true;
        int? failureStatus = null;
        DateTimeOffset? retryAfterUtc = null;
        var seenPageFingerprints = new HashSet<string>(StringComparer.Ordinal);
        while (offset < total)
        {
            if (++pageCount > MaximumProviderPlaylistPages)
            {
                isComplete = false;
                break;
            }
            // Stop paging once the shared snapshot ceiling is reached. The provider's own total is
            // still reported below, so this surfaces as a truncated snapshot rather than a failure.
            if (candidates.Count >= maxCandidates)
            {
                isComplete = false;
                break;
            }
            WatchlistPerformanceMeasurement.Current?.Increment("snapshot_pages_attempted");
            var page = await FetchTidalPlaylistItemsPageAsync(client, playlistId, token, offset, cancellationToken);
            if (page.FailureHttpStatusCode is { } status)
            {
                isComplete = false;
                failureStatus = status;
                retryAfterUtc = page.RetryAfterUtc;
                break;
            }
            if (page.Items.ValueKind == JsonValueKind.Array) WatchlistPerformanceMeasurement.Current?.Increment("snapshot_pages_succeeded");
            if (page.Items.ValueKind != JsonValueKind.Array || page.Items.GetArrayLength() == 0)
            {
                break;
            }
            var pageFingerprint = string.Concat(
                page.Items.GetArrayLength(),
                ":",
                page.Items[0].GetRawText(),
                ":",
                page.Items[page.Items.GetArrayLength() - 1].GetRawText());
            if (!seenPageFingerprints.Add(pageFingerprint))
            {
                isComplete = false;
                break;
            }

            total = page.Total > 0 ? page.Total : total;
            foreach (var wrapper in page.Items.EnumerateArray())
            {
                // Also bound within the page so a final page cannot overshoot the ceiling.
                if (candidates.Count >= maxCandidates)
                {
                    isComplete = false;
                    break;
                }

                TryAddTidalTrackCandidate(wrapper, seen, candidates);
            }

            offset += page.Items.GetArrayLength();
        }

        return BuildLivePlaylistSnapshot(
            candidates,
            new LivePlaylistSnapshotMetadata(
                TrackCount: total == int.MaxValue ? candidates.Count : total,
                IsComplete: isComplete && candidates.Count < maxCandidates && (total == int.MaxValue || offset >= total),
                SourceItemsObserved: total == int.MaxValue ? null : (int?)total,
                FailureCode: failureStatus is null ? null : $"tidal_items_http_{failureStatus}",
                FailureHttpStatusCode: failureStatus, RetryAfterUtc: retryAfterUtc));
    }

    private async Task<LivePlaylistSnapshotMetadata> GetTidalSnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        var playlistId = ResolveTidalPlaylistId(sourceId);
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "tidal_playlist_id_invalid");
        }

        var token = await _tidalAccessTokenProvider.GetAccessTokenAsync(cancellationToken);
        var client = _httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.tidal.com/v1/playlists/{Uri.EscapeDataString(playlistId)}?countryCode=US");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: $"tidal_head_http_{(int)response.StatusCode}", FailureHttpStatusCode: (int)response.StatusCode, RetryAfterUtc: GetProviderRetryAfterUtc(response, DateTimeOffset.UtcNow));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var imageId = GetJsonString(root, "squareImage") ?? GetJsonString(root, "image");
        var creator = root.TryGetProperty("creator", out var creatorNode) && creatorNode.ValueKind == JsonValueKind.Object
            ? GetJsonString(creatorNode, "name")
            : null;
        return new LivePlaylistSnapshotMetadata(
            SnapshotId: EmptyToNull(GetJsonString(root, "lastUpdated")),
            Name: EmptyToNull(GetJsonString(root, JsonTitleProperty)),
            Description: EmptyToNull(GetJsonString(root, "description")),
            ImageUrl: BuildTidalPlaylistImageUrl(imageId),
            TrackCount: GetJsonInt(root, "numberOfTracks") is var count && count > 0 ? count : null,
            IsComplete: true,
            OwnerName: EmptyToNull(creator));
    }

    internal static DateTimeOffset? GetProviderRetryAfterUtc(HttpResponseMessage response, DateTimeOffset nowUtc)
    {
        var retry = response.Headers.RetryAfter;
        var deadline = retry?.Date ?? (retry?.Delta is { } delta ? nowUtc + delta : (DateTimeOffset?)null);
        return deadline is { } value && value < nowUtc ? nowUtc : deadline;
    }

    private static async Task<TidalPlaylistItemsPage> FetchTidalPlaylistItemsPageAsync(
        HttpClient client,
        string playlistId,
        string token,
        int offset,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.tidal.com/v1/playlists/{Uri.EscapeDataString(playlistId)}/items?countryCode=US&limit=100&offset={offset}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new TidalPlaylistItemsPage(default, 0, (int)response.StatusCode, GetProviderRetryAfterUtc(response, DateTimeOffset.UtcNow));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;
        var total = root.TryGetProperty("totalNumberOfItems", out var totalElement)
            && totalElement.TryGetInt32(out var parsedTotal)
            ? parsedTotal
            : 0;
        var items = root.TryGetProperty(JsonItemsProperty, out var itemsElement)
            ? itemsElement.Clone()
            : default;
        return new TidalPlaylistItemsPage(items, total);
    }

    private static void TryAddTidalTrackCandidate(
        JsonElement wrapper,
        HashSet<string> seen,
        List<PlaylistTrackCandidate> candidates)
    {
        var track = wrapper.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
            ? item
            : wrapper;
        var trackId = GetJsonString(track, "id");
        if (string.IsNullOrWhiteSpace(trackId) || !seen.Add(trackId))
        {
            return;
        }

        var album = track.TryGetProperty(JsonAlbumProperty, out var albumElement) && albumElement.ValueKind == JsonValueKind.Object
            ? albumElement
            : default;
        var duration = GetJsonInt(track, "duration");
        candidates.Add(new PlaylistTrackCandidate(
            trackId,
            EmptyToNull(GetJsonString(track, "isrc")),
            GetJsonString(track, JsonTitleProperty) ?? string.Empty,
            ResolveTidalArtistName(track),
            album.ValueKind == JsonValueKind.Object ? GetJsonString(album, JsonTitleProperty) ?? string.Empty : string.Empty,
            null,
            duration > 0 ? duration * 1000 : null,
            null,
            Array.Empty<string>(),
            ReleaseIdentity: BuildReleaseIdentity("tidal", album.ValueKind == JsonValueKind.Object ? GetJsonString(album, "id") : null)));
    }

    private async Task<string?> ResolveYouTubeHomeTrendingPlaylistIdAsync(string country, string language, CancellationToken cancellationToken)
    {
        if (_youtubeMusicClient is null)
        {
            return null;
        }

        try
        {
            using var charts = await _youtubeMusicClient.BrowseAsync("FEmusic_charts", country, language, null, cancellationToken);
            var sections = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.MapBrowseSections(charts.RootElement);
            var browseId = sections
                .SelectMany(section => (section?["items"] as System.Text.Json.Nodes.JsonArray)?.OfType<System.Text.Json.Nodes.JsonObject>() ?? [])
                .FirstOrDefault(item => item["title"]?.GetValue<string>()?.StartsWith("Trending 20", StringComparison.OrdinalIgnoreCase) == true)
                ?["browseId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(browseId))
            {
                return null;
            }

            return DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.NormalizeCollectionId(browseId, "playlist");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "YouTube Music home trending chart resolution failed.");
            return null;
        }
    }

    private async Task<LivePlaylistSnapshot> GetYouTubeMusicSnapshotAsync(string sourceId, int maxCandidates, CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var country = (string.IsNullOrWhiteSpace(settings.YouTubeMusicCountry) ? settings.DeezerCountry : settings.YouTubeMusicCountry).Trim().ToUpperInvariant();
        var language = settings.DeezerLanguage.Trim();
        var effectiveSourceId = sourceId;
        if (IsHomeTrendingSourceId(sourceId))
        {
            // The sentinel stands for the market's Trending 20 playlist; resolve it at
            // check time and then treat the row exactly like that normal playlist.
            var resolved = await ResolveYouTubeHomeTrendingPlaylistIdAsync(country, language, cancellationToken);
            if (resolved is null)
            {
                return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(), new LivePlaylistSnapshotMetadata(
                    IsComplete: false, FailureCode: "ytmusic_home_trending_unavailable"));
            }

            effectiveSourceId = resolved;
        }

        var collection = await (_youtubeMusicClient ?? throw new InvalidOperationException("YouTube Music client unavailable."))
            .GetCollectionAsync(effectiveSourceId, "playlist", country, language, cancellationToken);
        var rows = collection["tracks"]!.AsArray();
        var candidates = new List<PlaylistTrackCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in rows.Take(maxCandidates))
        {
            var videoId = track!["videoId"]!.GetValue<string>();
            if (!seen.Add(videoId)) continue;
            candidates.Add(new PlaylistTrackCandidate(videoId, null, track["title"]!.GetValue<string>(),
                track["artist"]!["name"]!.GetValue<string>(), track["album"]!["title"]!.GetValue<string>(), null,
                track["duration"]!.GetValue<int>() * 1000, null, Array.Empty<string>(), track["album"]!["cover_big"]?.GetValue<string>(),
                SourceUrl: track["link"]!.GetValue<string>(), SourcePosition: candidates.Count,
                ReleaseIdentity: BuildReleaseIdentity("ytmusic", track["album"]?["browseId"]?.ToString())));
        }
        return BuildLivePlaylistSnapshot(candidates, new LivePlaylistSnapshotMetadata(
            Name: collection["title"]!.GetValue<string>(), ImageUrl: collection["cover_big"]?.GetValue<string>(),
            TrackCount: rows.Count, IsComplete: rows.Count <= maxCandidates, IsAuthoritativeEmpty: rows.Count == 0,
            OwnerName: "YouTube Music", SourceItemsObserved: Math.Min(rows.Count, maxCandidates)));
    }

    private async Task<LivePlaylistSnapshotMetadata> GetYouTubeMusicSnapshotHeadAsync(string sourceId, CancellationToken cancellationToken)
    {
        var snapshot = await GetYouTubeMusicSnapshotAsync(sourceId, int.MaxValue, cancellationToken);
        return new LivePlaylistSnapshotMetadata(Name: snapshot.Name, ImageUrl: snapshot.ImageUrl, TrackCount: snapshot.TrackCount,
            IsComplete: snapshot.IsComplete, IsAuthoritativeEmpty: snapshot.IsAuthoritativeEmpty, OwnerName: snapshot.OwnerName,
            SourceItemsObserved: snapshot.SourceItemsObserved);
    }

    private async Task<LivePlaylistSnapshot> GetQobuzSnapshotAsync(
        string sourceId,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var playlistUrl = ResolveQobuzPlaylistUrl(sourceId);
        if (string.IsNullOrWhiteSpace(playlistUrl))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        var client = _httpClientFactory.CreateClient();
        using var response = await client.GetAsync(playlistUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>(), new LivePlaylistSnapshotMetadata(
                IsComplete: false, FailureCode: $"qobuz_items_http_{(int)response.StatusCode}",
                FailureHttpStatusCode: (int)response.StatusCode, RetryAfterUtc: GetProviderRetryAfterUtc(response, DateTimeOffset.UtcNow)));
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(html))
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        var document = new HtmlDocument();
        document.LoadHtml(html);
        var rows = document.DocumentNode.SelectNodes("//div[contains(@class,'track') and @data-track]");
        if (rows == null || rows.Count == 0)
        {
            return BuildLivePlaylistSnapshot(Array.Empty<PlaylistTrackCandidate>());
        }

        // Qobuz serves the whole playlist as one HTML page, so the ceiling is applied to the parsed
        // rows and the row count is the provider's reported total.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PlaylistTrackCandidate>(Math.Min(rows.Count, maxCandidates));
        foreach (var row in rows)
        {
            if (candidates.Count >= maxCandidates)
            {
                break;
            }

            var trackId = row.GetAttributeValue("data-track", string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trackId) || !seen.Add(trackId))
            {
                continue;
            }

            var title = GetHtmlText(row, ".//div[contains(@class,'track__item--name')]");
            var artist = GetHtmlText(row, ".//span[contains(@class,'track__item--artist')]");
            var album = GetHtmlText(row, ".//span[contains(@class,'track__item--album')]");
            var durationText = GetHtmlText(row, ".//span[contains(@class,'track__item--duration')]");
            var durationSeconds = ParseClockDurationSeconds(durationText);
            candidates.Add(new PlaylistTrackCandidate(
                trackId,
                null,
                title,
                string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                album,
                null,
                durationSeconds > 0 ? durationSeconds * 1000 : null,
                null,
                Array.Empty<string>()));
        }

        return BuildPlaylistSnapshot(candidates, rows.Count, SourceItemsObserved: rows.Count);
    }

    private async Task<LivePlaylistSnapshotMetadata> GetQobuzSnapshotHeadAsync(
        string sourceId,
        CancellationToken cancellationToken)
    {
        var playlistUrl = ResolveQobuzPlaylistUrl(sourceId);
        if (string.IsNullOrWhiteSpace(playlistUrl))
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: "qobuz_playlist_url_invalid");
        }

        var client = _httpClientFactory.CreateClient();
        using var response = await client.GetAsync(playlistUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new LivePlaylistSnapshotMetadata(IsComplete: false, FailureCode: $"qobuz_head_http_{(int)response.StatusCode}", FailureHttpStatusCode: (int)response.StatusCode, RetryAfterUtc: GetProviderRetryAfterUtc(response, DateTimeOffset.UtcNow));
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        var document = new HtmlDocument();
        document.LoadHtml(html);
        string? Meta(string property)
            => EmptyToNull(HtmlEntity.DeEntitize(
                document.DocumentNode
                    .SelectSingleNode($"//meta[@property='{property}']")
                    ?.GetAttributeValue("content", string.Empty)
                ?? string.Empty));

        return new LivePlaylistSnapshotMetadata(
            Name: Meta("og:title"),
            Description: Meta("og:description"),
            ImageUrl: Meta("og:image"),
            IsComplete: true);
    }

    private static IReadOnlyList<PlaylistTrackCandidate> MapWatchIntentTrackCandidates(
        IReadOnlyCollection<WatchIntentTrack>? tracks)
    {
        if (tracks == null || tracks.Count == 0)
        {
            return Array.Empty<PlaylistTrackCandidate>();
        }

        var candidates = new List<PlaylistTrackCandidate>(tracks.Count);
        var position = 0;
        foreach (var track in tracks)
        {
            position++;
            var trackId = (track.TrackId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trackId))
            {
                continue;
            }

            candidates.Add(new PlaylistTrackCandidate(
                trackId,
                string.IsNullOrWhiteSpace(track.Isrc) ? null : track.Isrc.Trim(),
                track.Intent.Title?.Trim() ?? string.Empty,
                track.Intent.Artist?.Trim() ?? string.Empty,
                track.Intent.Album?.Trim() ?? string.Empty,
                ParseFirstYear(track.Intent.ReleaseDate),
                track.Intent.DurationMs > 0 ? track.Intent.DurationMs : null,
                track.Intent.Explicit,
                NormalizeGenres(track.Intent.Genres),
                EmptyToNull(track.Intent.Cover),
                SourceUrl: EmptyToNull(track.Intent.SourceUrl),
                SourcePosition: track.SourcePosition ?? position,
                ReleaseIdentity: track.ReleaseIdentity ?? DeriveReleaseIdentityFromIntent(track.Intent)));
        }

        return candidates;
    }

    private static int? ParseFirstYear(params string?[] values)
    {
        return values
            .Select(TryParseReleaseYearNullable)
            .FirstOrDefault(static year => year.HasValue);
    }

    private static int? TryParseReleaseYearNullable(string? value)
        => TryParseReleaseYear(value, out var year) ? year : null;

    private static bool TryParseReleaseYear(string? value, out int year)
    {
        year = 0;
        var normalized = value?.Trim();
        return normalized is { Length: >= 4 } && int.TryParse(normalized[..4], out year);
    }

    private static IReadOnlyList<string> NormalizeGenres(IReadOnlyCollection<string>? genres)
    {
        if (genres == null || genres.Count == 0)
        {
            return Array.Empty<string>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>(genres.Count);
        foreach (var value in genres.Select(static genre => (genre ?? string.Empty).Trim()))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (seen.Add(value))
            {
                normalized.Add(value);
            }
        }

        return normalized;
    }

    private async Task<IReadOnlyList<PlaylistTrackBlockRule>> GetGlobalPlaylistBlockRulesAsync(CancellationToken cancellationToken)
    {
        var preferences = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchPreferencesAsync(cancellationToken));
        return PlaylistTrackBlockRuleHelper.BuildGlobalRules(preferences);
    }

    private async Task<SmartTracklistWatchData?> GetSmartTracklistWatchDataAsync(
        string smartTracklistId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(smartTracklistId))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var page = await _deezerGatewayService.GetSmartTracklistPageAsync(smartTracklistId);
        var results = page["results"] as JObject ?? page;
        var data = results["DATA"] as JObject ?? results["data"] as JObject;
        var songs = results["SONGS"] as JObject ?? results["songs"] as JObject;
        var songsData = songs?["data"] as JArray ?? songs?["DATA"] as JArray;
        if (data == null || songsData == null)
        {
            return null;
        }

        var title = data.Value<string>("TITLE")?.Trim();
        var description = data.Value<string>("DESCRIPTION");
        var cover = data["COVER"] as JObject;
        var coverMd5 = cover?.Value<string>("MD5")
            ?? cover?.Value<string>("md5")
            ?? data.Value<string>("COVER");
        var imageUrl = BuildDeezerCoverUrl(coverMd5);
        var tracks = new List<WatchIntentTrack>();

        foreach (var token in songsData)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token is not JObject track)
            {
                continue;
            }

            var trackId = (track.Value<string>("SNG_ID")
                          ?? track.Value<string>("id")
                          ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trackId))
            {
                continue;
            }

            var isrc = track.Value<string>("ISRC")
                ?? track.Value<string>("isrc")
                ?? string.Empty;
            var artistName = track.Value<string>("ART_NAME")
                ?? track[JsonArtistProperty]?.Value<string>("name")
                ?? string.Empty;
            var albumTitle = track.Value<string>("ALB_TITLE")
                ?? track[AlbumField]?.Value<string>(JsonTitleProperty)
                ?? string.Empty;
            var albumId = track.Value<string>("ALB_ID")
                ?? track.Value<string>("alb_id")
                ?? track[AlbumField]?.Value<string>("id")
                ?? track[AlbumField]?.Value<string>("ALB_ID")
                ?? string.Empty;
            var albumCoverId = track.Value<string>("ALB_PICTURE")
                ?? track[AlbumField]?.Value<string>("md5_image")
                ?? track[AlbumField]?.Value<string>("cover");
            var durationSeconds = track.Value<int?>("DURATION")
                ?? track.Value<int?>("duration")
                ?? 0;
            var position = track.Value<int?>("TRACK_NUMBER")
                ?? track.Value<int?>("POSITION")
                ?? tracks.Count + 1;
            var coverUrl = BuildDeezerCoverUrl(albumCoverId);
            if (string.IsNullOrWhiteSpace(coverUrl))
            {
                coverUrl = imageUrl;
            }
            var intent = new DownloadIntent
            {
                SourceService = DeezerSource,
                SourceUrl = BuildDeezerTrackUrl(trackId),
                DeezerId = trackId,
                DeezerAlbumId = albumId,
                Isrc = isrc,
                Title = track.Value<string>("SNG_TITLE")
                    ?? track.Value<string>(JsonTitleProperty)
                    ?? string.Empty,
                Artist = artistName,
                Album = albumTitle,
                AlbumArtist = artistName,
                Cover = coverUrl,
                DurationMs = durationSeconds > 0 ? durationSeconds * 1000 : 0,
                Position = position,
                TrackNumber = position
            };

            tracks.Add(new WatchIntentTrack(
                trackId,
                isrc,
                intent,
                ReleaseIdentity: BuildReleaseIdentity("deezer", albumId)));
        }

        var trackCount = data.Value<int?>("NB_SONG")
            ?? songsData.Count;
        return new SmartTracklistWatchData(
            string.IsNullOrWhiteSpace(title) ? "Smart Tracklist" : title,
            description,
            imageUrl,
            trackCount,
            tracks);
    }

private async Task<ApplePlaylistWatchData?> GetApplePlaylistWatchDataAsync(
        string playlistId,
        string storefront,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return null;
        }

        using var doc = await _appleCatalogService.GetPlaylistAsync(
            playlistId,
            storefront,
            language: "en-US",
            cancellationToken,
            includeTracks: false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
        {
            return null;
        }

        var playlist = dataArr[0];
        if (!playlist.TryGetProperty("attributes", out var attributes)
            || attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = GetJsonString(attributes, "name") ?? "Apple Playlist";
        var description = GetJsonString(attributes, "description");
        var imageUrl = ResolveAppleArtworkUrl(attributes);
        int? trackCount = GetJsonInt(attributes, "trackCount");
        var tracks = new List<WatchIntentTrack>();
        var playlistTracks = await _appleCatalogService.GetCompletePlaylistTracksAsync(
            playlistId,
            storefront,
            "en-US",
            cancellationToken,
            maxCandidates);
        var sourcePosition = 0;
        foreach (var track in playlistTracks.Tracks)
        {
            sourcePosition++;
            var watchTrack = BuildApplePlaylistWatchTrack(track, storefront, imageUrl, sourcePosition);
            if (watchTrack is not null)
            {
                tracks.Add(watchTrack);
            }
        }

        if (!trackCount.HasValue)
        {
            trackCount = tracks.Count;
        }

        var countMatches = !trackCount.HasValue
                           || trackCount.Value <= 0
                           || trackCount.Value == tracks.Count;
        return new ApplePlaylistWatchData(
            name,
            description,
            imageUrl,
            trackCount,
            tracks,
            playlistTracks.IsComplete && countMatches);
    }

    private static WatchIntentTrack? BuildApplePlaylistWatchTrack(
        JsonElement track,
        string storefront,
        string? fallbackImageUrl,
        int sourcePosition)
    {
        if (track.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var trackId = GetJsonString(track, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        if (!track.TryGetProperty("attributes", out var trackAttributes)
            || trackAttributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var sourceUrl = GetJsonString(trackAttributes, "url");
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            sourceUrl = $"https://music.apple.com/{storefront}/song/{trackId}?i={trackId}";
        }

        string? appleAlbumId = null;
        if (track.TryGetProperty("relationships", out var relationships)
            && relationships.ValueKind == JsonValueKind.Object
            && relationships.TryGetProperty("albums", out var albums)
            && albums.ValueKind == JsonValueKind.Object
            && albums.TryGetProperty("data", out var albumData)
            && albumData.ValueKind == JsonValueKind.Array
            && albumData.GetArrayLength() > 0)
        {
            appleAlbumId = GetJsonString(albumData[0], "id");
        }

        var intent = new DownloadIntent
        {
            SourceService = AppleSource,
            SourceUrl = sourceUrl ?? string.Empty,
            AppleId = trackId,
            AppleAlbumId = appleAlbumId ?? string.Empty,
            Isrc = GetJsonString(trackAttributes, "isrc") ?? string.Empty,
            Title = GetJsonString(trackAttributes, "name") ?? string.Empty,
            Artist = GetJsonString(trackAttributes, "artistName") ?? string.Empty,
            Album = GetJsonString(trackAttributes, "albumName") ?? string.Empty,
            AlbumArtist = GetJsonString(trackAttributes, "artistName") ?? string.Empty,
            Cover = ResolveAppleArtworkUrl(trackAttributes) ?? fallbackImageUrl ?? string.Empty,
            DurationMs = GetJsonInt(trackAttributes, "durationInMillis") ?? 0,
            TrackNumber = GetJsonInt(trackAttributes, "trackNumber") ?? 0,
            DiscNumber = GetJsonInt(trackAttributes, "discNumber") ?? 0,
            ReleaseDate = GetJsonString(trackAttributes, "releaseDate") ?? string.Empty,
            Explicit = string.Equals(GetJsonString(trackAttributes, "contentRating"), "explicit", StringComparison.OrdinalIgnoreCase)
                ? true
                : null,
            Composer = GetJsonString(trackAttributes, "composerName") ?? string.Empty,
            Genres = ReadJsonStringArray(trackAttributes, "genreNames")
        };

        return new WatchIntentTrack(
            trackId,
            intent.Isrc,
            intent,
            sourcePosition,
            BuildReleaseIdentity("apple", appleAlbumId));
    }

    private async Task<string?> GetPersistedAppleStorefrontAsync(
        string playlistId,
        CancellationToken cancellationToken)
    {
        var playlist = await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetPlaylistWatchlistEntryAsync(
            AppleSource,
            playlistId,
            cancellationToken));
        return NormalizeAppleStorefront(playlist?.SourceStorefront);
    }

    private static string? NormalizeAppleStorefront(string? storefront)
    {
        var normalized = (storefront ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.Length is >= 2 and <= 5
               && normalized.All(character => char.IsAsciiLetter(character) || character == '-')
            ? normalized
            : null;
    }

    private static bool IsPlaylistScopedSourceFailure(string? failureCode)
        => string.Equals(failureCode, "apple_storefront_not_persisted", StringComparison.OrdinalIgnoreCase)
           || string.Equals(failureCode, BoomplayFailureCodes.SessionMissing, StringComparison.OrdinalIgnoreCase)
           || string.Equals(failureCode, BoomplayFailureCodes.SessionChallenged, StringComparison.OrdinalIgnoreCase);

    private static string BuildSourceFailureFingerprint(string failureCode, string? incidentId)
        => string.IsNullOrWhiteSpace(incidentId)
            ? failureCode
            : $"{failureCode}:{incidentId}";

    private async Task<BoomplayPlaylistWatchData?> GetBoomplayPlaylistWatchDataAsync(
        string playlistId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return null;
        }

        BoomplayPlaylistMetadata? playlist = string.Equals(playlistId, "trending-songs", StringComparison.OrdinalIgnoreCase)
            ? await _boomplayMetadataService.GetTrendingSongsAsync(includeTracks: false, cancellationToken, bypassCache: true)
            : await _boomplayMetadataService.GetPlaylistAsync(playlistId, cancellationToken, bypassCache: true);

        if (playlist == null)
        {
            return null;
        }

        var tracks = playlist.Tracks.Count > 0
            ? BuildBoomplayWatchTracksFromPlaylistItems(playlist.Tracks)
            : BuildBoomplayWatchTracksFromHints(playlist.TrackIds, playlist.TrackHints);

        var trackCount = playlist.TrackIds.Count > 0
            ? playlist.TrackIds.Count
            : tracks.Count;

        return new BoomplayPlaylistWatchData(
            string.IsNullOrWhiteSpace(playlist.Title) ? "Boomplay Playlist" : playlist.Title,
            playlist.Description,
            playlist.ImageUrl,
            trackCount,
            tracks);
    }

    private static List<WatchIntentTrack> BuildBoomplayWatchTracksFromPlaylistItems(
        List<BoomplayTrackMetadata> tracks)
    {
        var watchTracks = new List<WatchIntentTrack>(tracks.Count);
        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.Id))
            {
                continue;
            }

            var trackId = track.Id.Trim();
            var sourceUrl = string.IsNullOrWhiteSpace(track.Url)
                ? $"https://www.boomplay.com/songs/{trackId}"
                : track.Url;

            var intent = new DownloadIntent
            {
                SourceService = BoomplaySource,
                SourceUrl = sourceUrl,
                Isrc = track.Isrc ?? string.Empty,
                Title = track.Title ?? string.Empty,
                Artist = track.Artist ?? string.Empty,
                Album = track.Album ?? string.Empty,
                AlbumArtist = string.IsNullOrWhiteSpace(track.AlbumArtist)
                    ? track.Artist ?? string.Empty
                    : track.AlbumArtist,
                Cover = track.CoverUrl ?? string.Empty,
                DurationMs = track.DurationMs,
                TrackNumber = track.TrackNumber,
                DiscNumber = track.DiscNumber,
                ReleaseDate = track.ReleaseDate ?? string.Empty,
                Composer = track.Composer ?? string.Empty,
                Genres = track.Genres?
                    .Where(static genre => !string.IsNullOrWhiteSpace(genre))
                    .Select(static genre => genre.Trim())
                    .ToList() ?? new List<string>()
            };

            watchTracks.Add(new WatchIntentTrack(
                trackId,
                intent.Isrc,
                intent,
                ReleaseIdentity: BuildReleaseIdentity("boomplay", track.AlbumId)));
        }

        return watchTracks;
    }

    private static List<WatchIntentTrack> BuildBoomplayWatchTracksFromHints(
        List<string> trackIds,
        Dictionary<string, BoomplayTrackHint> trackHints)
    {
        var watchTracks = new List<WatchIntentTrack>(trackIds.Count);
        foreach (var trackId in trackIds.Select(static trackIdRaw => trackIdRaw?.Trim()))
        {
            if (string.IsNullOrWhiteSpace(trackId))
            {
                continue;
            }

            trackHints.TryGetValue(trackId, out var hint);
            var intent = new DownloadIntent
            {
                SourceService = BoomplaySource,
                SourceUrl = string.IsNullOrWhiteSpace(hint?.Url)
                    ? $"https://www.boomplay.com/songs/{trackId}"
                    : hint.Url,
                Title = hint?.Title ?? string.Empty,
                Artist = hint?.Artist ?? string.Empty,
                Album = hint?.Album ?? string.Empty,
                AlbumArtist = hint?.Artist ?? string.Empty,
                Cover = hint?.CoverUrl ?? string.Empty
            };

            watchTracks.Add(new WatchIntentTrack(
                trackId,
                null,
                intent,
                ReleaseIdentity: BuildReleaseIdentity("boomplay", hint?.AlbumId)));
        }

        return watchTracks;
    }

    public async Task<ArtistWatchQueueOutcome> AdmitSpotifyWatchTracksToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<SpotifyTrackSummary> tracks,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
    {
        var watchTracks = tracks
            .Where(track => !string.IsNullOrWhiteSpace(track.Id))
            .Select(track =>
            {
                var trackId = track.Id.Trim();
                var intent = new DownloadIntent
                {
                    SourceService = SpotifySource,
                    SourceUrl = BuildSpotifyTrackUrl(trackId, track.SourceUrl),
                    SpotifyId = trackId,
                    Isrc = track.Isrc ?? string.Empty,
                    Title = track.Name ?? string.Empty,
                    Artist = track.Artists ?? string.Empty,
                    Album = track.Album ?? string.Empty,
                    AlbumArtist = track.AlbumArtist ?? track.Artists ?? string.Empty,
                    Cover = track.ImageUrl ?? string.Empty,
                    DurationMs = track.DurationMs ?? 0,
                    Position = track.TrackNumber ?? 0,
                    ReleaseDate = track.ReleaseDate ?? string.Empty,
                    TrackNumber = track.TrackNumber ?? 0,
                    DiscNumber = track.DiscNumber ?? 0,
                    TrackTotal = track.TrackTotal ?? 0,
                    Explicit = track.Explicit,
                    Label = track.Label ?? string.Empty,
                    Genres = track.Genres?
                        .Where(static genre => !string.IsNullOrWhiteSpace(genre))
                        .Select(static genre => genre.Trim())
                        .ToList() ?? new List<string>()
                };
                return new WatchIntentTrack(
                    trackId,
                    track.Isrc,
                    intent,
                    track.TrackNumber,
                    BuildReleaseIdentity("spotify", track.AlbumId));
            })
            .ToList();

        return await WriteArtistWatchTracksToLedgerAsync(
            artist,
            SpotifySource,
            options,
            watchTracks,
            releasePositionBase,
            tracks.Count,
            cancellationToken);
    }

    public async Task<ArtistWatchQueueOutcome> AdmitDeezerWatchTracksToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<GwTrack> tracks,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
    {
        var watchTracks = tracks
            .Where(track => track.SngId > 0)
            .Select(track =>
            {
                var trackId = track.SngId.ToString();
                var durationMs = track.Duration > 0 ? track.Duration * 1000 : 0;
                var intent = new DownloadIntent
                {
                    SourceService = DeezerSource,
                    SourceUrl = BuildDeezerTrackUrl(trackId),
                    DeezerId = trackId,
                    DeezerAlbumId = track.AlbId ?? string.Empty,
                    Isrc = track.Isrc ?? string.Empty,
                    Title = track.SngTitle ?? string.Empty,
                    Artist = track.ArtName ?? string.Empty,
                    Album = track.AlbTitle ?? string.Empty,
                    AlbumArtist = track.ArtName ?? string.Empty,
                    Cover = BuildDeezerCoverUrl(track.AlbPicture),
                    DurationMs = durationMs,
                    Position = track.Position > 0 ? track.Position : track.TrackNumber
                };
                return new WatchIntentTrack(
                    trackId,
                    track.Isrc,
                    intent,
                    track.Position > 0 ? track.Position : track.TrackNumber,
                    BuildReleaseIdentity("deezer", track.AlbId));
            })
            .ToList();

        return await WriteArtistWatchTracksToLedgerAsync(
            artist,
            DeezerSource,
            options,
            watchTracks,
            releasePositionBase,
            tracks.Count,
            cancellationToken);
    }

    public Task<ArtistWatchQueueOutcome> AdmitAppleWatchIntentsToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<DownloadIntent> intents,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
        => AdmitWatchIntentsToLedgerAsync(artist, intents, options, "Apple Music", releasePositionBase, cancellationToken);

    public async Task<ArtistWatchQueueOutcome> AdmitWatchIntentsToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<DownloadIntent> intents,
        ArtistWatchQueueOptions options,
        string platformLabel,
        int releasePositionBase,
        CancellationToken cancellationToken)
    {
        if (intents.Count == 0)
        {
            return new ArtistWatchQueueOutcome(0, 0, 0, 0, 0, 0);
        }

        var watchTracks = intents
            .Select(intent =>
            {
                var trackId = ResolveIntentTrackId(intent);
                if (string.IsNullOrWhiteSpace(trackId))
                {
                    return null;
                }

                return new WatchIntentTrack(
                    trackId,
                    intent.Isrc,
                    intent,
                    intent.Position > 0 ? intent.Position : null,
                    DeriveReleaseIdentityFromIntent(intent));
            })
            .Where(static track => track is not null)
            .Select(static track => track!)
            .ToList();

        // The ledger row's source decides how admission rebuilds the download intent, so it must
        // be the platform the intents were discovered on (Qobuz/Tidal/Apple flows included),
        // not the artist's primary platform.
        var discoverySource = watchTracks.Count > 0
                              && !string.IsNullOrWhiteSpace(watchTracks[0].Intent.SourceService)
            ? watchTracks[0].Intent.SourceService
            : artist.SpotifyId is { Length: > 0 } ? SpotifySource : DeezerSource;

        return await WriteArtistWatchTracksToLedgerAsync(
            artist,
            NormalizeWatchSource(discoverySource),
            options,
            watchTracks,
            releasePositionBase,
            intents.Count,
            cancellationToken);
    }

    internal static string BuildArtistWatchContainerId(long artistId)
        => $"artist:{artistId}";

    internal static bool IsArtistWatchContainerKey(string? sourceId)
        => !string.IsNullOrWhiteSpace(sourceId)
           && sourceId.StartsWith("artist:", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseArtistWatchContainerId(string? sourceId, out long artistId)
    {
        artistId = 0;
        if (!IsArtistWatchContainerKey(sourceId)
            || !long.TryParse(sourceId!["artist:".Length..], out var parsed))
        {
            return false;
        }

        artistId = parsed;
        return true;
    }

    /// <summary>
    /// Artist discovery no longer queues downloads directly. Tracks funnel through the same
    /// library-match and dedupe gates as playlists and land in the shared missing ledger under
    /// the artist's own container key ("artist:{id}"), so ordered, budgeted admission owns the
    /// only path into the download queue.
    /// </summary>
    private async Task<ArtistWatchQueueOutcome> WriteArtistWatchTracksToLedgerAsync(
        WatchlistArtistDto artist,
        string source,
        ArtistWatchQueueOptions options,
        IReadOnlyList<WatchIntentTrack> watchTracks,
        int releasePositionBase,
        int requestedCount,
        CancellationToken cancellationToken)
    {
        var unavailableCount = requestedCount - watchTracks.Count;
        if (watchTracks.Count == 0)
        {
            return new ArtistWatchQueueOutcome(requestedCount, 0, 0, unavailableCount, 0, 0);
        }

        var inputs = watchTracks
            .Select(track =>
            {
                var identitySource = !string.IsNullOrWhiteSpace(track.Intent.DeezerId)
                    ? DeezerSource
                    : NormalizeWatchSource(source);
                var identityTrackId = !string.IsNullOrWhiteSpace(track.Intent.DeezerId)
                    ? track.Intent.DeezerId
                    : track.TrackId;
                return new LibraryRepository.LibraryExistenceInput(
                    track.Isrc,
                    track.Intent.Title,
                    track.Intent.Artist,
                    track.Intent.DurationMs,
                    identitySource,
                    identityTrackId,
                    track.Intent.Album,
                    track.Intent.Explicit);
            })
            .ToList();
        var identities = await WatchlistPerformanceMeasurement.TimeAsync("batch_identity_lookup", () => _libraryRepository.ResolveLocalTrackIdentitiesAsync(
            inputs,
            cancellationToken,
            audioVariant: "stereo_preferred"));

        var dedupeService = _serviceProvider.GetRequiredService<DownloadDedupeService>();
        var inLibrary = 0;
        var alreadyHandled = 0;
        var ledgerRows = new List<PlaylistWatchMissingTrackUpsert>();
        for (var index = 0; index < watchTracks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = watchTracks[index];
            var identity = identities[index];
            if (identity.LocalTrackId.HasValue && !identity.IsAmbiguous)
            {
                inLibrary++;
                continue;
            }

            var dedupeDecision = await dedupeService.CheckAsync(
                DownloadDedupeService.FromDownloadIntent(
                    track.Intent,
                    requestedLocalQualityRank: null,
                    blockRules: options.BlockRules),
                cancellationToken);
            if (!dedupeDecision.Allowed)
            {
                alreadyHandled++;
                continue;
            }

            var withinReleasePosition = track.SourcePosition
                ?? (track.Intent.Position > 0 ? track.Intent.Position : index + 1);
            ledgerRows.Add(new PlaylistWatchMissingTrackUpsert(
                track.TrackId,
                track.Isrc,
                releasePositionBase + withinReleasePosition,
                track.Intent.Title,
                track.Intent.Artist,
                track.Intent.Album,
                track.Intent.DurationMs,
                track.Intent.Cover,
                track.Intent.DeezerId,
                MappingStatus: null,
                SnapshotId: null,
                CandidateRevision: null,
                ProviderReadinessRevision: null,
                ReleaseIdentity: track.ReleaseIdentity ?? DeriveReleaseIdentityFromIntent(track.Intent)));
        }

        if (ledgerRows.Count > 0)
        {
            var artistContainerId = BuildArtistWatchContainerId(artist.ArtistId);
            var existingArtistMissing = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(
                source, artistContainerId, cancellationToken);
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistWatchMissingTracksAsync(
                source,
                artistContainerId,
                ledgerRows,
                cancellationToken));
            var ledgerTrackIds = new HashSet<string>(
                ledgerRows.Select(static row => row.TrackSourceId),
                StringComparer.OrdinalIgnoreCase);
            await WatchlistPerformanceMeasurement.TimeAsync("identity_resolution", () => ResolveMissingTrackIdentitiesAsync(
                source,
                artistContainerId,
                watchTracks.Where(track => ledgerTrackIds.Contains(track.TrackId)).ToList(),
                candidateRevision: null,
                existingArtistMissing.ToDictionary(
                    static row => row.TrackSourceId,
                    static row => row,
                    StringComparer.OrdinalIgnoreCase),
                cancellationToken));
        }

        return new ArtistWatchQueueOutcome(
            requestedCount,
            ledgerRows.Count,
            inLibrary + alreadyHandled,
            unavailableCount,
            0,
            0);
    }

    private static WatchIntentTrack? BuildWatchIntentTrackFromCandidate(string source, PlaylistTrackCandidate candidate)
    {
        var intent = BuildWatchDownloadIntentFromCandidate(source, candidate);
        var trackId = (candidate.TrackSourceId ?? string.Empty).Trim();
        return intent == null || string.IsNullOrWhiteSpace(trackId)
            ? null
            : new WatchIntentTrack(
                trackId,
                candidate.Isrc,
                intent,
                candidate.SourcePosition,
                candidate.ReleaseIdentity ?? DeriveReleaseIdentityFromIntent(intent));
    }

    private static WatchIntentTrack? BuildWatchIntentTrackFromMissingTrack(PlaylistWatchMissingTrackDto row)
    {
        var candidate = new PlaylistTrackCandidate(
            row.TrackSourceId,
            row.Isrc,
            row.Title ?? string.Empty,
            row.Artist ?? string.Empty,
            row.Album ?? string.Empty,
            ReleaseYear: null,
            row.DurationMs,
            Explicit: null,
            Array.Empty<string>(),
            row.CoverUrl,
            row.DeezerId,
            row.MappingStatus,
            MappingError: null,
            SourceUrl: null,
            row.SourcePosition,
            ResolveVerifiedReleaseIdentity(row));
        var intent = BuildWatchDownloadIntentFromCandidate(row.Source, candidate);
        var trackId = (row.TrackSourceId ?? string.Empty).Trim();
        if (intent == null || string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        // Transfer with the identity matrix already resolved at missing-table insert:
        // applying it here means intent preparation finds every platform ID present and
        // skips live lookups. Unresolved/corrupt stored resolutions fall back to the
        // normal live resolution at enqueue, exactly as before.
        if (!string.IsNullOrWhiteSpace(row.IdentityResolutionJson))
        {
            try
            {
                var resolution = JsonSerializer.Deserialize<TrackIdentityResolution>(row.IdentityResolutionJson);
                if (resolution != null)
                {
                    DownloadIntentService.ApplyStoredIdentityResolution(intent, resolution);
                }
            }
            catch (JsonException)
            {
                // Stored resolution unreadable: live resolution at enqueue still applies.
            }
        }

        return new WatchIntentTrack(
            trackId,
            row.Isrc,
            intent,
            row.SourcePosition,
            ResolveVerifiedReleaseIdentity(row) ?? DeriveReleaseIdentityFromIntent(intent));
    }

    private static PlaylistWatchMissingTrackUpsert ToMissingTrackUpsert(
        WatchIntentTrack track,
        string? snapshotId,
        string? candidateIdentityRevision,
        string? providerReadinessRevision)
        => new(
            track.TrackId,
            track.Isrc,
            track.SourcePosition,
            track.Intent.Title,
            track.Intent.Artist,
            track.Intent.Album,
            track.Intent.DurationMs,
            track.Intent.Cover,
            track.Intent.DeezerId,
            MappingStatus: null,
            snapshotId,
            candidateIdentityRevision,
            providerReadinessRevision,
            ReleaseIdentity: track.ReleaseIdentity ?? DeriveReleaseIdentityFromIntent(track.Intent));

    internal static IReadOnlyList<string> BuildWatchIdentityKeys(
        string? trackId,
        string? isrc,
        DownloadIntent? intent)
    {
        var keys = new List<string>(8);
        AddIdentityKey(keys, "isrc", TrackCandidateValidator.NormalizeIsrc(isrc ?? intent?.Isrc));
        AddIdentityKey(keys, "deezer", intent?.DeezerId);
        AddIdentityKey(keys, "spotify", intent?.SpotifyId);
        AddIdentityKey(keys, "apple", intent?.AppleId);
        AddIdentityKey(keys, "qobuz", intent?.QobuzId);
        AddIdentityKey(keys, "tidal", intent?.TidalId);
        AddIdentityKey(keys, "amazon", intent?.AmazonId);

        var title = NormalizeIdentityToken(intent?.Title);
        var artist = NormalizeIdentityToken(intent?.Artist);
        if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist))
        {
            var durationMs = intent?.DurationMs > 0 ? intent.DurationMs : 0;
            keys.Add($"meta:{artist}|{title}|{durationMs}");
        }

        AddIdentityKey(keys, "track", trackId);
        return keys;
    }

    private static void AddIdentityKey(List<string> keys, string prefix, string? value)
    {
        var normalized = NormalizeIdentityToken(value);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            keys.Add($"{prefix}:{normalized}");
        }
    }

    private static string NormalizeIdentityToken(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();

    internal static int CountRemainingQueueableTracks(
        string source,
        IReadOnlyList<PlaylistTrackCandidate> candidates,
        IReadOnlyList<PlaylistWatchTrackStatusDto> statuses,
        IReadOnlyCollection<string> ignoredTrackIds)
    {
        var ignored = ignoredTrackIds as HashSet<string>
            ?? new HashSet<string>(ignoredTrackIds, StringComparer.OrdinalIgnoreCase);
        var statusByTrackId = statuses
            .Where(static item => !string.IsNullOrWhiteSpace(item.TrackSourceId))
            .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);

        var remaining = 0;
        foreach (var candidate in candidates)
        {
            if (!PlaylistCandidateContract.IsResolvable(source, candidate)
                || (string.Equals(source, AudiomackSource, StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrWhiteSpace(candidate.DeezerId))
                || string.Equals(
                    candidate.MappingStatus,
                    BoomplayWatchlistMappingService.MappingRetryStatus,
                    StringComparison.OrdinalIgnoreCase)
                || ignored.Contains(candidate.TrackSourceId))
            {
                continue;
            }

            if (statusByTrackId.TryGetValue(candidate.TrackSourceId, out var status))
            {
                if (status.LocalTrackId.HasValue)
                {
                    continue;
                }

                var persistedStatus = (status.Status ?? string.Empty).Trim().ToLowerInvariant();
                var identityStatus = (status.IdentityStatus ?? string.Empty).Trim().ToLowerInvariant();
                if (persistedStatus is "blocked" or "ignored"
                    || identityStatus == "review"
                    || string.Equals(
                        status.SyncStatus,
                        BoomplayWatchlistMappingService.MappingRetryStatus,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            remaining++;
        }

        return remaining;
    }

    internal static bool HasAuthoritativeCandidateCountDisagreement(
        int sourceTrackCount,
        int candidateCount)
        => sourceTrackCount != candidateCount;

    internal static DownloadIntent? BuildWatchDownloadIntentFromCandidate(
        string source,
        PlaylistTrackCandidate candidate)
    {
        if (!IsDownloadableWatchSource(source))
        {
            return null;
        }

        var trackId = (candidate.TrackSourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        var spotifyRecommendation = source == RecommendationsSource && trackId.StartsWith("spotify:track:", StringComparison.Ordinal);
        if (spotifyRecommendation) trackId = trackId[14..];
        var canonicalTrackId = source is BoomplaySource or AudiomackSource
            ? (candidate.DeezerId ?? string.Empty).Trim()
            : trackId;
        if (string.IsNullOrWhiteSpace(canonicalTrackId))
        {
            return null;
        }

        var sourceService = source switch
        {
            RecommendationsSource => spotifyRecommendation ? SpotifySource : DeezerSource,
            SmartTracklistSource => DeezerSource,
            BoomplaySource => DeezerSource,
            AudiomackSource => DeezerSource,
            _ => source
        };
        var intent = new DownloadIntent
        {
            SourceService = sourceService,
            SourceUrl = BuildCandidateSourceUrl(sourceService, canonicalTrackId),
            Isrc = candidate.Isrc ?? string.Empty,
            Title = candidate.Title ?? string.Empty,
            Artist = candidate.Artist ?? string.Empty,
            Album = candidate.Album ?? string.Empty,
            AlbumArtist = candidate.Artist ?? string.Empty,
            DurationMs = candidate.DurationMs ?? 0,
            Explicit = candidate.Explicit,
            ReleaseDate = candidate.ReleaseYear?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            Genres = candidate.Genres?
                .Where(static genre => !string.IsNullOrWhiteSpace(genre))
                .Select(static genre => genre.Trim())
                .ToList() ?? new List<string>()
        };

        switch (sourceService)
        {
            case SpotifySource:
                intent.SpotifyId = trackId;
                if (spotifyRecommendation) intent.DeezerId = candidate.DeezerId ?? string.Empty;
                break;
            case DeezerSource:
            case SmartTracklistSource:
                // canonicalTrackId, not trackId. Boomplay and Audiomack playlists download through
                // Deezer, so sourceService has already been rewritten while trackId is still the
                // original provider id here. Deezer
                // has never heard of that id: the track lookup would miss and the finished
                // file would be tagged with it. canonicalTrackId is the matched Deezer id,
                // and it equals trackId for every other source that lands on this branch.
                intent.DeezerId = canonicalTrackId;
                break;
            case BoomplaySource:
                intent.DeezerId = canonicalTrackId;
                break;
            case AppleSource:
                intent.AppleId = trackId;
                break;
            case QobuzSource:
                intent.PreferredEngine = QobuzSource;
                break;
            case TidalSource:
                intent.PreferredEngine = TidalSource;
                break;
        }

        var releaseIdentity = NormalizeReleaseIdentity(candidate.ReleaseIdentity);
        if (releaseIdentity is not null)
        {
            var separator = releaseIdentity.IndexOf(':');
            var provider = releaseIdentity[..separator];
            var releaseId = releaseIdentity[(separator + 1)..];
            if (string.Equals(provider, "deezer", StringComparison.Ordinal))
            {
                intent.DeezerAlbumId = releaseId;
            }
            else if (string.Equals(provider, "apple", StringComparison.Ordinal))
            {
                intent.AppleAlbumId = releaseId;
            }
        }

        return intent;
    }

    private static string BuildCandidateSourceUrl(string source, string trackId)
        => source switch
        {
            SpotifySource => BuildSpotifyTrackUrl(trackId, null),
            DeezerSource or RecommendationsSource or SmartTracklistSource => BuildDeezerTrackUrl(trackId),
            AppleSource => $"https://music.apple.com/song/{Uri.EscapeDataString(trackId)}",
            BoomplaySource => $"https://www.boomplay.com/songs/{Uri.EscapeDataString(trackId)}",
            YouTubeMusicSource => $"https://music.youtube.com/watch?v={Uri.EscapeDataString(trackId)}",
            QobuzSource => BuildQobuzTrackUrl(trackId),
            TidalSource => BuildTidalTrackUrl(trackId),
            _ => string.Empty
        };

    private static bool IsDownloadableWatchSource(string source)
    {
        return source switch
        {
            SpotifySource => true,
            DeezerSource => true,
            RecommendationsSource => true,
            SmartTracklistSource => true,
            AppleSource => true,
            BoomplaySource => true,
            AudiomackSource => true,
            YouTubeMusicSource => true,
            QobuzSource => true,
            TidalSource => true,
            _ => false
        };
    }

    private QueueWatchOptions BuildQueueWatchOptions(QueueWatchOptionsInput input)
    {
        var globalSettings = _settingsService.LoadSettings();
        var preferredEngine = ResolveAutomaticPreferredEngine(input.PreferredEngine, globalSettings);
        return new QueueWatchOptions(
            input.SourceLabel,
            input.WatchlistSource,
            input.WatchlistPlaylistId,
            preferredEngine,
            ResolveDownloadEngineOrder(preferredEngine, input.DownloadEngineOrder, globalSettings),
            input.DownloadVariantMode,
            input.AtmosDestinationFolderId,
            input.RuleSet?.RoutingRules,
            input.RuleSet?.BlockRules,
            input.WatchlistOrigin,
            input.CandidateIdentityRevision,
            input.ProviderReadinessRevision,
            input.AdmissionReleaseKey,
            input.AdmissionRecordingKey);
    }

    private static DownloadEngineOrderSettings? ResolveDownloadEngineOrder(
        string? resolvedPreferredEngine,
        DownloadEngineOrderSettings? itemDownloadEngineOrder,
        DeezSpoTagSettings globalSettings)
    {
        if (!string.Equals(resolvedPreferredEngine, DownloadSourceCatalog.Custom, StringComparison.Ordinal))
        {
            return null;
        }

        return itemDownloadEngineOrder ?? globalSettings.DownloadEngineOrder ?? DownloadEngineOrderSettings.CreateDefault();
    }

    private long? ResolveArtistDestinationFolderId(WatchlistArtistDto artist, IReadOnlyList<FolderDto> folders)
        => artist.DestinationFolderOverride == true
            ? artist.DestinationFolderId
            : FolderContentTypeResolver.ResolveDefaultFolderId(
                folders,
                FolderContentRole.Stereo,
                _settingsService.LoadSettings().MultiQuality?.PrimaryDestinationFolderId);

    private long? ResolvePlaylistDestinationFolderId(
        PlaylistWatchPreferenceDto? preference,
        IReadOnlyList<FolderDto> folders)
        => preference?.DestinationFolderId is > 0
            ? preference.DestinationFolderId
            : FolderContentTypeResolver.ResolveDefaultFolderId(
                folders,
                FolderContentRole.Stereo,
                _settingsService.LoadSettings().MultiQuality?.PrimaryDestinationFolderId);

    private long? ResolveDefaultAtmosDestinationFolderId(IReadOnlyList<FolderDto> folders)
        => FolderContentTypeResolver.ResolveDefaultFolderId(
            folders,
            FolderContentRole.Atmos,
            _settingsService.LoadSettings().MultiQuality?.SecondaryDestinationFolderId);

    private async Task<IReadOnlyList<FolderDto>> GetLibraryFoldersAsync(CancellationToken cancellationToken)
        => _libraryRepository.IsConfigured
            ? await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.GetFoldersAsync(cancellationToken))
            : Array.Empty<FolderDto>();

    private string ResolveGlobalArtistDownloadVariantMode()
    {
        var multiQuality = _settingsService.LoadSettings().MultiQuality;
        return multiQuality?.Enabled == true && multiQuality.SecondaryEnabled
            ? "dual_quality"
            : "standard";
    }

    private static string? ResolveAutomaticPreferredEngine(string? itemPreferredEngine, DeezSpoTagSettings globalSettings)
    {
        var normalizedItemEngine = NormalizePreferredEngine(itemPreferredEngine);
        if (!string.IsNullOrWhiteSpace(normalizedItemEngine))
        {
            return normalizedItemEngine;
        }

        return ManualDownloadPreferenceResolver.ResolvePreferredEngine(globalSettings);
    }

    private static long? ResolveRoutingFolderId(DownloadIntent intent, IReadOnlyList<PlaylistTrackRoutingRule>? rules, long? defaultFolderId)
    {
        if (rules is null || rules.Count == 0)
        {
            return defaultFolderId;
        }

        var matchedRule = WatchlistSelectionPolicy.ResolveRoutingRule(intent, rules);

        return matchedRule?.DestinationFolderId ?? defaultFolderId;
    }

    private static string? NormalizePreferredEngine(string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine))
        {
            return null;
        }

        return DownloadSourceCatalog.NormalizeSourcePolicy(engine);
    }

    private static string NormalizeDownloadVariantMode(string? mode)
    {
        var normalized = string.IsNullOrWhiteSpace(mode)
            ? "standard"
            : mode.Trim().ToLowerInvariant();

        return normalized is "dual_quality" or "atmos_only"
            ? normalized
            : "standard";
    }

    private DownloadIntent CreateAtmosIntent(DownloadIntent sourceIntent, long? atmosDestinationFolderId = null)
    {
        atmosDestinationFolderId ??= _settingsService.LoadSettings().MultiQuality?.SecondaryDestinationFolderId;

        return new DownloadIntent
        {
            SourceService = sourceIntent.SourceService,
            SourceUrl = sourceIntent.SourceUrl,
            SpotifyId = sourceIntent.SpotifyId,
            SpotifyArtistId = sourceIntent.SpotifyArtistId,
            DeezerId = sourceIntent.DeezerId,
            DeezerAlbumId = sourceIntent.DeezerAlbumId,
            DeezerArtistId = sourceIntent.DeezerArtistId,
            AppleId = sourceIntent.AppleId,
            AppleArtistId = sourceIntent.AppleArtistId,
            AppleAlbumId = sourceIntent.AppleAlbumId,
            AppleAlbumName = sourceIntent.AppleAlbumName,
            AppleArtistName = sourceIntent.AppleArtistName,
            AppleIsrc = sourceIntent.AppleIsrc,
            AppleDurationMs = sourceIntent.AppleDurationMs,
            QobuzId = sourceIntent.QobuzId,
            TidalId = sourceIntent.TidalId,
            AmazonId = sourceIntent.AmazonId,
            Isrc = sourceIntent.Isrc,
            Title = sourceIntent.Title,
            Artist = sourceIntent.Artist,
            Album = sourceIntent.Album,
            AlbumArtist = sourceIntent.AlbumArtist,
            Cover = sourceIntent.Cover,
            DurationMs = sourceIntent.DurationMs,
            Position = sourceIntent.Position,
            Genres = new List<string>(sourceIntent.Genres ?? []),
            Label = sourceIntent.Label,
            Copyright = sourceIntent.Copyright,
            Explicit = sourceIntent.Explicit,
            Composer = sourceIntent.Composer,
            ReleaseDate = sourceIntent.ReleaseDate,
            TrackNumber = sourceIntent.TrackNumber,
            DiscNumber = sourceIntent.DiscNumber,
            TrackTotal = sourceIntent.TrackTotal,
            DiscTotal = sourceIntent.DiscTotal,
            Url = sourceIntent.Url,
            Barcode = sourceIntent.Barcode,
            PreferredEngine = DownloadSourceCatalog.Auto,
            Quality = "atmos",
            ContentType = DownloadContentTypes.Atmos,
            DestinationFolderId = atmosDestinationFolderId,
            SecondaryDestinationFolderId = null,
            WatchlistSource = sourceIntent.WatchlistSource,
            WatchlistPlaylistId = sourceIntent.WatchlistPlaylistId,
            WatchlistTrackId = sourceIntent.WatchlistTrackId,
            WatchlistOrigin = sourceIntent.WatchlistOrigin,
            WatchlistUnavailableSettingsFingerprint = sourceIntent.WatchlistUnavailableSettingsFingerprint,
            HasAtmos = sourceIntent.HasAtmos,
            HasAppleDigitalMaster = sourceIntent.HasAppleDigitalMaster,
            Danceability = sourceIntent.Danceability,
            Energy = sourceIntent.Energy,
            Valence = sourceIntent.Valence,
            Acousticness = sourceIntent.Acousticness,
            Instrumentalness = sourceIntent.Instrumentalness,
            Speechiness = sourceIntent.Speechiness,
            Loudness = sourceIntent.Loudness,
            Tempo = sourceIntent.Tempo,
            TimeSignature = sourceIntent.TimeSignature,
            Liveness = sourceIntent.Liveness,
            MusicKey = sourceIntent.MusicKey,
            AllowQualityUpgrade = sourceIntent.AllowQualityUpgrade
        };
    }

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Queue orchestration keeps guardrails and accounting in one flow to preserve strict enqueue semantics.")]
    private readonly DeezSpoTag.Services.Download.Shared.Models.INotificationSink _notifications;

    internal sealed record WatchContentNotification(
        string Kind,
        string Title,
        string Body,
        string DedupeKey,
        string EntityType,
        string EntityId);

    internal static WatchContentNotification? BuildWatchContentNotification(
        int queuedCount,
        string? sourceLabel,
        string? watchlistPlaylistId)
    {
        if (queuedCount <= 0)
        {
            return null;
        }

        var isPlaylist = !string.IsNullOrWhiteSpace(watchlistPlaylistId);
        var label = string.IsNullOrWhiteSpace(sourceLabel)
            ? (isPlaylist ? "Watched playlist" : "Watched artist")
            : sourceLabel.Trim();
        var kind = isPlaylist ? "playlist_updated" : "artist_new_release";
        var entityId = isPlaylist ? watchlistPlaylistId!.Trim() : label;
        var track = queuedCount == 1 ? "track" : "tracks";

        // The key identifies one announcement, not the artist forever: repeats on the same day
        // coalesce, but a later day's distinct update must be able to announce again instead of
        // being suppressed by an incident that is still open.
        var dayBucket = DateTimeOffset.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

        return new WatchContentNotification(
            kind,
            isPlaylist ? $"New in playlist: {label}" : $"New release: {label}",
            $"{queuedCount} {track} queued for download.",
            $"{kind}:{entityId.ToLowerInvariant()}:{dayBucket}",
            isPlaylist ? "playlist" : "artist",
            entityId);
    }

    private async ValueTask NotifyWatchContentQueued(QueueWatchOptions options, int queuedCount)
    {
        var notification = BuildWatchContentNotification(
            queuedCount,
            options.SourceLabel,
            options.WatchlistPlaylistId);
        if (notification is null)
        {
            return;
        }

        await _notifications.TryRaiseAsync(new NotificationRaiseContext(
            notification.Kind,
            notification.Title,
            notification.Body)
        {
            Severity = "Info",
            // The run summary carries outbound delivery; this incident stays in the sidebar.
            SuppressOutbound = true,
            DedupeKey = notification.DedupeKey,
            EntityType = notification.EntityType,
            EntityId = notification.EntityId
        }, _logger);
    }

    private async Task<QueueWatchResult> QueueWatchIntentTracksAsync(
        IReadOnlyCollection<WatchIntentTrack> tracks,
        long? destinationFolderId,
        QueueWatchOptions options,
        CancellationToken cancellationToken)
    {
        using var performanceStage = WatchlistPerformanceMeasurement.Current?.Measure("queue_admission");
        if (tracks.Count == 0)
        {
            return default;
        }

        var watchSettings = _settingsService.LoadSettings();
        if (!watchSettings.WatchEnabled)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "{Source} watch queue skipped because watchlist is disabled.",
                    options.SourceLabel);
            }

            return new QueueWatchResult(
                0,
                0,
                0,
                Deferred: true,
                AttemptedCount: 0,
                FirstFailureMessage: null,
                StopReason: WatchQueueStopReason.WatchlistDisabled,
                RemainingQueueableCount: tracks.Count,
                UnavailableCount: 0);
        }

        using var scope = _serviceProvider.CreateScope();
        var intentService = scope.ServiceProvider.GetRequiredService<DownloadIntentService>();
        var normalizedPreferredEngine = NormalizePreferredEngine(options.PreferredEngine);
        var normalizedDownloadVariantMode = NormalizeDownloadVariantMode(options.DownloadVariantMode);

        var queueContext = new QueuedWatchIntentContext(intentService, options, normalizedDownloadVariantMode);
        var trackList = tracks as IReadOnlyList<WatchIntentTrack> ?? tracks.ToList();
        var queuedCount = 0;
        var completedCount = 0;
        var failedCount = 0;
        var unavailableCount = 0;
        var attemptedCount = 0;
        string? firstFailureMessage = null;
        var deferred = false;
        var stopReason = WatchQueueStopReason.None;
        for (var index = 0; index < trackList.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = trackList[index];
                var identityKeys = BuildWatchIdentityKeys(track.TrackId, track.Isrc, track.Intent);
                if (_queueAdmission.HasAnyAttemptedIdentity(identityKeys))
                {
                    continue;
                }

                // The saved-ignore ledger is checked immediately before admission, on
                // every funnel path: a selection made before the click must not authorize
                // a later enqueue. A check failure defers the track instead of queuing it.
                var ignoreBlockReason = await ResolveSavedIgnoreBlockReasonAsync(options, track.TrackId, cancellationToken);
                if (ignoreBlockReason is not null)
                {
                    var ignoredIntent = PrepareWatchIntent(
                        track.Intent,
                        track.TrackId,
                        options,
                        destinationFolderId,
                        normalizedDownloadVariantMode,
                        normalizedPreferredEngine);
                    await RecordWatchQueueTrackOutcomeAsync(
                        options, track, ignoredIntent, "deferred", ignoreBlockReason, cancellationToken);
                    LogWatchTrackDeferred(options.SourceLabel, track.TrackId, ignoreBlockReason);
                    deferred = true;
                    stopReason = WatchQueueStopReason.TrackDeferred;
                    continue;
                }

                var admissionRecordingKey = !string.IsNullOrWhiteSpace(options.AdmissionRecordingKey)
                    ? options.AdmissionRecordingKey
                    : BuildAdmissionRecordingKey(options.WatchlistSource, options.WatchlistPlaylistId, track.TrackId);
                var admission = _queueAdmission.TryAdmitTrack(1, options.AdmissionReleaseKey, admissionRecordingKey, out var albumContinuation);
                if (!admission.Allowed)
                {
                    LogWatchRunQueueAdmissionDeferred(options, queuedCount);
                    deferred = true;
                    stopReason = admission.Reason;
                    break;
                }

                _queueAdmission.RememberAttemptedIdentities(identityKeys);

                var intent = PrepareWatchIntent(
                    track.Intent,
                    track.TrackId,
                    options,
                    destinationFolderId,
                    normalizedDownloadVariantMode,
                    normalizedPreferredEngine);

                var result = await TryQueuePrimaryIntentAsync(
                    intentService,
                    intent,
                    options.SourceLabel,
                    track.TrackId,
                    options.BlockRules,
                    allowAutomaticSecondaryQuality: false,
                    cancellationToken);
                attemptedCount++;
                if (result is null)
                {
                    _queueAdmission.Release(1, albumContinuation);
                    await TryMarkWatchTrackStatusAsync(
                        options.WatchlistSource,
                        options.WatchlistPlaylistId,
                        track.TrackId,
                        FailedStatus,
                        cancellationToken);
                    await RecordWatchQueueTrackOutcomeAsync(
                        options, track, intent, "failed", "Primary enqueue failed without result.", cancellationToken);
                    failedCount++;
                    if (string.IsNullOrWhiteSpace(firstFailureMessage))
                    {
                        firstFailureMessage = "Primary enqueue failed without result.";
                    }
                    continue;
                }

                var primaryQueuedCount = result.Success ? result.Queued.Count : 0;
                if (primaryQueuedCount > 0) WatchlistPerformanceMeasurement.Current?.RecordFirst("first_successful_enqueue");

                if (ShouldDeferWatchTrack(result))
                {
                    // One deferred track never stops the batch: release its token
                    // (nothing queued) and continue with the next track.
                    _queueAdmission.Release(1, albumContinuation);
                    await RecordWatchQueueTrackOutcomeAsync(
                        options, track, intent, "deferred", result.Message, cancellationToken);
                    LogWatchTrackDeferred(options.SourceLabel, track.TrackId, result.Message);
                    deferred = true;
                    stopReason = WatchQueueStopReason.TrackDeferred;
                    continue;
                }

                // Quota counts queued files only, and only a confirmed queued file can
                // establish the boundary release. Confirm a successful primary before
                // handling it so its paired Atmos sidecar can use that boundary. When
                // the primary queued nothing, release its reservation before handling
                // so an Atmos sidecar queued after the skip can take the freed slot
                // (or the existing boundary continuation) on its own reservation.
                if (primaryQueuedCount > 0)
                {
                    _queueAdmission.ConfirmQueuedFile(
                        options.AdmissionReleaseKey,
                        admissionRecordingKey,
                        albumContinuation);
                }
                else
                {
                    _queueAdmission.Release(1, albumContinuation);
                }

                var trackResult = await HandleQueuedWatchIntentResultAsync(
                    queueContext,
                    result,
                    track,
                    intent,
                    primaryQueuedCount,
                    cancellationToken);
                queuedCount += trackResult.QueuedCount;
                if (trackResult.Completed)
                {
                    completedCount++;
                }

                if (trackResult.Failed)
                {
                    failedCount++;
                    if (string.IsNullOrWhiteSpace(firstFailureMessage))
                    {
                        firstFailureMessage = result.Message;
                    }
                }
                else if (trackResult.Unavailable)
                {
                    unavailableCount++;
                }
            }

        if (stopReason == WatchQueueStopReason.None)
        {
            stopReason = ResolveCompletedStopReason(failedCount, queuedCount);
        }

        await NotifyWatchContentQueued(options, queuedCount);

        return new QueueWatchResult(
            queuedCount,
            completedCount,
            failedCount,
            Deferred: deferred,
            AttemptedCount: attemptedCount,
            FirstFailureMessage: firstFailureMessage,
            StopReason: stopReason,
            RemainingQueueableCount: Math.Max(0, trackList.Count - attemptedCount),
            UnavailableCount: unavailableCount);
    }

    private static WatchQueueStopReason ResolveCompletedStopReason(
        int failedCount,
        int queuedCount)
    {
        return failedCount > 0 && queuedCount == 0
            ? WatchQueueStopReason.TrackFailures
            : WatchQueueStopReason.Completed;
    }

    private void LogWatchRunQueueAdmissionDeferred(
        QueueWatchOptions options,
        int queuedCount)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "{Source} watch queue reached per-run budget. queuedThisRun={QueuedThisRun}",
            options.SourceLabel,
            queuedCount);
    }

    private static string ResolveDeferredDownloadReason(string? message)
        => string.IsNullOrWhiteSpace(message) ? "downloads paused" : message;

    private void LogWatchTrackDeferred(string sourceLabel, string trackId, string? message)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "{Source} watch queue deferred for track {TrackId}: {Reason}",
            sourceLabel,
            trackId,
            ResolveDeferredDownloadReason(message));
    }

    private async Task RecordWatchQueueTrackOutcomeAsync(
        QueueWatchOptions options,
        WatchIntentTrack track,
        DownloadIntent intent,
        string category,
        string? reason,
        CancellationToken cancellationToken)
    {
        var source = NormalizeWatchSource(options.WatchlistSource ?? intent.SourceService);
        var sourceId = (options.WatchlistPlaylistId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        long? runId = null;
        var activeRun = _activePlaylistCheckRun.Value;
        if (activeRun is not null
            && string.Equals(activeRun.Source, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(activeRun.SourceId, sourceId, StringComparison.Ordinal))
        {
            runId = activeRun.Id;
        }
        else
        {
            // Queue admission runs outside the check that populated the missing ledger, so
            // the candidate revision carried by the ledger row is the only durable link to
            // the check that observed this track set. Without an exact revision match the
            // outcome belongs to no recorded check; attributing it to the newest run of
            // the same playlist would rewrite an unrelated check's summary.
            if (string.IsNullOrWhiteSpace(options.CandidateIdentityRevision))
            {
                return;
            }

            runId = await _watchlistHistory.ResolveLatestPlaylistCheckRunIdAsync(
                source,
                sourceId,
                options.CandidateIdentityRevision,
                cancellationToken: cancellationToken);
        }

        if (runId is null)
        {
            return;
        }

        await _watchlistHistory.RecordPlaylistCheckTrackEventsAsync(
            runId.Value,
            [
                new PlaylistWatchCheckTrackEventInsert(
                    track.TrackId,
                    string.IsNullOrWhiteSpace(intent.Title) ? null : intent.Title,
                    string.IsNullOrWhiteSpace(intent.Artist) ? null : intent.Artist,
                    category,
                    TruncateHistoryText(reason, 500),
                    track.SourcePosition)
            ],
            cancellationToken);
    }

    private async Task<QueueWatchTrackResult> HandleQueuedWatchIntentResultAsync(
        QueuedWatchIntentContext context,
        DownloadIntentResult result,
        WatchIntentTrack track,
        DownloadIntent intent,
        int primaryQueuedCount,
        CancellationToken cancellationToken)
    {
        var queuedCount = primaryQueuedCount;
        if (result.Success)
        {
            await TryRecordWatchDownloadClaimsAsync(
                context.Options,
                track.TrackId,
                result.Queued,
                intent.DestinationFolderId,
                cancellationToken);
            queuedCount += await TryQueueAtmosIntentAsync(
                context.IntentService,
                context.NormalizedDownloadVariantMode,
                intent,
                new AtmosQueueRequest(context.Options.SourceLabel, track.TrackId, AfterPrimarySkip: false),
                context.Options,
                cancellationToken);
            await TryMarkWatchTrackStatusAsync(
                context.Options.WatchlistSource,
                context.Options.WatchlistPlaylistId,
                track.TrackId,
                QueuedStatus,
                cancellationToken);
            await RecordWatchQueueTrackOutcomeAsync(
                context.Options, track, intent, "queued", result.Message, cancellationToken);
            return new QueueWatchTrackResult(queuedCount, Completed: false, Failed: false, Unavailable: false);
        }

        if (ShouldKeepSharedQueueClaimPending(result))
        {
            await TryRecordWatchDownloadClaimsAsync(
                context.Options,
                track.TrackId,
                result.RelatedQueueUuids,
                intent.DestinationFolderId,
                cancellationToken);
            await AddPlaylistWatchHistoryStageAsync(
                context.Options.WatchlistSource ?? string.Empty,
                context.Options.WatchlistPlaylistId ?? string.Empty,
                context.Options.SourceLabel,
                1,
                WatchlistHistoryStatus.DuplicateSharedTrackLinked,
                cancellationToken);
            await TryMarkWatchTrackStatusAsync(
                context.Options.WatchlistSource,
                context.Options.WatchlistPlaylistId,
                track.TrackId,
                QueuedStatus,
                cancellationToken);
            await RecordWatchQueueTrackOutcomeAsync(
                context.Options, track, intent, "shared_queue_linked", result.Message, cancellationToken);
            return new QueueWatchTrackResult(queuedCount, Completed: false, Failed: false, Unavailable: false);
        }

        if (ShouldMarkWatchTrackAsCompleted(result))
        {
            if (ShouldPersistBlockedTrackIgnore(result))
            {
                await TryPersistWatchTrackIgnoreAsync(
                    context.Options.WatchlistSource,
                    context.Options.WatchlistPlaylistId,
                    track,
                    cancellationToken);
                await TryMarkWatchTrackStatusAsync(
                    context.Options.WatchlistSource,
                    context.Options.WatchlistPlaylistId,
                    track.TrackId,
                    "blocked",
                    cancellationToken);
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.MarkPlaylistWatchMissingTrackStatusAsync(
                    context.Options.WatchlistSource!,
                    context.Options.WatchlistPlaylistId!,
                    track.TrackId,
                    "blocked",
                    result.Message,
                    retryAfterUtc: null,
                    cancellationToken));
                await RecordWatchQueueTrackOutcomeAsync(
                    context.Options, track, intent, "blocked", result.Message, cancellationToken);
                return new QueueWatchTrackResult(queuedCount, Completed: true, Failed: false, Unavailable: false);
            }
            queuedCount += await TryQueueAtmosIntentAsync(
                context.IntentService,
                context.NormalizedDownloadVariantMode,
                intent,
                new AtmosQueueRequest(context.Options.SourceLabel, track.TrackId, AfterPrimarySkip: true),
                context.Options,
                cancellationToken);
            var libraryDecision = await _serviceProvider.GetRequiredService<DownloadDedupeService>()
                .CheckLibraryPresenceAsync(
                    DownloadDedupeService.FromDownloadIntent(
                        intent,
                        blockRules: context.Options.BlockRules),
                    cancellationToken);
            if (!libraryDecision.LocalTrackId.HasValue)
            {
                await TryMarkWatchTrackStatusAsync(
                    context.Options.WatchlistSource,
                    context.Options.WatchlistPlaylistId,
                    track.TrackId,
                    "missing",
                    cancellationToken);
                await RecordWatchQueueTrackOutcomeAsync(
                    context.Options, track, intent, "failed", result.Message, cancellationToken);
                return new QueueWatchTrackResult(queuedCount, Completed: false, Failed: true, Unavailable: false);
            }
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                context.Options.WatchlistSource!,
                context.Options.WatchlistPlaylistId!,
                new PlaylistWatchTrackVerification(
                    track.TrackId,
                    libraryDecision.LocalTrackId,
                    "identity_verified",
                    libraryDecision.Message),
                cancellationToken));
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_read", () => _libraryRepository.ResolvePlaylistWatchMissingTrackAsync(
                context.Options.WatchlistSource!,
                context.Options.WatchlistPlaylistId!,
                track.TrackId,
                cancellationToken));
            await RecordWatchQueueTrackOutcomeAsync(
                context.Options, track, intent, "already_local", libraryDecision.Message ?? result.Message, cancellationToken);
            return new QueueWatchTrackResult(queuedCount, Completed: true, Failed: false, Unavailable: false);
        }

        if (ShouldMarkWatchTrackUnavailable(result))
        {
            await TryMarkWatchTrackUnavailableAsync(
                context.Options,
                track.TrackId,
                track.Isrc,
                result.Message,
                nextRecheckUtcOverride: null,
                cancellationToken);
            await RecordWatchQueueTrackOutcomeAsync(
                context.Options, track, intent, "unavailable", result.Message, cancellationToken);
            return new QueueWatchTrackResult(queuedCount, Completed: false, Failed: false, Unavailable: true);
        }

        LogWatchEnqueueFailure(context.Options, track, result);
        await TryMarkWatchTrackStatusAsync(
            context.Options.WatchlistSource,
            context.Options.WatchlistPlaylistId,
            track.TrackId,
            FailedStatus,
            cancellationToken);
        await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.MarkPlaylistWatchMissingTrackStatusAsync(
            context.Options.WatchlistSource!,
            context.Options.WatchlistPlaylistId!,
            track.TrackId,
            FailedStatus,
            result.Message,
            retryAfterUtc: null,
            cancellationToken));
        await RecordWatchQueueTrackOutcomeAsync(
            context.Options, track, intent, "failed", result.Message, cancellationToken);
        return new QueueWatchTrackResult(queuedCount, Completed: false, Failed: true, Unavailable: false);
    }

    private DownloadIntent PrepareWatchIntent(
        DownloadIntent intent,
        string trackId,
        QueueWatchOptions options,
        long? destinationFolderId,
        string normalizedDownloadVariantMode,
        string? normalizedPreferredEngine)
    {
        intent.DestinationFolderId = ResolveRoutingFolderId(intent, options.RoutingRules, destinationFolderId);
        if (normalizedDownloadVariantMode == "atmos_only")
        {
            intent = CreateAtmosIntent(intent, options.AtmosDestinationFolderId);
        }
        else if (string.Equals(normalizedPreferredEngine, DownloadSourceCatalog.Custom, StringComparison.Ordinal))
        {
            intent.PreferredEngine = DownloadSourceCatalog.Custom;
            intent.DownloadEngineOrder = options.DownloadEngineOrder ?? DownloadEngineOrderSettings.CreateDefault();
        }
        else if (!string.IsNullOrWhiteSpace(normalizedPreferredEngine))
        {
            intent.PreferredEngine = normalizedPreferredEngine;
        }

        if (HasWatchlistContext(options.WatchlistSource, options.WatchlistPlaylistId))
        {
            intent.WatchlistSource = options.WatchlistSource!;
            intent.WatchlistPlaylistId = options.WatchlistPlaylistId!;
            intent.WatchlistTrackId = trackId;
            intent.WatchlistUnavailableSettingsFingerprint = BuildUnavailableSettingsFingerprint(options);
        }

        intent.WatchlistOrigin = options.WatchlistOrigin ?? string.Empty;

        return CreateManualParityQueueIntent(intent);
    }

    private static DownloadIntent CreateManualParityQueueIntent(DownloadIntent intent)
    {
        if (!HasResolvableSourceIdentity(intent))
        {
            return intent;
        }

        return new DownloadIntent
        {
            SourceService = intent.SourceService,
            SourceUrl = intent.SourceUrl,
            SpotifyId = intent.SpotifyId,
            DeezerId = intent.DeezerId,
            QobuzId = intent.QobuzId,
            TidalId = intent.TidalId,
            AmazonId = intent.AmazonId,
            DeezerAlbumId = intent.DeezerAlbumId,
            DeezerArtistId = intent.DeezerArtistId,
            Isrc = intent.Isrc,
            Title = intent.Title,
            Artist = intent.Artist,
            Album = intent.Album,
            AlbumArtist = intent.AlbumArtist,
            Cover = intent.Cover,
            DurationMs = intent.DurationMs,
            Position = intent.Position,
            Genres = intent.Genres.ToList(),
            Label = intent.Label,
            Copyright = intent.Copyright,
            Explicit = intent.Explicit,
            Composer = intent.Composer,
            ReleaseDate = intent.ReleaseDate,
            TrackNumber = intent.TrackNumber,
            DiscNumber = intent.DiscNumber,
            TrackTotal = intent.TrackTotal,
            DiscTotal = intent.DiscTotal,
            Url = intent.Url,
            Barcode = intent.Barcode,
            PreferredEngine = intent.PreferredEngine,
            Quality = intent.Quality,
            ContentType = intent.ContentType,
            DestinationFolderId = intent.DestinationFolderId,
            SecondaryDestinationFolderId = intent.SecondaryDestinationFolderId,
            AppleId = intent.AppleId,
            WatchlistSource = intent.WatchlistSource,
            WatchlistPlaylistId = intent.WatchlistPlaylistId,
            WatchlistTrackId = intent.WatchlistTrackId,
            WatchlistOrigin = intent.WatchlistOrigin,
            WatchlistUnavailableSettingsFingerprint = intent.WatchlistUnavailableSettingsFingerprint,
            HasAtmos = intent.HasAtmos,
            HasAppleDigitalMaster = intent.HasAppleDigitalMaster,
            AllowQualityUpgrade = true,
            DownloadEngineOrder = intent.DownloadEngineOrder
        };
    }

    private static int? ResolveWatchRequestedLocalQualityRank(DownloadIntent intent)
        => DownloadDedupeService.ResolveRequestedLocalQualityRank(intent.Quality) ?? 3;

    private static bool HasResolvableSourceIdentity(DownloadIntent intent)
    {
        return !string.IsNullOrWhiteSpace(intent.SourceUrl)
               || !string.IsNullOrWhiteSpace(intent.SpotifyId)
               || !string.IsNullOrWhiteSpace(intent.DeezerId)
               || !string.IsNullOrWhiteSpace(intent.AppleId)
               || !string.IsNullOrWhiteSpace(intent.QobuzId)
               || !string.IsNullOrWhiteSpace(intent.TidalId)
               || !string.IsNullOrWhiteSpace(intent.AmazonId);
    }

    private async Task<DownloadIntentResult?> TryQueuePrimaryIntentAsync(
        DownloadIntentService intentService,
        DownloadIntent intent,
        string sourceLabel,
        string trackId,
        IReadOnlyList<PlaylistTrackBlockRule>? blockRules,
        bool allowAutomaticSecondaryQuality,
        CancellationToken cancellationToken)
    {
        try
        {
            return await intentService.EnqueueAsync(
                intent,
                cancellationToken,
                blockRules: blockRules,
                allowAutomaticSecondaryQuality: allowAutomaticSecondaryQuality,
                skipDownloadGate: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Source} watch queue failed for track {TrackId}", sourceLabel, trackId);
            return null;
        }
    }

    private void LogWatchEnqueueFailure(
        QueueWatchOptions options,
        WatchIntentTrack track,
        DownloadIntentResult result)
    {
        var message = string.IsNullOrWhiteSpace(result.Message)
            ? "No item was queued."
            : result.Message.Trim();
        var reasonCodes = result.SkipReasonCodes is { Count: > 0 }
            ? string.Join(",", result.SkipReasonCodes.Where(static code => !string.IsNullOrWhiteSpace(code)))
            : "";
        var reasons = result.SkipReasons is { Count: > 0 }
            ? string.Join(" | ", result.SkipReasons.Where(static reason => !string.IsNullOrWhiteSpace(reason)))
            : "";

        _logger.LogWarning(
            "{Source} watch enqueue failed for playlist {PlaylistId}, track {TrackId} ({Title} - {Artist}). engine={Engine}, message={Message}, reasonCodes={ReasonCodes}, reasons={Reasons}",
            options.SourceLabel,
            options.WatchlistPlaylistId ?? "",
            track.TrackId,
            track.Intent.Title,
            track.Intent.Artist,
            result.Engine,
            message,
            reasonCodes,
            reasons);
    }

    private async Task<int> TryQueueAtmosIntentAsync(
        DownloadIntentService intentService,
        string normalizedDownloadVariantMode,
        DownloadIntent baseIntent,
        AtmosQueueRequest request,
        QueueWatchOptions options,
        CancellationToken cancellationToken)
    {
        if (normalizedDownloadVariantMode != "dual_quality")
        {
            return 0;
        }

        // The Atmos sidecar follows the primary, but the persisted ignore may have
        // landed between the two enqueues: recheck before admitting the sidecar.
        var atmosIgnoreReason = await ResolveSavedIgnoreBlockReasonAsync(options, request.TrackId, cancellationToken);
        if (atmosIgnoreReason is not null)
        {
            _logger.LogInformation(
                "{Source} watch Atmos sidecar deferred for track {TrackId}: {Reason}",
                request.SourceLabel, request.TrackId, atmosIgnoreReason);
            return 0;
        }

        var admissionRecordingKey = !string.IsNullOrWhiteSpace(options.AdmissionRecordingKey)
            ? options.AdmissionRecordingKey
            : BuildAdmissionRecordingKey(options.WatchlistSource, options.WatchlistPlaylistId, request.TrackId);
        if (!_queueAdmission.TryAdmitTrack(1, options.AdmissionReleaseKey, admissionRecordingKey, out var albumContinuation).Allowed)
        {
            return 0;
        }

        var atmosIntent = CreateAtmosIntent(baseIntent, options.AtmosDestinationFolderId);
        try
        {
            var atmosResult = await intentService.EnqueueAsync(
                atmosIntent,
                cancellationToken,
                blockRules: options.BlockRules,
                allowAutomaticSecondaryQuality: false,
                skipDownloadGate: true);
            if (atmosResult.Success)
            {
                _queueAdmission.ConfirmQueuedFile(
                    options.AdmissionReleaseKey,
                    admissionRecordingKey,
                    albumContinuation);
                return 1;
            }

            _queueAdmission.Release(1, albumContinuation);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _queueAdmission.Release(1, albumContinuation);
            var messageSuffix = request.AfterPrimarySkip ? " after primary skip" : string.Empty;
            _logger.LogWarning(
                ex,
                "{Source} watch Atmos queue failed{Suffix} for track {TrackId}",
                request.SourceLabel,
                messageSuffix,
                request.TrackId);
            return 0;
        }
    }

    private static bool HasWatchlistContext(string? watchlistSource, string? watchlistPlaylistId)
    {
        return !string.IsNullOrWhiteSpace(watchlistSource)
               && !string.IsNullOrWhiteSpace(watchlistPlaylistId);
    }

    private async Task TryMarkWatchTrackStatusAsync(
        string? watchlistSource,
        string? watchlistPlaylistId,
        string trackId,
        string status,
        CancellationToken cancellationToken)
    {
        if (!HasWatchlistContext(watchlistSource, watchlistPlaylistId)
            || string.IsNullOrWhiteSpace(trackId))
        {
            return;
        }

        try
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                watchlistSource!,
                watchlistPlaylistId!,
                trackId,
                status,
                cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to mark watch track as {Status}: {Source}:{PlaylistId}:{TrackId}", status, watchlistSource, watchlistPlaylistId, trackId);
            }
        }
    }

    private async Task TryMarkWatchTrackUnavailableAsync(
        QueueWatchOptions options,
        string trackId,
        string? isrc,
        string? reason,
        DateTimeOffset? nextRecheckUtcOverride,
        CancellationToken cancellationToken)
    {
        if (!HasWatchlistContext(options.WatchlistSource, options.WatchlistPlaylistId)
            || string.IsNullOrWhiteSpace(trackId))
        {
            return;
        }

        var nextRecheckUtc = nextRecheckUtcOverride ?? DateTimeOffset.UtcNow.AddDays(UnavailableRecheckDays);
        var message = string.IsNullOrWhiteSpace(reason)
            ? "Track unavailable from enabled sources."
            : reason.Trim();
        try
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.MarkPlaylistWatchTrackUnavailableAsync(
                options.WatchlistSource!,
                options.WatchlistPlaylistId!,
                trackId,
                isrc,
                message,
                BuildUnavailableSettingsFingerprint(options),
                nextRecheckUtc,
                cancellationToken));
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.MarkPlaylistWatchMissingTrackStatusAsync(
                options.WatchlistSource!,
                options.WatchlistPlaylistId!,
                trackId,
                UnavailableStatus,
                message,
                nextRecheckUtc,
                cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Failed to mark watch track unavailable: {Source}:{PlaylistId}:{TrackId}",
                    options.WatchlistSource,
                    options.WatchlistPlaylistId,
                    trackId);
            }
        }
    }

    private async Task TryPersistWatchTrackIgnoreAsync(
        string? watchlistSource,
        string? watchlistPlaylistId,
        WatchIntentTrack track,
        CancellationToken cancellationToken)
    {
        if (!HasWatchlistContext(watchlistSource, watchlistPlaylistId)
            || string.IsNullOrWhiteSpace(track.TrackId))
        {
            return;
        }

        try
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.AddPlaylistWatchIgnoredTracksAsync(
                watchlistSource!,
                watchlistPlaylistId!,
                new List<PlaylistWatchIgnoreInsert> { new(track.TrackId, track.Isrc) },
                cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Failed to persist watch ignore entry: {Source}:{PlaylistId}:{TrackId}",
                    watchlistSource,
                    watchlistPlaylistId,
                    track.TrackId);
            }
        }
    }

    private static bool ShouldMarkWatchTrackAsCompleted(DownloadIntentResult result)
    {
        if (result?.SkipReasonCodes == null || result.SkipReasonCodes.Count == 0)
        {
            return false;
        }

        foreach (var reasonCode in result.SkipReasonCodes)
        {
            switch (reasonCode?.Trim().ToLowerInvariant())
            {
                case "library_duplicate":
                case "library_quality_not_higher":
                case "blocklist_match":
                    return true;
            }
        }

        return false;
    }

    private static bool ShouldKeepSharedQueueClaimPending(DownloadIntentResult result)
    {
        if (result?.SkipReasonCodes == null || result.SkipReasonCodes.Count == 0)
        {
            return false;
        }

        foreach (var reasonCode in result.SkipReasonCodes)
        {
            switch (reasonCode?.Trim().ToLowerInvariant())
            {
                case "queue_duplicate":
                case "queue_insert_ignored":
                    return true;
            }
        }

        return false;
    }

    private static bool ShouldMarkWatchTrackUnavailable(DownloadIntentResult result)
    {
        var normalizedCodes = result.SkipReasonCodes?
            .Where(static code => !string.IsNullOrWhiteSpace(code))
            .Select(NormalizeReasonCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (normalizedCodes.Overlaps(new[]
            {
                "track_unavailable",
                "engine_identity_unavailable",
                "track_identity_unavailable",
                "source_identity_unavailable",
                "qobuz_identity_unavailable",
                "tidal_identity_unavailable",
                "amazon_identity_unavailable",
                "download_url_unavailable",
                "track_not_found",
                "not_found",
                "no_match",
                "no_source_match",
                "metadata_unresolved",
                "source_unavailable_for_track",
                "region_blocked",
                "region_restricted",
                "geo_blocked",
                "geo_restricted",
                "market_restricted",
                "content_not_available_in_region"
            }))
        {
            return true;
        }

        var message = result.Message?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("not available in your", StringComparison.Ordinal)
            || message.Contains("not available in this region", StringComparison.Ordinal)
            || message.Contains("not available in the region", StringComparison.Ordinal)
            || message.Contains("region blocked", StringComparison.Ordinal)
            || message.Contains("region-blocked", StringComparison.Ordinal)
            || message.Contains("geo blocked", StringComparison.Ordinal)
            || message.Contains("geo-blocked", StringComparison.Ordinal)
            || message.Contains("geo restricted", StringComparison.Ordinal)
            || message.Contains("geo-restricted", StringComparison.Ordinal)
            || message.Contains("blocked in your country", StringComparison.Ordinal)
            || message.Contains("not available in your country", StringComparison.Ordinal))
        {
            return true;
        }

        if (message.Contains("credentials", StringComparison.Ordinal)
            || message.Contains("login required", StringComparison.Ordinal)
            || message.Contains("unauthorized", StringComparison.Ordinal)
            || message.Contains("forbidden", StringComparison.Ordinal)
            || message.Contains("rate limit", StringComparison.Ordinal)
            || message.Contains("too many requests", StringComparison.Ordinal)
            || message.Contains("timed out", StringComparison.Ordinal)
            || message.Contains("timeout", StringComparison.Ordinal))
        {
            return false;
        }

        return message.Contains("track not found", StringComparison.Ordinal)
            || message.Contains("track id unavailable", StringComparison.Ordinal)
            || message.Contains("track unavailable", StringComparison.Ordinal)
            || message.Contains("identity unavailable", StringComparison.Ordinal)
            || message.Contains("download url not available", StringComparison.Ordinal)
            || message.Contains("not available from enabled", StringComparison.Ordinal)
            || message.Contains("not found for isrc or metadata", StringComparison.Ordinal)
            || message.Contains("could not be resolved for this download", StringComparison.Ordinal);
    }

    /// <summary>
    /// Fresh saved-ignore read for one watch membership. Returns the truthful block
    /// reason when the membership is ignored, or when the check itself fails (a
    /// failed check never reads as permission to queue); null clears the track.
    /// </summary>
    private async Task<string?> ResolveSavedIgnoreBlockReasonAsync(
        QueueWatchOptions options,
        string trackId,
        CancellationToken cancellationToken)
    {
        var source = options.WatchlistSource;
        var sourceId = options.WatchlistPlaylistId;
        if (string.IsNullOrWhiteSpace(source)
            || string.IsNullOrWhiteSpace(sourceId)
            || string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        try
        {
            var ignored = await WatchlistPerformanceMeasurement.TimeAsync(
                "ledger_read",
                () => _libraryRepository.GetPlaylistWatchIgnoredTrackIdsAsync(source!, sourceId!, cancellationToken));
            return ignored.Contains(trackId, StringComparer.OrdinalIgnoreCase)
                ? "Saved ignore: this membership is ignored for the monitored playlist."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Saved-ignore check failed for {Source}:{SourceId}; deferring admission of {TrackId}.",
                source, sourceId, trackId);
            return "Saved-ignore check is unavailable; admission deferred.";
        }
    }

    private async Task<IReadOnlyList<PlaylistWatchMissingMembershipDto>> ResolveMissingMembershipsForQueueClaimsAsync(
        string source,
        string sourceId,
        string trackId,
        CancellationToken cancellationToken)
    {
        try
        {
            var rows = await _libraryRepository.GetPlaylistWatchMissingTracksAsync(source, sourceId, cancellationToken);
            var row = rows.FirstOrDefault(candidate =>
                string.Equals(candidate.TrackSourceId, trackId, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                return [];
            }

            var memberships = await _libraryRepository.GetPlaylistWatchMissingMembershipsAsync(row.Id, cancellationToken);
            // An ignored member must never receive a claim for work queued under the
            // shared record; a failed ignore check excludes the member rather than
            // reading as permission to serve it.
            var kept = new List<PlaylistWatchMissingMembershipDto>();
            foreach (var membership in memberships)
            {
                try
                {
                    var memberIgnored = await _libraryRepository.GetPlaylistWatchIgnoredTrackIdsAsync(
                        membership.Source, membership.SourceId, cancellationToken);
                    if (memberIgnored.Contains(membership.TrackSourceId, StringComparer.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation(
                            "Skipping watch claim for ignored membership {Source}:{SourceId}:{TrackId}.",
                            membership.Source, membership.SourceId, membership.TrackSourceId);
                        continue;
                    }
                }
                catch (Exception memberEx) when (memberEx is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        memberEx,
                        "Ignore check failed for membership {Source}:{SourceId}; excluding its claim for {TrackId}.",
                        membership.Source, membership.SourceId, membership.TrackSourceId);
                    continue;
                }

                kept.Add(membership);
            }

            return kept.Count > 1 ? kept : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(
                ex,
                "Missing-record memberships unavailable for queue claims {Source}:{SourceId}:{TrackId}; recording the owner claim only.",
                source, sourceId, trackId);
            return [];
        }
    }

    private async Task TryRecordWatchDownloadClaimsAsync(
        QueueWatchOptions options,
        string trackId,
        IReadOnlyCollection<string>? queueUuids,
        long? destinationFolderId,
        CancellationToken cancellationToken)
    {
        if (queueUuids is not { Count: > 0 }
            || !HasWatchlistContext(options.WatchlistSource, options.WatchlistPlaylistId))
        {
            return;
        }

        // A shared missing record queues once for every playlist containing the song:
        // record the claim against each member playlist so finalization and per-playlist
        // status stay correct everywhere. Rows without memberships keep the single claim.
        var memberships = await ResolveMissingMembershipsForQueueClaimsAsync(
            options.WatchlistSource!, options.WatchlistPlaylistId!, trackId, cancellationToken);
        if (memberships.Count > 0)
        {
            foreach (var membership in memberships)
            {
                var member = membership;
                await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistWatchDownloadClaimsAsync(
                    member.Source,
                    member.SourceId,
                    member.TrackSourceId,
                    queueUuids,
                    destinationFolderId,
                    cancellationToken));
            }
        }
        else
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.UpsertPlaylistWatchDownloadClaimsAsync(
                options.WatchlistSource!,
                options.WatchlistPlaylistId!,
                trackId,
                queueUuids,
                destinationFolderId,
                cancellationToken));
        }
        var queueUuid = queueUuids.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(queueUuid))
        {
            await WatchlistPerformanceMeasurement.TimeAsync("ledger_mutation", () => _libraryRepository.MarkPlaylistWatchMissingTrackQueuedAsync(
                options.WatchlistSource!,
                options.WatchlistPlaylistId!,
                trackId,
                queueUuid,
                cancellationToken));
        }
    }

    private static bool ShouldDeferWatchTrack(DownloadIntentResult result)
    {
        _ = result;
        return false;
    }

    private static bool ShouldPersistBlockedTrackIgnore(DownloadIntentResult result)
    {
        if (result?.SkipReasonCodes == null || result.SkipReasonCodes.Count == 0)
        {
            return false;
        }

        return result.SkipReasonCodes.Any(
            reasonCode => string.Equals(reasonCode?.Trim(), "blocklist_match", StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildSpotifyTrackUrl(string trackId, string? sourceUrl)
    {
        return string.IsNullOrWhiteSpace(sourceUrl)
            ? $"https://open.spotify.com/track/{trackId}"
            : sourceUrl;
    }

    private static string BuildDeezerTrackUrl(string trackId)
    {
        return $"https://www.deezer.com/track/{trackId}";
    }

    private static string BuildQobuzTrackUrl(string trackId)
    {
        return $"https://open.qobuz.com/track/{Uri.EscapeDataString(trackId)}";
    }

    private static string BuildTidalTrackUrl(string trackId)
    {
        return $"https://tidal.com/browse/track/{Uri.EscapeDataString(trackId)}";
    }

    private static string ResolveSourceLabel(string source)
        => source switch
        {
            SpotifySource => SpotifyLabel,
            DeezerSource => DeezerLabel,
            AppleSource => "Apple Music",
            BoomplaySource => "Boomplay",
            AudiomackSource => "Audiomack",
            SmartTracklistSource => "Smart Tracklist",
            RecommendationsSource => "Recommendations",
            YouTubeMusicSource => "YouTube Music",
            QobuzSource => "Qobuz",
            TidalSource => "Tidal",
            _ => source
        };

    private static string? EmptyToNull(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string ResolveTidalPlaylistId(string sourceId)
    {
        var value = (sourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return value;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("playlist", StringComparison.OrdinalIgnoreCase))
            {
                return segments[i + 1];
            }
        }

        return segments.Length > 0 ? segments[^1] : string.Empty;
    }

    private static string ResolveQobuzPlaylistUrl(string sourceId)
    {
        var value = (sourceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out _)
            ? value
            : $"https://open.qobuz.com/playlist/{Uri.EscapeDataString(value)}";
    }

    private static string? BuildTidalPlaylistImageUrl(string? imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
        {
            return null;
        }

        var normalized = imageId.Trim().Replace("-", "/", StringComparison.Ordinal).Trim('/');
        return string.IsNullOrWhiteSpace(normalized)
            ? null
            : $"https://resources.tidal.com/images/{normalized}/1280x1280.jpg";
    }

    private static string ResolveTidalArtistName(JsonElement track)
    {
        if (track.TryGetProperty(JsonArtistProperty, out var artist) && artist.ValueKind == JsonValueKind.Object)
        {
            var name = GetJsonString(artist, "name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }

        if (track.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
        {
            var names = artists.EnumerateArray()
                .Select(artist => artist.ValueKind == JsonValueKind.Object ? GetJsonString(artist, "name") : null)
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name!.Trim())
                .ToList();
            if (names.Count > 0)
            {
                return string.Join(", ", names);
            }
        }

        return string.Empty;
    }

    private static string GetHtmlText(HtmlNode node, string xpath)
    {
        var text = node.SelectSingleNode(xpath)?.InnerText ?? string.Empty;
        return HtmlEntity.DeEntitize(text).Trim();
    }

    private static int ParseClockDurationSeconds(string? value)
    {
        var parts = (value ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var parsed))
            {
                return 0;
            }

            total = (total * 60) + parsed;
        }

        return total;
    }

    private static string BuildDeezerCoverUrl(string? coverId)
    {
        if (string.IsNullOrWhiteSpace(coverId))
        {
            return string.Empty;
        }

        return $"https://cdns-images.dzcdn.net/images/cover/{coverId}/1000x1000-000000-80-0-0.jpg";
    }

    private static string? ResolveIntentTrackId(DownloadIntent intent)
    {
        if (!string.IsNullOrWhiteSpace(intent.SpotifyId))
        {
            return intent.SpotifyId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(intent.DeezerId))
        {
            return intent.DeezerId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(intent.AppleId))
        {
            return intent.AppleId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(intent.QobuzId))
        {
            return intent.QobuzId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(intent.TidalId))
        {
            return intent.TidalId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(intent.SourceUrl))
        {
            return intent.SourceUrl.Trim();
        }

        return null;
    }

    private static bool TryParseRecommendationLibraryId(string? stationId, out long libraryId)
    {
        libraryId = 0;
        if (string.IsNullOrWhiteSpace(stationId))
        {
            return false;
        }

        var value = stationId.Trim();
        if (LibraryRecommendationService.TryParseWeeklyStation(value, out libraryId, out _, out _)) return true;
        if (!value.StartsWith("daily-rotation:l", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = value.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            return false;
        }

        var libraryPart = parts[1];
        if (!libraryPart.StartsWith("l", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return long.TryParse(libraryPart[1..], out libraryId) && libraryId > 0;
    }

    private static string NormalizeWatchSource(string? source)
    {
        var normalized = source?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized switch
        {
            "smarttracks" => SmartTracklistSource,
            "recommendation" => RecommendationsSource,
            "itunes" => AppleSource,
            "applemusic" => AppleSource,
            _ => string.IsNullOrWhiteSpace(normalized) ? DeezerSource : normalized
        };
    }

    private static bool TryGetSpotifyArtistTopTracksSourceId(string? sourceId, out string artistId)
    {
        artistId = string.Empty;
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return false;
        }

        const string prefix = "artist-top:";
        if (!sourceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        artistId = sourceId.Substring(prefix.Length).Trim();
        return !string.IsNullOrWhiteSpace(artistId);
    }

    private static bool IsSpotifyHomeTrendingSourceId(string? sourceId)
    {
        return !string.IsNullOrWhiteSpace(sourceId)
               && string.Equals(
                   sourceId.Trim(),
                   SpotifyHomeTrendingSourceId,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHomeTrendingSourceId(string? sourceId)
        => IsSpotifyHomeTrendingSourceId(sourceId);

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetRawText();
        }

        if (value.ValueKind == JsonValueKind.True)
        {
            return bool.TrueString;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return bool.FalseString;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            return GetJsonStringFromObject(value);
        }

        return null;
    }

    private static string? GetJsonStringFromObject(JsonElement value)
    {
        var candidate = JsonStringObjectPropertyNames
            .Select(propertyName => value.TryGetProperty(propertyName, out var candidate) ? candidate : default)
            .FirstOrDefault(candidate => candidate.ValueKind == JsonValueKind.String);
        return candidate.ValueKind == JsonValueKind.String ? candidate.GetString() : null;
    }

    private static int? GetJsonInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static List<string> ReadJsonStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return new List<string>();
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!.Trim())
            .ToList();
    }

    private static string? ResolveAppleArtworkUrl(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("artwork", out var artwork)
            || artwork.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!artwork.TryGetProperty("url", out var urlValue)
            || urlValue.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var url = urlValue.GetString();
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var width = GetJsonInt(artwork, "width") ?? 1000;
        var height = GetJsonInt(artwork, "height") ?? 1000;

        return url
            .Replace("{w}", width.ToString(), StringComparison.Ordinal)
            .Replace("{h}", height.ToString(), StringComparison.Ordinal)
            .Replace("{f}", "jpg", StringComparison.Ordinal);
    }

    private sealed record QueueWatchOptions(
        string SourceLabel,
        string? WatchlistSource,
        string? WatchlistPlaylistId,
        string? PreferredEngine,
        DownloadEngineOrderSettings? DownloadEngineOrder,
        string? DownloadVariantMode,
        long? AtmosDestinationFolderId,
        IReadOnlyList<PlaylistTrackRoutingRule>? RoutingRules,
        IReadOnlyList<PlaylistTrackBlockRule>? BlockRules,
        string? WatchlistOrigin,
        string? CandidateIdentityRevision,
        string? ProviderReadinessRevision,
        string? AdmissionReleaseKey = null,
        string? AdmissionRecordingKey = null);

    private sealed record WatchIntentTrack(
        string TrackId,
        string? Isrc,
        DownloadIntent Intent,
        int? SourcePosition = null,
        string? ReleaseIdentity = null);

    private interface IPlaylistSourceAdapter
    {
        string Source { get; }
        Task<LivePlaylistSnapshot> FetchAsync(string sourceId, int maxCandidates, CancellationToken cancellationToken);
        Task<LivePlaylistSnapshotMetadata> FetchHeadAsync(string sourceId, CancellationToken cancellationToken);
    }

    private sealed class PlaylistSourceAdapter : IPlaylistSourceAdapter
    {
        private readonly Func<string, int, CancellationToken, Task<LivePlaylistSnapshot>> _fetch;
        private readonly Func<string, CancellationToken, Task<LivePlaylistSnapshotMetadata>> _fetchHead;

        public PlaylistSourceAdapter(
            string source,
            Func<string, int, CancellationToken, Task<LivePlaylistSnapshot>> fetch,
            Func<string, CancellationToken, Task<LivePlaylistSnapshotMetadata>> fetchHead)
        {
            Source = source;
            _fetch = fetch;
            _fetchHead = fetchHead;
        }

        public string Source { get; }

        public Task<LivePlaylistSnapshot> FetchAsync(
            string sourceId,
            int maxCandidates,
            CancellationToken cancellationToken)
            => _fetch(sourceId, maxCandidates, cancellationToken);

        public Task<LivePlaylistSnapshotMetadata> FetchHeadAsync(
            string sourceId,
            CancellationToken cancellationToken)
            => _fetchHead(sourceId, cancellationToken);
    }

    private readonly record struct TidalPlaylistItemsPage(JsonElement Items, int Total, int? FailureHttpStatusCode = null, DateTimeOffset? RetryAfterUtc = null);

    private sealed record AppleHomeTrendingItem(
        string Id,
        string Title,
        string Artist,
        string AlbumName,
        string? CoverUrl,
        string? Url,
        int DurationSeconds);

    private sealed record ApplePlaylistWatchData(
        string Name,
        string? Description,
        string? ImageUrl,
        int? TrackCount,
        IReadOnlyCollection<WatchIntentTrack> Tracks,
        bool IsComplete);

    private sealed record BoomplayPlaylistWatchData(
        string Name,
        string? Description,
        string? ImageUrl,
        int? TrackCount,
        IReadOnlyCollection<WatchIntentTrack> Tracks);

    private sealed record SmartTracklistWatchData(
        string Name,
        string? Description,
        string? ImageUrl,
        int? TrackCount,
        IReadOnlyCollection<WatchIntentTrack> Tracks);
}

public sealed class PlaylistWatchReconciler
{
    private readonly WatchlistEngine _engine;

    internal PlaylistWatchReconciler(WatchlistEngine engine)
    {
        _engine = engine;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _executionGates = new();

    internal async Task<T> WithPlaylistExecutionAsync<T>(string source, string sourceId,
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var key = source.Trim().ToLowerInvariant() + ":" + sourceId.Trim();
        var gate = _executionGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try { return await action(); }
        finally { gate.Release(); }
    }

    public Task<PreparedPlaylistSnapshot> PreparePlaylistSnapshotAsync(
        PlaylistWatchlistDto playlist, PlaylistHeadSnapshot? head, CancellationToken cancellationToken)
        => _engine.PreparePlaylistSnapshotAsync(playlist, head, cancellationToken);

    public Task<PlaylistReconciliationResult> ReconcilePlaylistAsync(
        PlaylistWatchlistDto playlist, CancellationToken cancellationToken,
        bool forceMediaServerSync = false, PlaylistHeadSnapshot? prefetchedHead = null,
        PreparedPlaylistSnapshot? preparedSnapshot = null,
        Func<Task<bool>>? validateClaim = null)
        => WithPlaylistExecutionAsync(playlist.Source, playlist.SourceId, async () =>
        {
            if (validateClaim is not null && !await validateClaim())
                return new PlaylistReconciliationResult(false, "Prepared request was superseded.",
                    playlist.TrackCount ?? 0, 0, 0, 0, 0, 0, 1, null, FailureFingerprint: "prepared_snapshot_obsolete");
            // A direct/manual source read supersedes any older preparation still in flight.
            // Update existing work only; a manual operation must not create a second queue job.
            if (preparedSnapshot is null)
                await _engine.InvalidatePreparedPlaylistRequestAsync(playlist.Source, playlist.SourceId, cancellationToken);
            return await _engine.ReconcilePlaylistAsync(playlist, cancellationToken, forceMediaServerSync, prefetchedHead, preparedSnapshot);
        }, cancellationToken);

    /// <summary>Read-only head fetch used by the platform snapshot discovery phase.</summary>
    public Task<PlaylistHeadSnapshot> FetchPlaylistHeadAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
        => _engine.FetchPlaylistHeadAsync(source, sourceId, cancellationToken);

    public Task<PlaylistWatchlistDto> RefreshPlaylistMetadataOnlyAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken,
        bool forceArtworkRefresh = false)
        => _engine.RefreshPlaylistMetadataOnlyAsync(playlist, cancellationToken, forceArtworkRefresh);

    public Task<IReadOnlyList<PlaylistReconciliationResult>> AdmitDueMissingTracksFromLedgerAsync(
        IReadOnlyList<PlaylistWatchlistDto> playlists,
        CancellationToken cancellationToken,
        bool allowBelowQuota = false)
        => _engine.AdmitDueMissingTracksFromLedgerAsync(playlists, cancellationToken, allowBelowQuota);

    public Task<ArtistWatchQueueOutcome> AdmitSpotifyWatchTracksToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<SpotifyTrackSummary> tracks,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
        => _engine.AdmitSpotifyWatchTracksToLedgerAsync(artist, tracks, options, releasePositionBase, cancellationToken);

    public Task<ArtistWatchQueueOutcome> AdmitDeezerWatchTracksToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<GwTrack> tracks,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
        => _engine.AdmitDeezerWatchTracksToLedgerAsync(artist, tracks, options, releasePositionBase, cancellationToken);

    public Task<ArtistWatchQueueOutcome> AdmitAppleWatchIntentsToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<DownloadIntent> intents,
        ArtistWatchQueueOptions options,
        int releasePositionBase,
        CancellationToken cancellationToken)
        => _engine.AdmitAppleWatchIntentsToLedgerAsync(artist, intents, options, releasePositionBase, cancellationToken);

    public Task<ArtistWatchQueueOutcome> AdmitWatchIntentsToLedgerAsync(
        WatchlistArtistDto artist,
        IReadOnlyCollection<DownloadIntent> intents,
        ArtistWatchQueueOptions options,
        string platformLabel,
        int releasePositionBase,
        CancellationToken cancellationToken)
        => _engine.AdmitWatchIntentsToLedgerAsync(artist, intents, options, platformLabel, releasePositionBase, cancellationToken);

    public Task<IReadOnlyList<PlaylistTrackCandidate>> GetPlaylistTrackCandidatesAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
        => _engine.GetPlaylistTrackCandidatesAsync(source, sourceId, cancellationToken);

    public Task<IReadOnlyList<PlaylistTrackCandidate>> GetCachedPlaylistTrackCandidatesAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
        => _engine.GetCachedPlaylistTrackCandidatesAsync(source, sourceId, cancellationToken);

    public async Task<IReadOnlyList<PlaylistWatchBlockedTrackDto>> GetBlockedTrackDetailsAsync(
        IReadOnlyList<PlaylistWatchIgnoredTrackDto> ignoredTracks,
        CancellationToken cancellationToken)
    {
        if (ignoredTracks.Count == 0)
        {
            return Array.Empty<PlaylistWatchBlockedTrackDto>();
        }

        var rows = new List<PlaylistWatchBlockedTrackDto>(ignoredTracks.Count);
        foreach (var group in ignoredTracks.GroupBy(
                     static item => $"{item.Source}:{item.SourceId}",
                     StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = group.First();
            var candidates = (await _engine.GetCachedPlaylistTrackCandidatesAsync(
                    first.Source,
                    first.SourceId,
                    cancellationToken))
                .ToDictionary(static candidate => candidate.TrackSourceId, StringComparer.OrdinalIgnoreCase);
            foreach (var ignored in group)
            {
                candidates.TryGetValue(ignored.TrackSourceId, out var candidate);
                if (candidate is null
                    && string.IsNullOrWhiteSpace(ignored.FallbackTitle)
                    && string.Equals(ignored.Source, "spotify", StringComparison.OrdinalIgnoreCase))
                {
                    candidate = await _engine.ResolveSpotifyTrackCandidateByIdAsync(
                        ignored.TrackSourceId, cancellationToken);
                }
                // Name/artwork fallback: candidate cache first, then the watch-track
                // row recorded in the library. The raw track source ID is only the
                // last resort when neither source knows the track.
                var title = !string.IsNullOrWhiteSpace(candidate?.Title)
                    ? candidate.Title
                    : !string.IsNullOrWhiteSpace(ignored.FallbackTitle)
                        ? ignored.FallbackTitle!
                        : ignored.TrackSourceId;
                rows.Add(new PlaylistWatchBlockedTrackDto(
                    ignored.Source,
                    ignored.SourceId,
                    ignored.PlaylistName,
                    ignored.TrackSourceId,
                    title,
                    !string.IsNullOrWhiteSpace(candidate?.Artist) ? candidate.Artist : ignored.FallbackArtist ?? string.Empty,
                    !string.IsNullOrWhiteSpace(candidate?.Album) ? candidate.Album : ignored.FallbackAlbum ?? string.Empty,
                    candidate?.Isrc ?? ignored.Isrc ?? string.Empty)
                {
                    ArtworkUrl = !string.IsNullOrWhiteSpace(candidate?.CoverUrl)
                        ? candidate.CoverUrl
                        : ignored.FallbackArtworkUrl
                });
            }
        }

        return rows;
    }

    public Task<int> RecoverInvalidPendingWatchClaimsAsync(CancellationToken cancellationToken = default)
        => _engine.RecoverInvalidPendingWatchClaimsAsync(cancellationToken);

    public Task UpdatePlaylistStateAsync(
        string source,
        string sourceId,
        int? trackCount,
        string? snapshotId,
        WatchlistPlaylistState state,
        string? lastRunMessage,
        DateTimeOffset? nextAttemptUtc,
        int? consecutiveFailures,
        CancellationToken cancellationToken,
        bool touchLastChecked = true)
        => _engine.UpdatePlaylistStateAsync(
            source,
            sourceId,
            trackCount,
            snapshotId,
            state,
            lastRunMessage,
            nextAttemptUtc,
            consecutiveFailures,
            cancellationToken,
            touchLastChecked);
}

public static class WatchlistSelectionPolicy
{
    public static PlaylistTrackRoutingRule? ResolveRoutingRule(
        DownloadIntent intent,
        IReadOnlyList<PlaylistTrackRoutingRule> rules)
        => rules
            .OrderBy(static rule => rule.Order)
            .FirstOrDefault(rule => RuleMatches(intent, rule));

    private static bool RuleMatches(DownloadIntent intent, PlaylistTrackRoutingRule rule)
        => rule.ConditionField switch
        {
            "artist" => EvalString(intent.Artist, rule.ConditionOperator, rule.ConditionValue),
            "title" => EvalString(intent.Title, rule.ConditionOperator, rule.ConditionValue),
            "album" => EvalString(intent.Album, rule.ConditionOperator, rule.ConditionValue),
            "genre" => EvalGenres(intent.Genres, rule.ConditionOperator, rule.ConditionValue),
            "explicit" => rule.ConditionOperator == "is_true" ? intent.Explicit == true : intent.Explicit != true,
            "year" => EvalYear(intent.ReleaseDate, rule.ConditionOperator, rule.ConditionValue),
            _ => false
        };

    private static bool EvalString(string value, string operation, string conditionValue)
        => operation switch
        {
            "contains" => value.Contains(conditionValue, StringComparison.OrdinalIgnoreCase),
            "equals" => string.Equals(value, conditionValue, StringComparison.OrdinalIgnoreCase),
            "starts_with" => value.StartsWith(conditionValue, StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static bool EvalGenres(List<string>? genres, string operation, string conditionValue)
    {
        var normalized = conditionValue?.Trim();
        return !string.IsNullOrWhiteSpace(normalized)
            && genres?.Any(genre => !string.IsNullOrWhiteSpace(genre) && EvalString(genre.Trim(), operation, normalized)) == true;
    }

    private static bool EvalYear(string? releaseDate, string operation, string conditionValue)
    {
        var value = releaseDate?.Trim();
        if (value is not { Length: >= 4 }
            || !int.TryParse(value[..4], out var trackYear)
            || !int.TryParse(conditionValue?.Trim(), out var ruleYear))
        {
            return false;
        }

        return operation switch
        {
            "gte" => trackYear >= ruleYear,
            "lte" => trackYear <= ruleYear,
            _ => trackYear == ruleYear
        };
    }
}
