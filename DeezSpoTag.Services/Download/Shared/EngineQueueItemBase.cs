using System.Text.Json.Serialization;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Core.Models;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>
/// One download identity the existing matrix resolved from a Fallback Search seed,
/// tied to the saved plan step it may dispatch. Ordered as the saved plan is ordered.
/// </summary>
public sealed record FallbackSeedMappedCandidate(
    string Engine,
    string Id,
    string Url,
    string StepId,
    string? Quality);

/// <summary>A durable alternate-release search claim for one retry generation.</summary>
public sealed record FallbackSeedReservationMarker(int Generation, DateTimeOffset ClaimedAtUtc);

public abstract class EngineQueueItemBase : MusicKeyAudioFeaturesBase
{    public string Id { get; set; } = "";
    public string Engine { get; set; } = "";
    public string QueueOrigin { get; set; } = "";
    public string SourceService { get; set; } = "";
    /// <summary>The initiating UI, retained separately from the catalog source and delivering engine.</summary>
    public string DownloadOrigin { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string CollectionName { get; set; } = "";
    public string CollectionType { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Isrc { get; set; } = "";
    public List<string> Genres { get; set; } = new();
    public string Label { get; set; } = "";
    public string Copyright { get; set; } = "";
    public bool? Explicit { get; set; }
    public string Composer { get; set; } = "";
    public string Url { get; set; } = "";
    public string Barcode { get; set; } = "";
    public string DeezerId { get; set; } = "";
    public string DeezerArtistId { get; set; } = "";
    public string AppleId { get; set; } = "";
    public string AppleArtistId { get; set; } = "";
    public string AppleAlbumId { get; set; } = "";
    public string AppleAlbumName { get; set; } = "";
    public string AppleArtistName { get; set; } = "";
    public string AppleIsrc { get; set; } = "";
    public int? AppleDurationMs { get; set; }
    public string QobuzId { get; set; } = "";
    public string TidalId { get; set; } = "";
    /// <summary>Quality tier saved with the matrix Tidal identity, when established.</summary>
    public string TidalAudioQuality { get; set; } = "";
    /// <summary>Media tags saved with the matrix Tidal identity, when established.</summary>
    public List<string> TidalMediaTags { get; set; } = new();
    /// <summary>Audio modes saved with the matrix Tidal identity, when established.</summary>
    public List<string> TidalAudioModes { get; set; } = new();
    public string AmazonId { get; set; } = "";
    public string SoundCloudId { get; set; } = "";
    public string LyricsIdentityTitle { get; set; } = "";
    public string LyricsIdentityArtist { get; set; } = "";
    public string LyricsIdentityAlbum { get; set; } = "";
    public string LyricsIdentityIsrc { get; set; } = "";
    public int LyricsIdentityDurationSeconds { get; set; }
    public string LyricsIdentitySpotifyId { get; set; } = "";
    public string LyricsIdentityDeezerId { get; set; } = "";
    public string LyricsIdentityAppleId { get; set; } = "";
    public string LyricsIdentityQobuzId { get; set; } = "";
    public string LyricsIdentityTidalId { get; set; } = "";
    public string LyricsIdentityAmazonId { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string WatchlistSource { get; set; } = "";
    public string WatchlistPlaylistId { get; set; } = "";
    public string WatchlistTrackId { get; set; } = "";
    public string WatchlistOrigin { get; set; } = "";
    public string WatchlistUnavailableSettingsFingerprint { get; set; } = "";
    public string Cover { get; set; } = "";
    /// <summary>Artwork for queue presentation only; never used as the tagging artwork source.</summary>
    public string DisplayCoverUrl { get; set; } = "";
    /// <summary>The validated recording that supplied <see cref="DisplayCoverUrl"/>.</summary>
    public string DisplayCoverIdentityKey { get; set; } = "";
    /// <summary>True when a different validated recording replaced previously accepted artwork.</summary>
    public bool DisplayCoverInvalidated { get; set; }
    public QueueSourceSettingsSnapshot SourceSettingsSnapshot { get; set; } = new();
    public int AutoIndex { get; set; }
    public string Quality { get; set; } = "";
    public string RequestedQuality { get; set; } = "";
    public string DeliveredQuality { get; set; } = "";
    public LyricsArtifactState LyricsArtifacts { get; set; } = new();
    public List<Dictionary<string, object>> Files { get; set; } = new();
    public int DurationSeconds { get; set; }
    public string ReleaseDate { get; set; } = "";
    public int Position { get; set; }
    public int TrackNumber { get; set; }
    public int DiscNumber { get; set; }
    public int TrackTotal { get; set; }
    public int DiscTotal { get; set; }
    public int SpotifyTrackNumber { get; set; }
    public int SpotifyDiscNumber { get; set; }
    public int SpotifyTotalTracks { get; set; }
    public bool UseAlbumTrackNumber { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AppliedPlaylistCompilation { get; set; }
    public string SpotifyId { get; set; } = "";

    /// <summary>
    ///     The exact YouTube Music video id for this recording, when one is known. The
    ///     canonical source URL is authoritative over any conflicting video id, and the field
    ///     never turns YouTube into a downloadable audio engine: it persists identity only.
    /// </summary>
    public string YouTubeMusicId { get; set; } = "";

    /// <summary>The canonical music.youtube.com watch URL for the exact video.</summary>
    public string YouTubeMusicUrl { get; set; } = "";
    /// <summary>The exact selected item, retained as provenance while YouTubeMusicId is the resolved song.</summary>
    public string OriginalYouTubeMusicId { get; set; } = "";
    public string OriginalYouTubeMusicUrl { get; set; } = "";

    /// <summary>The resolved song/art-track entry, distinct from the originally selected video.</summary>
    public string ResolvedYouTubeSongId { get; set; } = "";
    public string ResolvedYouTubeSongUrl { get; set; } = "";
    public int? ResolvedYouTubeSongDurationMs { get; set; }
    public string SpotifyArtistId { get; set; } = "";
    public string ArtistArtworkProvider { get; set; } = "";
    public string ArtistArtworkSourceUrl { get; set; } = "";
    public string ArtistArtworkResolutionMethod { get; set; } = "";
    public int? ArtistArtworkWidth { get; set; }
    public int? ArtistArtworkHeight { get; set; }
    public bool ArtistArtworkExistingRetained { get; set; }
    public int Size { get; set; } = 1;
    public int Downloaded { get; set; }
    public int Failed { get; set; }
    public double Progress { get; set; }
    public double TotalSize { get; set; }
    public double Speed { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public string ErrorMessage { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string ExpectedFinalOutputPath { get; set; } = "";
    public string Profile { get; set; } = "";
    public string QualityBucket { get; set; } = "";
    public bool MultiQualityAtmosSecondary { get; set; }
    [JsonPropertyName("finalDestinations")]
    public Dictionary<string, string> FinalDestinations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long? DestinationFolderId { get; set; }
    public List<DeezSpoTag.Services.Download.Fallback.FallbackPlanStep> FallbackPlan { get; set; } = new();
    public List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt> FallbackHistory { get; set; } = new();

    /// <summary>
    /// Typed outcomes of the original identity matrix, one per platform. Later audio
    /// dispatch reads only these answers (plus the approved IDs): a platform with no
    /// approved ID is skipped without another catalog lookup.
    /// </summary>
    public List<MatrixPlatformOutcome> MatrixOutcomes { get; set; } = new();

    /// <summary>
    /// The retry generation this payload is currently executing. Each automatic retry
    /// bumps it; fallback-attempt diagnostics of earlier generations are retained for
    /// diagnosis while the current walk records and decides from its own generation only.
    /// </summary>
    public int RetryGeneration { get; set; }
    /// <summary>
    /// Semantic identity-preparation stage persisted with this payload ("original-complete",
    /// "metadata-recovery-complete"). Separate from the operational <see cref="RetryGeneration"/>.
    /// </summary>
    public string IdentityPreparationStage { get; set; } = "";
    /// <summary>
    /// Atomic claim that one consumer is searching an alternate release for
    /// <see cref="RetryGeneration"/>; written before the search and released on an
    /// operational failure, so a duplicate search cannot be dispatched concurrently.
    /// </summary>
    public FallbackSeedReservationMarker? FallbackSeedReservation { get; set; }
    public string ResolutionStatus { get; set; } = "";
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public string ResolvedEngine { get; set; } = "";
    public string ResolvedSourceUrl { get; set; } = "";
    public string ResolvedQuality { get; set; } = "";
    public int? ResolvedAutoIndex { get; set; }
    public string ResolutionError { get; set; } = "";

    /// <summary>
    /// Fallback Search seed state: the verified alternate-edition catalog entry found after
    /// the original matrix conclusively could not map the requested edition. This is
    /// metadata handed back to the existing matrix resolver; it is never a download
    /// instruction, never written to the requested edition's SourceUrl/ResolvedSourceUrl,
    /// and never overwrites the saved matrix IDs or tag fields.
    /// </summary>
    public string FallbackSeedCatalog { get; set; } = "";
    public string FallbackSeedId { get; set; } = "";
    public string FallbackSeedUrl { get; set; } = "";
    public string FallbackSeedTitle { get; set; } = "";
    public string FallbackSeedArtist { get; set; } = "";
    public string FallbackSeedAlbum { get; set; } = "";
    public string FallbackSeedIsrc { get; set; } = "";
    public int? FallbackSeedDurationMs { get; set; }
    public int? FallbackSeedGeneration { get; set; }

    /// <summary>
    /// Seed keys already consumed ("catalog:id"), persisted so a requeue, retry or restart
    /// never searches for or dispatches the same alternate edition again.
    /// </summary>
    public List<string> FallbackSeedTriedKeys { get; set; } = new();

    /// <summary>
    /// Mapped candidates the matrix resolved from the seed, in saved-plan order. The seed
    /// pass runs once; a failed mapped download advances to the next untried candidate
    /// from this same list, never to a newly searched seed.
    /// </summary>
    public List<FallbackSeedMappedCandidate> FallbackSeedMappedCandidates { get; set; } = new();

    /// <summary>Step IDs of mapped candidates already dispatched for this seed.</summary>
    public List<string> FallbackSeedAttemptedStepIds { get; set; } = new();

    /// <summary>The mapped candidate currently selected for acquisition.</summary>
    public string FallbackSeedMappedEngine { get; set; } = "";
    public string FallbackSeedMappedId { get; set; } = "";
    public string FallbackSeedMappedUrl { get; set; } = "";
    public string FallbackSeedMappedStepId { get; set; } = "";

    /// <summary>Whether a seed was accepted for the retry generation this payload is executing.</summary>
    public bool HasFallbackSeedForCurrentGeneration()
        => !string.IsNullOrWhiteSpace(FallbackSeedCatalog)
           && !string.IsNullOrWhiteSpace(FallbackSeedId)
           && FallbackSeedGeneration == RetryGeneration;

    /// <summary>
    /// Whether the currently selected mapped candidate belongs to this engine's current
    /// saved step. The mapped identity is consulted for acquisition only.
    /// </summary>
    public bool HasFallbackSeedMappedAudioFor(string engine)
    {
        if (string.IsNullOrWhiteSpace(FallbackSeedMappedId)
            || string.IsNullOrWhiteSpace(FallbackSeedMappedUrl)
            || string.IsNullOrWhiteSpace(FallbackSeedMappedStepId)
            || string.IsNullOrWhiteSpace(FallbackSeedMappedEngine)
            || !string.Equals(FallbackSeedMappedEngine, engine, StringComparison.OrdinalIgnoreCase)
            || AutoIndex < 0
            || AutoIndex >= FallbackPlan.Count)
        {
            return false;
        }

        var step = FallbackPlan[AutoIndex];
        return string.Equals(step.StepId, FallbackSeedMappedStepId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(step.Engine, engine, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The ID used for AUDIO acquisition: the matrix-mapped seed identity when one is
    /// selected for this engine's current step, otherwise the saved matrix ID.
    /// </summary>
    public string ResolveAudioAcquisitionId(string engine, string? matrixId)
        => HasFallbackSeedMappedAudioFor(engine) ? FallbackSeedMappedId : (matrixId ?? string.Empty);

    /// <summary>The acquisition URL, mirroring <see cref="ResolveAudioAcquisitionId"/>.</summary>
    public string? ResolveAudioAcquisitionUrl(string engine, string? matrixUrl)
        => HasFallbackSeedMappedAudioFor(engine) && !string.IsNullOrWhiteSpace(FallbackSeedMappedUrl)
            ? FallbackSeedMappedUrl
            : matrixUrl;

    /// <summary>Clears only the currently selected mapped candidate; the seed itself is retained.</summary>
    public void ClearFallbackSeedMappedSelection()
    {
        FallbackSeedMappedEngine = string.Empty;
        FallbackSeedMappedId = string.Empty;
        FallbackSeedMappedUrl = string.Empty;
        FallbackSeedMappedStepId = string.Empty;
    }

    /// <summary>
    /// Records a newly accepted seed for the current generation and clears any mapped
    /// state from an earlier seed. Tried seed keys are retained across generations.
    /// </summary>
    public void AcceptFallbackSeed(
        string catalog,
        string id,
        string url,
        string? title,
        string? artist,
        string? album,
        string? isrc,
        int? durationMs)
    {
        FallbackSeedCatalog = catalog.Trim().ToLowerInvariant();
        FallbackSeedId = id.Trim();
        FallbackSeedUrl = url.Trim();
        FallbackSeedTitle = title ?? string.Empty;
        FallbackSeedArtist = artist ?? string.Empty;
        FallbackSeedAlbum = album ?? string.Empty;
        FallbackSeedIsrc = isrc ?? string.Empty;
        FallbackSeedDurationMs = durationMs;
        FallbackSeedGeneration = RetryGeneration;
        FallbackSeedMappedCandidates = new();
        FallbackSeedAttemptedStepIds = new();
        ClearFallbackSeedMappedSelection();
        var key = $"{FallbackSeedCatalog}:{FallbackSeedId}";
        if (!FallbackSeedTriedKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            FallbackSeedTriedKeys.Add(key);
        }
    }

    /// <summary>Selects a mapped candidate for acquisition and records the dispatch attempt.</summary>
    public void SelectFallbackSeedMappedCandidate(FallbackSeedMappedCandidate candidate)
    {
        FallbackSeedMappedEngine = candidate.Engine;
        FallbackSeedMappedId = candidate.Id;
        FallbackSeedMappedUrl = candidate.Url;
        FallbackSeedMappedStepId = candidate.StepId;
        if (!FallbackSeedAttemptedStepIds.Contains(candidate.StepId, StringComparer.OrdinalIgnoreCase))
        {
            FallbackSeedAttemptedStepIds.Add(candidate.StepId);
        }
    }

    /// <summary>Undoes a mapped selection whose requeue was rejected.</summary>
    public void UndoFallbackSeedMappedSelection(FallbackSeedMappedCandidate candidate)
    {
        ClearFallbackSeedMappedSelection();
        FallbackSeedAttemptedStepIds.RemoveAll(stepId =>
            string.Equals(stepId, candidate.StepId, StringComparison.OrdinalIgnoreCase));
    }
    public bool AudioAcquired { get; set; }
    public string AcquiredAudioPath { get; set; } = "";
    public string AcquiredRequestedQuality { get; set; } = "";
    public string AcquiredDeliveredQuality { get; set; } = "";
    public string AcquiredEngine { get; set; } = "";
    public long AcquiredFileSizeBytes { get; set; }
    public string AcquisitionStage { get; set; } = "";
    public string AcquisitionProvider { get; set; } = "";
    public string AcquisitionFailureReason { get; set; } = "";
    public DateTimeOffset? AcquisitionStageUpdatedUtc { get; set; }
    public string FinalizationStage { get; set; } = "";
    public string FinalizationError { get; set; } = "";
    public string FinalizationInnerError { get; set; } = "";
    public DateTimeOffset? FinalizationRetryAtUtc { get; set; }
    public string PrefetchedArtworkPath { get; set; } = "";
    public string PrefetchedArtworkProvider { get; set; } = "";
    public string PrefetchedArtworkError { get; set; } = "";
    public string EnhancementBatchId { get; set; } = "";
    public string EnhancementOperation { get; set; } = "";
    public long? EnhancementSourceTrackId { get; set; }
    public long? EnhancementSourceAlbumId { get; set; }
    public long? EnhancementSourceAudioFileId { get; set; }
    public string EnhancementSourceAudioPath { get; set; } = "";
    public string EnhancementDuplicatesFolderName { get; set; } = "";

    protected Dictionary<string, object> BuildQueuePayload(string mappedStatus, Dictionary<string, object?>? extra = null)
    {
        var extras = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["autoIndex"] = AutoIndex,
            ["fallbackPlan"] = FallbackPlan,
            ["fallbackHistory"] = FallbackHistory,
            ["retryGeneration"] = RetryGeneration,
            ["sourceSettingsSnapshot"] = SourceSettingsSnapshot,
            ["multiQualityAtmosSecondary"] = MultiQualityAtmosSecondary,
            ["resolutionStatus"] = ResolutionStatus,
            ["IdentityPreparationStage"] = IdentityPreparationStage,
            ["resolvedAtUtc"] = ResolvedAtUtc,
            ["resolvedEngine"] = ResolvedEngine,
            ["resolvedSourceUrl"] = ResolvedSourceUrl,
            ["resolvedQuality"] = ResolvedQuality,
            ["resolvedAutoIndex"] = ResolvedAutoIndex,
            ["resolutionError"] = ResolutionError,
            ["requestedQuality"] = RequestedQuality,
            ["deliveredQuality"] = DeliveredQuality,
            ["appleId"] = AppleId,
            ["appleArtistId"] = AppleArtistId,
            ["deezerArtistId"] = DeezerArtistId,
            ["spotifyArtistId"] = SpotifyArtistId,
            // Presentation-only artwork. The existing queue-update event carries it so the browser can
            // repaint the current row as soon as matching supplies validated catalogue artwork.
            ["displayCoverUrl"] = DisplayCoverUrl,
            ["displayCoverInvalidated"] = DisplayCoverInvalidated,
            ["youtubeMusicId"] = YouTubeMusicId,
            ["youtubeMusicUrl"] = YouTubeMusicUrl,
            ["originalYouTubeMusicId"] = OriginalYouTubeMusicId,
            ["originalYouTubeMusicUrl"] = OriginalYouTubeMusicUrl,
            ["resolvedYouTubeSongId"] = ResolvedYouTubeSongId,
            ["resolvedYouTubeSongUrl"] = ResolvedYouTubeSongUrl,
            ["resolvedYouTubeSongDurationMs"] = ResolvedYouTubeSongDurationMs,
            ["appleAlbumId"] = AppleAlbumId,
            ["appleAlbumName"] = AppleAlbumName,
            ["appleArtistName"] = AppleArtistName,
            ["appleIsrc"] = AppleIsrc,
            ["appleDurationMs"] = AppleDurationMs,
            ["qobuzId"] = QobuzId,
            ["tidalId"] = TidalId,
            ["tidalAudioQuality"] = TidalAudioQuality,
            ["tidalMediaTags"] = TidalMediaTags,
            ["tidalAudioModes"] = TidalAudioModes,
            ["amazonId"] = AmazonId,
            ["lyricsIdentityTitle"] = LyricsIdentityTitle,
            ["lyricsIdentityArtist"] = LyricsIdentityArtist,
            ["lyricsIdentityAlbum"] = LyricsIdentityAlbum,
            ["lyricsIdentityIsrc"] = LyricsIdentityIsrc,
            ["lyricsIdentityDurationSeconds"] = LyricsIdentityDurationSeconds,
            ["lyricsIdentitySpotifyId"] = LyricsIdentitySpotifyId,
            ["lyricsIdentityDeezerId"] = LyricsIdentityDeezerId,
            ["lyricsIdentityAppleId"] = LyricsIdentityAppleId,
            ["lyricsIdentityQobuzId"] = LyricsIdentityQobuzId,
            ["lyricsIdentityTidalId"] = LyricsIdentityTidalId,
            ["lyricsIdentityAmazonId"] = LyricsIdentityAmazonId,
            ["expectedFinalOutputPath"] = ExpectedFinalOutputPath,
            ["watchlistUnavailableSettingsFingerprint"] = WatchlistUnavailableSettingsFingerprint,
            ["lyricsArtifacts"] = LyricsArtifacts,
            ["artistArtworkProvider"] = ArtistArtworkProvider,
            ["artistArtworkSourceUrl"] = ArtistArtworkSourceUrl,
            ["artistArtworkResolutionMethod"] = ArtistArtworkResolutionMethod,
            ["artistArtworkWidth"] = ArtistArtworkWidth,
            ["artistArtworkHeight"] = ArtistArtworkHeight,
            ["artistArtworkExistingRetained"] = ArtistArtworkExistingRetained,
            ["audioAcquired"] = AudioAcquired,
            ["acquiredAudioPath"] = AcquiredAudioPath,
            ["acquiredRequestedQuality"] = AcquiredRequestedQuality,
            ["acquiredDeliveredQuality"] = AcquiredDeliveredQuality,
            ["acquiredEngine"] = AcquiredEngine,
            ["acquiredFileSizeBytes"] = AcquiredFileSizeBytes,
            ["finalizationStage"] = FinalizationStage,
            ["finalizationError"] = FinalizationError,
            ["finalizationInnerError"] = FinalizationInnerError,
            ["finalizationRetryAtUtc"] = FinalizationRetryAtUtc,
            ["prefetchedArtworkPath"] = PrefetchedArtworkPath,
            ["prefetchedArtworkProvider"] = PrefetchedArtworkProvider,
            ["prefetchedArtworkError"] = PrefetchedArtworkError,
            ["enhancementBatchId"] = EnhancementBatchId,
            ["enhancementOperation"] = EnhancementOperation,
            ["enhancementSourceTrackId"] = EnhancementSourceTrackId,
            ["enhancementSourceAlbumId"] = EnhancementSourceAlbumId,
            ["enhancementSourceAudioFileId"] = EnhancementSourceAudioFileId,
            ["enhancementSourceAudioPath"] = EnhancementSourceAudioPath,
            ["enhancementDuplicatesFolderName"] = EnhancementDuplicatesFolderName
        };

        if (extra != null)
        {
            foreach (var entry in extra)
            {
                extras[entry.Key] = entry.Value;
            }
        }

        return QueuePayloadBuilder.BuildBasePayload(new QueuePayloadBuilder.QueuePayloadInput
        {
            Id = Id,
            Title = Title,
            Artist = Artist,
            Album = Album,
            Isrc = Isrc,
            Cover = Cover,
            Quality = Quality,
            Size = Size,
            Downloaded = Downloaded,
            Failed = Failed,
            Progress = Progress,
            Status = mappedStatus,
            Engine = Engine,
            ContentType = ContentType,
            Files = Files,
            Profile = Profile,
            FinalDestinations = FinalDestinations,
            DestinationFolderId = DestinationFolderId,
            Extras = extras
        });
    }
}
