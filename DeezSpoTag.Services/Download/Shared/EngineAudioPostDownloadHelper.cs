using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using DeezerClient = DeezSpoTag.Integrations.Deezer.DeezerClient;

namespace DeezSpoTag.Services.Download.Shared;

public static partial class EngineAudioPostDownloadHelper
{
    private const string PlaylistType = "playlist";
    private const string AlbumType = "album";
    private const string TrackType = "track";
    private const string DeezerSource = "deezer";
    private const string SpotifySource = "spotify";
    private const string AppleSource = "apple";
    private const string QobuzSource = "qobuz";
    private const string TidalSource = "tidal";
    private const string AmazonSource = "amazon";
    private const string TrackRoute = "track/";
    private const string MzStaticHost = "mzstatic.com";
    private const string UnknownArtist = "Unknown Artist";
    private const string CompletedStatus = "completed";
    private const string DownloadedStatus = "downloaded";
    private const string FailedStatus = "failed";
    private const string UnavailableStatus = "unavailable";
    private const string FetchingStatus = "fetching";
    private const string SkippedStatus = "skipped";
    private const string CompletedStatusName = "completed";
    private const string CancelledStatus = "cancelled";
    private const string PausedStatus = "paused";
    private const string CanceledStatus = "canceled";
    private const string UpdateQueueEvent = "updateQueue";
    private const string DeezerTrackIdKey = "deezer_track_id";
    private const int WatchlistUnavailableRecheckDays = 7;
    private static readonly TimeSpan PrefetchCancelDrainTimeout = TimeSpan.FromSeconds(15);
    private static readonly Regex LrcTimestampRegex = LrcTimestampPatternRegex();

    [GeneratedRegex(
        @"^\[(?<m>\d{1,3}):(?<s>\d{2})(?:\.(?<f>\d{1,3}))?\]",
        RegexOptions.CultureInvariant,
        250)]
    private static partial Regex LrcTimestampPatternRegex();
    [GeneratedRegex(
        @"\s*\(\s*Dolby\s+Atmos\s+Version\s*\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        250)]
    private static partial Regex TidalAtmosAlbumFolderSuffixRegex();
    private static readonly HashSet<string> KnownAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac",
        ".mp3",
        ".m4a",
        ".mp4",
        ".aac",
        ".alac",
        ".wav",
        ".aif",
        ".aiff",
        ".ogg",
        ".oga",
        ".opus",
        ".wma",
        ".mka",
        ".webm"
    };

    public sealed record EngineTrackContext(
        Track Track,
        PathGenerationResult PathResult,
        string OutputDir,
        string FilenameFormat);

    public sealed record PrefetchPathContext(
        string QueueUuid,
        string FileDir,
        string CoverPath,
        string ArtistPath,
        string ExtrasPath,
        string ExpectedBaseName);

    public sealed record PostDownloadSettingsRequest(
        string QueueUuid,
        EngineTrackContext Context,
        EngineQueueItemBase Payload,
        string OutputPath,
        DeezSpoTagSettings Settings,
        IServiceProvider Scope,
        string Engine,
        ILogger Logger,
        string? AppleCoverLookupIdOverride = null,
        string? AnimatedArtworkAppleIdOverride = null);

    public sealed record PrefetchRequest(
        string QueueUuid,
        EngineTrackContext Context,
        EngineQueueItemBase Payload,
        DeezSpoTagSettings Settings,
        string ExpectedOutputPath,
        IPostDownloadTaskScheduler TaskScheduler,
        LyricsService LyricsService,
        DownloadQueueRepository QueueRepository,
        IDeezSpoTagListener Listener,
        IActivityLogWriter ActivityLog,
        ILogger Logger,
        string Engine,
        string? AppleCoverLookupIdOverride = null,
        string? AnimatedArtworkAppleIdOverride = null);

    public sealed record InitializeQueueItemContext<TPayload>(
        DownloadQueueRepository QueueRepository,
        DownloadRetryScheduler RetryScheduler,
        IActivityLogWriter ActivityLog,
        IDownloadTagSettingsResolver TagSettingsResolver,
        IFolderConversionSettingsOverlay FolderConversionSettingsOverlay,
        IDeezSpoTagListener Listener,
        Func<string, string, TPayload, CancellationToken, Task<bool>> TryAdvanceAsync,
        Func<TPayload, Dictionary<string, object>> QueuePayloadFactory,
        DeezSpoTagSettings Settings,
        string EngineName,
        ILogger Logger)
        where TPayload : EngineQueueItemBase;

    public sealed record CancellationHandlingContext(
        DownloadQueueRepository QueueRepository,
        DownloadCancellationRegistry CancellationRegistry,
        IDeezSpoTagListener Listener,
        DownloadRetryScheduler RetryScheduler,
        string EngineName,
        IServiceProvider ServiceProvider);

    public sealed record FailureHandlingContext<TPayload>(
        DownloadQueueRepository QueueRepository,
        IActivityLogWriter ActivityLog,
        IDeezSpoTagListener Listener,
        DownloadRetryScheduler RetryScheduler,
        IServiceProvider ServiceProvider,
        Func<string, string, TPayload, CancellationToken, Task<bool>> TryAdvanceAsync,
        Func<TPayload, Dictionary<string, object>> QueuePayloadFactory,
        string EngineName,
        ILogger Logger)
        where TPayload : EngineQueueItemBase;

    public static string? DescribePrefetchWork(PrefetchRequest request)
    {
        var requirements = BuildPrefetchRequirements(request);
        return SidecarFetchActivity.Describe(new SidecarFetchWork(
            requirements.ShouldFetchPrimaryArtwork,
            requirements.ShouldFetchAnimatedArtwork,
            requirements.ShouldFetchArtistArtwork,
            requirements.ShouldFetchLyrics));
    }

    private sealed record PrefetchRequirements(
        bool ShouldFetchPrimaryArtwork,
        bool ShouldFetchAnimatedArtwork,
        bool ShouldFetchArtistArtwork,
        bool ShouldFetchLyrics,
        bool ShouldRequireEmbeddedArtwork)
    {
        public bool ShouldFetchArtwork => ShouldFetchPrimaryArtwork || ShouldFetchAnimatedArtwork || ShouldFetchArtistArtwork;
        public bool ShouldQueueWork => ShouldFetchArtwork || ShouldFetchLyrics;
    }

    private sealed record PrefetchArtworkResult(
        bool Success,
        string? FailureReason = null,
        IReadOnlyList<string>? GeneratedSidecarPaths = null,
        string? PrimaryArtworkPath = null,
        IReadOnlyList<string>? AnimatedArtworkPaths = null);

    private sealed record PrefetchCompletionResult(
        bool ArtworkReady,
        string? ArtworkFailureReason,
        string? PrimaryArtworkPath);

    private sealed record RequiredArtworkResult(
        string? FailureReason,
        string? PrimaryArtworkPath);

    private sealed class PrefetchRunState
    {
        public PrefetchRunState(PrefetchRequirements requirements, LyricsArtifactState lyricsArtifacts)
        {
            ArtworkStatus = requirements.ShouldFetchArtwork ? FetchingStatus : SkippedStatus;
            ArtworkResult = new PrefetchArtworkResult(!requirements.ShouldFetchArtwork);
            LyricsArtifacts = lyricsArtifacts;
        }

        public string ArtworkStatus { get; set; }

        public LyricsArtifactState LyricsArtifacts { get; }

        public PrefetchArtworkResult ArtworkResult { get; set; }
    }

    private sealed class PrefetchGateState
    {
        public PrefetchGateState(bool requiresEmbeddedArtwork)
        {
            RequiresEmbeddedArtwork = requiresEmbeddedArtwork;
        }

        public bool RequiresEmbeddedArtwork { get; }

        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource<PrefetchCompletionResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<PrefetchCompletionResult> ArtworkCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource LyricsCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PrefetchExecutionContext(
        PrefetchRequest Request,
        PrefetchPathContext Paths,
        PrefetchRequirements Requirements,
        PrefetchGateState GateState,
        LyricsArtifactState LyricsArtifacts);

    private sealed record PrefetchRuntimeServices(
        ImageDownloader ImageDownloader,
        EnhancedPathTemplateProcessor PathProcessor,
        ISpotifyArtworkResolver? SpotifyArtworkResolver,
        ILastFmArtistImageResolver? LastFmArtistImageResolver,
        IHttpClientFactory? HttpClientFactory,
        AppleMusicCatalogService? AppleCatalog,
        DeezerClient? DeezerApiClient);

    private sealed record AppleArtworkIdentity(
        string? AppleId,
        string? AlbumId,
        string? AlbumName,
        string? ArtistName,
        string? Isrc,
        int? DurationMs);

    private sealed record ArtworkPrefetchOptions(
        AppleArtworkIdentity? AppleIdentity,
        int AppleArtworkSize,
        bool PreferMaxQualityCover);

    private static readonly ConcurrentDictionary<string, PrefetchGateState> PrefetchGates =
        new(StringComparer.OrdinalIgnoreCase);

    public static EngineTrackContext BuildTrackContext(
        EngineQueueItemBase payload,
        DeezSpoTagSettings settings,
        EnhancedPathTemplateProcessor pathProcessor,
        string source,
        string? sourceId)
        => BuildTrackContext(payload, settings, pathProcessor, source, sourceId, null, null);

    public static EngineTrackContext BuildTrackContext(
        EngineQueueItemBase payload,
        DeezSpoTagSettings settings,
        EnhancedPathTemplateProcessor pathProcessor,
        string source,
        string? sourceId,
        Func<EngineQueueItemBase, string>? downloadTypeResolver,
        Action<Track, EngineQueueItemBase>? configureTrack)
    {
        var track = CreateTrackFromPayload(payload, settings, source, sourceId, out var artistName);
        PopulateTrackUrls(track, payload);
        PopulateTrackMetadata(track, payload, artistName);

        configureTrack?.Invoke(track, payload);
        return BuildTrackContextFromTrack(track, payload, settings, pathProcessor, downloadTypeResolver);
    }

    public static EngineTrackContext BuildTrackContextFromTrack(
        Track track,
        EngineQueueItemBase payload,
        DeezSpoTagSettings settings,
        EnhancedPathTemplateProcessor pathProcessor,
        Func<EngineQueueItemBase, string>? downloadTypeResolver = null)
    {
        if (!string.IsNullOrWhiteSpace(payload.CollectionName)
            && string.Equals(payload.CollectionType, PlaylistType, StringComparison.OrdinalIgnoreCase))
        {
            track.Playlist = new Playlist("0", payload.CollectionName);
        }

        payload.AppliedPlaylistCompilation = track.Playlist != null && settings.Tags.SavePlaylistAsCompilation;
        track.ApplySettings(settings);

        var downloadType = ResolveDownloadType(payload, downloadTypeResolver);
        var pathResult = GeneratePathResult(track, payload, settings, pathProcessor, downloadType);
        var filenameStem = ResolveFilenameStem(pathResult.Filename);
        if (string.IsNullOrWhiteSpace(filenameStem))
        {
            filenameStem = pathResult.Filename;
        }

        var outputDir = DownloadPathResolver.ResolveIoPath(pathResult.FilePath);
        return new EngineTrackContext(track, pathResult, outputDir, $"literal:{filenameStem}");
    }

    private static PathGenerationResult GeneratePathResult(
        Track track,
        EngineQueueItemBase payload,
        DeezSpoTagSettings settings,
        EnhancedPathTemplateProcessor pathProcessor,
        string downloadType)
    {
        var originalAlbumTitle = track.Album?.Title;
        var folderAlbumTitle = ResolveAlbumFolderTitle(payload, originalAlbumTitle);
        var shouldRestoreAlbumTitle = track.Album != null
            && !string.Equals(originalAlbumTitle, folderAlbumTitle, StringComparison.Ordinal);
        if (shouldRestoreAlbumTitle)
        {
            track.Album!.Title = folderAlbumTitle;
        }

        try
        {
            return pathProcessor.GeneratePaths(track, downloadType, settings);
        }
        finally
        {
            if (shouldRestoreAlbumTitle)
            {
                track.Album!.Title = originalAlbumTitle ?? string.Empty;
            }
        }
    }

    private static string ResolveAlbumFolderTitle(EngineQueueItemBase payload, string? albumTitle)
    {
        if (string.IsNullOrWhiteSpace(albumTitle) || !IsTidalAtmosPayload(payload))
        {
            return albumTitle ?? string.Empty;
        }

        var cleaned = TidalAtmosAlbumFolderSuffixRegex().Replace(albumTitle, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? albumTitle.Trim() : cleaned;
    }

    private static bool IsTidalAtmosPayload(EngineQueueItemBase payload)
    {
        var isTidal = string.Equals(payload.Engine, TidalSource, StringComparison.OrdinalIgnoreCase)
            || string.Equals(payload.SourceService, TidalSource, StringComparison.OrdinalIgnoreCase)
            || string.Equals(payload.ResolvedEngine, TidalSource, StringComparison.OrdinalIgnoreCase);
        if (!isTidal)
        {
            return false;
        }

        return ContainsAtmos(payload.Quality)
            || ContainsAtmos(payload.QualityBucket)
            || ContainsAtmos(payload.ContentType)
            || payload.FallbackPlan.Any(static step =>
                ContainsAtmos(step.Quality)
                || ContainsAtmos(step.ResolutionStrategy));
    }

    private static bool ContainsAtmos(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Contains("atmos", StringComparison.OrdinalIgnoreCase);

    public static async Task<string?> ResolveProfileDownloadTagSourceAsync(
        IDownloadTagSettingsResolver tagSettingsResolver,
        long? destinationFolderId,
        DeezSpoTagSettings settings,
        string engineName,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var profile = await tagSettingsResolver.ResolveProfileAsync(destinationFolderId, cancellationToken);
            if (profile == null)
            {
                return null;
            }

            return DownloadTagSourceHelper.ResolveDownloadTagSource(
                profile.DownloadTagSource,
                engineName,
                settings.Service);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Failed to resolve profile download tag source for folder {FolderId}", destinationFolderId);
            }

            return null;
        }
    }

    public sealed record ProfileMetadataOverrideRequest(
        Track Track,
        EngineQueueItemBase Payload,
        DeezSpoTagSettings Settings,
        IServiceProvider ServiceProvider,
        string EngineName,
        string? ResolvedDownloadTagSource,
        ILogger Logger,
        CancellationToken CancellationToken);

    public static async Task<bool> ApplyProfileMetadataOverrideAsync(ProfileMetadataOverrideRequest request)
    {
        var source = DownloadTagSourceHelper.NormalizeResolvedDownloadTagSource(request.ResolvedDownloadTagSource);
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        using var scope = request.ServiceProvider.CreateScope();
        var registry = scope.ServiceProvider.GetService<IMetadataResolverRegistry>();
        if (registry == null)
        {
            request.Logger.LogWarning(
                "{Engine} profile metadata registry unavailable; skipping profile source {Source} for track {TrackId}",
                request.EngineName,
                source,
                request.Track.Id);
            return false;
        }

        var resolver = registry.GetResolver(source);
        if (resolver == null)
        {
            request.Logger.LogWarning(
                "{Engine} profile metadata source {Source} is not registered; skipping metadata override for track {TrackId}",
                request.EngineName,
                source,
                request.Track.Id);
            return false;
        }

        var originalTrack = TrackMetadataSnapshot.Capture(request.Track);
        var originalPayload = PayloadSourceIdentitySnapshot.Capture(request.Payload);
        ApplyResolvedTagSourceIdentity(request.Track, request.Payload, source);
        await TryHydrateResolvedTagSourceIdentityAsync(
            request.Track,
            request.Payload,
            source,
            scope.ServiceProvider,
            request.Logger,
            request.CancellationToken);
        ApplyResolvedTagSourceIdentity(request.Track, request.Payload, source);
        try
        {
            await resolver.ResolveTrackAsync(request.Track, request.Settings, request.CancellationToken);
            if (!IsResolvedMetadataCompatible(originalTrack, request.Payload, request.Track))
            {
                originalTrack.Restore(request.Track);
                originalPayload.Restore(request.Payload);
                request.Logger.LogWarning(
                    "{Engine} profile metadata source {Source} rejected for track {TrackId}: resolved identity does not match requested queue identity.",
                    request.EngineName,
                    source,
                    request.Track.Id);
                return false;
            }

            PreserveRequestedAlbumTextStyle(originalTrack, request.Payload, request.Track, request.EngineName, source, request.Logger);
            if (ResolveTrackNumber(request.Payload) > 0)
            {
                ApplyQueuedReleaseNumbering(request.Track, request.Payload);
            }
            else
            {
                // Once resolved, keep the same facts for the filename, tag writer and
                // post-download enrichment. Playlist compilation is applied separately.
                request.Payload.TrackNumber = Math.Max(request.Track.TrackNumber, 0);
                request.Payload.DiscNumber = Math.Max(request.Track.DiscNumber, 0);
                request.Payload.TrackTotal = Math.Max(request.Track.Album?.TrackTotal ?? 0, 0);
                request.Payload.DiscTotal = Math.Max(request.Track.Album?.DiscTotal ?? 0, 0);
                request.Payload.Album = request.Track.Album?.Title ?? request.Payload.Album;
            }
            ApplyResolvedTagSourceIdentity(request.Track, request.Payload, source);
            request.Track.ApplySettings(request.Settings);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            originalTrack.Restore(request.Track);
            originalPayload.Restore(request.Payload);
            request.Logger.LogWarning(
                ex,
                "{Engine} profile metadata resolver failed for source {Source} and track {TrackId}",
                request.EngineName,
                source,
                request.Track.Id);
            return false;
        }
    }

    private static async Task TryHydrateResolvedTagSourceIdentityAsync(
        Track track,
        EngineQueueItemBase payload,
        string source,
        IServiceProvider scopedProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(source, DeezerSource, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var existingSourceId = ResolveTagSourceId(payload, source, track);
        if (!string.IsNullOrWhiteSpace(existingSourceId))
        {
            return;
        }

        var deezerClient = scopedProvider.GetService<DeezerClient>();
        if (deezerClient == null)
        {
            return;
        }

        try
        {
            var resolvedDeezerId = await ResolveDeezerIdForTagSourceAsync(
                track,
                payload,
                deezerClient,
                logger,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(resolvedDeezerId))
            {
                return;
            }

            payload.DeezerId = resolvedDeezerId;
            track.Urls[DeezerTrackIdKey] = resolvedDeezerId;
            track.Urls[DeezerSource] = $"https://www.deezer.com/track/{resolvedDeezerId}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Failed to hydrate Deezer identity for metadata override on track {TrackId}",
                    track.Id);
            }
        }
    }

    private static async Task<string?> ResolveDeezerIdForTagSourceAsync(
        Track track,
        EngineQueueItemBase payload,
        DeezerClient deezerClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var knownDeezerId = ResolveKnownDeezerId(track, payload);
        if (!string.IsNullOrWhiteSpace(knownDeezerId))
        {
            return knownDeezerId;
        }

        return await ResolveDeezerIdFromLookupAsync(track, payload, deezerClient, logger, cancellationToken);
    }

    private static string? ResolveKnownDeezerId(Track track, EngineQueueItemBase payload)
    {
        return NormalizeDeezerId(FirstNonEmpty(
            payload.DeezerId,
            track.Urls.GetValueOrDefault(DeezerTrackIdKey),
            track.Urls.GetValueOrDefault("deezer_id"),
            ExtractSourceTrackId(track.Urls.GetValueOrDefault(DeezerSource), DeezerSource),
            ExtractSourceTrackId(payload.SourceUrl, DeezerSource, allowRawId: false),
            ExtractSourceTrackId(payload.Url, DeezerSource, allowRawId: false),
            ExtractSourceTrackId(track.DownloadURL, DeezerSource, allowRawId: false)));
    }

    private static async Task<string?> ResolveDeezerIdFromLookupAsync(
        Track track,
        EngineQueueItemBase payload,
        DeezerClient deezerClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var isrc = FirstNonEmpty(track.ISRC, payload.Isrc);
        var fromIsrc = await TryResolveDeezerIdByIsrcAsync(isrc, deezerClient, logger, cancellationToken);
        if (!string.IsNullOrWhiteSpace(fromIsrc))
        {
            return fromIsrc;
        }

        var artist = FirstNonEmpty(track.MainArtist?.Name, track.ArtistString, payload.Artist);
        var title = FirstNonEmpty(track.Title, payload.Title);
        return await TryResolveDeezerIdByMetadataAsync(track, payload, artist, title, deezerClient, logger, cancellationToken);
    }

    private static async Task<string?> TryResolveDeezerIdByIsrcAsync(
        string? isrc,
        DeezerClient deezerClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        try
        {
            var byIsrc = await deezerClient.GetTrackByIsrcAsync(isrc);
            return NormalizeDeezerId(byIsrc?.Id);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Failed to resolve Deezer track id by ISRC {Isrc}.", isrc);
            }
        }

        return null;
    }

    private static async Task<string?> TryResolveDeezerIdByMetadataAsync(
        Track track,
        EngineQueueItemBase payload,
        string? artist,
        string? title,
        DeezerClient deezerClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var durationMs = ResolveDurationMilliseconds(track, payload);
        var album = FirstNonEmpty(track.Album?.Title, payload.Album) ?? string.Empty;

        try
        {
            var byMetadata = await deezerClient.GetTrackIdFromMetadataAsync(
                artist,
                title,
                album,
                durationMs,
                cancellationToken);
            return NormalizeDeezerId(byMetadata);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Failed to resolve Deezer track id by metadata for {Artist} - {Title}.", artist, title);
            }
        }

        return null;
    }

    private static int? ResolveDurationMilliseconds(Track track, EngineQueueItemBase payload)
    {
        if (track.Duration > 0)
        {
            return track.Duration * 1000;
        }

        return payload.DurationSeconds > 0 ? payload.DurationSeconds * 1000 : null;
    }

    private static string? NormalizeDeezerId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var candidate = value.Trim();
        if (long.TryParse(candidate, out var numeric) && numeric > 0)
        {
            return numeric.ToString();
        }

        if (candidate.StartsWith("deezer:track:", StringComparison.OrdinalIgnoreCase))
        {
            var rawId = candidate["deezer:track:".Length..].Trim();
            return long.TryParse(rawId, out numeric) && numeric > 0 ? numeric.ToString() : null;
        }

        var fromUrl = ExtractSourceTrackId(candidate, DeezerSource, allowRawId: false);
        if (long.TryParse(fromUrl, out numeric) && numeric > 0)
        {
            return numeric.ToString();
        }

        return null;
    }

    private static void ApplyResolvedTagSourceIdentity(Track track, EngineQueueItemBase payload, string source)
    {
        track.Source = source;
        var sourceId = ResolveTagSourceId(payload, source, track);
        if (!string.IsNullOrWhiteSpace(sourceId))
        {
            track.SourceId = sourceId;
            ApplyResolvedPayloadSourceId(payload, source, sourceId);
        }
    }

    private static void ApplyResolvedPayloadSourceId(EngineQueueItemBase payload, string source, string sourceId)
    {
        switch (source)
        {
            case DeezerSource:
                payload.DeezerId = sourceId;
                return;
            case SpotifySource:
                payload.SpotifyId = sourceId;
                return;
            case AppleSource:
                payload.AppleId = sourceId;
                return;
        }

        var property = payload.GetType().GetProperty(
            $"{source}Id",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (property?.CanWrite == true && property.PropertyType == typeof(string))
        {
            property.SetValue(payload, sourceId);
        }
    }

    private static string? ResolveTagSourceId(EngineQueueItemBase payload, string source, Track track)
    {
        return source switch
        {
            DeezerSource => FirstNonEmpty(
                NormalizeDeezerId(payload.DeezerId),
                NormalizeDeezerId(track.Urls.GetValueOrDefault(DeezerTrackIdKey)),
                NormalizeDeezerId(track.Urls.GetValueOrDefault("deezer_id")),
                NormalizeDeezerId(ExtractSourceTrackId(track.Urls.GetValueOrDefault(DeezerSource), DeezerSource))),
            SpotifySource => FirstNonEmpty(
                payload.SpotifyId,
                track.Urls.GetValueOrDefault("spotify_track_id"),
                track.Urls.GetValueOrDefault("spotify_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(SpotifySource), SpotifySource)),
            AppleSource => FirstNonEmpty(
                payload.AppleId,
                track.Urls.GetValueOrDefault("apple_track_id"),
                track.Urls.GetValueOrDefault("apple_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(AppleSource), AppleSource)),
            QobuzSource => FirstNonEmpty(
                ReadStringProperty(payload, "QobuzId"),
                ReadStringProperty(payload, "QobuzTrackId"),
                track.Urls.GetValueOrDefault("qobuz_track_id"),
                track.Urls.GetValueOrDefault("qobuz_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(QobuzSource), QobuzSource)),
            TidalSource => FirstNonEmpty(
                ReadStringProperty(payload, "TidalId"),
                ReadStringProperty(payload, "TidalTrackId"),
                track.Urls.GetValueOrDefault("tidal_track_id"),
                track.Urls.GetValueOrDefault("tidal_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(TidalSource), TidalSource)),
            AmazonSource => FirstNonEmpty(
                ReadStringProperty(payload, "AmazonId"),
                ReadStringProperty(payload, "AmazonTrackId"),
                track.Urls.GetValueOrDefault("amazon_track_id"),
                track.Urls.GetValueOrDefault("amazon_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(AmazonSource), AmazonSource)),
            _ => FirstNonEmpty(
                ReadStringProperty(payload, $"{source}Id"),
                ReadStringProperty(payload, $"{source}TrackId"),
                track.Urls.GetValueOrDefault($"{source}_track_id"),
                track.Urls.GetValueOrDefault($"{source}_id"),
                ExtractSourceTrackId(track.Urls.GetValueOrDefault(source), source))
        };
    }

    private static bool IsResolvedMetadataCompatible(
        TrackMetadataSnapshot original,
        EngineQueueItemBase payload,
        Track resolved)
    {
        var expectedTitle = FirstNonEmpty(payload.Title, original.Title);
        var resolvedTitle = FirstNonEmpty(resolved.Title, original.Title);
        if (!string.IsNullOrWhiteSpace(expectedTitle)
            && !string.IsNullOrWhiteSpace(resolvedTitle)
            && !TrackTitleMatcher.TitlesMatch(expectedTitle, resolvedTitle))
        {
            return false;
        }

        var expectedArtist = FirstNonEmpty(payload.Artist, original.Artist);
        var resolvedArtist = FirstNonEmpty(resolved.MainArtist?.Name, resolved.ArtistString, resolved.ArtistsString);
        if (!string.IsNullOrWhiteSpace(expectedArtist)
            && !string.IsNullOrWhiteSpace(resolvedArtist)
            && !TrackTitleMatcher.ArtistsMatch(expectedArtist, resolvedArtist))
        {
            return false;
        }

        var expectedIsrc = FirstNonEmpty(payload.Isrc, original.Isrc);
        if (!string.IsNullOrWhiteSpace(expectedIsrc)
            && !string.IsNullOrWhiteSpace(resolved.ISRC)
            && !string.Equals(expectedIsrc.Trim(), resolved.ISRC.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedDurationMs = ResolveExpectedDurationMilliseconds(original, payload);
        if (expectedDurationMs > 0 && resolved.Duration > 0)
        {
            var resolvedDurationMs = resolved.Duration * 1000;
            if (Math.Abs(expectedDurationMs - resolvedDurationMs) > 10_000)
            {
                return false;
            }
        }

        return true;
    }

    private static void PreserveRequestedAlbumTextStyle(
        TrackMetadataSnapshot original,
        EngineQueueItemBase payload,
        Track resolved,
        string engineName,
        string source,
        ILogger logger)
    {
        var requestedAlbum = FirstNonEmpty(payload.Album, original.AlbumTitle);
        var resolvedAlbum = resolved.Album?.Title;
        if (string.IsNullOrWhiteSpace(requestedAlbum)
            || string.IsNullOrWhiteSpace(resolvedAlbum)
            || string.Equals(requestedAlbum.Trim(), resolvedAlbum.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        if (!IsLatinScriptText(requestedAlbum) || !HasNonLatinLetters(resolvedAlbum))
        {
            return;
        }

        resolved.Album!.Title = requestedAlbum.Trim();
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "{Engine} profile metadata source {Source} kept requested album title '{RequestedAlbum}' instead of localized album title '{ResolvedAlbum}'.",
                engineName,
                source,
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(requestedAlbum),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(resolvedAlbum));
        }
    }

    private static bool IsLatinScriptText(string value)
    {
        var hasLetter = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (!RuneIsLetter(rune))
            {
                continue;
            }

            hasLetter = true;
            if (!IsLatinLetter(rune.Value))
            {
                return false;
            }
        }

        return hasLetter;
    }

    private static bool HasNonLatinLetters(string value)
    {
        return value.EnumerateRunes().Any(rune => RuneIsLetter(rune) && !IsLatinLetter(rune.Value));
    }

    private static bool RuneIsLetter(Rune rune)
        => Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter;

    private static bool IsLatinLetter(int codePoint)
        => codePoint is >= 0x0041 and <= 0x007A
           or >= 0x00C0 and <= 0x024F
           or >= 0x1E00 and <= 0x1EFF;

    private static double ResolveExpectedDurationMilliseconds(TrackMetadataSnapshot original, EngineQueueItemBase payload)
    {
        if (original.DurationSeconds > 0)
        {
            return (double)original.DurationSeconds * 1000;
        }

        return payload.DurationSeconds > 0 ? (double)payload.DurationSeconds * 1000 : 0;
    }

    private static string? ReadStringProperty(object instance, string propertyName)
    {
        var property = instance.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return property?.GetValue(instance) as string;
    }

    private static void WriteStringProperty(object instance, string propertyName, string? value)
    {
        var property = instance.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (property?.CanWrite == true && property.PropertyType == typeof(string))
        {
            property.SetValue(instance, value ?? string.Empty);
        }
    }

    private static string? ExtractSourceTrackId(string? value, string source, bool allowRawId = true)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var candidate = value.Trim();
        if (allowRawId && !LooksLikeUrlOrUri(candidate))
        {
            return candidate;
        }

        var sourcePrefix = $"{source}:track:";
        if (candidate.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rawId = candidate[sourcePrefix.Length..].Trim();
            return string.IsNullOrWhiteSpace(rawId) ? null : rawId;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !IsTrustedSourceHost(uri.Host, source))
        {
            return null;
        }

        if (string.Equals(source, SpotifySource, StringComparison.OrdinalIgnoreCase))
        {
            return ExtractSegmentAfter(uri, "track");
        }

        if (string.Equals(source, AppleSource, StringComparison.OrdinalIgnoreCase))
        {
            var appleTrackId = ExtractQueryValue(uri.Query, "i");
            if (!string.IsNullOrWhiteSpace(appleTrackId))
            {
                return appleTrackId;
            }
        }

        return ExtractTrailingId(uri.GetLeftPart(UriPartial.Path));
    }

    private static bool LooksLikeUrlOrUri(string value)
    {
        return value.Contains("://", StringComparison.Ordinal)
            || value.Contains('.', StringComparison.Ordinal)
            || value.Contains(':', StringComparison.Ordinal);
    }

    private static bool IsTrustedSourceHost(string host, string source)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedHost = host.Trim().TrimEnd('.').ToLowerInvariant();
        return source.ToLowerInvariant() switch
        {
            DeezerSource => HostMatches(normalizedHost, "deezer.com"),
            SpotifySource => HostMatches(normalizedHost, "spotify.com"),
            AppleSource => HostMatches(normalizedHost, "music.apple.com") || HostMatches(normalizedHost, "itunes.apple.com"),
            QobuzSource => HostMatches(normalizedHost, "qobuz.com"),
            TidalSource => HostMatches(normalizedHost, "tidal.com"),
            AmazonSource => HostMatches(normalizedHost, "amazon.com") || HostMatches(normalizedHost, "music.amazon.com"),
            _ => false
        };
    }

    private static bool HostMatches(string host, string expectedRoot)
    {
        return string.Equals(host, expectedRoot, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith($".{expectedRoot}", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractSegmentAfter(Uri uri, string segmentName)
    {
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], segmentName, StringComparison.OrdinalIgnoreCase))
            {
                return segments[i + 1];
            }
        }

        return null;
    }

    private static string? ExtractQueryValue(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var name = separator >= 0 ? pair[..separator] : pair;
            if (!string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = separator >= 0 ? pair[(separator + 1)..] : string.Empty;
            return string.IsNullOrWhiteSpace(value) ? null : Uri.UnescapeDataString(value);
        }

        return null;
    }

    private static string? ExtractTrailingId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().TrimEnd('/');
        var queryIndex = trimmed.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            trimmed = trimmed[..queryIndex].TrimEnd('/');
        }

        var slashIndex = trimmed.LastIndexOf('/');
        return slashIndex >= 0 && slashIndex < trimmed.Length - 1
            ? trimmed[(slashIndex + 1)..]
            : trimmed;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
    }

    private sealed record TrackMetadataSnapshot(
        string? Title,
        string? Artist,
        string? ArtistString,
        string? ArtistsString,
        string? AlbumTitle,
        string? Isrc,
        int DurationSeconds,
        string? Source,
        string? SourceId,
        int TrackNumber,
        int DiscNumber,
        int TrackTotal,
        int? DiscTotal,
        IReadOnlyDictionary<string, string> Urls)
    {
        public static TrackMetadataSnapshot Capture(Track track)
        {
            return new TrackMetadataSnapshot(
                track.Title,
                FirstNonEmpty(track.MainArtist?.Name, track.ArtistString, track.ArtistsString),
                track.ArtistString,
                track.ArtistsString,
                track.Album?.Title,
                track.ISRC,
                track.Duration,
                track.Source,
                track.SourceId,
                track.TrackNumber,
                track.DiscNumber,
                track.Album?.TrackTotal ?? 0,
                track.Album?.DiscTotal,
                new Dictionary<string, string>(track.Urls, StringComparer.OrdinalIgnoreCase));
        }

        public void Restore(Track track)
        {
            track.Title = Title ?? string.Empty;
            track.ISRC = Isrc ?? string.Empty;
            track.Duration = DurationSeconds;
            track.TrackNumber = TrackNumber;
            track.DiscNumber = DiscNumber;
            track.ArtistString = ArtistString ?? string.Empty;
            track.ArtistsString = ArtistsString ?? string.Empty;
            track.Source = Source ?? string.Empty;
            track.SourceId = SourceId ?? string.Empty;
            track.Urls = new Dictionary<string, string>(Urls, StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(Artist))
            {
                track.MainArtist = new Artist("0", Artist);
                track.Artists = new List<string> { Artist };
                track.Artist["Main"] = new List<string> { Artist };
            }

            if (track.Album != null)
            {
                track.Album.Title = AlbumTitle ?? string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(AlbumTitle))
            {
                track.Album = new Album("0", AlbumTitle);
            }
            if (track.Album != null)
            {
                track.Album.TrackTotal = TrackTotal;
                track.Album.DiscTotal = DiscTotal;
            }
        }
    }

    private sealed record PayloadSourceIdentitySnapshot(IReadOnlyDictionary<string, string?> Values)
    {
        private static readonly string[] SourceIdentityProperties =
        [
            "DeezerId",
            "SpotifyId",
            "AppleId",
            "QobuzId",
            "QobuzTrackId",
            "TidalId",
            "TidalTrackId",
            "AmazonId",
            "AmazonTrackId"
        ];

        public static PayloadSourceIdentitySnapshot Capture(EngineQueueItemBase payload)
        {
            return new PayloadSourceIdentitySnapshot(SourceIdentityProperties
                .ToDictionary(
                    static propertyName => propertyName,
                    propertyName => ReadStringProperty(payload, propertyName),
                    StringComparer.OrdinalIgnoreCase));
        }

        public void Restore(EngineQueueItemBase payload)
        {
            foreach (var entry in Values)
            {
                WriteStringProperty(payload, entry.Key, entry.Value);
            }
        }
    }

    private static string ResolveFilenameStem(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return string.Empty;
        }

        var normalized = filename.Trim();
        var extension = Path.GetExtension(normalized);
        if (string.IsNullOrWhiteSpace(extension) || !KnownAudioExtensions.Contains(extension))
        {
            return normalized;
        }

        var stem = Path.GetFileNameWithoutExtension(normalized);
        return string.IsNullOrWhiteSpace(stem) ? normalized : stem;
    }

    private static Track CreateTrackFromPayload(
        EngineQueueItemBase payload,
        DeezSpoTagSettings settings,
        string source,
        string? sourceId,
        out string artistName)
    {
        artistName = string.IsNullOrWhiteSpace(payload.Artist) ? UnknownArtist : payload.Artist;
        var albumArtistName = string.IsNullOrWhiteSpace(payload.AlbumArtist) ? artistName : payload.AlbumArtist;
        var albumTitle = string.IsNullOrWhiteSpace(payload.Album) ? "Unknown Album" : payload.Album;
        var mainArtist = new Artist("0", artistName);
        var albumArtist = new Artist("0", albumArtistName);
        var parsedDate = CustomDate.FromString(payload.ReleaseDate);
        var album = new Album("0", albumTitle)
        {
            MainArtist = albumArtist,
            RootArtist = albumArtist,
            TrackTotal = ResolveTrackTotal(payload),
            DiscTotal = ResolveDiscTotal(payload),
            Date = parsedDate,
            DateString = parsedDate.Format(settings.DateFormat),
            Genre = payload.Genres.ToList(),
            Label = payload.Label,
            Barcode = payload.Barcode
        };

        var track = new Track
        {
            Id = string.IsNullOrWhiteSpace(payload.Isrc) ? payload.Id : payload.Isrc,
            Title = payload.Title ?? string.Empty,
            MainArtist = mainArtist,
            Album = album,
            TrackNumber = ResolveTrackNumber(payload),
            DiscNumber = ResolveDiscNumber(payload),
            Position = payload.Position,
            ISRC = payload.Isrc ?? string.Empty,
            Duration = Math.Max(0, payload.DurationSeconds),
            Date = parsedDate,
            DateString = parsedDate.Format(settings.DateFormat),
            Danceability = payload.Danceability,
            Energy = payload.Energy,
            Valence = payload.Valence,
            Acousticness = payload.Acousticness,
            Instrumentalness = payload.Instrumentalness,
            Speechiness = payload.Speechiness,
            Loudness = payload.Loudness,
            Tempo = payload.Tempo,
            TimeSignature = payload.TimeSignature,
            Liveness = payload.Liveness,
            Source = source,
            SourceId = NormalizeSourceId(sourceId),
            DownloadURL = !string.IsNullOrWhiteSpace(payload.Url) ? payload.Url : payload.SourceUrl
        };

        if (payload.Tempo is > 0)
        {
            track.Bpm = payload.Tempo.Value;
        }

        if (!string.IsNullOrWhiteSpace(payload.MusicKey))
        {
            track.Key = payload.MusicKey;
        }

        return track;
    }

    private static void PopulateTrackUrls(Track track, EngineQueueItemBase payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.SpotifyId))
        {
            track.Urls["spotify_track_id"] = payload.SpotifyId;
            track.Urls[SpotifySource] = $"https://open.spotify.com/track/{payload.SpotifyId}";
        }
        if (!string.IsNullOrWhiteSpace(payload.SpotifyArtistId))
        {
            track.Urls["spotify_artist_id"] = payload.SpotifyArtistId;
        }

        if (!string.IsNullOrWhiteSpace(payload.DeezerId))
        {
            track.Urls[DeezerTrackIdKey] = payload.DeezerId;
            track.Urls[DeezerSource] = $"https://www.deezer.com/track/{payload.DeezerId}";
        }
        if (!string.IsNullOrWhiteSpace(payload.DeezerArtistId))
        {
            track.Urls["deezer_artist_id"] = payload.DeezerArtistId;
        }

        if (!string.IsNullOrWhiteSpace(payload.AppleId))
        {
            track.Urls["apple_track_id"] = payload.AppleId;
            track.Urls["apple_id"] = payload.AppleId;
            track.Urls[AppleSource] = $"https://music.apple.com/us/song/{payload.AppleId}?i={payload.AppleId}";
        }
        if (!string.IsNullOrWhiteSpace(payload.AppleArtistId))
        {
            track.Urls["apple_artist_id"] = payload.AppleArtistId;
        }

        if (!string.IsNullOrWhiteSpace(payload.QobuzId))
        {
            track.Urls["qobuz_track_id"] = payload.QobuzId;
            track.Urls[QobuzSource] = $"https://play.qobuz.com/track/{payload.QobuzId}";
        }

        if (!string.IsNullOrWhiteSpace(payload.TidalId))
        {
            track.Urls["tidal_track_id"] = payload.TidalId;
            track.Urls[TidalSource] = $"https://listen.tidal.com/track/{payload.TidalId}";
        }

        if (!string.IsNullOrWhiteSpace(payload.AmazonId))
        {
            track.Urls["amazon_track_id"] = payload.AmazonId;
            track.Urls[AmazonSource] = $"https://music.amazon.com/tracks/{payload.AmazonId}";
        }

        if (!string.IsNullOrWhiteSpace(payload.SourceUrl))
        {
            track.Urls["source_url"] = payload.SourceUrl;
        }
    }

    private static Track CreateLyricsLookupTrack(Track variantTrack, EngineQueueItemBase payload)
    {
        var artistName = FirstNonEmpty(payload.LyricsIdentityArtist, variantTrack.MainArtist?.Name, payload.Artist, UnknownArtist)
            ?? UnknownArtist;
        var albumTitle = FirstNonEmpty(payload.LyricsIdentityAlbum, variantTrack.Album?.Title, payload.Album, "Unknown Album")
            ?? "Unknown Album";
        var lookupTrack = new Track
        {
            Id = FirstNonEmpty(payload.LyricsIdentityIsrc, variantTrack.Id, payload.Id) ?? payload.Id,
            Title = FirstNonEmpty(payload.LyricsIdentityTitle, variantTrack.Title, payload.Title) ?? string.Empty,
            MainArtist = new Artist("0", artistName),
            Album = new Album("0", albumTitle),
            ISRC = FirstNonEmpty(payload.LyricsIdentityIsrc, variantTrack.ISRC, payload.Isrc) ?? string.Empty,
            Duration = Math.Max(0, payload.LyricsIdentityDurationSeconds > 0
                ? payload.LyricsIdentityDurationSeconds
                : variantTrack.Duration),
            Source = variantTrack.Source,
            SourceId = variantTrack.SourceId,
            DownloadURL = variantTrack.DownloadURL,
            Artists = new List<string> { artistName },
            Urls = new Dictionary<string, string>(variantTrack.Urls, StringComparer.OrdinalIgnoreCase)
        };
        lookupTrack.Artist["Main"] = new List<string> { artistName };
        ApplyLyricsIdentityUrls(lookupTrack, payload);
        return lookupTrack;
    }

    private static void ApplyLyricsIdentityUrls(Track track, EngineQueueItemBase payload)
    {
        ApplyTrackUrl(track, "spotify_track_id", SpotifySource, payload.LyricsIdentitySpotifyId, BuildTrackEndpoint("open.spotify.com", TrackRoute));
        ApplyTrackUrl(track, DeezerTrackIdKey, DeezerSource, payload.LyricsIdentityDeezerId, BuildTrackEndpoint("www.deezer.com", TrackRoute));
        ApplyTrackUrl(track, "qobuz_track_id", QobuzSource, payload.LyricsIdentityQobuzId, BuildTrackEndpoint("play.qobuz.com", TrackRoute));
        ApplyTrackUrl(track, "tidal_track_id", TidalSource, payload.LyricsIdentityTidalId, BuildTrackEndpoint("listen.tidal.com", TrackRoute));
        ApplyTrackUrl(track, "amazon_track_id", AmazonSource, payload.LyricsIdentityAmazonId, BuildTrackEndpoint("music.amazon.com", "tracks/"));
        if (!string.IsNullOrWhiteSpace(payload.LyricsIdentityAppleId))
        {
            var appleId = payload.LyricsIdentityAppleId;
            track.Urls["apple_track_id"] = appleId;
            track.Urls["apple_id"] = appleId;
            track.Urls[AppleSource] = $"https://music.apple.com/us/song/{appleId}?i={appleId}";
        }
    }

    private static string BuildTrackEndpoint(string host, string route)
        => $"{Uri.UriSchemeHttps}://{host}/{route}";

    private static void ApplyTrackUrl(Track track, string idKey, string sourceKey, string? id, string urlPrefix)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        track.Urls[idKey] = id;
        track.Urls[sourceKey] = $"{urlPrefix}{id}";
    }

    private static string? NormalizeSourceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static void PopulateTrackMetadata(Track track, EngineQueueItemBase payload, string artistName)
    {
        track.Artists = new List<string> { artistName };
        track.Artist["Main"] = new List<string> { artistName };
        track.Copyright = payload.Copyright ?? string.Empty;
        track.Explicit = payload.Explicit ?? false;
        if (!string.IsNullOrWhiteSpace(payload.Composer))
        {
            track.Contributors["composer"] = new List<string> { payload.Composer };
        }
    }

    private static string ResolveDownloadType(
        EngineQueueItemBase payload,
        Func<EngineQueueItemBase, string>? downloadTypeResolver)
        => downloadTypeResolver?.Invoke(payload)
            ?? payload.CollectionType?.ToLowerInvariant() switch
            {
                PlaylistType => PlaylistType,
                AlbumType => AlbumType,
                _ => TrackType
            };

    private static int ResolveTrackTotal(EngineQueueItemBase payload)
    {
        if (payload.TrackTotal > 0)
        {
            return payload.TrackTotal;
        }

        return payload.SpotifyTotalTracks > 0 ? payload.SpotifyTotalTracks : 0;
    }

    private static int? ResolveDiscTotal(EngineQueueItemBase payload)
        => payload.DiscTotal > 0 ? payload.DiscTotal : null;

    private static int ResolveTrackNumber(EngineQueueItemBase payload)
    {
        if (payload.TrackNumber > 0)
        {
            return payload.TrackNumber;
        }

        return Math.Max(0, payload.SpotifyTrackNumber);
    }

    private static int ResolveDiscNumber(EngineQueueItemBase payload)
    {
        if (payload.DiscNumber > 0)
        {
            return payload.DiscNumber;
        }

        return Math.Max(0, payload.SpotifyDiscNumber);
    }

    internal static void ApplyQueuedReleaseNumbering(Track track, EngineQueueItemBase payload)
    {
        var number = ResolveTrackNumber(payload);
        if (number <= 0) return;

        track.TrackNumber = number;
        track.DiscNumber = ResolveDiscNumber(payload);
        track.Album ??= new Album(payload.Album);
        if (!string.IsNullOrWhiteSpace(payload.Album)) track.Album.Title = payload.Album;
        track.Album.TrackTotal = ResolveTrackTotal(payload);
        track.Album.DiscTotal = ResolveDiscTotal(payload);
    }

    public static async Task<string> ApplyPostDownloadSettingsAsync(
        PostDownloadSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        await ReportFinalizationStageAsync(request, DownloadFinalizationStage.ArtworkPrefetch, cancellationToken);
        RequiredArtworkResult requiredArtwork;
        try
        {
            requiredArtwork = await AwaitRequiredArtworkBeforeTaggingAsync(
                request.QueueUuid,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DownloadFinalizationException(
                DownloadFinalizationStage.ArtworkPrefetch,
                "Audio downloaded; waiting to retry required album artwork.",
                ex);
        }
        if (!string.IsNullOrWhiteSpace(requiredArtwork.FailureReason))
        {
            throw new DownloadFinalizationException(
                DownloadFinalizationStage.ArtworkPrefetch,
                "Audio downloaded; waiting to retry required album artwork.",
                new InvalidOperationException(requiredArtwork.FailureReason));
        }

        request.Payload.PrefetchedArtworkPath = requiredArtwork.PrimaryArtworkPath ?? string.Empty;
        request.Payload.PrefetchedArtworkProvider = ResolveArtworkProvider(request.Payload.Cover);
        request.Payload.PrefetchedArtworkError = string.Empty;
        var queueRepository = request.Scope.GetService<DownloadQueueRepository>();
        if (queueRepository != null)
        {
            await QueueHelperUtils.UpdatePayloadAsync(
                queueRepository,
                request.QueueUuid,
                request.Payload,
                cancellationToken);
        }

        SynchronizeTrackWithPayloadForTagging(request.Context.Track, request.Payload);

        var audioTagger = request.Scope.GetRequiredService<AudioTagger>();
        if (RequiresEmbeddedAlbumArtwork(request.Payload, request.Settings))
        {
            ApplyRequiredEmbeddedArtworkPath(request, requiredArtwork.PrimaryArtworkPath);
        }

        if (request.Settings.Tags is { } tags && (tags.Lyrics || tags.SyncedLyrics)
            && PrefetchGates.TryGetValue(request.QueueUuid, out var lyricsGate))
        {
            await ReportFinalizationStageAsync(request, "lyrics-prefetch", cancellationToken);
            await lyricsGate.LyricsCompletion.Task.WaitAsync(cancellationToken);
        }
        EnsureLyricsForTagging(request);
        await ReportFinalizationStageAsync(request, DownloadFinalizationStage.TagWriting, cancellationToken);

        try
        {
            await DownloadEngineArtworkHelper.TagAudioWithResolvedCoverAsync(
                new DownloadEngineArtworkHelper.AudioTagWithCoverRequest(
                    request.OutputPath,
                    request.Context.Track,
                    request.Settings,
                    request.Engine,
                    audioTagger,
                    request.Logger),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DownloadFinalizationException(
                DownloadFinalizationStage.TagWriting,
                "Audio downloaded; tag writing will be retried.",
                ex);
        }
        finally
        {
            CleanupTemporaryEmbeddedArtwork(request.Context.Track.Album?.EmbeddedCoverPath);
        }

        try
        {
            EnsureEmbeddedArtworkPreferenceSatisfied(request);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DownloadFinalizationException(
                DownloadFinalizationStage.FinalVerification,
                "Audio downloaded; embedded artwork verification will be retried.",
                ex);
        }

        if (PrefetchGates.TryGetValue(request.QueueUuid, out var remainingGate) && !remainingGate.Completion.Task.IsCompleted)
            await ReportFinalizationStageAsync(request, "sidecar-prefetch", cancellationToken);
        UpdateAudioPayloadFiles(request.Payload, request.Context.PathResult, request.OutputPath);
        return request.OutputPath;
    }

    private static async Task ReportFinalizationStageAsync(
        PostDownloadSettingsRequest request, string stage, CancellationToken cancellationToken)
    {
        request.Payload.FinalizationStage = stage;
        var elapsed = request.Payload.AcquisitionStageUpdatedUtc is { } started
            ? Math.Max(0, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds) : 0;
        if (request.Logger.IsEnabled(LogLevel.Information))
        {
            request.Logger.LogInformation("Download {QueueUuid} finalization stage {Stage}, elapsed {ElapsedMs} ms.",
                request.QueueUuid, stage, elapsed);
        }
        var repository = request.Scope.GetService<DownloadQueueRepository>();
        if (repository != null)
            await QueueHelperUtils.UpdatePayloadAsync(repository, request.QueueUuid, request.Payload, cancellationToken);
        request.Scope.GetService<IDeezSpoTagListener>()?.Send("updateQueue", new
        {
            uuid = request.QueueUuid, audioAcquired = request.Payload.AudioAcquired, finalizationStage = stage, finalizationElapsedMs = elapsed
        });
    }

    private static string ResolveArtworkProvider(string? artworkUrl)
    {
        if (!Uri.TryCreate(artworkUrl, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("mzstatic", StringComparison.Ordinal)) return AppleSource;
        if (host.Contains(DeezerSource, StringComparison.Ordinal) || host.Contains("dzcdn", StringComparison.Ordinal)) return DeezerSource;
        if (host.Contains(SpotifySource, StringComparison.Ordinal) || host.Contains("scdn", StringComparison.Ordinal)) return SpotifySource;
        if (host.Contains(QobuzSource, StringComparison.Ordinal)) return QobuzSource;
        if (host.Contains(TidalSource, StringComparison.Ordinal)) return TidalSource;
        if (host.Contains(AmazonSource, StringComparison.Ordinal) || host.Contains("media-amazon", StringComparison.Ordinal)) return AmazonSource;
        return uri.Host;
    }

    private static void EnsureEmbeddedArtworkPreferenceSatisfied(PostDownloadSettingsRequest request)
    {
        if (!RequiresEmbeddedAlbumArtwork(request.Payload, request.Settings))
        {
            return;
        }

        var artworkBytes = ReadEmbeddedArtwork(request.OutputPath);
        if (artworkBytes is { Length: > 0 })
        {
            try
            {
                using var image = Image.Load(artworkBytes);
                if (!request.Settings.EmbedMaxQualityCover
                    && Math.Max(image.Width, image.Height) > request.Settings.EmbeddedArtworkSize)
                {
                    throw new InvalidDataException(
                        $"Embedded artwork is {image.Width}x{image.Height}, exceeding the configured {request.Settings.EmbeddedArtworkSize}px limit.");
                }

                var expectedFormat = ArtworkFormatPolicy.ResolveEmbeddedFormat(
                    request.Settings.LocalArtworkFormat,
                    Path.GetExtension(request.OutputPath));
                var actualMime = CoverArtMimeTypeResolver.Resolve(null, artworkBytes);
                var expectedMime = expectedFormat switch
                {
                    "png" => "image/png",
                    "webp" => "image/webp",
                    _ => "image/jpeg"
                };
                if (!string.Equals(actualMime, expectedMime, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Embedded artwork format is {actualMime}, expected {expectedMime}.");
                }

                return;
            }
            catch (UnknownImageFormatException ex)
            {
                throw new InvalidDataException("Embedded artwork is not a decodable image.", ex);
            }
        }

        throw new InvalidOperationException(
            $"Album artwork embedding was enabled but the completed {request.Engine} audio file contains no embedded picture.");
    }

    public static void SynchronizeTrackWithPayloadForTagging(Track track, EngineQueueItemBase payload)
    {
        if (track == null || payload == null)
        {
            return;
        }

        SynchronizeTrackCoreFields(track, payload);
        SynchronizeTrackSequenceFields(track, payload);
        SynchronizeTrackAlbumAndArtistFields(track, payload);
        PopulateTrackUrls(track, payload);

        if (string.IsNullOrWhiteSpace(track.DownloadURL))
        {
            track.DownloadURL = !string.IsNullOrWhiteSpace(payload.Url)
                ? payload.Url
                : payload.SourceUrl ?? string.Empty;
        }

        var normalizedSource = DownloadTagSourceHelper.NormalizeResolvedDownloadTagSource(track.Source);
        if (!string.IsNullOrWhiteSpace(normalizedSource))
        {
            ApplyResolvedTagSourceIdentity(track, payload, normalizedSource);
        }
    }

    private static void SynchronizeTrackCoreFields(Track track, EngineQueueItemBase payload)
    {
        if (string.IsNullOrWhiteSpace(track.Title) && !string.IsNullOrWhiteSpace(payload.Title))
        {
            track.Title = payload.Title.Trim();
        }

        if (string.IsNullOrWhiteSpace(track.ISRC) && !string.IsNullOrWhiteSpace(payload.Isrc))
        {
            track.ISRC = payload.Isrc.Trim();
        }

        if (track.Duration <= 0 && payload.DurationSeconds > 0)
        {
            track.Duration = payload.DurationSeconds;
        }
    }

    private static void SynchronizeTrackSequenceFields(Track track, EngineQueueItemBase payload)
    {
        if (track.TrackNumber <= 0)
        {
            if (payload.TrackNumber > 0)
            {
                track.TrackNumber = payload.TrackNumber;
            }
            else if (payload.SpotifyTrackNumber > 0)
            {
                track.TrackNumber = payload.SpotifyTrackNumber;
            }
        }

        if (track.DiscNumber <= 0)
        {
            if (payload.DiscNumber > 0)
            {
                track.DiscNumber = payload.DiscNumber;
            }
            else if (payload.SpotifyDiscNumber > 0)
            {
                track.DiscNumber = payload.SpotifyDiscNumber;
            }
        }
    }

    private static void SynchronizeTrackAlbumAndArtistFields(Track track, EngineQueueItemBase payload)
    {
        if (track.Album != null)
        {
            if (string.IsNullOrWhiteSpace(track.Album.Title) && !string.IsNullOrWhiteSpace(payload.Album))
            {
                track.Album.Title = payload.Album.Trim();
            }

            if (track.Album.TrackTotal <= 0 && payload.TrackTotal > 0)
            {
                track.Album.TrackTotal = payload.TrackTotal;
            }

            if (track.Album.DiscTotal <= 0 && payload.DiscTotal > 0)
            {
                track.Album.DiscTotal = payload.DiscTotal;
            }
        }

        if ((track.Artists?.Count ?? 0) == 0 && !string.IsNullOrWhiteSpace(payload.Artist))
        {
            var artistName = payload.Artist.Trim();
            track.Artists = new List<string> { artistName };
            track.Artist["Main"] = new List<string> { artistName };
            track.MainArtist ??= new Artist("0", artistName);
        }
    }

    private static void ApplyRequiredEmbeddedArtworkPath(
        PostDownloadSettingsRequest request,
        string? artworkPath)
    {
        if (request.Context.Track.Album == null)
        {
            throw new InvalidOperationException("Required album artwork cannot be embedded because album metadata is unavailable.");
        }

        if (string.IsNullOrWhiteSpace(artworkPath) || !File.Exists(artworkPath))
        {
            throw new InvalidOperationException("Required album artwork was reported as ready but its downloaded file is unavailable.");
        }

        request.Context.Track.Album.EmbeddedCoverPath = artworkPath;
    }

    private static void EnsureLyricsForTagging(PostDownloadSettingsRequest request)
    {
        if (!LyricsSettingsPolicy.CanFetchLyrics(request.Settings))
        {
            return;
        }

        var tagSettings = request.Settings.Tags;
        if (tagSettings == null || (!tagSettings.Lyrics && !tagSettings.SyncedLyrics))
        {
            return;
        }

        var track = request.Context.Track;
        track.Lyrics ??= new Lyrics(track.LyricsId ?? "0");

        try
        {
            HydrateLyricsFromSidecars(track, request.OutputPath, tagSettings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (request.Logger.IsEnabled(LogLevel.Debug))
            {
                request.Logger.LogDebug(ex, "{Engine} failed lyrics hydration for {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(request.Engine), DeezSpoTag.Core.Security.LogSanitizer.OneLine(request.OutputPath));
            }
        }
    }

    private static void HydrateLyricsFromSidecars(
        Track track,
        string outputPath,
        TagSettings tagSettings)
    {
        var ioOutputPath = DownloadPathResolver.ResolveIoPath(outputPath);
        if (string.IsNullOrWhiteSpace(ioOutputPath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(ioOutputPath);
        var baseName = Path.GetFileNameWithoutExtension(ioOutputPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(baseName))
        {
            return;
        }

        var lrcPath = Path.Join(directory, $"{baseName}.lrc");
        var ttmlPath = Path.Join(directory, $"{baseName}.ttml");
        var txtPath = Path.Join(directory, $"{baseName}.txt");

        if (tagSettings.SyncedLyrics && !HasSyncedLyrics(track))
        {
            var syncedLines = ResolveSyncedLinesFromSidecars(lrcPath, ttmlPath);
            if (syncedLines.Count > 0)
            {
                track.Lyrics!.Sync = string.Join(Environment.NewLine, syncedLines);
                track.Lyrics.SyncID3 = syncedLines
                    .Select(ToSyncLyricOrNull)
                    .Where(line => line != null)
                    .Select(line => line!)
                    .ToList();
            }
        }

        if (tagSettings.Lyrics && string.IsNullOrWhiteSpace(track.Lyrics!.Unsync))
        {
            var unsyncedText = ResolveUnsyncedTextFromSidecars(txtPath, lrcPath, ttmlPath);
            if (!string.IsNullOrWhiteSpace(unsyncedText))
            {
                track.Lyrics.Unsync = unsyncedText;
            }
            else if (HasSyncedLyrics(track))
            {
                track.Lyrics.Unsync = ConvertSyncedLyricsToUnsynced(track.Lyrics.SyncID3);
            }
        }
    }

    private static List<string> ResolveSyncedLinesFromSidecars(string lrcPath, string ttmlPath)
    {
        if (File.Exists(lrcPath))
        {
            return NormalizeLrcLines(File.ReadAllLines(lrcPath));
        }

        if (!File.Exists(ttmlPath))
        {
            return new List<string>();
        }

        return new List<string>();
    }

    private static string ResolveUnsyncedTextFromSidecars(string txtPath, string lrcPath, string ttmlPath)
    {
        if (File.Exists(txtPath))
        {
            return (File.ReadAllText(txtPath) ?? string.Empty).Trim();
        }

        var syncedLines = ResolveSyncedLinesFromSidecars(lrcPath, ttmlPath);
        if (syncedLines.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            syncedLines
                .Select(static line => TryExtractLrcText(line, out var text) ? text : string.Empty)
                .Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    private static List<string> NormalizeLrcLines(IEnumerable<string> lines)
    {
        return lines
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Trim())
            .Where(line => LrcTimestampRegex.IsMatch(line))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static SyncLyric? ToSyncLyricOrNull(string line)
    {
        if (!TryExtractLrcText(line, out var text) || !TryParseLrcTimestamp(line, out var timestampMs))
        {
            return null;
        }

        return new SyncLyric
        {
            Timestamp = timestampMs,
            Text = text
        };
    }

    private static bool TryExtractLrcText(string line, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = LrcTimestampRegex.Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        text = line[(match.Index + match.Length)..].Trim();
        return true;
    }

    private static bool TryParseLrcTimestamp(string line, out int milliseconds)
    {
        milliseconds = 0;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = LrcTimestampRegex.Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["m"].Value, out var minutes))
        {
            return false;
        }

        if (!int.TryParse(match.Groups["s"].Value, out var seconds))
        {
            return false;
        }

        var fractionRaw = match.Groups["f"].Success ? match.Groups["f"].Value : "0";
        if (!int.TryParse(fractionRaw, out var fraction))
        {
            return false;
        }

        var ms = fractionRaw.Length switch
        {
            1 => fraction * 100,
            2 => fraction * 10,
            _ => fraction
        };
        milliseconds = Math.Max(0, (minutes * 60 * 1000) + (seconds * 1000) + ms);
        return true;
    }

    private static string ConvertSyncedLyricsToUnsynced(IEnumerable<SyncLyric>? syncLyrics)
    {
        if (syncLyrics == null)
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            syncLyrics
                .Select(static line => line.Text?.Trim() ?? string.Empty)
                .Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    private static bool HasSyncedLyrics(Track track)
    {
        return !string.IsNullOrWhiteSpace(track.Lyrics?.Sync)
            || (track.Lyrics?.SyncID3?.Count ?? 0) > 0;
    }

    public static async Task QueueParallelPostDownloadPrefetchAsync(
        PrefetchRequest request,
        CancellationToken cancellationToken = default)
    {
        var requirements = BuildPrefetchRequirements(request);
        if (requirements.ShouldFetchLyrics)
        {
            SynchronizeTrackWithPayloadForTagging(request.Context.Track, request.Payload);
        }

        if (!requirements.ShouldQueueWork)
        {
            ClearPrefetchState(request.QueueUuid);
            return;
        }

        var prefetchPaths = BuildPrefetchPathContext(request.QueueUuid, request.Context, request.ExpectedOutputPath);
        var previousLyricsArtifacts = requirements.ShouldFetchLyrics
            ? await request.QueueRepository.GetLyricsArtifactsAsync(prefetchPaths.QueueUuid, cancellationToken)
            : null;
        if (PrefetchGates.ContainsKey(prefetchPaths.QueueUuid))
        {
            return;
        }

        var gateState = new PrefetchGateState(requirements.ShouldRequireEmbeddedArtwork);
        if (!PrefetchGates.TryAdd(prefetchPaths.QueueUuid, gateState))
        {
            gateState.Cancellation.Dispose();
            return;
        }

        var initialArtworkStatus = requirements.ShouldFetchArtwork ? FetchingStatus : SkippedStatus;
        var lyricsArtifacts = LyricsArtifactState.Fetching(
            LyricsService.DescribeResolutionPlan(request.Settings),
            previousLyricsArtifacts);
        await PersistInitialPrefetchProgressAsync(
            request,
            prefetchPaths,
            requirements,
            gateState,
            initialArtworkStatus,
            lyricsArtifacts,
            cancellationToken);
        ArtworkPrefetchStatusHelper.Send(
            request.Listener,
            prefetchPaths.QueueUuid,
            initialArtworkStatus);
        if (requirements.ShouldFetchLyrics)
        {
            QueueLyricsArtifactHelper.Send(request.Listener, prefetchPaths.QueueUuid, lyricsArtifacts);
        }

        var execution = new PrefetchExecutionContext(request, prefetchPaths, requirements, gateState, lyricsArtifacts);
        await TryEnqueuePrefetchWorkAsync(request, execution);
    }

    private static async Task PersistInitialPrefetchProgressAsync(
        PrefetchRequest request,
        PrefetchPathContext prefetchPaths,
        PrefetchRequirements requirements,
        PrefetchGateState gateState,
        string initialArtworkStatus,
        LyricsArtifactState lyricsArtifacts,
        CancellationToken cancellationToken)
    {
        try
        {
            await request.QueueRepository.UpdateArtworkPrefetchProgressAsync(
                prefetchPaths.QueueUuid,
                initialArtworkStatus,
                cancellationToken);
            if (requirements.ShouldFetchLyrics)
            {
                await request.QueueRepository.UpdateLyricsArtifactsAsync(prefetchPaths.QueueUuid, lyricsArtifacts, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            PrefetchGates.TryRemove(prefetchPaths.QueueUuid, out _);
            gateState.Cancellation.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (request.Logger.IsEnabled(LogLevel.Debug))
            {
                request.Logger.LogDebug(
                    ex,
                    "{Engine} failed to persist initial prefetch progress for {QueueUuid}",
                    request.Engine,
                    prefetchPaths.QueueUuid);
            }
        }
    }

    private static async Task TryEnqueuePrefetchWorkAsync(PrefetchRequest request, PrefetchExecutionContext execution)
    {
        try
        {
            var queued = request.TaskScheduler.TryEnqueue(
                execution.Paths.QueueUuid,
                request.Engine,
                async (provider, token) =>
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, execution.GateState.Cancellation.Token);
                    await RunPrefetchWorkAsync(provider, execution, linkedCts.Token);
                });
            if (queued)
            {
                return;
            }

            request.Logger.LogWarning(
                "{Engine} prefetch scheduler is saturated for {QueueUuid}; audio acquisition will continue and finalization will retry sidecars.",
                request.Engine,
                execution.Paths.QueueUuid);
            var unavailable = new PrefetchCompletionResult(false, "Sidecar prefetch is waiting for scheduler capacity.", null);
            execution.GateState.ArtworkCompletion.TrySetResult(unavailable);
            execution.GateState.LyricsCompletion.TrySetResult();
            execution.GateState.Completion.TrySetResult(unavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            request.Logger.LogWarning(
                ex,
                "{Engine} prefetch scheduling failed for {QueueUuid}",
                request.Engine,
                execution.Paths.QueueUuid);
            await PersistFailedPrefetchSchedulingStateAsync(request, execution);
        }
    }

    private static async Task PersistFailedPrefetchSchedulingStateAsync(
        PrefetchRequest request,
        PrefetchExecutionContext execution)
    {
        var failedArtworkStatus = execution.Requirements.ShouldFetchArtwork ? FailedStatus : SkippedStatus;
        try
        {
            await request.QueueRepository.UpdateArtworkPrefetchProgressAsync(
                execution.Paths.QueueUuid,
                failedArtworkStatus,
                CancellationToken.None);
        }
        catch (Exception persistEx) when (persistEx is not OperationCanceledException)
        {
            if (request.Logger.IsEnabled(LogLevel.Debug))
            {
                request.Logger.LogDebug(
                    persistEx,
                    "{Engine} failed to persist failed prefetch scheduling state for {QueueUuid}",
                    request.Engine,
                    execution.Paths.QueueUuid);
            }
        }
        ArtworkPrefetchStatusHelper.Send(
            request.Listener,
            execution.Paths.QueueUuid,
            failedArtworkStatus);
        if (execution.Requirements.ShouldFetchLyrics)
        {
            execution.LyricsArtifacts.Revision++;
            execution.LyricsArtifacts.Status = FailedStatus;
            execution.LyricsArtifacts.Error = "Lyrics work could not be scheduled.";
            await request.QueueRepository.UpdateLyricsArtifactsAsync(
                execution.Paths.QueueUuid,
                execution.LyricsArtifacts,
                CancellationToken.None);
            QueueLyricsArtifactHelper.Send(request.Listener, execution.Paths.QueueUuid, execution.LyricsArtifacts);
        }
        var unavailable = new PrefetchCompletionResult(false, "Artwork prefetch could not be scheduled.", null);
        execution.GateState.ArtworkCompletion.TrySetResult(unavailable);
        execution.GateState.LyricsCompletion.TrySetResult();
        execution.GateState.Completion.TrySetResult(unavailable);
    }

    private static async Task RunPrefetchWorkAsync(
        IServiceProvider provider,
        PrefetchExecutionContext execution,
        CancellationToken token)
    {
        var completionResult = BuildDefaultPrefetchCompletionResult(execution.Requirements);
        var runState = new PrefetchRunState(execution.Requirements, execution.LyricsArtifacts);

        try
        {
            var runtime = ResolvePrefetchRuntimeServices(provider);
            await PersistPrefetchProgressAsync(execution, runState, token);
            var settings = execution.Request.Settings;
            var appleArtworkSize = AppleQueueHelpers.GetAppleArtworkSize(settings);
            var preferMaxQualityCover = settings.EmbedMaxQualityCover;
            var appleIdentity = ResolveAppleArtworkIdentity(execution);
            var artworkOptions = new ArtworkPrefetchOptions(appleIdentity, appleArtworkSize, preferMaxQualityCover);
            var coverUrls = await DownloadEngineArtworkHelper.ResolveStandardAudioCoverUrlsAsync(
                new DownloadEngineArtworkHelper.StandardAudioCoverResolveRequest(
                    settings,
                    runtime.AppleCatalog,
                    runtime.HttpClientFactory,
                    runtime.SpotifyArtworkResolver,
                    runtime.DeezerApiClient,
                    appleIdentity?.AppleId ?? execution.Request.AppleCoverLookupIdOverride ?? execution.Request.Payload.AppleId,
                    execution.Request.Payload.Title,
                    execution.Request.Payload.Artist,
                    execution.Request.Payload.Album,
                    execution.Request.Payload.CollectionType,
                    execution.Request.Payload.DeezerId,
                    execution.Request.Payload.Cover,
                    execution.Request.Payload.Isrc,
                    execution.Request.Logger)
                    {
                        SpotifyId = execution.Request.Payload.SpotifyId
                    },
                token);
            var artworkTask = BuildArtworkPrefetchTask(
                execution,
                runtime,
                coverUrls,
                artworkOptions,
                runState,
                token);
            var lyricsTask = BuildLyricsPrefetchTask(execution, runState, token);
            await Task.WhenAll(artworkTask, lyricsTask);
            completionResult = BuildPrefetchCompletionResult(runState);
            await PersistPrefetchPayloadStateAsync(provider, execution, runState, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            completionResult = new PrefetchCompletionResult(
                false,
                "Artwork prefetch canceled.",
                null);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            completionResult = new PrefetchCompletionResult(
                false,
                ex.Message,
                null);
            execution.Request.Logger.LogWarning(
                ex,
                "{Engine} prefetch worker failed for {QueueUuid}",
                execution.Request.Engine,
                execution.Paths.QueueUuid);
            if (execution.Requirements.ShouldFetchLyrics
                && string.Equals(runState.LyricsArtifacts.Status, FetchingStatus, StringComparison.OrdinalIgnoreCase))
            {
                runState.LyricsArtifacts.Revision++;
                runState.LyricsArtifacts.Status = FailedStatus;
                runState.LyricsArtifacts.Error = ex.Message;
                await execution.Request.QueueRepository.UpdateLyricsArtifactsAsync(
                    execution.Paths.QueueUuid,
                    runState.LyricsArtifacts,
                    CancellationToken.None);
                QueueLyricsArtifactHelper.Send(
                    execution.Request.Listener,
                    execution.Paths.QueueUuid,
                    runState.LyricsArtifacts);
            }
        }
        finally
        {
            execution.GateState.ArtworkCompletion.TrySetResult(completionResult);
            execution.GateState.LyricsCompletion.TrySetResult();
            execution.GateState.Completion.TrySetResult(completionResult);
        }
    }

    private static PrefetchCompletionResult BuildDefaultPrefetchCompletionResult(PrefetchRequirements requirements)
    {
        return new PrefetchCompletionResult(
            !requirements.ShouldFetchArtwork,
            requirements.ShouldFetchArtwork ? "Artwork prefetch did not complete." : null,
            null);
    }

    private static PrefetchCompletionResult BuildPrefetchCompletionResult(PrefetchRunState runState)
    {
        return new PrefetchCompletionResult(
            runState.ArtworkResult.Success,
            runState.ArtworkResult.FailureReason,
            runState.ArtworkResult.PrimaryArtworkPath);
    }

    private static Task BuildArtworkPrefetchTask(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        IReadOnlyList<string> coverUrls,
        ArtworkPrefetchOptions options,
        PrefetchRunState runState,
        CancellationToken token)
    {
        if (!execution.Requirements.ShouldFetchArtwork)
        {
            execution.GateState.ArtworkCompletion.TrySetResult(new PrefetchCompletionResult(true, null, null));
            return Task.CompletedTask;
        }

        return RunArtworkPrefetchTaskAsync(
            execution,
            runtime,
            coverUrls,
            options,
            runState,
            token);
    }

    private static Task BuildLyricsPrefetchTask(
        PrefetchExecutionContext execution,
        PrefetchRunState runState,
        CancellationToken token)
    {
        if (!execution.Requirements.ShouldFetchLyrics)
        {
            execution.GateState.LyricsCompletion.TrySetResult();
            return Task.CompletedTask;
        }
        if (string.Equals(runState.LyricsArtifacts.Status, CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            execution.GateState.LyricsCompletion.TrySetResult();
            return Task.CompletedTask;
        }

        return RunLyricsPrefetchTaskAsync(execution, runState, token);
    }

    private static async Task RunArtworkPrefetchTaskAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        IReadOnlyList<string> coverUrls,
        ArtworkPrefetchOptions options,
        PrefetchRunState runState,
        CancellationToken token)
    {
        try
        {
            runState.ArtworkResult = await RunArtworkPrefetchAsync(
                execution,
                runtime,
                coverUrls,
                options,
                token);
            runState.ArtworkStatus = runState.ArtworkResult.Success ? CompletedStatus : FailedStatus;
            if (!runState.ArtworkResult.Success && !string.IsNullOrWhiteSpace(runState.ArtworkResult.FailureReason))
            {
                execution.Request.Logger.LogWarning(
                    "{Engine} artwork prefetch incomplete for {Path}: {Reason}",
                    execution.Request.Engine,
                    execution.Request.ExpectedOutputPath,
                    runState.ArtworkResult.FailureReason);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            runState.ArtworkResult = new PrefetchArtworkResult(false, ex.Message);
            runState.ArtworkStatus = FailedStatus;
            execution.Request.Logger.LogWarning(
                ex,
                "{Engine} artwork prefetch failed for {Path}",
                execution.Request.Engine,
                execution.Request.ExpectedOutputPath);
        }
        finally
        {
            execution.GateState.ArtworkCompletion.TrySetResult(BuildPrefetchCompletionResult(runState));
            await PersistPrefetchProgressAsync(execution, runState, CancellationToken.None);
            ArtworkPrefetchStatusHelper.Send(
                execution.Request.Listener,
                execution.Paths.QueueUuid,
                runState.ArtworkStatus);
        }
    }

    private static async Task PersistPrefetchProgressAsync(
        PrefetchExecutionContext execution,
        PrefetchRunState runState,
        CancellationToken cancellationToken)
    {
        try
        {
            await execution.Request.QueueRepository.UpdateArtworkPrefetchProgressAsync(
                execution.Paths.QueueUuid,
                runState.ArtworkStatus,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (execution.Request.Logger.IsEnabled(LogLevel.Debug))
            {
                execution.Request.Logger.LogDebug(
                    ex,
                    "{Engine} failed to persist prefetch progress for {QueueUuid}",
                    execution.Request.Engine,
                    execution.Paths.QueueUuid);
            }
        }
    }

    private static async Task RunLyricsPrefetchTaskAsync(
        PrefetchExecutionContext execution,
        PrefetchRunState runState,
        CancellationToken token)
    {
        try
        {
            await RunLyricsPrefetchAsync(execution, runState, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            runState.LyricsArtifacts.Revision++;
            runState.LyricsArtifacts.Status = FailedStatus;
            runState.LyricsArtifacts.Error = ex.Message;
            execution.Request.Logger.LogWarning(
                ex,
                "{Engine} lyrics download failed for {Path}",
                execution.Request.Engine,
                execution.Request.ExpectedOutputPath);
        }
        finally
        {
            execution.GateState.LyricsCompletion.TrySetResult();
            await execution.Request.QueueRepository.UpdateLyricsArtifactsAsync(
                execution.Paths.QueueUuid,
                runState.LyricsArtifacts,
                CancellationToken.None);
            QueueLyricsArtifactHelper.Send(
                execution.Request.Listener,
                execution.Paths.QueueUuid,
                runState.LyricsArtifacts);
        }
    }

    private static async Task PersistPrefetchPayloadStateAsync(
        IServiceProvider provider,
        PrefetchExecutionContext execution,
        PrefetchRunState runState,
        CancellationToken token)
    {
        try
        {
            var queueRepository = provider.GetService<DownloadQueueRepository>();
            if (queueRepository == null)
            {
                return;
            }

            var outputPath = ResolveCurrentOutputPath(execution);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return;
            }

            var files = QueuePayloadFileHelper.BuildAudioFiles(execution.Request.Context.PathResult, outputPath);
            QueuePayloadFileHelper.AddLyricsArtifactFiles(
                files,
                runState.LyricsArtifacts,
                execution.Request.Context.PathResult);
            AddGeneratedSidecars(
                files,
                runState.ArtworkResult.GeneratedSidecarPaths,
                runState.ArtworkResult.AnimatedArtworkPaths,
                execution.Request.Context.PathResult);
            execution.Request.Payload.Files = files;
            var filesJson = System.Text.Json.JsonSerializer.Serialize(files);
            await queueRepository.UpdatePrefetchFilesAndArtworkAsync(
                execution.Paths.QueueUuid,
                filesJson,
                runState.ArtworkStatus,
                runState.ArtworkResult.FailureReason,
                token);

            execution.Request.Listener.Send(UpdateQueueEvent, new
            {
                uuid = execution.Paths.QueueUuid,
                files
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (execution.Request.Logger.IsEnabled(LogLevel.Debug))
            {
                execution.Request.Logger.LogDebug(
                    ex,
                    "{Engine} failed to persist prefetch payload state for {QueueUuid}",
                    execution.Request.Engine,
                    execution.Paths.QueueUuid);
            }
        }
    }

    private static void AddGeneratedSidecars(
        List<Dictionary<string, object>> files,
        IReadOnlyList<string>? sidecarPaths,
        IReadOnlyList<string>? animatedSidecarPaths,
        PathGenerationResult pathResult)
    {
        if (sidecarPaths == null || sidecarPaths.Count == 0)
        {
            return;
        }

        var albumPath = DownloadPathResolver.NormalizeDisplayPath(pathResult.FilePath);
        var artistPath = DownloadPathResolver.NormalizeDisplayPath(pathResult.ArtistPath ?? pathResult.FilePath);
        var animatedPaths = (animatedSidecarPaths ?? Array.Empty<string>())
            .Select(DownloadPathResolver.NormalizeDisplayPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = files
            .Select(file => file.TryGetValue("path", out var value) ? value?.ToString() : null)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var sidecarPath in sidecarPaths)
        {
            var displayPath = DownloadPathResolver.NormalizeDisplayPath(sidecarPath);
            if (string.IsNullOrWhiteSpace(displayPath) || !existing.Add(displayPath))
            {
                continue;
            }

            var generated = new Dictionary<string, object>
            {
                ["path"] = displayPath,
                ["albumPath"] = albumPath,
                ["artistPath"] = artistPath,
                ["type"] = "artwork"
            };
            if (animatedPaths.Contains(displayPath))
            {
                generated["artworkKind"] = "album-animated";
            }

            files.Add(generated);
        }
    }

    private static string ResolveCurrentOutputPath(PrefetchExecutionContext execution)
    {
        if (!string.IsNullOrWhiteSpace(execution.Request.Payload.FilePath))
        {
            return DownloadPathResolver.NormalizeDisplayPath(execution.Request.Payload.FilePath);
        }

        var filePath = execution.Request.Payload.Files
            .Select(file => file.TryGetValue("path", out var value) ? value?.ToString() : null)
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            return DownloadPathResolver.NormalizeDisplayPath(filePath);
        }

        return DownloadPathResolver.NormalizeDisplayPath(execution.Request.ExpectedOutputPath);
    }

    private static PrefetchRuntimeServices ResolvePrefetchRuntimeServices(IServiceProvider provider)
    {
        var imageDownloader = provider.GetRequiredService<ImageDownloader>();
        var pathProcessor = provider.GetRequiredService<EnhancedPathTemplateProcessor>();
        var spotifyArtworkResolver = provider.GetService<ISpotifyArtworkResolver>();
        var lastFmArtistImageResolver = provider.GetService<ILastFmArtistImageResolver>();
        var httpClientFactory = provider.GetService<IHttpClientFactory>();
        var appleCatalog = provider.GetService<AppleMusicCatalogService>();
        var deezerClient = provider.GetService<DeezerClient>();
        return new PrefetchRuntimeServices(
            imageDownloader,
            pathProcessor,
            spotifyArtworkResolver,
            lastFmArtistImageResolver,
            httpClientFactory,
            appleCatalog,
            deezerClient);
    }

    private static async Task<PrefetchArtworkResult> RunArtworkPrefetchAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        IReadOnlyList<string> coverUrls,
        ArtworkPrefetchOptions options,
        CancellationToken token)
    {
        var generatedSidecarPaths = new List<string>();
        var animatedSidecarPaths = new List<string>();
        string? primaryArtworkPath = null;
        if (execution.Requirements.ShouldFetchPrimaryArtwork)
        {
            var primaryResult = await TrySavePrimaryArtworkAsync(
                execution,
                runtime,
                coverUrls,
                options.AppleArtworkSize,
                options.PreferMaxQualityCover,
                token);
            if (!primaryResult.Success)
            {
                return primaryResult;
            }

            if (primaryResult.GeneratedSidecarPaths != null)
            {
                generatedSidecarPaths.AddRange(primaryResult.GeneratedSidecarPaths);
            }
            primaryArtworkPath = primaryResult.PrimaryArtworkPath;
        }

        if (execution.Requirements.ShouldFetchAnimatedArtwork && runtime.AppleCatalog != null && runtime.HttpClientFactory != null)
        {
            animatedSidecarPaths.AddRange(await LogMissingAnimatedArtworkAsync(execution, runtime, options.AppleIdentity, token));
            generatedSidecarPaths.AddRange(animatedSidecarPaths);
        }

        if (execution.Requirements.ShouldFetchArtistArtwork)
        {
            var artistResult = await TrySaveArtistArtworkAsync(execution, runtime, options.PreferMaxQualityCover, token);
            if (artistResult.GeneratedSidecarPaths != null)
            {
                generatedSidecarPaths.AddRange(artistResult.GeneratedSidecarPaths);
            }
            if (!artistResult.Success && execution.Request.Logger.IsEnabled(LogLevel.Debug))
            {
                execution.Request.Logger.LogDebug(
                    "{Engine} artist artwork sidecar was not saved for {QueueUuid}: {Reason}",
                    execution.Request.Engine,
                    execution.Paths.QueueUuid,
                    artistResult.FailureReason);
            }
        }

        return new PrefetchArtworkResult(
            true,
            GeneratedSidecarPaths: generatedSidecarPaths,
            PrimaryArtworkPath: primaryArtworkPath,
            AnimatedArtworkPaths: animatedSidecarPaths);
    }

    private static AppleArtworkIdentity? ResolveAppleArtworkIdentity(PrefetchExecutionContext execution)
    {
        var payload = execution.Request.Payload;
        var appleId = execution.Request.AnimatedArtworkAppleIdOverride
            ?? execution.Request.AppleCoverLookupIdOverride
            ?? payload.LyricsIdentityAppleId
            ?? payload.AppleId;
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        if (!AreExactArtworkAlbumsCompatible(payload.Album, payload.AppleAlbumName))
        {
            execution.Request.ActivityLog.Warn(
                $"Animated artwork skipped: persisted Apple release '{payload.AppleAlbumName}' does not match source release '{payload.Album}'.");
            return null;
        }

        return new AppleArtworkIdentity(
            appleId,
            payload.AppleAlbumId,
            payload.AppleAlbumName,
            payload.AppleArtistName,
            payload.AppleIsrc,
            payload.AppleDurationMs);
    }

    private static bool AreExactArtworkAlbumsCompatible(string? sourceAlbum, string? candidateAlbum)
    {
        if (string.IsNullOrWhiteSpace(sourceAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
        {
            return false;
        }

        var source = TrackTitleMatcher.RemoveAtmosVersionMarker(sourceAlbum).Trim();
        var candidate = TrackTitleMatcher.RemoveAtmosVersionMarker(candidateAlbum).Trim();
        return string.Equals(source, candidate, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The lyrics or cue sheet a Soulseek peer shipped, when the reader opted in and one arrived.
    /// </summary>
    /// <remarks>
    ///     Null for everything else, so the peer lyrics provider is never reached unless this download really
    ///     carries a peer file. The file is only handed over if it is still there: a staging area the
    ///     cleanup has already swept must not make the provider report a phantom answer.
    /// </remarks>
    private static string? ResolvePeerLyricsPath(PrefetchExecutionContext execution)
    {
        if (execution.Request.Payload is not SoulseekQueueItem soulseek
            || !SoulseekSidecarPolicy.UsesPeerSidecars(soulseek)
            || string.IsNullOrWhiteSpace(soulseek.SoulseekPeerLyricsPath))
        {
            return null;
        }

        try
        {
            return File.Exists(soulseek.SoulseekPeerLyricsPath)
                ? soulseek.SoulseekPeerLyricsPath
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The local cover image a Soulseek peer shipped, when the reader opted in and it actually arrived.
    /// </summary>
    /// <remarks>
    ///     Read off the engine payload by type rather than by a new field on the shared request, so no other
    ///     engine carries the concept at all and none of them can be affected by it. Returns null for anything
    ///     that is not a Soulseek download, which is the answer for every other source in the app.
    /// </remarks>
    private static string? ResolvePeerArtworkPath(PrefetchExecutionContext execution)
    {
        if (execution.Request.Payload is not SoulseekQueueItem soulseek
            || !SoulseekSidecarPolicy.UsesPeerSidecars(soulseek)
            || string.IsNullOrWhiteSpace(soulseek.SoulseekPeerArtworkPath))
        {
            return null;
        }

        try
        {
            return File.Exists(soulseek.SoulseekPeerArtworkPath)
                ? soulseek.SoulseekPeerArtworkPath
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A path the staging area has since removed is not a reason to fail the download.
            return null;
        }
    }

    private static async Task<PrefetchArtworkResult> TrySavePrimaryArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        IReadOnlyList<string> coverUrls,
        int appleArtworkSize,
        bool preferMaxQualityCover,
        CancellationToken token)
    {
        // A cover the peer shipped beside the audio is tried before the resolved catalogue URLs. It is the art
        // that belongs to the exact release this file came from, and for a release no streaming service
        // carries it is frequently the only art there is. It is already a local file, so it goes through the
        // same processing - resize, format, quality, sidecars - as every other cover rather than a second
        // path. Absent for every other engine, and absent whenever the reader did not opt in.
        var peerArtwork = ResolvePeerArtworkPath(execution);
        if (peerArtwork is not null)
        {
            var peerResult = await PrepareDownloadedArtworkAsync(
                execution, peerArtwork, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token)
                .ConfigureAwait(false);

            return new PrefetchArtworkResult(
                true,
                GeneratedSidecarPaths: execution.Request.Settings.SaveArtwork
                    ? peerResult.SidecarPaths
                    : Array.Empty<string>(),
                PrimaryArtworkPath: peerResult.EmbeddedPath);
        }

        if (coverUrls.Count == 0)
        {
            return new PrefetchArtworkResult(false, "Album artwork URL could not be resolved.");
        }

        foreach (var coverUrl in coverUrls)
        {
            var isAppleCover = coverUrl.Contains(MzStaticHost, StringComparison.OrdinalIgnoreCase);
            var savedArtwork = await SavePrimaryArtworkAsync(
                execution,
                runtime,
                coverUrl,
                isAppleCover,
                appleArtworkSize,
                preferMaxQualityCover,
                token);
            if (savedArtwork.Paths.Count > 0)
            {
                var prepared = await PrepareDownloadedArtworkAsync(
                    execution, savedArtwork.Paths[0], savedArtwork.ProtectedPaths, token);
                return new PrefetchArtworkResult(
                    true,
                    GeneratedSidecarPaths: execution.Request.Settings.SaveArtwork
                        ? prepared.SidecarPaths
                        : Array.Empty<string>(),
                    PrimaryArtworkPath: prepared.EmbeddedPath);
            }
        }

        return new PrefetchArtworkResult(false, "Album artwork download failed.");
    }

    private static async Task<IReadOnlyList<string>> LogMissingAnimatedArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        AppleArtworkIdentity? appleIdentity,
        CancellationToken token)
    {
        var animatedPaths = await SaveAnimatedArtworkAsync(execution, runtime, appleIdentity, token);
        if (animatedPaths.Count == 0 && execution.Request.Logger.IsEnabled(LogLevel.Debug))
        {
            execution.Request.Logger.LogDebug(
                "{Engine} animated artwork not available for {QueueUuid}",
                execution.Request.Engine,
                execution.Paths.QueueUuid);
        }

        return animatedPaths;
    }

    private static async Task<PrefetchArtworkResult> TrySaveArtistArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        bool preferMaxQualityCover,
        CancellationToken token)
    {
        var savedPaths = await SaveArtistArtworkAsync(execution, runtime, preferMaxQualityCover, token);
        return savedPaths.Count > 0
            ? new PrefetchArtworkResult(true, GeneratedSidecarPaths: savedPaths)
            : new PrefetchArtworkResult(false, "Artist artwork download failed.");
    }

    private sealed record PrimaryArtworkSaveContext(
        PrefetchExecutionContext Execution,
        PrefetchRuntimeServices Runtime,
        string CoverUrl,
        string OutputDirectory,
        string CoverName,
        List<string> SavedPaths,
        HashSet<string> ProtectedPaths);

    private sealed record DownloadedArtworkPaths(
        IReadOnlyList<string> Paths,
        IReadOnlySet<string> ProtectedPaths);

    private static async Task<DownloadedArtworkPaths> SavePrimaryArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        string coverUrl,
        bool isAppleCover,
        int appleArtworkSize,
        bool preferMaxQualityCover,
        CancellationToken token)
    {
        var settings = execution.Request.Settings;
        var outputDirectory = settings.SaveArtwork
            ? execution.Paths.CoverPath
            : BuildTemporaryEmbeddedArtworkDirectory(execution.Paths.QueueUuid);
        Directory.CreateDirectory(outputDirectory);
        var savedPaths = new List<string>();
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coverName = runtime.PathProcessor.GenerateAlbumName(
            settings.CoverImageTemplate,
            execution.Request.Context.Track.Album,
            settings,
            execution.Request.Context.Track.Playlist);
        var saveContext = new PrimaryArtworkSaveContext(
            execution, runtime, coverUrl, outputDirectory, coverName, savedPaths, protectedPaths);
        var options = new ArtworkPrefetchOptions(null, appleArtworkSize, preferMaxQualityCover);
        if (isAppleCover)
        {
            await SaveApplePrimaryArtworkAsync(saveContext, options, token);
        }
        else
        {
            await SaveStandardPrimaryArtworkAsync(saveContext, options, token);
        }

        ApplyTemporaryEmbeddedArtworkPath(execution, savedPaths);
        return new DownloadedArtworkPaths(savedPaths, protectedPaths);
    }

    private static async Task SaveApplePrimaryArtworkAsync(
        PrimaryArtworkSaveContext context,
        ArtworkPrefetchOptions options,
        CancellationToken token)
    {
        var settings = context.Execution.Request.Settings;
        foreach (var format in AppleQueueHelpers.GetArtworkOutputFormats(settings))
        {
            var targetPath = ResolveArtworkTargetPath(
                context.OutputDirectory, context.CoverName, format, settings.OverwriteFile, context.ProtectedPaths);
            var downloaded = await AppleQueueHelpers.DownloadAppleArtworkAsync(
                context.Runtime.ImageDownloader,
                new AppleQueueHelpers.AppleArtworkDownloadRequest
                {
                    RawUrl = context.CoverUrl,
                    OutputPath = targetPath,
                    Settings = settings,
                    Size = options.AppleArtworkSize,
                    Overwrite = settings.OverwriteFile,
                    PreferMaxQuality = options.PreferMaxQualityCover,
                    Logger = context.Execution.Request.Logger
                },
                token);
            AddDownloadedArtworkPath(context.SavedPaths, downloaded);
        }
    }

    private static async Task SaveStandardPrimaryArtworkAsync(
        PrimaryArtworkSaveContext context,
        ArtworkPrefetchOptions options,
        CancellationToken token)
    {
        var settings = context.Execution.Request.Settings;
        foreach (var format in ArtworkFormatPolicy.Parse(settings.LocalArtworkFormat))
        {
            var targetPath = ResolveArtworkTargetPath(
                context.OutputDirectory, context.CoverName, format, settings.OverwriteFile, context.ProtectedPaths);
            var downloaded = await context.Runtime.ImageDownloader.DownloadImageAsync(
                context.CoverUrl,
                targetPath,
                settings.OverwriteFile,
                options.PreferMaxQualityCover,
                token);
            AddDownloadedArtworkPath(context.SavedPaths, downloaded);
        }
    }

    private static string ResolveArtworkTargetPath(
        string outputDirectory,
        string coverName,
        string format,
        string? overwrite,
        HashSet<string> protectedPaths)
    {
        var targetPath = Path.Join(outputDirectory, $"{coverName}.{format}");
        if (File.Exists(targetPath) && overwrite is not ("y" or "t"))
        {
            protectedPaths.Add(targetPath);
        }
        return targetPath;
    }

    private static void AddDownloadedArtworkPath(List<string> savedPaths, string? downloaded)
    {
        if (!string.IsNullOrWhiteSpace(downloaded) && File.Exists(downloaded))
        {
            savedPaths.Add(downloaded);
        }
    }

    private sealed record PreparedArtworkPaths(string EmbeddedPath, IReadOnlyList<string> SidecarPaths);

    private static async Task<PreparedArtworkPaths> PrepareDownloadedArtworkAsync(
        PrefetchExecutionContext execution,
        string sourcePath,
        IReadOnlySet<string> protectedPaths,
        CancellationToken cancellationToken)
    {
        var settings = execution.Request.Settings;
        var result = await ArtworkAssetProcessor.PrepareAsync(
            new ArtworkAssetRequest(
                await File.ReadAllBytesAsync(sourcePath, cancellationToken),
                settings.LocalArtworkFormat,
                settings.LocalArtworkSize,
                settings.EmbeddedArtworkSize,
                settings.EmbedMaxQualityCover,
                settings.JpegImageQuality,
                Path.GetExtension(execution.Request.ExpectedOutputPath)),
            cancellationToken);

        var sidecars = new List<string>();
        if (settings.SaveArtwork)
        {
            var directory = Path.GetDirectoryName(sourcePath)!;
            var stem = Path.GetFileNameWithoutExtension(sourcePath);
            foreach (var variant in result.Sidecars.Values)
            {
                var path = Path.Join(directory, $"{stem}.{variant.Extension}");
                if (protectedPaths.Contains(path))
                {
                    sidecars.Add(path);
                    continue;
                }
                await File.WriteAllBytesAsync(path, variant.Bytes, cancellationToken);
                sidecars.Add(path);
            }
        }

        var embeddedDirectory = BuildTemporaryEmbeddedArtworkDirectory(execution.Paths.QueueUuid);
        Directory.CreateDirectory(embeddedDirectory);
        var embeddedPath = Path.Join(embeddedDirectory, $"embedded.{result.Embedded.Extension}");
        await File.WriteAllBytesAsync(embeddedPath, result.Embedded.Bytes, cancellationToken);
        return new PreparedArtworkPaths(embeddedPath, sidecars);
    }

    private static void ApplyTemporaryEmbeddedArtworkPath(
        PrefetchExecutionContext execution,
        List<string> savedPaths)
    {
        if (execution.Request.Settings.SaveArtwork
            || execution.Request.Settings.Tags?.Cover != true
            || execution.Request.Context.Track.Album == null
            || savedPaths.Count == 0)
        {
            return;
        }

        execution.Request.Context.Track.Album.EmbeddedCoverPath = savedPaths[0];
    }

    private static string BuildTemporaryEmbeddedArtworkDirectory(string queueUuid)
    {
        var safeQueueUuid = new string((queueUuid ?? string.Empty)
            .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .Take(96)
            .ToArray());
        if (string.IsNullOrWhiteSpace(safeQueueUuid))
        {
            safeQueueUuid = Guid.NewGuid().ToString("N");
        }

        return Path.Join(Path.GetTempPath(), "deezspotag", "embedded-artwork", safeQueueUuid);
    }

    private static void CleanupTemporaryEmbeddedArtwork(string? embeddedCoverPath)
    {
        if (string.IsNullOrWhiteSpace(embeddedCoverPath))
        {
            return;
        }

        try
        {
            var temporaryRoot = Path.GetFullPath(Path.Join(Path.GetTempPath(), "deezspotag", "embedded-artwork"));
            var candidate = Path.GetFullPath(embeddedCoverPath);
            var rootPrefix = temporaryRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var queueDirectory = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(queueDirectory) && Directory.Exists(queueDirectory))
            {
                Directory.Delete(queueDirectory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Temporary embedded artwork cleanup must not fail an otherwise successful download.
        }
    }

    private static async Task<IReadOnlyList<string>> SaveAnimatedArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        AppleArtworkIdentity? appleIdentity,
        CancellationToken token)
    {
        var resolvedAppleId = appleIdentity?.AppleId;
        var settings = execution.Request.Settings;
        var storefront = settings.AppleMusic?.Storefront;
        var request = new AppleQueueHelpers.AnimatedArtworkSaveRequest
        {
            AppleId = resolvedAppleId,
            Artist = appleIdentity?.ArtistName ?? execution.Request.Payload.Artist,
            Album = appleIdentity?.AlbumName ?? execution.Request.Payload.Album,
            SquareFileName = settings.AnimatedArtworkSquareFileName,
            TallFileName = settings.AnimatedArtworkTallFileName,
            Storefront = string.IsNullOrWhiteSpace(storefront) ? "us" : storefront,
            MaxResolution = settings.Video.AppleMusicVideoMaxResolution,
            OutputDir = execution.Paths.CoverPath,
            Logger = execution.Request.Logger,
            CollectionType = string.IsNullOrWhiteSpace(appleIdentity?.AlbumId) ? null : AlbumType,
            CollectionId = appleIdentity?.AlbumId,
            OutputFormats = AppleQueueHelpers.ResolveAnimatedArtworkFormats(settings),
            MaxSizeMb = AppleQueueHelpers.ResolveAnimatedArtworkMaxSizeMb(settings),
            SaveSquareVariant = settings.SaveAnimatedArtwork && settings.SaveSquareAnimatedArtwork,
            SaveTallVariant = settings.SaveAnimatedArtwork && settings.SaveTallAnimatedArtwork
        };

        var existingAnimatedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            request,
            execution.Request.Logger,
            token);
        var stems = AppleQueueHelpers.ResolveAnimatedArtworkStems(request);
        var canonicalExisting = existingAnimatedPaths
            .Where(path => AnimatedArtworkNaming.IsCurrentStem(
                Path.GetFileNameWithoutExtension(path),
                stems.Square,
                stems.Tall))
            .ToList();
        if (canonicalExisting.Count > 0 && AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(request))
        {
            execution.Request.ActivityLog.Info($"Animated artwork reused: {execution.Paths.CoverPath}");
            return canonicalExisting;
        }

        if (string.IsNullOrWhiteSpace(resolvedAppleId))
        {
            execution.Request.ActivityLog.Warn(
                $"Animated artwork skipped: Apple identity could not be resolved for {execution.Request.Payload.Artist} - {execution.Request.Payload.Title}.");
            return Array.Empty<string>();
        }

        var animatedResult = await AppleQueueHelpers.SaveAnimatedArtworkAsync(
            runtime.AppleCatalog!,
            runtime.HttpClientFactory!,
            request,
            token);
        if (animatedResult.Paths.Count > 0)
        {
            execution.Request.ActivityLog.Info($"Animated artwork saved: {execution.Paths.CoverPath}");
        }
        else
        {
            execution.Request.ActivityLog.Warn(
                $"Animated artwork {animatedResult.Status} for resolved Apple track {resolvedAppleId}: {animatedResult.Message}");
        }

        return animatedResult.Paths;
    }

    private static async Task<IReadOnlyList<string>> SaveArtistArtworkAsync(
        PrefetchExecutionContext execution,
        PrefetchRuntimeServices runtime,
        bool preferMaxQualityCover,
        CancellationToken token)
    {
        var settings = execution.Request.Settings;
        if (!settings.SaveArtworkArtist)
        {
            return Array.Empty<string>();
        }

        var artistArtwork = await DownloadEngineArtworkHelper.ResolveArtistArtworkAsync(
            new DownloadEngineArtworkHelper.ArtistImageResolveRequest(
                runtime.AppleCatalog,
                runtime.HttpClientFactory,
                settings,
                runtime.DeezerApiClient,
                runtime.SpotifyArtworkResolver,
                runtime.LastFmArtistImageResolver,
                execution.Request.Payload.AppleId,
                execution.Request.Payload.DeezerId,
                execution.Request.Payload.SpotifyId,
                execution.Request.Payload.Artist,
                NullLogger.Instance)
            {
                AppleArtistId = execution.Request.Payload.AppleArtistId,
                DeezerArtistId = execution.Request.Payload.DeezerArtistId,
                SpotifyArtistId = execution.Request.Payload.SpotifyArtistId
            },
            token);
        if (artistArtwork == null)
        {
            return Array.Empty<string>();
        }

        execution.Request.Payload.ArtistArtworkProvider = artistArtwork.Provider;
        execution.Request.Payload.ArtistArtworkSourceUrl = artistArtwork.Url;
        execution.Request.Payload.ArtistArtworkResolutionMethod = artistArtwork.ResolutionMethod;

        var saveResult = await DownloadEngineArtworkHelper.SaveArtistArtworkAsync(
            new DownloadEngineArtworkHelper.SaveArtistArtworkRequest(
                runtime.ImageDownloader,
                runtime.PathProcessor,
                execution.Paths.ArtistPath,
                artistArtwork.Url,
                settings,
                execution.Request.Context.Track,
                AppleQueueHelpers.ArtistArtworkSize,
                preferMaxQualityCover,
                execution.Request.Logger),
            token);
        execution.Request.Payload.ArtistArtworkWidth = saveResult.Width;
        execution.Request.Payload.ArtistArtworkHeight = saveResult.Height;
        execution.Request.Payload.ArtistArtworkExistingRetained = saveResult.ExistingArtworkRetained;
        return saveResult.Paths;
    }

    private static async Task RunLyricsPrefetchAsync(
        PrefetchExecutionContext execution,
        PrefetchRunState runState,
        CancellationToken token)
    {
        Directory.CreateDirectory(execution.Paths.FileDir);
        var paths = (
            FilePath: execution.Paths.FileDir,
            Filename: execution.Paths.ExpectedBaseName,
            ExtrasPath: execution.Paths.ExtrasPath,
            CoverPath: execution.Paths.CoverPath,
            ArtistPath: execution.Paths.ArtistPath
        );
        var lyricsTrack = CreateLyricsLookupTrack(execution.Request.Context.Track, execution.Request.Payload);
        var resolution = await execution.Request.LyricsService.ResolveLyricsWithDetailsAsync(
            lyricsTrack,
            execution.Request.Settings,
            new LyricsProviderOptions { PeerLyricsPath = ResolvePeerLyricsPath(execution) },
            async (progress, progressToken) =>
            {
                runState.LyricsArtifacts.ApplyProgress(progress);
                execution.Request.Payload.LyricsArtifacts = runState.LyricsArtifacts;
                await execution.Request.QueueRepository.UpdateLyricsArtifactsAsync(
                    execution.Paths.QueueUuid,
                    runState.LyricsArtifacts,
                    progressToken);
                QueueLyricsArtifactHelper.Send(
                    execution.Request.Listener,
                    execution.Paths.QueueUuid,
                    runState.LyricsArtifacts);
            },
            token);
        runState.LyricsArtifacts.ApplyResolution(resolution);
        execution.Request.Payload.LyricsArtifacts = runState.LyricsArtifacts;
        await execution.Request.QueueRepository.UpdateLyricsArtifactsAsync(
            execution.Paths.QueueUuid,
            runState.LyricsArtifacts,
            token);
        QueueLyricsArtifactHelper.Send(
            execution.Request.Listener,
            execution.Paths.QueueUuid,
            runState.LyricsArtifacts);
        var lyrics = resolution.Lyrics;
        if (ShouldPersistLyricsResolution(resolution))
        {
            var savedLyrics = await execution.Request.LyricsService.SaveLyricsAsync(
                lyrics!,
                lyricsTrack,
                paths,
                execution.Request.Settings,
                token);
            runState.LyricsArtifacts.ApplyDownloadedFiles(savedLyrics.FilesByFormat);
            execution.Request.Payload.LyricsArtifacts = runState.LyricsArtifacts;
            await execution.Request.QueueRepository.UpdateLyricsArtifactsAsync(
                execution.Paths.QueueUuid,
                runState.LyricsArtifacts,
                token);
            QueueLyricsArtifactHelper.Send(
                execution.Request.Listener,
                execution.Paths.QueueUuid,
                runState.LyricsArtifacts);
        }
    }

    private static bool ShouldPersistLyricsResolution(LyricsResolutionResult resolution)
        => resolution.Lyrics?.IsLoaded() == true;

    public static PrefetchPathContext BuildPrefetchPathContext(
        string queueUuid,
        EngineTrackContext context,
        string expectedOutputPath)
    {
        var normalizedQueueUuid = string.IsNullOrWhiteSpace(queueUuid) ? "unknown" : queueUuid;
        var fileDir = DownloadPathResolver.ResolveIoPath(context.PathResult.FilePath);
        var coverPath = DownloadPathResolver.ResolveIoPath(context.PathResult.CoverPath ?? context.PathResult.FilePath);
        var artistPath = DownloadPathResolver.ResolveIoPath(context.PathResult.ArtistPath ?? context.PathResult.CoverPath ?? context.PathResult.FilePath);
        var extrasPath = DownloadPathResolver.ResolveIoPath(context.PathResult.ExtrasPath);
        var expectedOutputName = Path.GetFileName(expectedOutputPath);
        var expectedBaseName = ResolveFilenameStem(expectedOutputName);
        if (string.IsNullOrWhiteSpace(expectedBaseName))
        {
            expectedBaseName = context.PathResult.Filename;
        }

        return new PrefetchPathContext(
            normalizedQueueUuid,
            fileDir,
            coverPath,
            artistPath,
            extrasPath,
            expectedBaseName);
    }

    public static void UpdateAudioPayloadFiles(EngineQueueItemBase payload, PathGenerationResult pathResult, string outputPath)
    {
        var generatedArtworkFiles = payload.Files
            .Where(IsGeneratedArtworkFile)
            .Select(file => new Dictionary<string, object>(file, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var files = QueuePayloadFileHelper.BuildAudioFiles(pathResult, outputPath);
        QueuePayloadFileHelper.AddLyricsArtifactFiles(files, payload.LyricsArtifacts, pathResult);
        AddGeneratedArtworkFiles(files, generatedArtworkFiles);
        payload.Files = files;
    }

    private static bool IsGeneratedArtworkFile(IReadOnlyDictionary<string, object> file)
    {
        return file.TryGetValue("type", out var typeValue)
            && string.Equals(typeValue?.ToString(), "artwork", StringComparison.OrdinalIgnoreCase)
            && file.TryGetValue("path", out var pathValue)
            && !string.IsNullOrWhiteSpace(pathValue?.ToString())
            && File.Exists(DownloadPathResolver.ResolveIoPath(pathValue.ToString()!));
    }

    private static void AddGeneratedArtworkFiles(
        List<Dictionary<string, object>> files,
        IReadOnlyList<Dictionary<string, object>> generatedArtworkFiles)
    {
        var existing = files
            .Select(file => file.TryGetValue("path", out var value) ? value?.ToString() : null)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(path => DownloadPathResolver.NormalizeDisplayPath(path!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var artworkFile in generatedArtworkFiles)
        {
            var path = artworkFile["path"].ToString();
            if (string.IsNullOrWhiteSpace(path)
                || !existing.Add(DownloadPathResolver.NormalizeDisplayPath(path)))
            {
                continue;
            }

            files.Add(artworkFile);
        }
    }

    public static bool ShouldSaveLyrics(DeezSpoTagSettings settings) => LyricsSettingsPolicy.CanFetchLyrics(settings);

    private static async Task<RequiredArtworkResult> AwaitRequiredArtworkBeforeTaggingAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || !PrefetchGates.TryGetValue(queueUuid, out var gateState))
        {
            return new RequiredArtworkResult(null, null);
        }

        if (!gateState.RequiresEmbeddedArtwork)
        {
            return new RequiredArtworkResult(null, null);
        }

        // Keep the shared gate until all sidecars finish; readiness is not whole-item completion.
        var result = await gateState.ArtworkCompletion.Task.WaitAsync(cancellationToken);

        if (result.ArtworkReady)
        {
            return new RequiredArtworkResult(null, result.PrimaryArtworkPath);
        }

        // An unsuccessful gate must not be reused forever on finalization retries. Let
        // any lyrics writes settle before releasing it so the next pass cannot race them.
        try { await gateState.Completion.Task.WaitAsync(cancellationToken); }
        finally { if (gateState.Completion.Task.IsCompleted) TryRemovePrefetchState(queueUuid, gateState); }
        return new RequiredArtworkResult(
            string.IsNullOrWhiteSpace(result.ArtworkFailureReason)
                ? "Artwork prefetch did not complete successfully."
                : result.ArtworkFailureReason,
            null);
    }

    public static async Task AwaitRemainingPrefetchAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || !PrefetchGates.TryGetValue(queueUuid, out var gateState))
        {
            return;
        }

        try
        {
            await gateState.Completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            if (gateState.Completion.Task.IsCompleted) TryRemovePrefetchState(queueUuid, gateState);
        }
    }

    public static bool RequiresEmbeddedAlbumArtwork(EngineQueueItemBase payload, DeezSpoTagSettings settings)
        => ShouldAllowPlaylistCover(payload, settings)
           && settings.Tags?.Cover == true;

    private static byte[]? ReadEmbeddedArtwork(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)
            || !File.Exists(outputPath))
        {
            return null;
        }

        try
        {
            var extension = Path.GetExtension(outputPath);
            if (extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".m4b", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                var track = new ATL.Track(outputPath);
                return track.EmbeddedPictures?.FirstOrDefault(
                    static picture => picture?.PictureData?.Length > 0)?.PictureData;
            }

            using var file = TagLib.File.Create(outputPath);
            return file.Tag.Pictures?.FirstOrDefault(
                static picture => picture?.Data != null && picture.Data.Count > 0)?.Data?.Data;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    public static void ClearPrefetchState(string queueUuid)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        if (PrefetchGates.TryRemove(queueUuid, out var gateState))
        {
            gateState.Cancellation.Cancel();
            gateState.Cancellation.Dispose();
        }
    }

    public static async Task CancelPrefetchAndWaitAsync(
        string queueUuid,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || !PrefetchGates.TryGetValue(queueUuid, out var gateState))
        {
            return;
        }

        await gateState.Cancellation.CancelAsync();
        try
        {
            await gateState.Completion.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Terminal queue cleanup still runs after this. The prefetch worker is canceled
            // above, and cleanup removes any sidecars already written before cancellation.
        }
        finally
        {
            TryRemovePrefetchState(queueUuid, gateState);
        }
    }

    public static async Task UpdateWatchlistTrackStatusAsync(
        EngineQueueItemBase payload,
        string status,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken,
        string? queueUuid = null)
    {
        if (string.IsNullOrWhiteSpace(payload.WatchlistSource)
            || string.IsNullOrWhiteSpace(payload.WatchlistPlaylistId)
            || string.IsNullOrWhiteSpace(payload.WatchlistTrackId))
        {
            return;
        }

        using var scope = serviceProvider.CreateScope();
        var libraryRepository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        if (!libraryRepository.IsConfigured)
        {
            return;
        }

        if (string.Equals(status, UnavailableStatus, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(payload.WatchlistUnavailableSettingsFingerprint))
        {
            await libraryRepository.MarkPlaylistWatchTrackUnavailableAsync(
                payload.WatchlistSource,
                payload.WatchlistPlaylistId,
                payload.WatchlistTrackId,
                payload.Isrc,
                string.IsNullOrWhiteSpace(payload.ErrorMessage)
                    ? "Track unavailable from enabled sources."
                    : payload.ErrorMessage,
                payload.WatchlistUnavailableSettingsFingerprint,
                DateTimeOffset.UtcNow.AddDays(WatchlistUnavailableRecheckDays),
                cancellationToken);
        }
        else
        {
            var watchlistStatus = string.Equals(status, CompletedStatus, StringComparison.OrdinalIgnoreCase)
                ? DownloadedStatus
                : status;

            await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                payload.WatchlistSource,
                payload.WatchlistPlaylistId,
                payload.WatchlistTrackId,
                watchlistStatus,
                cancellationToken);
        }

        var resolvedQueueUuid = ResolveQueueUuid(queueUuid, payload);
        if (string.Equals(status, CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            await libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                resolvedQueueUuid,
                payload.WatchlistSource,
                payload.WatchlistPlaylistId,
                payload.WatchlistTrackId,
                CompletedStatus,
                cancellationToken);
            await MarkSharedWatchDownloadClaimsDownloadedAsync(
                libraryRepository,
                resolvedQueueUuid,
                payload,
                cancellationToken);
            // The missing row is deliberately not resolved here: queue completion is
            // not library presence. It clears when the file is verified in the library
            // (ingestion/finalization identity link), so a track that never actually
            // lands stays missing and admissible.
            return;
        }

        if (IsFailedOrCanceledWatchStatus(status)
            || string.Equals(status, UnavailableStatus, StringComparison.OrdinalIgnoreCase))
        {
            await UpdateSharedWatchDownloadClaimsStatusAsync(
                libraryRepository,
                resolvedQueueUuid,
                payload,
                status,
                cancellationToken);
            await libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                resolvedQueueUuid,
                payload.WatchlistSource,
                payload.WatchlistPlaylistId,
                payload.WatchlistTrackId,
                status,
                cancellationToken);
        }
    }

    private static async Task MarkSharedWatchDownloadClaimsDownloadedAsync(
        LibraryRepository libraryRepository,
        string queueUuid,
        EngineQueueItemBase payload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        var claims = await libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
            queueUuid,
            status: "pending",
            cancellationToken);
        foreach (var claim in claims)
        {
            if (IsOriginalWatchClaim(payload, claim))
            {
                continue;
            }

            await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                DownloadedStatus,
                cancellationToken);
            await libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                queueUuid,
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                CompletedStatus,
                cancellationToken);
        }
    }

    private static async Task UpdateSharedWatchDownloadClaimsStatusAsync(
        LibraryRepository libraryRepository,
        string queueUuid,
        EngineQueueItemBase payload,
        string status,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        var claims = await libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
            queueUuid,
            status: "pending",
            cancellationToken);
        foreach (var claim in claims)
        {
            if (IsOriginalWatchClaim(payload, claim))
            {
                continue;
            }

            if (string.Equals(status, UnavailableStatus, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(payload.WatchlistUnavailableSettingsFingerprint))
            {
                await libraryRepository.MarkPlaylistWatchTrackUnavailableAsync(
                    claim.Source,
                    claim.SourceId,
                    claim.TrackSourceId,
                    payload.Isrc,
                    string.IsNullOrWhiteSpace(payload.ErrorMessage)
                        ? "Track unavailable from enabled sources."
                        : payload.ErrorMessage,
                    payload.WatchlistUnavailableSettingsFingerprint,
                    DateTimeOffset.UtcNow.AddDays(WatchlistUnavailableRecheckDays),
                    cancellationToken);
            }
            else
            {
                await libraryRepository.UpdatePlaylistWatchTrackStatusAsync(
                    claim.Source,
                    claim.SourceId,
                    claim.TrackSourceId,
                    status,
                    cancellationToken);
            }
        }
    }

    private static bool IsFailedOrCanceledWatchStatus(string status)
    {
        return string.Equals(status, FailedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, CancelledStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, CanceledStatus, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOriginalWatchClaim(EngineQueueItemBase payload, PlaylistWatchDownloadClaimDto claim)
    {
        return string.Equals(payload.WatchlistSource, claim.Source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(payload.WatchlistPlaylistId, claim.SourceId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(payload.WatchlistTrackId, claim.TrackSourceId, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveQueueUuid(string? queueUuid, EngineQueueItemBase payload)
    {
        return !string.IsNullOrWhiteSpace(queueUuid)
            ? queueUuid.Trim()
            : payload.Id ?? string.Empty;
    }

    private static bool CanProcessAtmosPayload(string? engineName)
    {
        return string.Equals(engineName, AppleSource, StringComparison.OrdinalIgnoreCase)
            || string.Equals(engineName, TidalSource, StringComparison.OrdinalIgnoreCase)
            || string.Equals(engineName, AmazonSource, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<TPayload?> InitializeQueueItemAsync<TPayload>(
        DownloadQueueItem queueItem,
        string? payloadJson,
        Func<string, TPayload?> deserialize,
        InitializeQueueItemContext<TPayload> context,
        CancellationToken cancellationToken)
        where TPayload : EngineQueueItemBase
    {
        var payload = deserialize(payloadJson ?? string.Empty);
        if (payload == null)
        {
            await context.QueueRepository.UpdateStatusAsync(queueItem.QueueUuid, FailedStatus, "Invalid payload", cancellationToken: cancellationToken);
            await context.RetryScheduler.ScheduleRetryAsync(queueItem.QueueUuid, context.EngineName, "invalid payload", cancellationToken);
            return null;
        }

        if (DownloadLifecycleCheckpoint.TryAdoptExistingAudio(payload))
        {
            await QueueHelperUtils.UpdatePayloadAsync(
                context.QueueRepository,
                queueItem.QueueUuid,
                payload,
                cancellationToken);
        }

        if (DownloadEngineSettingsHelper.IsAtmosOnlyPayload(payload.ContentType, payload.Quality)
            && !CanProcessAtmosPayload(context.EngineName))
        {
            const string message = "Atmos payload must be processed by Apple Music, Tidal, or Amazon Music.";
            context.ActivityLog.Warn($"Atmos guard blocked non-Apple processing: {queueItem.QueueUuid} engine={context.EngineName}");
            var advanced = await context.TryAdvanceAsync(
                queueItem.QueueUuid,
                queueItem.Engine,
                payload,
                cancellationToken);
            if (advanced)
            {
                context.ActivityLog.Info($"Fallback advanced: {queueItem.QueueUuid} -> {payload.Engine} (auto_index={payload.AutoIndex})");
                context.Listener.SendAddedToQueue(context.QueuePayloadFactory(payload));
                return null;
            }

            await context.QueueRepository.UpdateStatusAsync(queueItem.QueueUuid, FailedStatus, message, cancellationToken: cancellationToken);
            await context.RetryScheduler.ScheduleRetryAsync(queueItem.QueueUuid, context.EngineName, message, cancellationToken);
            return null;
        }

        await DownloadEngineSettingsHelper.ResolveAndApplyProfileAsync(
            context.TagSettingsResolver,
            context.Settings,
            payload.DestinationFolderId,
            context.Logger,
            cancellationToken,
            new DownloadEngineSettingsHelper.ProfileResolutionOptions(CurrentEngine: context.EngineName));
        await context.FolderConversionSettingsOverlay.ApplyAsync(context.Settings, payload.DestinationFolderId, cancellationToken);
        DownloadEngineSettingsHelper.ApplyQualityBucketToSettings(context.Settings, payload.QualityBucket);
        await QueueHelperUtils.SendRunningStartedAsync(
            context.QueueRepository,
            context.Listener,
            queueItem.QueueUuid,
            payload.Downloaded,
            payload.Failed,
            queueItem.ProgressGeneration,
            cancellationToken);
        return payload;
    }

    public enum CancellationDecision
    {
        UserPaused,
        UserCanceled,
        Other,
        Terminal
    }

    public static async Task<CancellationDecision> GetCancellationDecisionAsync(
        string queueUuid,
        CancellationHandlingContext context,
        CancellationToken cancellationToken)
    {
        // Bookkeeping must complete even when the caller's processing token is already
        // cancelled, so the status read is not aborted by it.
        var current = await context.QueueRepository.GetByUuidAsync(queueUuid, CancellationToken.None);
        var status = current?.Status ?? CancelledStatus;
        if (status is CompletedStatusName or FailedStatus or UnavailableStatus)
        {
            return CancellationDecision.Terminal;
        }

        if (context.CancellationRegistry.WasUserPaused(queueUuid))
        {
            return CancellationDecision.UserPaused;
        }

        if (context.CancellationRegistry.WasUserCanceled(queueUuid))
        {
            return CancellationDecision.UserCanceled;
        }

        return CancellationDecision.Other;
    }

    public static async Task HandleCancellationAsync<TPayload>(
        string queueUuid,
        TPayload? payload,
        CancellationHandlingContext context,
        CancellationToken cancellationToken = default)
        where TPayload : EngineQueueItemBase
    {
        await CancelPrefetchAndWaitAsync(queueUuid, PrefetchCancelDrainTimeout, cancellationToken);
        var decision = await GetCancellationDecisionAsync(queueUuid, context, cancellationToken);
        if (decision is CancellationDecision.UserPaused)
        {
            // The write is conditional: completion landing between the decision and the write
            // must not be overwritten by a late pause or cancel.
            if (await context.QueueRepository.UpdateStatusUnlessTerminalAsync(queueUuid, PausedStatus, cancellationToken: CancellationToken.None))
            {
                context.Listener.Send(UpdateQueueEvent, new { uuid = queueUuid, status = PausedStatus });
            }

            return;
        }

        if (decision is CancellationDecision.UserCanceled)
        {
            if (await context.QueueRepository.UpdateStatusUnlessTerminalAsync(queueUuid, CanceledStatus, cancellationToken: CancellationToken.None))
            {
                context.Listener.Send(UpdateQueueEvent, new { uuid = queueUuid, status = CanceledStatus });
            }

            return;
        }

        if (decision is not CancellationDecision.Other)
        {
            return;
        }

        if (await context.QueueRepository.UpdateStatusUnlessTerminalAsync(queueUuid, CancelledStatus, "Cancelled", CancellationToken.None))
        {
            if (payload != null)
            {
                await UpdateWatchlistTrackStatusAsync(payload, CancelledStatus, context.ServiceProvider, CancellationToken.None);
            }

            // Retry bookkeeping must complete even when the processing token is already
            // cancelled, so the retry write is not aborted by it.
            await context.RetryScheduler.ScheduleRetryAsync(queueUuid, context.EngineName, CancelledStatus, CancellationToken.None);
        }
    }

    public static async Task HandleFailureAsync<TPayload>(
        Exception exception,
        string queueUuid,
        TPayload? payload,
        FailureHandlingContext<TPayload> context,
        CancellationToken stoppingToken)
        where TPayload : EngineQueueItemBase
    {
        context.Logger.LogError(exception, "{Engine} download failed for {QueueUuid}", context.EngineName, queueUuid);
        if (payload != null && exception is DownloadFinalizationException finalizationFailure)
        {
            await DownloadLifecycleCheckpoint.PersistFinalizationFailureAsync(
                new DownloadLifecycleCheckpoint.DownloadFinalizationFailureContext(
                    context.QueueRepository,
                    context.RetryScheduler,
                    context.Listener,
                    queueUuid,
                    context.EngineName,
                    payload,
                    finalizationFailure),
                CancellationToken.None);
            return;
        }

        if (await TryRecordAndAdvanceFallbackAsync(exception, queueUuid, payload, context, stoppingToken))
        {
            return;
        }

        await PersistTerminalFailureAsync(exception, queueUuid, payload, context);
    }

    private static async Task<bool> TryRecordAndAdvanceFallbackAsync<TPayload>(
        Exception exception,
        string queueUuid,
        TPayload? payload,
        FailureHandlingContext<TPayload> context,
        CancellationToken stoppingToken)
        where TPayload : EngineQueueItemBase
    {
        if (payload == null || stoppingToken.IsCancellationRequested)
        {
            return false;
        }

        var quality = string.IsNullOrWhiteSpace(payload.Quality) ? "unknown" : payload.Quality;
        if (exception is not DeliveredAudioQualityBelowPlanStepException)
        {
            var stepEngine = ResolveCurrentStepEngine(payload);
            FallbackAttemptRecorder.RecordCurrent(new(
                payload,
                FailedStatus,
                FallbackFailureClassifier.Classify(exception),
                FallbackFailureClassifier.BuildAcquisitionFailureDetail(exception))
            {
                FailureStage = FallbackFailureClassifier.AcquisitionStage,
                ValidatedIdentity = ResolveValidatedAudioIdentity(payload, stepEngine),
                HttpStatusCode = FallbackFailureClassifier.GetHttpStatusCode(exception),
                ProviderContract = FallbackFailureClassifier.GetProviderContract(exception),
                RetryAfterUtc = FallbackFailureClassifier.GetRetryAfterUtc(exception),
                DeferredBeforeRequest = FallbackFailureClassifier.GetDeferredUntilUtc(exception).HasValue
            });
        }
        context.ActivityLog.Warn($"Download failed (engine={context.EngineName} quality={quality}): {queueUuid} {exception.Message}");
        var advanced = await context.TryAdvanceAsync(
            queueUuid,
            payload.Engine,
            payload,
            stoppingToken);
        if (!advanced)
        {
            return false;
        }

        context.ActivityLog.Info($"Fallback advanced: {queueUuid} -> {payload.Engine} (auto_index={payload.AutoIndex})");
        context.Listener.SendAddedToQueue(context.QueuePayloadFactory(payload));
        return true;
    }

    private static async Task PersistTerminalFailureAsync<TPayload>(
        Exception exception,
        string queueUuid,
        TPayload? payload,
        FailureHandlingContext<TPayload> context)
        where TPayload : EngineQueueItemBase
    {
        await CancelPrefetchAndWaitAsync(queueUuid, PrefetchCancelDrainTimeout, CancellationToken.None);
        var failureMessage = !string.IsNullOrWhiteSpace(payload?.ResolutionError)
            ? payload.ResolutionError
            : FallbackFailureClassifier.BuildAcquisitionFailureDetail(exception);
        var terminalStatus = ResolveTerminalDownloadStatus(payload, queueUuid, failureMessage, context.Logger);
        var finalDestinationDedupeBlock = IsFinalDestinationDedupeBlock(failureMessage);
        if (finalDestinationDedupeBlock
            && payload != null
            && await TryCompleteWatchlistFinalDestinationDedupeAsync(
                queueUuid,
                payload,
                failureMessage,
                context,
                CancellationToken.None))
        {
            context.ActivityLog.Info($"Download satisfied by existing final destination (engine={context.EngineName}): {queueUuid}");
            return;
        }

        if (!finalDestinationDedupeBlock)
        {
            await context.QueueRepository.UpdatePrefetchFilesAndArtworkAsync(
                queueUuid,
                "[]",
                terminalStatus,
                "Audio download failed before prefetched assets could be finalized.",
                CancellationToken.None);
        }
        await context.QueueRepository.UpdateStatusAsync(queueUuid, terminalStatus, failureMessage, cancellationToken: CancellationToken.None);
        if (payload != null)
        {
            payload.ErrorMessage = failureMessage;
            await UpdateWatchlistTrackStatusAsync(payload, terminalStatus, context.ServiceProvider, CancellationToken.None);
        }

        context.ActivityLog.Error($"Download failed (engine={context.EngineName}): {queueUuid} {failureMessage}");
        if (!string.Equals(terminalStatus, UnavailableStatus, StringComparison.OrdinalIgnoreCase)
            && !finalDestinationDedupeBlock)
        {
            // A generation in which every usable step stopped at a local provider cooldown made
            // no provider requests that could fail. Defer it to the latest cooldown instant
            // without consuming the attempt budget; any real provider failure in the generation
            // keeps the normal bounded retry, spaced to the latest advertised retry instant.
            if (payload != null
                && FallbackFailureClassifier.TryGetDeferredRetryUntil(
                    payload.FallbackPlan,
                    payload.FallbackHistory,
                    payload.SourceSettingsSnapshot,
                    payload.RetryGeneration,
                    DateTimeOffset.UtcNow,
                    out var deferredUntilUtc,
                    payload.MultiQualityAtmosSecondary, payload.ContentType, payload.QualityBucket))
            {
                await context.RetryScheduler.DeferRetryAsync(
                    queueUuid, failureMessage, deferredUntilUtc, CancellationToken.None);
            }
            else
            {
                await context.RetryScheduler.ScheduleRetryAsync(queueUuid, context.EngineName, failureMessage,
                    FallbackFailureClassifier.GetPlanMinimumRetryDelay(
                        exception, payload?.FallbackHistory, payload?.RetryGeneration),
                    CancellationToken.None);
            }
        }
    }

    public static bool IsFinalDestinationDedupeBlock(string? message)
        => message?.StartsWith("Skipped before download: final destination already contains", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<bool> TryCompleteWatchlistFinalDestinationDedupeAsync<TPayload>(
        string queueUuid,
        TPayload payload,
        string failureMessage,
        FailureHandlingContext<TPayload> context,
        CancellationToken cancellationToken)
        where TPayload : EngineQueueItemBase
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || string.IsNullOrWhiteSpace(payload.WatchlistSource)
            || string.IsNullOrWhiteSpace(payload.WatchlistPlaylistId)
            || string.IsNullOrWhiteSpace(payload.WatchlistTrackId))
        {
            return false;
        }

        var finalPath = ExtractFinalDestinationDedupePath(failureMessage);
        if (string.IsNullOrWhiteSpace(finalPath) || !File.Exists(finalPath))
        {
            return false;
        }

        using var scope = context.ServiceProvider.CreateScope();
        var libraryRepository = scope.ServiceProvider.GetService<LibraryRepository>();
        if (libraryRepository is null || !libraryRepository.IsConfigured)
        {
            return false;
        }

        await libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
            queueUuid,
            payload.WatchlistSource,
            payload.WatchlistPlaylistId,
            payload.WatchlistTrackId,
            CompletedStatus,
            cancellationToken);
        // Not resolving the missing row here: the deduped file still has to be verified
        // in the library (ingestion/finalization link) before it can leave the missing set.

        await context.QueueRepository.UpdateStatusAsync(
            queueUuid,
            CompletedStatus,
            downloaded: 1,
            progress: 100,
            cancellationToken: cancellationToken);
        await context.RetryScheduler.ClearAsync(queueUuid, cancellationToken);

        await UpdateWatchlistTrackStatusAsync(
            payload,
            CompletedStatus,
            context.ServiceProvider,
            cancellationToken,
            queueUuid);

        // No post-download reconciliation/sync request: target sync is recorded by the
        // verified library link and stored server ids, never by a download finishing.

        var completedItem = await context.QueueRepository.GetByUuidAsync(queueUuid, cancellationToken);
        context.Listener.Send(UpdateQueueEvent, new
        {
            uuid = queueUuid,
            status = "completed",
            progress = 100,
            progressGeneration = completedItem?.ProgressGeneration,
            downloaded = 1,
            failed = 0,
            engine = payload.Engine,
            quality = payload.Quality
        });

        return true;
    }

    private static string? ExtractFinalDestinationDedupePath(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var match = Regex.Match(
            message,
            @"final destination already contains '([^']+)'",
            RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(250));
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    ///     One evidence rule for the persisted terminal status after a download failure: a
    ///     saved plan whose enabled steps all conclusively prove absence becomes
    ///     "unavailable"; every other failure stays "failed" and retry-eligible. Error text
    ///     alone is never proof - without saved plan evidence a substring match is downgraded
    ///     to failed with a warning.
    /// </summary>
    public static string ResolveTerminalDownloadStatus<TPayload>(
        TPayload? payload,
        string queueUuid,
        string failureMessage,
        ILogger logger)
        where TPayload : EngineQueueItemBase
    {
        _ = queueUuid;
        _ = failureMessage;
        _ = logger;
        // Error prose is not evidence. The classifier judges the saved plan steps that
        // actually answered for this generation; anything less than conclusive absence on
        // every enabled step is Failed and retry-eligible.
        return payload is null
            ? FailedStatus
            : FallbackFailureClassifier.ResolveTerminalStatus(
                payload.FallbackPlan,
                payload.FallbackHistory,
                payload.SourceSettingsSnapshot,
                payload.RetryGeneration,
                multiQualityAtmosSecondary: payload.MultiQualityAtmosSecondary,
                contentType: payload.ContentType,
                qualityBucket: payload.QualityBucket);
    }

    /// <summary>
    ///     Records a conclusive engine answer against the saved plan step that actually
    ///     answered - the step for this engine and quality - so the shared reducer can
    ///     decide the item from real per-step evidence. The answer is never attributed to
    ///     another engine's step, and no fabricated step is invented when the plan has none
    ///     for this engine: without a matching step there is nothing to answer for.
    /// </summary>
    public static bool RecordConclusiveStepAnswer<TPayload>(
        TPayload payload,
        string engine,
        string? quality,
        string errorClass,
        string message)
        where TPayload : EngineQueueItemBase
    {
        var stepId = ResolveEnginePlanStepId(payload, engine, quality);
        if (string.IsNullOrWhiteSpace(stepId))
        {
            return false;
        }

        payload.FallbackHistory.Add(new FallbackAttempt(
            stepId, "failed", errorClass, message, payload.RetryGeneration,
            FailureStage: FallbackFailureClassifier.LookupStage));
        return true;
    }

    /// <summary>
    ///     The saved plan step for one engine and quality: an exact quality match wins, the
    ///     engine's first step is the fallback when the stored quality spelling differs, and
    ///     an engine absent from the plan has no step at all.
    /// </summary>
    public static string? ResolveEnginePlanStepId(EngineQueueItemBase payload, string engine, string? quality)
    {
        var engineSteps = payload.FallbackPlan
            .Where(step => string.Equals(step.Engine, engine, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (engineSteps.Count == 0)
        {
            return null;
        }

        var normalizedQuality = (quality ?? string.Empty).Trim();
        var exact = engineSteps.FirstOrDefault(step =>
            string.Equals((step.Quality ?? string.Empty).Trim(), normalizedQuality, StringComparison.OrdinalIgnoreCase));
        return (exact ?? engineSteps[0]).StepId;
    }

    /// <summary>
    /// The engine of the plan step the item is currently executing. Attribution of an
    /// acquisition failure uses the saved step, not a positional guess.
    /// </summary>
    public static string? ResolveCurrentStepEngine(EngineQueueItemBase payload)
    {
        var index = Math.Max(0, payload.AutoIndex);
        if (index < payload.FallbackPlan.Count
            && !string.IsNullOrWhiteSpace(payload.FallbackPlan[index].Engine))
        {
            return payload.FallbackPlan[index].Engine;
        }
        return string.IsNullOrWhiteSpace(payload.Engine) ? null : payload.Engine;
    }

    /// <summary>
    /// The validated AUDIO identity for one engine. Presentation-only ids (artwork, lyrics,
    /// artist ids) are deliberately absent: keeping them out prevents a saved sidebar id from
    /// being mistaken for proof that audio acquisition was attempted for this recording.
    /// </summary>
    public static string? ResolveValidatedAudioIdentity(EngineQueueItemBase payload, string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine)) return null;
        var value = engine.Trim().ToLowerInvariant() switch
        {
            AmazonSource => payload.AmazonId,
            QobuzSource => payload.QobuzId,
            TidalSource => payload.TidalId,
            DeezerSource => payload.DeezerId,
            AppleSource => payload.AppleId,
            SpotifySource => payload.SpotifyId,
            "soundcloud" => payload.SoundCloudId,
            _ => string.Empty
        };
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static PrefetchRequirements BuildPrefetchRequirements(PrefetchRequest request)
    {
        var allowPlaylistCover = ShouldAllowPlaylistCover(request.Payload, request.Settings);
        var shouldRequirePrefetchedEmbeddedArtwork = allowPlaylistCover
            && request.Settings.Tags?.Cover == true;
        return new PrefetchRequirements(
            allowPlaylistCover && (request.Settings.SaveArtwork || shouldRequirePrefetchedEmbeddedArtwork),
            allowPlaylistCover && request.Settings.SaveAnimatedArtwork,
            request.Settings.SaveArtworkArtist,
            ShouldSaveLyrics(request.Settings),
            shouldRequirePrefetchedEmbeddedArtwork);
    }

    private static bool ShouldAllowPlaylistCover(EngineQueueItemBase payload, DeezSpoTagSettings settings)
    {
        var isPlaylist = string.Equals(payload.CollectionType, PlaylistType, StringComparison.OrdinalIgnoreCase);
        return !isPlaylist || settings.DlAlbumcoverForPlaylist;
    }

    private static void TryRemovePrefetchState(string queueUuid, PrefetchGateState expected)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        if (PrefetchGates.TryGetValue(queueUuid, out var current)
            && ReferenceEquals(current, expected))
        {
            PrefetchGates.TryRemove(queueUuid, out _);
            expected.Cancellation.Dispose();
        }
    }
}
