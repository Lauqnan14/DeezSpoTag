using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Download;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Exceptions;
using DeezSpoTag.Services.Crypto;
using DeezerClient = DeezSpoTag.Integrations.Deezer.DeezerClient;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Apple;
using DeezerModels = DeezSpoTag.Integrations.Deezer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Linq;
using System.Globalization;
using DeezSpoTag.Core.Enums;
using DeezSpoTag.Core.Utils;
using DeezSpoTagModels = DeezSpoTag.Services.Download.Shared.Models;

namespace DeezSpoTag.Services.Download;

/// <summary>
/// Track downloader (ported from deezspotag download method)
/// </summary>
public class TrackDownloader
{
    private const string ArtistKey = "artist";
    private const string ArtistType = "artist";
    private const string UnknownArtist = "Unknown Artist";
    private const string DeezerSource = "deezer";
    private const string AppleSource = "apple";
    private static readonly string[] BlockedGenres = ["other", "others"];
    private static readonly string[] AppleTargetPlatforms = [AppleSource];
    private static readonly string[] SpotifyTargetPlatforms = ["spotify"];
    private readonly ILogger<TrackDownloader> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EnhancedPathTemplateProcessor _pathProcessor;
    private readonly AudioTagger _audioTagger;
    private readonly ImageDownloader _imageDownloader;
    private readonly BitrateSelector _bitrateSelector;
    private readonly DecryptionStreamProcessor _streamProcessor;
    private readonly Utils.TrackEnrichmentService _trackEnrichmentService;
    private readonly SearchFallbackService _searchFallbackService;
    private readonly AuthenticatedDeezerService _authenticatedDeezerService;
    private readonly Utils.LyricsService _lyricsService;
    private readonly ITrackIdentityResolver _trackIdentityResolver;
    private readonly ISpotifyArtworkResolver _spotifyArtworkResolver;
    private readonly ILastFmArtistImageResolver? _lastFmArtistImageResolver;
    private readonly AppleMusicCatalogService _appleCatalogService;
    private readonly IDownloadTagSettingsResolver _tagSettingsResolver;
    private readonly IServiceProvider _serviceProvider;
    private readonly IDeezerPublicDownloadService? _deezerPublicDownloads;

    // File extensions mapping (ported from deezspotag extensions)
    private static readonly Dictionary<int, string> Extensions = new()
    {
        { 9, ".flac" },   // FLAC
        { 3, ".mp3" },    // MP3_320
        { 1, ".mp3" },    // MP3_128
        { 8, ".mp3" },    // DEFAULT
        { 13, ".mp4" },   // MP4_RA3
        { 14, ".mp4" },   // MP4_RA2
        { 15, ".mp4" },   // MP4_RA1
        { 0, ".mp3" }     // LOCAL
    };

    private readonly string _tempDir;

    // Static dictionary to track active downloads and prevent duplicates
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _activeDownloads = new();

    private sealed class CoverResolutionRequest
    {
        public required Track Track { get; init; }
        public required DeezSpoTagSettings Settings { get; init; }
        public required IReadOnlyList<string> FallbackOrder { get; init; }
        public required Album CoverAlbum { get; init; }
        public string? AlbumConstraint { get; init; }
        public bool HasDeezerCover { get; init; }
        public string? AppleTrackId { get; init; }
        public string? DeezerTrackId { get; init; }
        public DeezerClient? DeezerClient { get; init; }
    }

    private sealed class CoverResolutionState
    {
        public bool AllowAppleCover { get; init; }
        public bool AllowSpotifyCover { get; init; }
        public int AppleArtworkSize { get; init; }
        public string? ResolvedCoverUrl { get; set; }
        public string? SpotifyId { get; set; }
        public string? AppleCoverUrl { get; set; }
        public bool UseDeezerCover { get; set; }
        public bool CoverIsApple { get; set; }
    }

    private sealed class EmbeddedCoverPathRequest
    {
        public required Track Track { get; init; }
        public Playlist? Playlist { get; init; }
        public required Album CoverAlbum { get; init; }
        public required string EmbeddedUrl { get; init; }
        public bool CoverIsApple { get; init; }
        public required DeezSpoTagSettings Settings { get; init; }
        public int EmbeddedSize { get; init; }
        public string? ResolvedCoverUrl { get; init; }
    }

    private sealed class AlbumArtworkPopulationRequest
    {
        public required Track Track { get; init; }
        public required DeezSpoTagModels.TrackDownloadResult DownloadResult { get; init; }
        public required DeezSpoTagSettings Settings { get; init; }
        public required DeezSpoTagModels.PathGenerationResult PathResult { get; init; }
        public required Album CoverAlbum { get; init; }
        public Playlist? Playlist { get; init; }
        public string? ResolvedCoverUrl { get; init; }
        public bool CoverIsApple { get; init; }
        public string? AlbumMd5 { get; init; }
        public bool UseDeezerCover { get; init; }
    }

    private sealed class TrackDownloadExecutionContext
    {
        public required Track Track { get; init; }
        public Album? Album { get; init; }
        public Playlist? Playlist { get; init; }
        public required DownloadObject DownloadObject { get; init; }
        public required DeezSpoTagSettings Settings { get; init; }
        public required IDownloadListener? Listener { get; init; }
        public required TagSettings TagSettings { get; init; }
        public required DeezSpoTagModels.PathGenerationResult PathResult { get; init; }
        public required DeezSpoTagModels.TrackDownloadResult DownloadResult { get; init; }
        public required string Extension { get; init; }
        public required string WritePath { get; set; }
        public required int SelectedFormat { get; init; }
        public bool AllowPublicApiFallback { get; init; } = true;
        public required CancellationToken CancellationToken { get; init; }
    }

    public sealed record TrackDownloadRequest(
        Track Track,
        Album? Album,
        Playlist? Playlist,
        DownloadObject DownloadObject,
        DeezSpoTagSettings Settings,
        IDownloadListener? Listener,
        bool AllowInEngineBitrateFallback = true,
        CancellationToken CancellationToken = default,
        bool AllowPublicApiFallback = true,
        EngineQueueItemBase? QueuePayload = null);

    public TrackDownloader(
        ILogger<TrackDownloader> logger,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
        _pathProcessor = serviceProvider.GetRequiredService<EnhancedPathTemplateProcessor>();
        _audioTagger = serviceProvider.GetRequiredService<AudioTagger>();
        _imageDownloader = serviceProvider.GetRequiredService<ImageDownloader>();
        _bitrateSelector = serviceProvider.GetRequiredService<BitrateSelector>();
        _streamProcessor = serviceProvider.GetRequiredService<DecryptionStreamProcessor>();
        _trackEnrichmentService = serviceProvider.GetRequiredService<Utils.TrackEnrichmentService>();
        _searchFallbackService = serviceProvider.GetRequiredService<SearchFallbackService>();
        _authenticatedDeezerService = serviceProvider.GetRequiredService<AuthenticatedDeezerService>();
        _lyricsService = serviceProvider.GetRequiredService<Utils.LyricsService>();
        _trackIdentityResolver = serviceProvider.GetRequiredService<ITrackIdentityResolver>();
        _spotifyArtworkResolver = serviceProvider.GetRequiredService<ISpotifyArtworkResolver>();
        _lastFmArtistImageResolver = serviceProvider.GetService<ILastFmArtistImageResolver>();
        _appleCatalogService = serviceProvider.GetRequiredService<AppleMusicCatalogService>();
        _tagSettingsResolver = serviceProvider.GetRequiredService<IDownloadTagSettingsResolver>();
        _deezerPublicDownloads = serviceProvider.GetService<IDeezerPublicDownloadService>();

        _tempDir = Path.Join(Path.GetTempPath(), "deezspotag-imgs");
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>
    /// Download a single track (port of download method from deezspotag downloader)
    /// </summary>
    public async Task<DeezSpoTagModels.TrackDownloadResult> DownloadTrackAsync(TrackDownloadRequest request)
    {
        var track = request.Track;
        var album = request.Album;
        var playlist = request.Playlist;
        var downloadObject = request.DownloadObject;
        var settings = request.Settings;
        var listener = request.Listener;
        var allowInEngineBitrateFallback = request.AllowInEngineBitrateFallback;
        var cancellationToken = request.CancellationToken;

        var result = new DeezSpoTagModels.TrackDownloadResult
        {
            ItemData = new Dictionary<string, object>
            {
                { "id", track.Id ?? "0" },
                { "title", track.Title ?? "Unknown Title" },
                { ArtistKey, track.MainArtist?.Name ?? UnknownArtist }
            }
        };

        try
        {
            await EnsureTrackReadyForDownloadAsync(track, downloadObject, cancellationToken);
            var selectedFormat = await SelectAndApplyBitrateAsync(
                track,
                album,
                downloadObject,
                settings,
                listener,
                allowInEngineBitrateFallback);

            var resolvedDownloadTagSource = await ResolveAndApplyDownloadProfileAsync(
                downloadObject.DestinationFolderId,
                settings,
                cancellationToken);
            await ApplyProfileMetadataOverrideAsync(track, settings, resolvedDownloadTagSource, cancellationToken, request.QueuePayload);
            track.ApplySettings(settings);
            var tagSettings = settings.Tags ?? new TagSettings();

            // Generate file paths
            var pathResult = _pathProcessor.GeneratePaths(track, downloadObject.Type, settings);
            var extension = Extensions.GetValueOrDefault(track.Bitrate, ".mp3");
            var writePath = Path.Join(pathResult.FilePath, $"{pathResult.Filename}{extension}");
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Downloading track to: {WritePath}", writePath);            }

            // Create directory
            Directory.CreateDirectory(pathResult.FilePath);

            // CRITICAL FIX: Prevent duplicate downloads of the same file
            var downloadKey = writePath.ToLowerInvariant();
            var semaphore = _activeDownloads.GetOrAdd(downloadKey, _ => new SemaphoreSlim(1, 1));

            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var context = new TrackDownloadExecutionContext
                {
                    Track = track,
                    Album = album,
                    Playlist = playlist,
                    DownloadObject = downloadObject,
                    Settings = settings,
                    Listener = listener,
                    TagSettings = tagSettings,
                    PathResult = pathResult,
                    DownloadResult = result,
                    Extension = extension,
                    WritePath = writePath,
                    SelectedFormat = selectedFormat,
                    AllowPublicApiFallback = request.AllowPublicApiFallback,
                    CancellationToken = cancellationToken
                };

                return await ExecuteTrackDownloadAsync(context);

            } // End of semaphore try block
            finally
            {
                ReleaseActiveDownloadSemaphore(downloadKey, semaphore);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DownloadException)
        {
            downloadObject.CompleteTrackProgress(listener);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            downloadObject.CompleteTrackProgress(listener);
            _logger.LogError(ex, "Error downloading track: {TrackId}", track.Id);
            throw new DownloadException($"Download failed: {ex.Message}", ex, "downloadError");
        }
    }

    private async Task EnsureTrackReadyForDownloadAsync(
        Track track,
        DownloadObject downloadObject,
        CancellationToken cancellationToken)
    {
        if (downloadObject.IsCancellationRequested(cancellationToken))
        {
            throw new OperationCanceledException("Download cancelled");
        }

        if (string.IsNullOrEmpty(track.Id) || track.Id == "0")
        {
            throw new DownloadException(
                "Spotify to Deezer mapping did not resolve to a valid Deezer track.",
                "mapping_miss");
        }

        await EnrichTrackDataAsync(track, cancellationToken);

        if (downloadObject.IsCancellationRequested(cancellationToken))
        {
            throw new OperationCanceledException("Download cancelled");
        }

        if (string.IsNullOrEmpty(track.MD5))
        {
            throw new DownloadException("Track is not encoded", "notEncoded");
        }
    }

    private async Task<int> SelectAndApplyBitrateAsync(
        Track track,
        Album? album,
        DownloadObject downloadObject,
        DeezSpoTagSettings settings,
        IDownloadListener? listener,
        bool allowInEngineBitrateFallback)
    {
        int selectedFormat;
        try
        {
            selectedFormat = await _bitrateSelector.GetPreferredBitrateAsync(
                track,
                downloadObject.Bitrate,
                settings.FallbackBitrate && allowInEngineBitrateFallback,
                settings.FeelingLucky,
                downloadObject.Uuid,
                listener);
        }
        catch (BitrateException ex)
        {
            var mappedErrorId = NormalizeBitrateErrorCode(ex.ErrorCode);
            throw new DownloadException(
                BuildBitrateFailureMessage(mappedErrorId, ex.Message),
                mappedErrorId,
                track);
        }

        track.Bitrate = selectedFormat;
        downloadObject.Bitrate = selectedFormat;
        if (album != null)
        {
            album.Bitrate = selectedFormat;
        }

        return selectedFormat;
    }

    private async Task<DeezSpoTagModels.TrackDownloadResult> ExecuteTrackDownloadAsync(TrackDownloadExecutionContext context)
    {
        var shouldDownload = DownloadUtils.CheckShouldDownload(
            context.PathResult.Filename,
            context.PathResult.FilePath,
            context.Extension,
            context.WritePath,
            EnumConverter.StringToOverwriteOption(context.Settings.OverwriteFile),
            context.Track);

        if (!shouldDownload)
        {
            return await HandleExistingTrackFileAsync(context);
        }

        ApplyKeepBothOverwriteMode(context);
        context.DownloadResult.ItemData = BuildTrackItemData(context.Track);
        EnsureExtrasPath(context);

        try
        {
            await GenerateCoverUrlsAsync(
                context.Track,
                context.Album,
                context.Playlist,
                context.Settings,
                context.DownloadResult,
                context.PathResult,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Deferred Deezer artwork preparation failed for track {TrackId}; continuing with audio download.",
                context.Track.Id);
        }


        var downloadResolution = await ResolveRequiredDownloadUrlAsync(context.Track, context.SelectedFormat, context.CancellationToken, context.AllowPublicApiFallback);
        await StreamTrackToFileAsync(
            downloadResolution.Url,
            context.WritePath,
            context.Track,
            context.DownloadObject,
            context.Settings,
            context.Listener,
            context.CancellationToken,
            downloadResolution.RequiresDecryption);

        EnsureTrackOutputExists(context.WritePath);
        ValidateDownloadedTrackDuration(context);
        await TagTrackIfNeededAsync(context);
        FinalizeTrackDownloadResult(context);
        context.Listener?.OnDownloadInfo(context.DownloadObject, "Track downloaded successfully", "downloaded");
        return context.DownloadResult;
    }

    private async Task<DeezSpoTagModels.TrackDownloadResult> HandleExistingTrackFileAsync(TrackDownloadExecutionContext context)
    {
        if (context.Settings.OverwriteFile == "t" || context.Settings.OverwriteFile == "y")
        {
            await TryTagTrackAsync(
                context,
                isExistingFile: true);
        }

        context.DownloadResult.Path = context.WritePath;
        context.DownloadResult.Filename = context.WritePath.Substring(context.PathResult.ExtrasPath.Length + 1);
        context.DownloadResult.GeneratedPathResult = context.PathResult;
        context.DownloadResult.ItemData = BuildTrackItemData(context.Track);

        context.DownloadObject.Files.Add(new DownloadFile
        {
            Filename = context.DownloadResult.Filename,
            Path = context.DownloadResult.Path,
            Data = context.DownloadResult.ItemData
        });

        context.DownloadObject.CompleteTrackProgress(context.Listener);
        context.DownloadObject.Downloaded++;
        context.Listener?.OnDownloadInfo(context.DownloadObject, "File already exists", "alreadyDownloaded");
        return context.DownloadResult;
    }

    private static Dictionary<string, object> BuildTrackItemData(Track track)
    {
        return new Dictionary<string, object>
        {
            { "id", track.Id ?? "0" },
            { "title", track.Title ?? "Unknown Title" },
            { ArtistKey, track.MainArtist?.Name ?? UnknownArtist }
        };
    }

    private static void ApplyKeepBothOverwriteMode(TrackDownloadExecutionContext context)
    {
        if (context.Settings.OverwriteFile != "b")
        {
            return;
        }

        var uniqueFilename = DownloadUtils.GenerateUniqueFilename(
            context.PathResult.FilePath,
            context.PathResult.Filename,
            context.Extension);
        context.WritePath = Path.Join(context.PathResult.FilePath, uniqueFilename + context.Extension);
    }

    private static void EnsureExtrasPath(TrackDownloadExecutionContext context)
    {
        if (!string.IsNullOrEmpty(context.PathResult.ExtrasPath) && string.IsNullOrEmpty(context.DownloadObject.ExtrasPath))
        {
            context.DownloadObject.ExtrasPath = context.PathResult.ExtrasPath;
        }
    }

    private sealed record TrackDownloadUrlResolution(string Url, bool? RequiresDecryption, string? MediaTrackId);

    private async Task<TrackDownloadUrlResolution> ResolveRequiredDownloadUrlAsync(Track track, int selectedFormat, CancellationToken cancellationToken, bool allowPublicApiFallback)
    {
        var resolution = await GetTrackDownloadUrlAsync(track, selectedFormat, cancellationToken, allowPublicApiFallback);
        if (resolution is not null)
        {
            return resolution;
        }

        throw new DownloadException(
            "Mapped track exists, but a playable media URL could not be resolved.",
            BitrateSelector.ErrorMappedButQualityUnavailable,
            track);
    }

    /// <summary> fallback after the ARL gateway route cannot produce a URL. Verification failures propagate preserving their message so the fallback classifier can record typed evidence; other failures return null and preserve the original ARL outcome.</summary>
    private async Task<TrackDownloadUrlResolution?> TryResolveDownloadUrlAsync(Track track, CancellationToken cancellationToken, bool allowPublicApiFallback = true)
    {
        if (!allowPublicApiFallback || _deezerPublicDownloads is null || string.IsNullOrWhiteSpace(track.Id)) return null;
        try
        {
            var descriptor = await _deezerPublicDownloads.ResolveDownloadAsync(track.Id, cancellationToken);
            if (int.TryParse(descriptor.MediaTrackId, out var mediaId) && mediaId > 0
                && !string.Equals(descriptor.MediaTrackId, track.Id, StringComparison.Ordinal))
            {
                // The CDN may serve a different Deezer entry for this recording; the
                // patterned Blowfish key must be that entry's (ResolveStreamTrackId
                // prefers FallbackID).
                track.FallbackID = mediaId;
            }
            return new TrackDownloadUrlResolution(descriptor.Url, descriptor.RequiresDecryption, descriptor.MediaTrackId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex.Message.Contains("verification", StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException(ex.Message, "downloadUrlError", track);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Deezer public API fallback could not resolve track {TrackId}.", track.Id);
            return null;
        }
    }

    private static void EnsureTrackOutputExists(string outputPath)
    {
        if (!System.IO.File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
        {
            throw new DownloadException("File was not written to disk or is empty", "downloadError");
        }
    }

    private static void ValidateDownloadedTrackDuration(TrackDownloadExecutionContext context)
    {
        var durationValidation = AudioDurationGuard.ValidateAgainstPreview(
            context.WritePath,
            context.Track.Duration);
        if (durationValidation.Success)
        {
            return;
        }

        DownloadFileUtilities.TryDeleteFile(context.WritePath);
        throw new DownloadException(durationValidation.Message, "previewDownloadRejected", context.Track);
    }

    private async Task TagTrackIfNeededAsync(TrackDownloadExecutionContext context)
    {
        if (context.Track.IsLocal)
        {
            return;
        }

        await TryTagTrackAsync(
            context,
            isExistingFile: false);
    }

    private async Task TryTagTrackAsync(
        TrackDownloadExecutionContext context,
        bool isExistingFile)
    {
        context.Listener?.OnDownloadInfo(context.DownloadObject, "Tagging track", "tagging");
        try
        {
            EnsureRequiredEmbeddedCoverForTagging(context);
            await EnsureLyricsForTaggingAsync(
                context.Track,
                context.Settings,
                context.TagSettings,
                context.CancellationToken);
            await _audioTagger.TagTrackAsync(context.Extension, context.WritePath, context.Track, context.TagSettings);
            context.Listener?.OnDownloadInfo(context.DownloadObject, "Track tagged", "tagged");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (isExistingFile)
            {
                _logger.LogWarning(ex, "Tagging existing Deezer file failed for {Path}; keeping audio file.", context.WritePath);
                context.Listener?.OnDownloadInfo(context.DownloadObject, "Track tag update failed; keeping audio file", "tagWarning");
                return;
            }

            _logger.LogWarning(ex, "Tagging Deezer download failed for {Path}; keeping audio file.", context.WritePath);
            context.Listener?.OnDownloadInfo(context.DownloadObject, "Track tagging failed; keeping audio file", "tagWarning");
            throw new DownloadException(
                $"Download tagging failed for {context.WritePath}",
                "taggingFailed",
                context.Track);
        }
    }

    private static void EnsureRequiredEmbeddedCoverForTagging(TrackDownloadExecutionContext context)
    {
        EnsureTrackEmbeddedCoverPathForTagging(context.Track, context.Album);
        if (!context.TagSettings.Cover
            || (context.Playlist != null && !context.Settings.DlAlbumcoverForPlaylist))
        {
            return;
        }

        var embeddedCoverPath = context.Track.Album?.EmbeddedCoverPath;
        if (!string.IsNullOrWhiteSpace(embeddedCoverPath) && System.IO.File.Exists(embeddedCoverPath))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Required cover artwork was not resolved for '{context.Track.Title}'.");
    }

    private static void FinalizeTrackDownloadResult(TrackDownloadExecutionContext context)
    {
        context.DownloadResult.Path = context.WritePath;
        context.DownloadResult.Filename = context.WritePath.Substring(context.PathResult.ExtrasPath.Length + 1);
        context.DownloadResult.GeneratedPathResult = context.PathResult;
        context.DownloadResult.Searched = context.Track.Searched;

        context.DownloadObject.Downloaded++;
        context.DownloadObject.Files.Add(new DownloadFile
        {
            Filename = context.DownloadResult.Filename,
            Path = context.DownloadResult.Path,
            Data = context.DownloadResult.ItemData,
            Searched = context.DownloadResult.Searched,
            AlbumUrls = context.DownloadResult.AlbumURLs?.Select(u => new ImageUrl { Url = u.Url, Extension = u.Ext }).ToList() ?? new List<ImageUrl>(),
            ArtistUrls = context.DownloadResult.ArtistURLs?.Select(u => new ImageUrl { Url = u.Url, Extension = u.Ext }).ToList() ?? new List<ImageUrl>(),
            AlbumPath = context.DownloadResult.AlbumPath ?? string.Empty,
            ArtistPath = context.DownloadResult.ArtistPath ?? string.Empty,
            AlbumFilename = context.DownloadResult.AlbumFilename ?? string.Empty,
            ArtistFilename = context.DownloadResult.ArtistFilename ?? string.Empty,
            ArtistArtworkProvider = context.DownloadResult.ArtistArtworkProvider ?? string.Empty,
            ArtistArtworkSourceUrl = context.DownloadResult.ArtistArtworkSourceUrl ?? string.Empty,
            ArtistArtworkResolutionMethod = context.DownloadResult.ArtistArtworkResolutionMethod ?? string.Empty
        });
    }

    private static void ReleaseActiveDownloadSemaphore(string downloadKey, SemaphoreSlim semaphore)
    {
        semaphore.Release();

        // Clean up semaphore only when this key is no longer contended.
        if (semaphore.CurrentCount != 1)
        {
            return;
        }

        if (_activeDownloads.TryRemove(downloadKey, out var removed))
        {
            removed.Dispose();
        }
    }

    private async Task<string?> ResolveAndApplyDownloadProfileAsync(
        long? destinationFolderId,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            return await DownloadEngineSettingsHelper.ResolveAndApplyProfileAsync(
                _tagSettingsResolver,
                settings,
                destinationFolderId,
                _logger,
                cancellationToken,
                new DownloadEngineSettingsHelper.ProfileResolutionOptions(
                    CurrentEngine: DeezerSource,
                    RequireProfile: destinationFolderId.HasValue));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to apply download profile for folder {FolderId}", destinationFolderId);
            throw new InvalidOperationException(
                $"Failed to apply download profile for folder {destinationFolderId}.",
                ex);
        }
    }

    private async Task ApplyProfileMetadataOverrideAsync(
        Track track,
        DeezSpoTagSettings settings,
        string? resolvedDownloadTagSource,
        CancellationToken cancellationToken,
        EngineQueueItemBase? queuePayload)
    {
        if (string.IsNullOrWhiteSpace(resolvedDownloadTagSource))
        {
            return;
        }

        await EngineAudioPostDownloadHelper.ApplyProfileMetadataOverrideAsync(
            new EngineAudioPostDownloadHelper.ProfileMetadataOverrideRequest(
                track,
                queuePayload ?? new TrackDownloaderMetadataPayload
                {
                    DeezerId = track.Id ?? string.Empty,
                    Title = track.Title ?? string.Empty,
                    Artist = track.MainArtist?.Name ?? string.Empty,
                    Album = track.Album?.Title ?? string.Empty,
                    Isrc = track.ISRC ?? string.Empty
                },
                settings,
                _serviceProvider,
                DeezerSource,
                resolvedDownloadTagSource,
                _logger,
                cancellationToken));
    }

    private sealed class TrackDownloaderMetadataPayload : EngineQueueItemBase
    {
    }

    private static string NormalizeBitrateErrorCode(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            return BitrateSelector.ErrorMappedButQualityUnavailable;
        }

        return errorCode switch
        {
            "WrongLicense" => BitrateSelector.ErrorMappedButLicenseBlocked,
            "WrongGeolocation" => BitrateSelector.ErrorMappedButGeoBlocked,
            "PreferredBitrateNotFound" => BitrateSelector.ErrorMappedButQualityUnavailable,
            "TrackNot360" => BitrateSelector.ErrorMappedButQualityUnavailable360,
            _ => errorCode
        };
    }

    private static string BuildBitrateFailureMessage(string errorCode, string fallbackMessage)
    {
        return errorCode switch
        {
            BitrateSelector.ErrorMappedButLicenseBlocked =>
                "Mapped track exists, but the current Deezer account cannot stream the requested quality.",
            BitrateSelector.ErrorMappedButGeoBlocked =>
                "Mapped track exists, but it is blocked in the current Deezer region.",
            BitrateSelector.ErrorTransientTokenFailure =>
                "Mapped track exists, but track-token validation failed. Retry may succeed.",
            BitrateSelector.ErrorTransientNetworkFailure =>
                "Mapped track exists, but availability checks failed due to transient network/auth issues.",
            BitrateSelector.ErrorMappedButQualityUnavailable360 =>
                "Mapped track exists, but 360/Atmos quality is unavailable for this track.",
            BitrateSelector.ErrorMappedButQualityUnavailable =>
                "Mapped track exists, but the requested quality is unavailable on Deezer media endpoints.",
            _ => string.IsNullOrWhiteSpace(fallbackMessage)
                ? "Mapped track exists, but bitrate selection failed."
                : fallbackMessage
        };
    }


    /// <summary>
    /// Enrich track with additional data
    /// </summary>
    private async Task EnrichTrackDataAsync(Track track, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(track.Id) || track.Id == "0")
        {
            return;
        }

        var deezerClient = await TryGetAuthenticatedClientForEnrichmentAsync(track.Id);
        if (deezerClient != null)
        {
            await TryApplySharedEnrichmentAsync(track, cancellationToken);
            await TryApplyPublicTrackEnrichmentAsync(track, deezerClient);
            await TryApplyPublicAlbumEnrichmentAsync(track, deezerClient);
        }

        if (string.IsNullOrWhiteSpace(track.MD5) || string.IsNullOrWhiteSpace(track.MediaVersion))
        {
            await TryApplySearchFallbackEnrichmentAsync(track, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(track.MD5))
        {
            _logger.LogWarning("Track MD5 not available for track: {TrackId}", track.Id);
        }
    }

    private async Task<DeezerClient?> TryGetAuthenticatedClientForEnrichmentAsync(string trackId)
    {
        try
        {
            var deezerClient = await _authenticatedDeezerService.GetAuthenticatedClientAsync();
            if (deezerClient == null)
            {
                _logger.LogWarning("Cannot enrich track {TrackId} - Deezer client not authenticated", trackId);
            }

            return deezerClient;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "GW enrichment failed for track {TrackId}", trackId);
            return null;
        }
    }

    private async Task TryApplySharedEnrichmentAsync(Track track, CancellationToken cancellationToken)
    {
        try
        {
            await _trackEnrichmentService.EnrichCoreTrackAsync(track, new Dictionary<string, object>(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Shared enrichment engine failed for track {TrackId}", track.Id);            }
        }
    }

    private async Task TryApplyPublicTrackEnrichmentAsync(Track track, DeezerClient deezerClient)
    {
        try
        {
            var apiTrack = await deezerClient.GetTrackAsync(track.Id);
            if (apiTrack == null)
            {
                return;
            }

            MergePublicTrackMetadata(track, apiTrack);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Public API track enrichment failed for {TrackId}", track.Id);            }
        }
    }

    private async Task TryApplyPublicAlbumEnrichmentAsync(Track track, DeezerClient deezerClient)
    {
        if (track.Album == null || string.IsNullOrWhiteSpace(track.Album.Id))
        {
            return;
        }

        try
        {
            var apiAlbum = await deezerClient.GetAlbumAsync(track.Album.Id);
            if (apiAlbum == null)
            {
                return;
            }

            MergePublicAlbumMetadata(track.Album, apiAlbum);
            ApplyAlbumCoverIfMissing(track.Album, apiAlbum.Md5Image);
            MergeAlbumGenres(track.Album, apiAlbum);
            TryApplyAlbumReleaseDate(track.Album, apiAlbum.ReleaseDate);
            MergeAlbumMainArtist(track.Album, apiAlbum.Artist);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Public API album enrichment failed for {AlbumId}", track.Album.Id);            }
        }
    }

    private async Task TryApplySearchFallbackEnrichmentAsync(Track track, CancellationToken cancellationToken)
    {
        try
        {
            var fallback = await _searchFallbackService.SearchForAlternativeTrackAsync(track, cancellationToken);
            if (fallback == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(track.MD5))
            {
                track.MD5 = fallback.MD5;
            }

            if (string.IsNullOrWhiteSpace(track.MediaVersion))
            {
                track.MediaVersion = fallback.MediaVersion;
            }

            if (string.IsNullOrWhiteSpace(track.TrackToken))
            {
                track.TrackToken = fallback.TrackToken;
            }

            if (track.FileSizes == null || track.FileSizes.Count == 0)
            {
                track.FileSizes = fallback.FileSizes;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Search fallback enrichment failed for track {TrackId}", track.Id);            }
        }
    }


    /// <summary>
    /// Generate cover URLs and paths
    /// </summary>
    private async Task GenerateCoverUrlsAsync(
        Track track,
        Album? album,
        Playlist? playlist,
        DeezSpoTagSettings settings,
        DeezSpoTagModels.TrackDownloadResult result,
        DeezSpoTagModels.PathGenerationResult pathResult,
        CancellationToken cancellationToken)
    {
        var coverAlbum = album ?? track.Album ?? new Album("Unknown Album");
        var allowAlbumArtwork = playlist == null || settings.DlAlbumcoverForPlaylist;
        var fallbackOrder = allowAlbumArtwork
            ? ResolveArtworkFallbackOrder(settings)
            : Array.Empty<string>();
        var artistFallbackOrder = ArtworkFallbackHelper.ResolveArtistOrder(settings);
        var albumConstraint = ArtworkFallbackHelper.ResolveAlbumConstraintForArtwork(coverAlbum.Title);
        var hasDeezerCover = coverAlbum.Pic != null && !string.IsNullOrEmpty(coverAlbum.Pic.Md5);
        var appleTrackId = await ResolveAppleArtworkTrackIdAsync(track, coverAlbum, settings, cancellationToken);
        var deezerTrackId = ArtworkFallbackHelper.TryExtractDeezerTrackId(track);

        var deezerClient = await TryGetDeezerArtworkClientAsync(fallbackOrder, artistFallbackOrder);
        var coverRequest = new CoverResolutionRequest
        {
            Track = track,
            Settings = settings,
            FallbackOrder = fallbackOrder,
            CoverAlbum = coverAlbum,
            AlbumConstraint = albumConstraint,
            HasDeezerCover = hasDeezerCover,
            AppleTrackId = appleTrackId,
            DeezerTrackId = deezerTrackId,
            DeezerClient = deezerClient
        };
        var coverResolution = allowAlbumArtwork
            ? await ResolveCoverArtworkAsync(coverRequest, cancellationToken)
            : (null, false, false, null);

        var (resolvedCoverUrl, coverIsApple, useDeezerCover, spotifyId) = coverResolution;
        await PopulateArtistArtworkAsync(
            coverRequest,
            pathResult,
            result,
            spotifyId,
            cancellationToken);

        if (!allowAlbumArtwork)
        {
            coverAlbum.EmbeddedCoverPath = null;
            if (track.Album != null)
            {
                track.Album.EmbeddedCoverPath = null;
            }
            return;
        }

        if (!TryResolveAlbumMd5(coverAlbum, resolvedCoverUrl, useDeezerCover, out var albumMd5))
        {
            return;
        }

        await PopulateAlbumArtworkAsync(
            new AlbumArtworkPopulationRequest
            {
                Track = track,
                DownloadResult = result,
                Settings = settings,
                PathResult = pathResult,
                CoverAlbum = coverAlbum,
                Playlist = playlist,
                ResolvedCoverUrl = resolvedCoverUrl,
                CoverIsApple = coverIsApple,
                AlbumMd5 = albumMd5,
                UseDeezerCover = useDeezerCover
            },
            cancellationToken);
    }

    private async Task PopulateAlbumArtworkAsync(
        AlbumArtworkPopulationRequest request,
        CancellationToken cancellationToken)
    {
        var embeddedSize = request.Settings.EmbedMaxQualityCover
            ? request.Settings.LocalArtworkSize
            : request.Settings.EmbeddedArtworkSize;
        var sourceSize = ResolveEmbeddedArtworkSourceSize(
            request.Settings,
            embeddedSize,
            request.CoverIsApple,
            request.UseDeezerCover);
        var embeddedFormat = ResolveEmbeddedFormat(request.Settings);
        var embeddedUrl = !string.IsNullOrWhiteSpace(request.ResolvedCoverUrl)
            ? request.ResolvedCoverUrl
            : GeneratePictureUrl(
                request.AlbumMd5 ?? throw new InvalidOperationException("Album artwork requires an MD5 when no cover URL was resolved."),
                sourceSize,
                embeddedFormat);
        var embeddedPath = BuildEmbeddedCoverPath(
            new EmbeddedCoverPathRequest
            {
                Track = request.Track,
                Playlist = request.Playlist,
                CoverAlbum = request.CoverAlbum,
                EmbeddedUrl = embeddedUrl,
                CoverIsApple = request.CoverIsApple,
                Settings = request.Settings,
                EmbeddedSize = sourceSize,
                ResolvedCoverUrl = request.ResolvedCoverUrl
            });

        await TryDownloadEmbeddedCoverAsync(
            embeddedPath,
            embeddedUrl,
            request.CoverIsApple,
            request.Settings,
            sourceSize,
            cancellationToken);
        if (!System.IO.File.Exists(embeddedPath))
        {
            PopulateAlbumArtworkResult(request);
            return;
        }

        var preparedEmbeddedPath = await PrepareDirectDownloadArtworkAsync(
            embeddedPath,
            request.PathResult.CoverPath
                ?? Path.GetDirectoryName(request.PathResult.FilePath)
                ?? request.PathResult.FilePath,
            _pathProcessor.GenerateAlbumName(
                request.Settings.CoverImageTemplate,
                request.CoverAlbum,
                request.Settings,
                request.Playlist),
            Path.GetExtension(request.PathResult.FilePath),
            request.Settings,
            cancellationToken);
        ApplyEmbeddedCoverPathForTagging(request.Track, request.CoverAlbum, preparedEmbeddedPath);
        PopulateAlbumArtworkResult(request);
    }

    private async Task PopulateArtistArtworkAsync(
        CoverResolutionRequest request,
        DeezSpoTagModels.PathGenerationResult pathResult,
        DeezSpoTagModels.TrackDownloadResult result,
        string? spotifyId,
        CancellationToken cancellationToken)
    {
        var track = request.Track;
        var hasDeezerArtist = request.CoverAlbum.MainArtist?.Pic != null
            && !string.IsNullOrEmpty(request.CoverAlbum.MainArtist.Pic.Md5);
        var artistResolution = await DownloadEngineArtworkHelper.ResolveArtistArtworkAsync(
            new DownloadEngineArtworkHelper.ArtistImageResolveRequest(
                _appleCatalogService,
                _httpClientFactory,
                request.Settings,
                request.DeezerClient,
                _spotifyArtworkResolver,
                _lastFmArtistImageResolver,
                request.AppleTrackId,
                request.DeezerTrackId,
                spotifyId,
                track.MainArtist?.Name,
                _logger)
            {
                AppleArtistId = track.Urls.GetValueOrDefault("apple_artist_id"),
                DeezerArtistId = track.Urls.GetValueOrDefault("deezer_artist_id")
                    ?? (hasDeezerArtist ? track.MainArtist?.Id : null),
                SpotifyArtistId = track.Urls.GetValueOrDefault("spotify_artist_id")
            },
            cancellationToken);
        var resolvedArtistUrl = artistResolution?.Url;
        var artistIsApple = string.Equals(artistResolution?.Provider, "apple", StringComparison.OrdinalIgnoreCase);
        const bool useDeezerArtist = false;
        result.ArtistArtworkProvider = artistResolution?.Provider;
        result.ArtistArtworkSourceUrl = artistResolution?.Url;
        result.ArtistArtworkResolutionMethod = artistResolution?.ResolutionMethod;
        PopulateArtistArtworkResult(
            result,
            request.Settings,
            pathResult,
            request.CoverAlbum,
            resolvedArtistUrl,
            artistIsApple,
            useDeezerArtist);
        if (!request.Settings.SaveArtworkArtist || string.IsNullOrWhiteSpace(resolvedArtistUrl))
        {
            return;
        }

        var artistPath = pathResult.ArtistPath
            ?? pathResult.CoverPath
            ?? Path.GetDirectoryName(pathResult.FilePath)
            ?? pathResult.FilePath;
        _ = await DownloadEngineArtworkHelper.SaveArtistArtworkAsync(
            new DownloadEngineArtworkHelper.SaveArtistArtworkRequest(
                _imageDownloader,
                _pathProcessor,
                artistPath,
                resolvedArtistUrl,
                request.Settings,
                track,
                AppleQueueHelpers.GetAppleArtworkSize(request.Settings),
                request.Settings.EmbedMaxQualityCover,
                _logger),
            cancellationToken);
    }

    private static int ResolveEmbeddedArtworkSourceSize(
        DeezSpoTagSettings settings,
        int embeddedSize,
        bool coverIsApple,
        bool useDeezerCover)
    {
        var deezerSource = useDeezerCover ? DeezerSource : null;
        return coverIsApple
            ? AppleQueueHelpers.GetAppleArtworkSize(settings)
            : ArtworkSizePolicy.ResolveRequestSize(
                Math.Max(settings.LocalArtworkSize, embeddedSize),
                deezerSource);
    }

    private static async Task<string> PrepareDirectDownloadArtworkAsync(
        string sourcePath,
        string outputDirectory,
        string outputName,
        string audioExtension,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var prepared = await ArtworkAssetProcessor.PrepareAsync(
            new ArtworkAssetRequest(
                await System.IO.File.ReadAllBytesAsync(sourcePath, cancellationToken),
                settings.LocalArtworkFormat,
                settings.LocalArtworkSize,
                settings.EmbeddedArtworkSize,
                settings.EmbedMaxQualityCover,
                settings.JpegImageQuality,
                audioExtension),
            cancellationToken);

        if (settings.SaveArtwork)
        {
            Directory.CreateDirectory(outputDirectory);
            foreach (var variant in prepared.Sidecars.Values)
            {
                var sidecarPath = Path.Join(outputDirectory, $"{outputName}.{variant.Extension}");
                if (System.IO.File.Exists(sidecarPath) && settings.OverwriteFile is not ("y" or "t"))
                {
                    continue;
                }
                await System.IO.File.WriteAllBytesAsync(sidecarPath, variant.Bytes, cancellationToken);
            }
        }

        var embeddedPath = Path.Join(
            Path.GetDirectoryName(sourcePath) ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(sourcePath)}.embedded.{prepared.Embedded.Extension}");
        await System.IO.File.WriteAllBytesAsync(embeddedPath, prepared.Embedded.Bytes, cancellationToken);
        return embeddedPath;
    }

    private static void EnsureTrackEmbeddedCoverPathForTagging(Track track, Album? contextAlbum)
    {
        if (!string.IsNullOrWhiteSpace(track.Album?.EmbeddedCoverPath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(contextAlbum?.EmbeddedCoverPath))
        {
            return;
        }

        ApplyEmbeddedCoverPathForTagging(track, contextAlbum, contextAlbum.EmbeddedCoverPath);
    }

    private async Task<string?> ResolveAppleArtworkTrackIdAsync(
        Track track,
        Album coverAlbum,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var storefront = string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront)
            ? "us"
            : settings.AppleMusic.Storefront;
        var identity = await _trackIdentityResolver.ResolveAsync(
            new TrackIdentityResolutionRequest(
                SourcePlatform: track.Source,
                SourceUrl: track.DownloadURL,
                Title: track.Title,
                Artist: track.MainArtist?.Name ?? track.ArtistString,
                Album: coverAlbum.Title,
                Isrc: track.ISRC,
                DurationMs: track.Duration > 0 ? track.Duration * 1000 : null,
                AppleId: ArtworkFallbackHelper.TryExtractAppleTrackId(track),
                TargetPlatforms: AppleTargetPlatforms,
                Storefront: storefront,
                Language: "en-US",
                MediaUserToken: settings.AppleMusic?.MediaUserToken),
            cancellationToken);
        return string.IsNullOrWhiteSpace(identity.AppleId)
            ? ArtworkFallbackHelper.TryExtractAppleTrackId(track)
            : identity.AppleId;
    }

    private static void ApplyEmbeddedCoverPathForTagging(Track track, Album? coverAlbum, string? embeddedPath)
    {
        if (string.IsNullOrWhiteSpace(embeddedPath))
        {
            return;
        }

        if (coverAlbum is not null)
        {
            coverAlbum.EmbeddedCoverPath = embeddedPath;
        }

        track.Album ??= coverAlbum ?? new Album("Unknown Album");
        track.Album.EmbeddedCoverPath = embeddedPath;
    }

    private async Task<DeezerClient?> TryGetDeezerArtworkClientAsync(
        IReadOnlyList<string> fallbackOrder,
        IReadOnlyList<string> artistFallbackOrder)
    {
        var needsDeezerClient = fallbackOrder.Contains(DeezerSource, StringComparer.OrdinalIgnoreCase)
            || artistFallbackOrder.Contains(DeezerSource, StringComparer.OrdinalIgnoreCase);
        if (!needsDeezerClient)
        {
            return null;
        }

        try
        {
            return await _authenticatedDeezerService.GetAuthenticatedClientAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Unable to acquire Deezer client for artwork fallback.");
            return null;
        }
    }

    private async Task<(string? resolvedCoverUrl, bool coverIsApple, bool useDeezerCover, string? spotifyId)> ResolveCoverArtworkAsync(
        CoverResolutionRequest request,
        CancellationToken cancellationToken)
    {
        var state = new CoverResolutionState
        {
            AllowAppleCover = AllowsJpegArtwork(request.Settings),
            AllowSpotifyCover = AllowsJpegArtwork(request.Settings),
            AppleArtworkSize = AppleQueueHelpers.GetAppleArtworkSize(request.Settings)
        };

        foreach (var source in request.FallbackOrder)
        {
            var shouldStop = source switch
            {
                "apple" => await TryHandleAppleCoverSourceAsync(request, state, cancellationToken),
                DeezerSource => await TryHandleDeezerCoverSourceAsync(request, state, cancellationToken),
                "spotify" => await TryHandleSpotifyCoverSourceAsync(request, state, cancellationToken),
                _ => false
            };

            if (shouldStop)
            {
                break;
            }
        }

        return (state.ResolvedCoverUrl, state.CoverIsApple, state.UseDeezerCover, state.SpotifyId);
    }

    private async Task<bool> TryHandleAppleCoverSourceAsync(
        CoverResolutionRequest request,
        CoverResolutionState state,
        CancellationToken cancellationToken)
    {
        if (!state.AllowAppleCover)
        {
            return false;
        }

        state.AppleCoverUrl = await ResolveAppleCoverUrlAsync(
            request.Track,
            request.Settings,
            request.AppleTrackId,
            request.AlbumConstraint,
            state.AppleArtworkSize,
            state.AppleCoverUrl,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(state.AppleCoverUrl))
        {
            return false;
        }

        state.ResolvedCoverUrl = state.AppleCoverUrl;
        state.CoverIsApple = true;
        return true;
    }

    private async Task<bool> TryHandleDeezerCoverSourceAsync(
        CoverResolutionRequest request,
        CoverResolutionState state,
        CancellationToken cancellationToken)
    {
        var deezerCoverUrl = await ResolveDeezerCoverUrlAsync(
            request.Track,
            request.Settings,
            request.CoverAlbum,
            request.AlbumConstraint,
            request.DeezerTrackId,
            request.DeezerClient,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(deezerCoverUrl))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Deezer album art selected: {Url}", deezerCoverUrl);            }
            state.ResolvedCoverUrl = deezerCoverUrl;
            return true;
        }

        if (!request.HasDeezerCover)
        {
            return false;
        }

        state.UseDeezerCover = true;
        return true;
    }

    private async Task<bool> TryHandleSpotifyCoverSourceAsync(
        CoverResolutionRequest request,
        CoverResolutionState state,
        CancellationToken cancellationToken)
    {
        if (!state.AllowSpotifyCover || string.IsNullOrWhiteSpace(request.Track.ISRC))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.SpotifyId))
        {
            var identity = await _trackIdentityResolver.ResolveAsync(
                new TrackIdentityResolutionRequest(
                    SourcePlatform: request.Track.Source,
                    SourceUrl: request.Track.DownloadURL,
                    Title: request.Track.Title,
                    Artist: request.Track.MainArtist?.Name ?? request.Track.ArtistString,
                    Album: request.AlbumConstraint,
                    Isrc: request.Track.ISRC,
                    DurationMs: request.Track.Duration > 0 ? request.Track.Duration * 1000 : null,
                    TargetPlatforms: SpotifyTargetPlatforms),
                cancellationToken);
            state.SpotifyId = identity.SpotifyId;
        }
        if (string.IsNullOrWhiteSpace(state.SpotifyId))
        {
            return false;
        }

        var spotifyCoverUrl = await _spotifyArtworkResolver.ResolveAlbumCoverUrlAsync(state.SpotifyId, cancellationToken);
        if (string.IsNullOrWhiteSpace(spotifyCoverUrl))
        {
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Spotify album art selected: {Url}", spotifyCoverUrl);        }
        state.ResolvedCoverUrl = spotifyCoverUrl;
        return true;
    }

    private async Task<string?> ResolveAppleCoverUrlAsync(
        Track track,
        DeezSpoTagSettings settings,
        string? appleTrackId,
        string? albumConstraint,
        int appleArtworkSize,
        string? currentValue,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(currentValue))
        {
            return currentValue;
        }

        var storefront = settings.AppleMusic?.Storefront;
        storefront = string.IsNullOrWhiteSpace(storefront) ? "us" : storefront;
        var appleCoverUrl = await AppleQueueHelpers.ResolveAppleCoverFromCatalogAsync(
            _appleCatalogService,
            new AppleQueueHelpers.AppleCatalogCoverLookup
            {
                AppleId = appleTrackId,
                Title = track.Title,
                Artist = track.MainArtist?.Name,
                Album = albumConstraint,
                Storefront = storefront,
                Size = appleArtworkSize,
                Logger = _logger
            },
            cancellationToken);

        if (string.IsNullOrWhiteSpace(appleCoverUrl))
        {
            appleCoverUrl = await AppleQueueHelpers.ResolveAppleCoverAsync(
                _httpClientFactory,
                track.Title,
                track.MainArtist?.Name,
                albumConstraint,
                appleArtworkSize,
                _logger,
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(appleCoverUrl) && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Apple album art selected: {Url}", appleCoverUrl);
        }

        return appleCoverUrl;
    }

    private async Task<string?> ResolveDeezerCoverUrlAsync(
        Track track,
        DeezSpoTagSettings settings,
        Album coverAlbum,
        string? albumConstraint,
        string? deezerTrackId,
        DeezerClient? deezerClient,
        CancellationToken cancellationToken)
    {
        var artworkTrackId = deezerTrackId;
        if (deezerClient != null && ArtworkFallbackHelper.IsCompilationLikeAlbum(coverAlbum))
        {
            var preferredTrackId = await TryResolvePreferredArtworkTrackIdAsync(
                deezerClient,
                track,
                albumConstraint,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(preferredTrackId))
            {
                artworkTrackId = preferredTrackId;
            }
        }

        var deezerCoverUrl = await ArtworkFallbackHelper.TryResolveDeezerCoverAsync(
            deezerClient,
            artworkTrackId,
            settings.LocalArtworkSize,
            _logger,
            cancellationToken,
            albumConstraint);

        if (!string.IsNullOrWhiteSpace(deezerCoverUrl)
            || string.IsNullOrWhiteSpace(artworkTrackId)
            || string.Equals(artworkTrackId, deezerTrackId, StringComparison.Ordinal))
        {
            return deezerCoverUrl;
        }

        return await ArtworkFallbackHelper.TryResolveDeezerCoverAsync(
            deezerClient,
            deezerTrackId,
            settings.LocalArtworkSize,
            _logger,
            cancellationToken,
            albumConstraint);
    }

    private bool TryResolveAlbumMd5(Album coverAlbum, string? resolvedCoverUrl, bool useDeezerCover, out string? albumMd5)
    {
        albumMd5 = null;
        if (!string.IsNullOrWhiteSpace(resolvedCoverUrl))
        {
            return true;
        }

        if (coverAlbum.Pic == null || string.IsNullOrEmpty(coverAlbum.Pic.Md5) || !useDeezerCover)
        {
            _logger.LogDebug("Skipping artwork generation - no album picture or empty MD5");
            return false;
        }

        albumMd5 = coverAlbum.Pic.Md5;
        return true;
    }

    private string BuildEmbeddedCoverPath(EmbeddedCoverPathRequest request)
    {
        string ext;
        if (request.CoverIsApple)
        {
            var appleExtension = AppleQueueHelpers.GetAppleArtworkExtension(
                request.ResolvedCoverUrl ?? string.Empty,
                AppleQueueHelpers.GetAppleArtworkFormat(request.Settings));
            ext = $".{appleExtension}";
        }
        else
        {
            ext = request.EmbeddedUrl.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
        }

        string coverKey;
        if (request.Playlist != null)
        {
            coverKey = $"pl{request.Playlist.Id}";
        }
        else if (!string.IsNullOrWhiteSpace(request.CoverAlbum.Id))
        {
            coverKey = $"alb{request.CoverAlbum.Id}";
        }
        else
        {
            coverKey = $"trk{request.Track.Id}";
        }

        return Path.Join(_tempDir, $"{coverKey}_{request.EmbeddedSize}{ext}");
    }

    private async Task TryDownloadEmbeddedCoverAsync(
        string embeddedPath,
        string embeddedUrl,
        bool coverIsApple,
        DeezSpoTagSettings settings,
        int embeddedSize,
        CancellationToken cancellationToken)
    {
        if (System.IO.File.Exists(embeddedPath))
        {
            return;
        }

        try
        {
            if (coverIsApple)
            {
                await AppleQueueHelpers.DownloadAppleArtworkAsync(
                    _imageDownloader,
                    new AppleQueueHelpers.AppleArtworkDownloadRequest
                    {
                        RawUrl = embeddedUrl,
                        OutputPath = embeddedPath,
                        Settings = settings,
                        Size = embeddedSize,
                        Overwrite = settings.OverwriteFile,
                        PreferMaxQuality = true,
                        Logger = _logger
                    },
                    cancellationToken);
            }
            else
            {
                await _imageDownloader.DownloadImageAsync(
                    embeddedUrl,
                    embeddedPath,
                    preferMaxQuality: true,
                    cancellationToken: cancellationToken);
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Downloaded embedded cover: {Url} to {Path}", embeddedUrl, embeddedPath);            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to download embedded cover: {Url}", embeddedUrl);
        }
    }

    private void PopulateAlbumArtworkResult(AlbumArtworkPopulationRequest request)
    {
        if (!request.Settings.SaveArtwork)
        {
            return;
        }

        var formats = ParseArtworkFormats(request.Settings.LocalArtworkFormat);
        foreach (var format in formats)
        {
            if (!string.IsNullOrWhiteSpace(request.ResolvedCoverUrl))
            {
                request.DownloadResult.AlbumURLs ??= new List<DeezSpoTagModels.ArtworkUrl>();
                if (request.CoverIsApple || format == "jpg")
                {
                    request.DownloadResult.AlbumURLs.Add(new DeezSpoTagModels.ArtworkUrl { Url = request.ResolvedCoverUrl, Ext = format });
                }

                continue;
            }

            var formatExt = format == "jpg" ? $"jpg-{request.Settings.JpegImageQuality}" : format;
            var url = GeneratePictureUrl(
                request.AlbumMd5 ?? throw new InvalidOperationException("Deezer album artwork requires an MD5."),
                request.Settings.LocalArtworkSize,
                formatExt);
            request.DownloadResult.AlbumURLs ??= new List<DeezSpoTagModels.ArtworkUrl>();
            request.DownloadResult.AlbumURLs.Add(new DeezSpoTagModels.ArtworkUrl { Url = url, Ext = format });
        }

        request.DownloadResult.AlbumPath = request.PathResult.CoverPath;
        request.DownloadResult.AlbumFilename = _pathProcessor.GenerateAlbumName(
            request.Settings.CoverImageTemplate,
            request.CoverAlbum,
            request.Settings,
            request.Playlist);
    }

    private void PopulateArtistArtworkResult(
        DeezSpoTagModels.TrackDownloadResult result,
        DeezSpoTagSettings settings,
        DeezSpoTagModels.PathGenerationResult pathResult,
        Album coverAlbum,
        string? resolvedArtistUrl,
        bool artistIsApple,
        bool useDeezerArtist)
    {
        if (!settings.SaveArtworkArtist)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(resolvedArtistUrl))
        {
            var formats = ParseArtworkFormats(settings.LocalArtworkFormat);
            foreach (var format in formats)
            {
                result.ArtistURLs ??= new List<DeezSpoTagModels.ArtworkUrl>();
                if (artistIsApple || format == "jpg")
                {
                    result.ArtistURLs.Add(new DeezSpoTagModels.ArtworkUrl { Url = resolvedArtistUrl, Ext = format });
                }
            }

            result.ArtistPath = pathResult.ArtistPath ?? pathResult.CoverPath ?? pathResult.FilePath;
            result.ArtistFilename = _pathProcessor.GenerateArtistName(settings.ArtistImageTemplate, coverAlbum.MainArtist, settings, coverAlbum.RootArtist);
            return;
        }

        if (coverAlbum.MainArtist?.Pic == null || string.IsNullOrEmpty(coverAlbum.MainArtist.Pic.Md5) || !useDeezerArtist)
        {
            return;
        }

        var artistPicMd5 = coverAlbum.MainArtist.Pic.Md5;
        if (IsKnownPlaceholderArtistImage(artistPicMd5))
        {
            return;
        }

        foreach (var format in ParseArtworkFormats(settings.LocalArtworkFormat).Where(static format => format == "jpg"))
        {
            var formatExt = $"jpg-{settings.JpegImageQuality}";
            var url = GeneratePictureUrl(artistPicMd5, settings.LocalArtworkSize, formatExt, ArtistType);
            if (!string.IsNullOrEmpty(url))
            {
                result.ArtistURLs ??= new List<DeezSpoTagModels.ArtworkUrl>();
                result.ArtistURLs.Add(new DeezSpoTagModels.ArtworkUrl { Url = url, Ext = format });
            }
        }

        result.ArtistPath = pathResult.ArtistPath ?? pathResult.CoverPath ?? pathResult.FilePath;
        result.ArtistFilename = _pathProcessor.GenerateArtistName(settings.ArtistImageTemplate, coverAlbum.MainArtist, settings, coverAlbum.RootArtist);
    }

    private static List<string> ParseArtworkFormats(string? localArtworkFormat)
    {
        return (localArtworkFormat ?? "jpg")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(format => format is "jpg" or "png")
            .ToList();
    }

    private static bool IsKnownPlaceholderArtistImage(string? artistPicMd5)
    {
        return string.IsNullOrWhiteSpace(artistPicMd5)
            || string.Equals(artistPicMd5, "d41d8cd98f00b204e9800998ecf8427e", StringComparison.OrdinalIgnoreCase)
            || string.Equals(artistPicMd5, "522c7b1de6d02790c348da447d3fd2b7", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Generate picture URL from MD5 hash for covers
    /// </summary>
    private string GeneratePictureUrl(string md5, int size, string format)
    {
        return GeneratePictureUrl(md5, size, format, "cover");
    }

    /// <summary>
    /// Generate picture URL from MD5 hash with type
    /// </summary>
    private string GeneratePictureUrl(string md5, int size, string format, string type)
    {
        // CRITICAL FIX: Handle empty MD5 gracefully - return empty string instead of throwing
        if (string.IsNullOrEmpty(md5))
        {
            _logger.LogDebug("Empty MD5 provided for picture URL generation");
            return "";
        }

        var url = $"https://e-cdns-images.dzcdn.net/images/{type}/{md5}/{size}x{size}";

        // Handle format exactly like deezspotag Picture.getURL
        if (format.StartsWith("jpg"))
        {
            var quality = 80;
            if (format.Contains('-'))
            {
                var qualityStr = format.Substring(4); // Remove "jpg-" prefix
                if (int.TryParse(qualityStr, out var parsedQuality))
                {
                    quality = parsedQuality;
                }
            }
            return $"{url}-000000-{quality}-0-0.jpg";
        }

        if (format == "png")
        {
            return $"{url}-none-100-0-0.png";
        }

        return $"{url}.jpg";
    }

    private static string ResolveEmbeddedFormat(DeezSpoTagSettings settings)
    {
        var formats = (settings.LocalArtworkFormat ?? "jpg")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(format => format.ToLowerInvariant())
            .ToList();

        if (formats.Contains("png"))
        {
            return "png";
        }

        return $"jpg-{settings.JpegImageQuality}";
    }

    private static IReadOnlyList<string> ResolveArtworkFallbackOrder(DeezSpoTagSettings settings)
    {
        return ArtworkFallbackHelper.ResolveOrder(settings);
    }

    private async Task<string?> TryResolvePreferredArtworkTrackIdAsync(
        DeezerClient deezerClient,
        Track track,
        string? albumConstraint,
        CancellationToken cancellationToken)
    {
        return await ArtworkFallbackHelper.TryResolvePreferredArtworkTrackIdAsync(
            deezerClient,
            track,
            albumConstraint,
            _logger,
            cancellationToken);
    }

    private static bool AllowsJpegArtwork(DeezSpoTagSettings settings)
    {
        var formats = (settings.LocalArtworkFormat ?? "jpg")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(format => format.ToLowerInvariant());
        return formats.Contains("jpg");
    }

    /// <summary>
    /// Get track download URL using media API (fallback method)
    /// </summary>
    private async Task<TrackDownloadUrlResolution?> GetTrackDownloadUrlAsync(Track track, int format, CancellationToken cancellationToken, bool allowPublicApiFallback = true)
    {
        try
        {
            if (string.IsNullOrEmpty(track.TrackToken))
            {
                _logger.LogError("Track {TrackId} has no track token", track.Id);
                return await TryResolveDownloadUrlAsync(track, cancellationToken, allowPublicApiFallback);
            }

            var formatString = ResolveDownloadFormatName(format);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Getting download URL for track {TrackId} with format {Format} ({FormatString})",
                    track.Id, format, formatString);            }

            var deezerClient = await RequireAuthenticatedClientAsync();
            var mediaResult = await ResolveMediaResultWithTokenRefreshAsync(track, deezerClient, formatString);
            var downloadUrl = mediaResult.Url;
            if (string.IsNullOrEmpty(downloadUrl) && mediaResult.ErrorCode == 2002)
            {
                _logger.LogWarning("Track {TrackId} is geolocked for format {Format}", track.Id, formatString);
                return await TryResolveDownloadUrlAsync(track, cancellationToken, allowPublicApiFallback);
            }

            if (string.IsNullOrEmpty(downloadUrl))
            {
                var cryptedFallbackUrl = TryBuildCryptedFallbackUrl(track, format, formatString);
                return string.IsNullOrEmpty(cryptedFallbackUrl)
                    ? await TryResolveDownloadUrlAsync(track, cancellationToken, allowPublicApiFallback)
                    : new TrackDownloadUrlResolution(cryptedFallbackUrl, null, null);
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Got download URL for track {TrackId}: {Url}", track.Id, downloadUrl);            }
            return new TrackDownloadUrlResolution(downloadUrl, null, null);
        }
        catch (DownloadException ex) when (ex.ErrorId is "notAuthenticated" or "downloadUrlError")
        {
            var zarzResolution = await TryResolveDownloadUrlAsync(track, cancellationToken, allowPublicApiFallback);
            if (zarzResolution is not null) return zarzResolution;
            throw;
        }
        catch (DownloadException)
        {
            throw; // Re-throw download exceptions as-is
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to get download URL for track {TrackId}", track.Id);
            var zarzResolution = await TryResolveDownloadUrlAsync(track, cancellationToken, allowPublicApiFallback);
            if (zarzResolution is not null) return zarzResolution;
            throw new DownloadException($"Failed to get download URL: {ex.Message}", "downloadUrlError");
        }
    }

    private static string ResolveDownloadFormatName(int format)
    {
        return format switch
        {
            9 => "FLAC",
            3 => "MP3_320",
            1 => "MP3_128",
            8 => "MP3_128",
            13 => "MP4_RA3",
            14 => "MP4_RA2",
            15 => "MP4_RA1",
            _ => "MP3_128"
        };
    }

    private async Task<DeezerClient> RequireAuthenticatedClientAsync()
    {
        var deezerClient = await _authenticatedDeezerService.GetAuthenticatedClientAsync();
        if (deezerClient == null)
        {
            throw new DownloadException("Deezer client not authenticated", "notAuthenticated");
        }

        return deezerClient;
    }

    private async Task<DeezSpoTag.Integrations.Deezer.DeezerMediaResult> ResolveMediaResultWithTokenRefreshAsync(
        Track track,
        DeezerClient deezerClient,
        string formatString)
    {
        var mediaResult = await deezerClient.GetTrackUrlWithStatusAsync(track.TrackToken, formatString);
        if (!string.IsNullOrEmpty(mediaResult.Url) || mediaResult.ErrorCode != 2001)
        {
            return mediaResult;
        }

        var refreshed = await RefreshTrackTokenAsync(track, deezerClient);
        if (!refreshed)
        {
            return mediaResult;
        }

        return await deezerClient.GetTrackUrlWithStatusAsync(track.TrackToken, formatString);
    }

    private string? TryBuildCryptedFallbackUrl(Track track, int format, string formatString)
    {
        if (!string.IsNullOrEmpty(track.MD5) && !string.IsNullOrEmpty(track.MediaVersion))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Falling back to crypted URL for track {TrackId} format {Format}", track.Id, formatString);
            }

            return CryptoService.GenerateCryptedStreamUrl(track.Id, track.MD5, track.MediaVersion, format.ToString());
        }

        _logger.LogWarning("No download URL returned for track {TrackId} with format {Format}", track.Id, formatString);
        return null;
    }

    private async Task<bool> RefreshTrackTokenAsync(Track track, DeezerClient deezerClient)
    {
        return await TrackTokenRefreshHelper.RefreshTrackTokenAsync(
            track,
            deezerClient,
            _logger,
            includeFileSizes: true);
    }

    /// <summary>
    /// Stream track to file with decryption (used by queue engine processors)
    /// </summary>
    public async Task StreamTrackToFileAsync(
        string downloadUrl,
        string writePath,
        Track track,
        DownloadObject downloadObject,
        DeezSpoTagSettings settings,
        IDownloadListener? listener,
        CancellationToken cancellationToken = default,
        bool? isCryptedOverride = null)
    {
        await _streamProcessor.StreamTrackAsync(
            writePath,
            track,
            downloadUrl,
            downloadObject,
            listener,
            new DecryptionStreamProcessor.StreamTrackRetryPolicy(
                settings.MaxRetries,
                settings.RetryDelaySeconds,
                settings.RetryDelayIncrease),
            cancellationToken: cancellationToken,
            isCryptedOverride: isCryptedOverride);
    }

    private async Task EnsureLyricsForTaggingAsync(
        Track track,
        DeezSpoTagSettings settings,
        TagSettings tagSettings,
        CancellationToken cancellationToken)
    {
        if (!LyricsSettingsPolicy.CanFetchLyrics(settings))
        {
            return;
        }

        if (ShouldSkipLyricsTagHydration(track, tagSettings))
        {
            return;
        }

        try
        {
            var lyricsSettings = BuildLyricsResolveSettings(settings, tagSettings);
            var lyrics = await _lyricsService.ResolveLyricsAsync(track, lyricsSettings, cancellationToken);
            if (lyrics == null || !string.IsNullOrWhiteSpace(lyrics.ErrorMessage))
            {
                return;
            }

            ApplyLyricsForTagging(track, tagSettings, lyrics, settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed pre-tag lyrics hydration for track {TrackId}", track.Id);            }
        }
    }

    private static bool ShouldSkipLyricsTagHydration(
        Track track,
        TagSettings tagSettings)
    {
        if (!tagSettings.Lyrics && !tagSettings.SyncedLyrics)
        {
            return true;
        }

        return HasRequiredLyricsAlready(track, tagSettings);
    }

    private static bool HasRequiredLyricsAlready(Track track, TagSettings tagSettings)
    {
        var hasUnsynced = !string.IsNullOrWhiteSpace(track.Lyrics?.Unsync);
        var hasSynced = !string.IsNullOrWhiteSpace(track.Lyrics?.Sync) || (track.Lyrics?.SyncID3?.Count ?? 0) > 0;
        return (!tagSettings.Lyrics || hasUnsynced) && (!tagSettings.SyncedLyrics || hasSynced);
    }

    private static void ApplyLyricsForTagging(Track track, TagSettings tagSettings, LyricsBase lyrics, DeezSpoTagSettings settings)
    {
        track.Lyrics ??= new Lyrics(track.LyricsId ?? "0");

        if (tagSettings.Lyrics && !string.IsNullOrWhiteSpace(lyrics.UnsyncedLyrics))
        {
            track.Lyrics.Unsync = lyrics.UnsyncedLyrics;
        }

        if (!tagSettings.SyncedLyrics || !lyrics.IsSynced())
        {
            return;
        }

        var timingPreference = LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc);
        var enhancedSync = LrcTimingModes.ImpliesEnhanced(timingPreference)
            ? lyrics.GenerateEnhancedLrcContent(track.Title, track.MainArtist?.Name, track.Album?.Title)
            : string.Empty;
        if (!string.IsNullOrEmpty(enhancedSync))
        {
            track.Lyrics.Sync = enhancedSync;
        }
        else if (timingPreference != LrcTimingModes.WordEnhanced)
        {
            track.Lyrics.Sync = lyrics.GenerateLrcContent(track.Title, track.MainArtist?.Name, track.Album?.Title);
        }
        var syncedLines = lyrics.SyncedLyrics?
            .Where(line => line != null && line.IsValid())
            .Select(line => new SyncLyric
            {
                Timestamp = Math.Max(0, line.Milliseconds),
                Text = line.Text ?? string.Empty
            })
            .ToList();

        if (syncedLines?.Count > 0)
        {
            track.Lyrics.SyncID3 = syncedLines;
        }
    }

    private static DeezSpoTagSettings BuildLyricsResolveSettings(DeezSpoTagSettings settings, TagSettings tagSettings)
    {
        return LyricsResolveSettingsBuilder.Build(settings, tagSettings);
    }

    private static void MergePublicTrackMetadata(Track track, DeezSpoTag.Core.Models.Deezer.ApiTrack apiTrack)
    {
        MergePublicTrackCoreMetadata(track, apiTrack);
        MergePublicTrackFlags(track, apiTrack);
        MergePublicTrackExtraMetadata(track, apiTrack);
    }

    private static void MergePublicTrackCoreMetadata(Track track, DeezSpoTag.Core.Models.Deezer.ApiTrack apiTrack)
    {
        if (string.IsNullOrWhiteSpace(track.Title) && !string.IsNullOrWhiteSpace(apiTrack.Title))
        {
            track.Title = apiTrack.Title;
        }

        if (track.Duration <= 0 && apiTrack.Duration > 0)
        {
            track.Duration = apiTrack.Duration;
        }

        if (track.TrackNumber <= 0 && apiTrack.TrackPosition > 0)
        {
            track.TrackNumber = apiTrack.TrackPosition;
        }

        if (track.DiscNumber <= 0 && apiTrack.DiskNumber > 0)
        {
            track.DiscNumber = apiTrack.DiskNumber;
        }
    }

    private static void MergePublicTrackFlags(Track track, DeezSpoTag.Core.Models.Deezer.ApiTrack apiTrack)
    {
        if (!track.Explicit && (apiTrack.ExplicitLyrics || apiTrack.ExplicitContentLyrics == 1))
        {
            track.Explicit = true;
        }

        if (track.Bpm <= 0 && apiTrack.Bpm > 0)
        {
            track.Bpm = apiTrack.Bpm;
        }

        if (track.Rank <= 0 && apiTrack.Rank > 0)
        {
            track.Rank = apiTrack.Rank;
        }

        if (Math.Abs(track.Gain) <= double.Epsilon && Math.Abs(apiTrack.Gain) > double.Epsilon)
        {
            track.Gain = apiTrack.Gain;
        }
    }

    private static void MergePublicTrackExtraMetadata(Track track, DeezSpoTag.Core.Models.Deezer.ApiTrack apiTrack)
    {
        if (string.IsNullOrWhiteSpace(track.ISRC) && !string.IsNullOrWhiteSpace(apiTrack.Isrc))
        {
            track.ISRC = apiTrack.Isrc;
        }

        if (string.IsNullOrWhiteSpace(track.Copyright) && !string.IsNullOrWhiteSpace(apiTrack.Copyright))
        {
            track.Copyright = apiTrack.Copyright;
        }

        if (string.IsNullOrWhiteSpace(track.PhysicalReleaseDate) && !string.IsNullOrWhiteSpace(apiTrack.PhysicalReleaseDate))
        {
            track.PhysicalReleaseDate = apiTrack.PhysicalReleaseDate;
        }

        if (string.IsNullOrWhiteSpace(track.LyricsId) && !string.IsNullOrWhiteSpace(apiTrack.LyricsId))
        {
            track.LyricsId = apiTrack.LyricsId;
        }
    }

    private static void MergePublicAlbumMetadata(Album album, DeezSpoTag.Core.Models.Deezer.ApiAlbum apiAlbum)
    {
        album.Title = string.IsNullOrWhiteSpace(album.Title) ? apiAlbum.Title : album.Title;
        if (string.IsNullOrWhiteSpace(album.Label) && !string.IsNullOrWhiteSpace(apiAlbum.Label))
        {
            album.Label = apiAlbum.Label;
        }

        if (string.IsNullOrWhiteSpace(album.Barcode) && !string.IsNullOrWhiteSpace(apiAlbum.Upc))
        {
            album.Barcode = apiAlbum.Upc;
        }

        if (string.IsNullOrWhiteSpace(album.RecordType) && !string.IsNullOrWhiteSpace(apiAlbum.RecordType))
        {
            album.RecordType = apiAlbum.RecordType;
        }

        if (album.TrackTotal <= 0 && apiAlbum.NbTracks is > 0)
        {
            album.TrackTotal = apiAlbum.NbTracks.Value;
        }

        if ((!album.DiscTotal.HasValue || album.DiscTotal.Value <= 0) && apiAlbum.NbDisk is > 0)
        {
            album.DiscTotal = apiAlbum.NbDisk.Value;
        }

        if (string.IsNullOrWhiteSpace(album.Copyright) && !string.IsNullOrWhiteSpace(apiAlbum.Copyright))
        {
            album.Copyright = apiAlbum.Copyright;
        }
    }

    private static void ApplyAlbumCoverIfMissing(Album album, string? md5Image)
    {
        if (string.IsNullOrWhiteSpace(md5Image)
            || (album.Pic != null && !string.IsNullOrWhiteSpace(album.Pic.Md5)))
        {
            return;
        }

        album.Pic = new Picture(md5Image, "cover");
        album.Md5Image = md5Image;
    }

    private static void MergeAlbumGenres(Album album, DeezSpoTag.Core.Models.Deezer.ApiAlbum apiAlbum)
    {
        if (apiAlbum.Genres?.Data is not { Count: > 0 })
        {
            return;
        }

        var incomingGenres = GenreTagAliasNormalizer.DedupeValues(apiAlbum.Genres.Data
            .Select(genre => genre.Name)
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name)), BlockedGenres);
        if (incomingGenres.Count == 0)
        {
            return;
        }

        if (album.Genre is not { Count: > 0 })
        {
            album.Genre = incomingGenres;
            return;
        }

        album.Genre = GenreTagAliasNormalizer.DedupeValues(album.Genre.Concat(incomingGenres), BlockedGenres);
    }

    private static void TryApplyAlbumReleaseDate(Album album, string? releaseDateText)
    {
        if (string.IsNullOrWhiteSpace(releaseDateText)
            || album.Date == null
            || !DateTime.TryParse(releaseDateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var releaseDate))
        {
            return;
        }

        album.Date.Day = releaseDate.Day.ToString("D2");
        album.Date.Month = releaseDate.Month.ToString("D2");
        album.Date.Year = releaseDate.Year.ToString();
        album.Date.FixDayMonth();
    }

    private static void MergeAlbumMainArtist(Album album, DeezSpoTag.Core.Models.Deezer.ApiArtist? apiArtist)
    {
        if (apiArtist == null || string.IsNullOrWhiteSpace(apiArtist.Name))
        {
            return;
        }

        if (album.MainArtist == null || string.IsNullOrWhiteSpace(album.MainArtist.Name))
        {
            album.MainArtist = new Artist(apiArtist.Id, apiArtist.Name);
        }

        if (!string.IsNullOrWhiteSpace(apiArtist.Md5Image)
            && string.IsNullOrWhiteSpace(album.MainArtist.Pic?.Md5))
        {
            album.MainArtist.Pic = new Picture(apiArtist.Md5Image, ArtistType);
        }

        if (!album.Artist.TryGetValue("Main", out var mainArtists))
        {
            mainArtists = new List<string>();
            album.Artist["Main"] = mainArtists;
        }

        if (mainArtists.Count == 0)
        {
            mainArtists.Add(album.MainArtist.Name);
        }

        if (album.Artists is not { Count: > 0 })
        {
            album.Artists = new List<string>(mainArtists);
            return;
        }

        if (!album.Artists.Contains(album.MainArtist.Name, StringComparer.OrdinalIgnoreCase))
        {
            album.Artists.Add(album.MainArtist.Name);
        }
    }
}
