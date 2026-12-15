using System.Text.Json.Serialization;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Core.Models;

namespace DeezSpoTag.Services.Download.Shared;

public abstract class EngineQueueItemBase : MusicKeyAudioFeaturesBase
{
    public string Id { get; set; } = "";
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
    [JsonPropertyName("finalDestinations")]
    public Dictionary<string, string> FinalDestinations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long? DestinationFolderId { get; set; }
    public List<DeezSpoTag.Services.Download.Fallback.FallbackPlanStep> FallbackPlan { get; set; } = new();
    public List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt> FallbackHistory { get; set; } = new();

    /// <summary>
    /// The retry generation this payload is currently executing. Each automatic retry
    /// bumps it; fallback-attempt diagnostics of earlier generations are retained for
    /// diagnosis while the current walk records and decides from its own generation only.
    /// </summary>
    public int RetryGeneration { get; set; }
    public string ResolutionStatus { get; set; } = "";
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public string ResolvedEngine { get; set; } = "";
    public string ResolvedSourceUrl { get; set; } = "";
    public string ResolvedQuality { get; set; } = "";
    public int? ResolvedAutoIndex { get; set; }
    public string ResolutionError { get; set; } = "";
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
            ["resolutionStatus"] = ResolutionStatus,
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
