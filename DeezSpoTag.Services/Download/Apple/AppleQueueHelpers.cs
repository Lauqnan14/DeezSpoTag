using System.Net.Http;
using System.Net;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Linq;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Apple;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Apple;

public static class AppleQueueHelpers
{
    private static readonly string[] ArtworkSearchBuckets = ["songs", "albums"];

    public sealed class AppleCatalogCoverLookup
    {
        public string? AppleId { get; init; }
        public string? Title { get; init; }
        public string? Artist { get; init; }
        public string? Album { get; init; }
        public string Storefront { get; init; } = "us";
        public int Size { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public sealed class AppleArtworkDownloadRequest
    {
        public string RawUrl { get; init; } = string.Empty;
        public string OutputPath { get; init; } = string.Empty;
        public DeezSpoTagSettings Settings { get; init; } = new();
        public int Size { get; init; }
        public string Overwrite { get; init; } = "overwrite";
        public bool PreferMaxQuality { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public sealed class AnimatedArtworkSaveRequest
    {
        public string? AppleId { get; init; }
        public string? Artist { get; init; }
        public string? Album { get; init; }
        public string? BaseFileName { get; init; }
        public string Storefront { get; init; } = "us";
        public int MaxResolution { get; init; }
        public string OutputDir { get; init; } = string.Empty;
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public string? CollectionType { get; init; }
        public string? CollectionId { get; init; }
        public IReadOnlyCollection<string>? OutputFormats { get; init; }
        public bool RenameExistingArtwork { get; init; }
        public bool OverwriteExisting { get; init; }
        public bool RemoveOldArtwork { get; init; }
        public string? SquareFileName { get; init; }
        public string? TallFileName { get; init; }
        public int MaxSizeMb { get; init; } = DefaultAnimatedArtworkMaxSizeMb;
        public bool SaveSquareVariant { get; init; } = true;
        public bool SaveTallVariant { get; init; } = true;
    }

    public sealed record AnimatedArtworkSaveResult(
        IReadOnlyList<string> Paths,
        string Status,
        string Message);

    private sealed class AnimatedArtworkResolveRequest
    {
        public string? AppleId { get; init; }
        public string? Artist { get; init; }
        public string? Album { get; init; }
        public string Storefront { get; init; } = "us";
        public int MaxResolution { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public string? CollectionType { get; init; }
        public string? CollectionId { get; init; }
    }

    private sealed class CollectionMotionResolveRequest
    {
        public string CollectionType { get; init; } = string.Empty;
        public string CollectionId { get; init; } = string.Empty;
        public string Storefront { get; init; } = "us";
        public int MaxResolution { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    private sealed class CollectionMotionCacheRequest
    {
        public string? CollectionType { get; init; }
        public string? CollectionId { get; init; }
        public string Storefront { get; init; } = "us";
        public int MaxResolution { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    private sealed class AnimatedArtworkFromSongRequest
    {
        public string SongId { get; init; } = string.Empty;
        public string? ExpectedArtist { get; init; }
        public string? ExpectedAlbum { get; init; }
        public string Storefront { get; init; } = "us";
        public int MaxResolution { get; init; }
        public ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    private const string DefaultArtworkFormat = "jpg";
    private const string DefaultLanguage = "en-US";

    /// <summary>
    /// Size requested for artist artwork. Artist images are always fetched at the largest size the
    /// provider serves, independently of the album artwork size settings: the CDN clamps a request
    /// above the largest real asset, so this yields the highest quality available rather than an
    /// upscaled original.
    /// </summary>
    public const int ArtistArtworkSize = 5000;
    public const int DefaultAnimatedArtworkMaxSizeMb = 10;
    private const string AnimatedArtworkMp4 = "mp4";
    private const string AnimatedArtworkWebp = "webp";
    private const string AnimatedArtworkGif = "gif";
    private const string AnimatedArtworkSquareVariant = "square";
    private const string AnimatedArtworkTallVariant = "tall";
    private const int AnimatedArtworkEncodeDurationSeconds = 6;
    private const int AnimatedArtworkMaxFps = 12;
    // The configured size budget is a hard cap and a quality target: an output must never
    // exceed it, and the encoder knob (WebP quality / MP4 CRF / GIF fps) is searched toward
    // the largest output that still fits — predicted from the first oversize probe's size
    // and refined by interpolation — so typical conversions land just under the budget
    // with a few encodes instead of a coarse fixed ladder or a long bisection.
    private const int AnimatedArtworkWebpQualityFloor = 45;
    private const int AnimatedArtworkWebpQualityGranularity = 6;
    private const int AnimatedArtworkGifFpsFloor = 2;
    private const int AnimatedArtworkGifFpsGranularity = 1;
    private const int AnimatedArtworkMp4CrfSpan = 18;
    private const int AnimatedArtworkMp4CrfGranularity = 2;
    private const int AnimatedArtworkMaxEncodeProbes = 20;
    private const int AnimatedArtworkMaxProbesPerRung = 4;

    // Probes held in reserve so the search always reaches the final (emergency) ladder
    // rung with probes to spare, instead of the global cap being drained by earlier
    // rungs and leaving no fitting output at all.
    private const int AnimatedArtworkEmergencyProbeReserve = 2;
    private const double AnimatedArtworkTargetBudgetFraction = 0.98;
    private const double AnimatedArtworkAcceptableBudgetFraction = 0.95;
    // Retained only so stale markers written by older builds are cleaned up; a marker no
    // longer legitimises an oversize output.
    private const string AnimatedArtworkBudgetMarkerSuffix = "size-budget";
    // Budget searches reuse a one-time intermediate of the source instead of re-fetching it
    // on every probe. A stream copy is preferred (network/disk bound, negligible CPU on
    // low-power NAS hosts); the CRF12 re-encode below is only a fallback for sources that
    // cannot be remuxed by copying.
    private const int AnimatedArtworkIntermediateCrf = 12;
    private const int AnimatedArtworkMaxIntermediateEntries = 4;
    // Two concurrent ffmpeg processes keep a multi-core NAS busy without starving the
    // rest of the app (deliberately fixed, not user-configurable).
    private const int AnimatedArtworkFfmpegMaxConcurrency = 2;
    private const string ResultsKey = "results";
    private const string ArtistNameKey = "artistName";
    private const string AttributesKey = "attributes";
    private const string AlbumNameKey = "albumName";
    private const string VideoType = "video";
    private const string UnknownValue = "Unknown";
    private const string RawItunesArtworkMarker = "#deezspotag-itunes-raw";
    private static readonly MemoryCache AppleArtworkCache = new(new MemoryCacheOptions { SizeLimit = 512 });
    private static readonly ConcurrentDictionary<string, Lazy<Task<AnimatedArtworkUrls?>>> AnimatedArtworkLookups =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> AnimatedArtworkConversions =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim AnimatedArtworkFfmpegGate = new(AnimatedArtworkFfmpegMaxConcurrency, AnimatedArtworkFfmpegMaxConcurrency);
    private static readonly TimeSpan AnimatedArtworkFfmpegTimeout = TimeSpan.FromMinutes(5);
    private static readonly object AnimatedArtworkIntermediateLock = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<AnimatedArtworkIntermediateEntry?>>> AnimatedArtworkIntermediates =
        new(StringComparer.Ordinal);
    private static readonly string? FfmpegExecutable = ResolveExecutablePath(
        OperatingSystem.IsWindows()
            ? new[] { "ffmpeg.exe" }
            : new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/bin/ffmpeg" });
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static Match MatchWithTimeout(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Regex.Match(input, pattern, options, RegexTimeout);
    private static string[] SplitWithTimeout(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Regex.Split(input, pattern, options, RegexTimeout);
    private static string ReplaceWithTimeout(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
        => Regex.Replace(input, pattern, replacement, options, RegexTimeout);

    public static async Task<string?> ResolveAppleCoverFromCatalogAsync(
        AppleMusicCatalogService appleCatalog,
        AppleCatalogCoverLookup request,
        CancellationToken cancellationToken)
    {
        var appleId = request.AppleId;
        var title = request.Title;
        var artist = request.Artist;
        var album = request.Album;
        var storefront = request.Storefront;
        var size = request.Size;
        var logger = request.Logger;

        if (!string.IsNullOrWhiteSpace(appleId))
        {
            try
            {
                using var doc = await appleCatalog.GetSongAsync(appleId, storefront, DefaultLanguage, cancellationToken);
                var cover = TryExtractArtwork(doc.RootElement, artist, album, size);
                if (!string.IsNullOrWhiteSpace(cover))
                {
                    return cover;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Apple catalog cover lookup failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));                }
            }
        }

        var termParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(artist))
        {
            termParts.Add(artist);
        }
        if (!string.IsNullOrWhiteSpace(album))
        {
            termParts.Add(album);
        }
        if (termParts.Count == 0 && !string.IsNullOrWhiteSpace(title))
        {
            termParts.Add(title);
        }

        if (termParts.Count == 0)
        {
            return null;
        }

        var term = string.Join(" ", termParts);
        try
        {
            using var doc = await appleCatalog.SearchAsync(
                term,
                limit: 5,
                storefront: storefront,
                language: DefaultLanguage,
                cancellationToken,
                new AppleMusicCatalogService.AppleSearchOptions(TypesOverride: "songs,albums"));
            var cover = TryExtractArtwork(doc.RootElement, artist, album, size);
            return string.IsNullOrWhiteSpace(cover) ? null : cover;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Apple catalog cover search failed.");
        }

        return null;
    }

    public static async Task<string?> ResolveAppleCollectionCoverFromCatalogAsync(
        AppleMusicCatalogService appleCatalog,
        string collectionType,
        string collectionId,
        string storefront,
        int size,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(collectionType) || string.IsNullOrWhiteSpace(collectionId))
        {
            return null;
        }

        try
        {
            using var document = collectionType.Trim().ToLowerInvariant() switch
            {
                "album" => await appleCatalog.GetAlbumAsync(collectionId, storefront, DefaultLanguage, cancellationToken),
                "playlist" => await appleCatalog.GetPlaylistAsync(collectionId, storefront, DefaultLanguage, cancellationToken),
                "station" => await appleCatalog.GetStationAsync(collectionId, storefront, DefaultLanguage, cancellationToken),
                _ => null
            };
            if (document == null
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0
                || !data[0].TryGetProperty(AttributesKey, out var attributes)
                || attributes.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var artworkUrl = TryExtractArtworkFromAttrs(attributes, size);
            if (!string.IsNullOrWhiteSpace(artworkUrl))
            {
                try
                {
                    await AppleAnimatedArtworkCache.SaveStaticArtworkUrlAsync(
                        collectionType.Trim().ToLowerInvariant(),
                        collectionId,
                        storefront,
                        artworkUrl,
                        cancellationToken);
                }
                catch (Exception cacheException) when (cacheException is not OperationCanceledException)
                {
                    logger.LogDebug(cacheException, "Persistent Apple collection still-artwork cache write failed.");
                }
            }

            return artworkUrl;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Apple collection cover lookup failed for {CollectionType}:{CollectionId}.",
                    LogSanitizer.OneLine(collectionType),
                    LogSanitizer.OneLine(collectionId));
            }
            return null;
        }
    }

    public static async Task<string?> ResolveAppleCoverAsync(
        IHttpClientFactory httpClientFactory,
        string? title,
        string? artist,
        string? album,
        int size,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var lookup = BuildItunesLookupContext(title, artist, album);
        if (lookup == null)
        {
            return null;
        }

        var cacheKey = $"itunes:cover:{lookup.Term}:{size}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(lookup.Term)}&entity=album&limit=5";

        try
        {
            var client = httpClientFactory.CreateClient();
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!doc.RootElement.TryGetProperty(ResultsKey, out var results) || results.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }

            var selectedRaw = SelectItunesArtworkRaw(results, lookup.NormalizedArtist, lookup.NormalizedAlbum, lookup.AlbumRequested);
            if (string.IsNullOrWhiteSpace(selectedRaw))
            {
                return null;
            }

            var normalized = NormalizeArtworkUrl(selectedRaw, size);
            CacheArtworkValue(cacheKey, normalized, TimeSpan.FromHours(1));
            return normalized;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Apple cover lookup failed.");
        }

        return null;
    }

    private static string? TryExtractArtwork(System.Text.Json.JsonElement root, string? artist, string? album, int size)
    {
        if (!root.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != System.Text.Json.JsonValueKind.Array || dataArr.GetArrayLength() == 0)
        {
            if (root.TryGetProperty(ResultsKey, out var results)
                && results.ValueKind == System.Text.Json.JsonValueKind.Object
                && TryExtractArtworkFromSearch(results, artist, album, size, out var result))
            {
                return result;
            }
            return null;
        }

        var entry = dataArr[0];
        if (!entry.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        var candidateArtist = TryReadItunesString(attrs, ArtistNameKey);
        var candidateAlbum = TryReadItunesString(attrs, AlbumNameKey)
            ?? TryReadItunesString(attrs, "name");
        if (ShouldRejectArtworkCandidate(artist, album, candidateArtist, candidateAlbum))
        {
            return null;
        }

        return TryExtractArtworkFromAttrs(attrs, size);
    }

    /// <summary>
    /// Artist-image lookup. Unlike <see cref="TryExtractArtwork"/> this never falls back to the
    /// song or album artwork buckets: an artist without a portrait must report a miss so the
    /// configured artist artwork fallback order can try the next provider.
    /// </summary>
    private static string? TryExtractArtistArtwork(System.Text.Json.JsonElement root, int size)
    {
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != System.Text.Json.JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
        {
            return null;
        }

        var entry = dataArr[0];
        return entry.TryGetProperty(AttributesKey, out var attrs)
               && attrs.ValueKind == System.Text.Json.JsonValueKind.Object
            ? TryExtractArtworkFromAttrs(attrs, size)
            : null;
    }

    private static bool TryExtractArtworkFromSearch(System.Text.Json.JsonElement results, string? artist, string? album, int size, out string? url)
    {
        url = null;
        var candidateUrl = ArtworkSearchBuckets
            .Select(key => TryExtractArtworkFromSearchBucket(results, key, artist, album, size, out var bucketUrl) ? bucketUrl : null)
            .FirstOrDefault(static bucketUrl => !string.IsNullOrWhiteSpace(bucketUrl));
        if (!string.IsNullOrWhiteSpace(candidateUrl))
        {
            url = candidateUrl;
            return true;
        }

        return false;
    }

    private static bool TryExtractArtworkFromSearchBucket(
        JsonElement results,
        string key,
        string? artist,
        string? album,
        int size,
        out string? url)
    {
        url = null;
        if (!results.TryGetProperty(key, out var bucket) || bucket.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!bucket.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
        {
            return false;
        }

        foreach (var entry in data.EnumerateArray())
        {
            if (!entry.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var candidateArtist = TryReadItunesString(attrs, ArtistNameKey);
            var candidateAlbum = TryReadItunesString(attrs, AlbumNameKey)
                ?? TryReadItunesString(attrs, "collectionName")
                ?? TryReadItunesString(attrs, "name");
            if (ShouldRejectArtworkCandidate(artist, album, candidateArtist, candidateAlbum))
            {
                continue;
            }

            url = TryExtractArtworkFromAttrs(attrs, size);
            if (!string.IsNullOrWhiteSpace(url))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldRejectArtworkCandidate(
        string? requestedArtist,
        string? requestedAlbum,
        string? candidateArtist,
        string? candidateAlbum)
    {
        if (ArtworkFallbackHelper.ShouldRejectCompilationArtworkCandidate(requestedAlbum, candidateAlbum))
        {
            return true;
        }

        if (ArtworkFallbackHelper.ShouldRejectAlbumArtworkCandidate(requestedAlbum, candidateAlbum))
        {
            return true;
        }

        var normalizedRequestedArtist = string.IsNullOrWhiteSpace(requestedArtist) ? string.Empty : NormalizeLookupToken(requestedArtist);
        var normalizedCandidateArtist = string.IsNullOrWhiteSpace(candidateArtist) ? string.Empty : NormalizeLookupToken(candidateArtist);
        if (!string.IsNullOrWhiteSpace(normalizedRequestedArtist)
            && !string.IsNullOrWhiteSpace(normalizedCandidateArtist)
            && !IsLikelySameArtist(normalizedRequestedArtist, normalizedCandidateArtist))
        {
            return true;
        }

        return false;
    }

    private static string ExtractArtworkUrl(System.Text.Json.JsonElement attrs)
    {
        if (!attrs.TryGetProperty("artwork", out var art) || art.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!art.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return string.Empty;
        }

        var raw = urlEl.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw;
    }

    private static string? TryExtractArtworkFromAttrs(System.Text.Json.JsonElement attrs, int size)
    {
        var raw = ExtractArtworkUrl(attrs);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sizeText = $"{size}x{size}";
        return BuildAppleArtworkUrl(raw, sizeText, size, size, DefaultArtworkFormat);
    }

    public static async Task<string?> ResolveAppleArtistImageAsync(
        AppleMusicCatalogService appleCatalog,
        string artist,
        string storefront,
        int size,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var cacheKey = $"apple:artist-image:{storefront}:{artist}:{size}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        using var doc = await appleCatalog.SearchAsync(
            artist,
            limit: 5,
            storefront: storefront,
            language: DefaultLanguage,
            cancellationToken,
            new AppleMusicCatalogService.AppleSearchOptions(TypesOverride: "artists"));

        if (!doc.RootElement.TryGetProperty(ResultsKey, out var results) || results.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        if (!results.TryGetProperty("artists", out var artists) || artists.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        if (!artists.TryGetProperty("data", out var data) || data.ValueKind != System.Text.Json.JsonValueKind.Array || data.GetArrayLength() == 0)
        {
            return null;
        }

        var resolved = TryResolveAppleArtistArtwork(data, artist, size);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            AppleArtworkCache.Set(cacheKey, resolved, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2),
                Size = 1
            });
        }

        return resolved;
    }

    public static async Task<string?> ResolveAppleArtistImageByIdAsync(
        AppleMusicCatalogService appleCatalog,
        string? artistId,
        string storefront,
        int size,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artistId))
        {
            return null;
        }

        var cacheKey = $"apple:artist-image-id:{storefront}:{artistId}:{size}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        using var doc = await appleCatalog.GetArtistAsync(artistId, storefront, DefaultLanguage, cancellationToken);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            return null;
        }

        var entry = data[0];
        if (!entry.TryGetProperty(AttributesKey, out var attributes)
            || attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var resolved = TryExtractArtworkFromAttrs(attributes, size);
        if (!string.IsNullOrWhiteSpace(resolved) && IsLikelyUsableItunesArtistPageArtwork(resolved))
        {
            CacheArtistArtwork(cacheKey, resolved);
            return resolved;
        }

        return null;
    }

    private static string? TryResolveAppleArtistArtwork(JsonElement data, string artist, int size)
    {
        var normalizedArtist = NormalizeLookupToken(artist);

        foreach (var entry in data.EnumerateArray())
        {
            if (!entry.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var artwork = TryExtractArtworkFromAttrs(attrs, size);
            if (string.IsNullOrWhiteSpace(artwork))
            {
                continue;
            }

            var candidateName = TryReadItunesString(attrs, "name")
                ?? TryReadItunesString(attrs, ArtistNameKey);
            if (!string.IsNullOrWhiteSpace(candidateName)
                && IsExactArtistIdentity(normalizedArtist, NormalizeLookupToken(candidateName)))
            {
                return artwork;
            }
        }

        return null;
    }

    public static async Task<string?> ResolveItunesArtistImageAsync(
        IHttpClientFactory httpClientFactory,
        string? artist,
        int size,
        ILogger logger,
        CancellationToken cancellationToken,
        bool allowArtistPageScrape = true)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var normalizedArtist = NormalizeLookupToken(artist);
        var cacheKey = $"itunes:artist-image:{normalizedArtist}:{size}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(artist)}&entity=musicArtist&limit=10";
        try
        {
            var client = httpClientFactory.CreateClient();
            var pageArtwork = await TryResolveItunesArtistSearchPageArtworkAsync(
                client,
                url,
                normalizedArtist,
                size,
                allowArtistPageScrape,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(pageArtwork))
            {
                CacheArtistArtwork(cacheKey, pageArtwork);
                return pageArtwork;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "iTunes artist image lookup failed for {Artist}", artist);
            }
        }

        return null;
    }

    private static void CacheArtistArtwork(string cacheKey, string artworkUrl)
    {
        AppleArtworkCache.Set(cacheKey, artworkUrl, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
            Size = 1
        });
    }

    private static async Task<string?> TryResolveItunesArtistSearchPageArtworkAsync(
        HttpClient client,
        string searchUrl,
        string normalizedArtist,
        int size,
        bool allowArtistPageScrape,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(searchUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!doc.RootElement.TryGetProperty(ResultsKey, out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in results.EnumerateArray())
        {
            var searchArtwork = TryReadItunesString(entry, "artworkUrl100")
                ?? TryReadItunesString(entry, "artworkUrl60");
            if (!string.IsNullOrWhiteSpace(searchArtwork)
                && IsLikelyUsableItunesArtistPageArtwork(searchArtwork))
            {
                return NormalizeArtworkUrl(searchArtwork, size);
            }

            if (!allowArtistPageScrape
                || !TryResolveItunesArtistLink(entry, normalizedArtist, out var artistLinkUrl))
            {
                continue;
            }

            var pageArtwork = await TryResolveItunesArtistPageArtworkAsync(
                client,
                artistLinkUrl,
                size,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(pageArtwork))
            {
                return pageArtwork;
            }
        }

        return null;
    }

    private static bool TryResolveItunesArtistLink(
        JsonElement entry,
        string normalizedArtist,
        out string artistLinkUrl)
    {
        artistLinkUrl = string.Empty;
        var candidateArtist = TryReadItunesString(entry, ArtistNameKey);
        if (string.IsNullOrWhiteSpace(candidateArtist)
            || !IsExactArtistIdentity(normalizedArtist, NormalizeLookupToken(candidateArtist)))
        {
            return false;
        }

        artistLinkUrl = TryReadItunesString(entry, "artistLinkUrl") ?? string.Empty;
        return !string.IsNullOrWhiteSpace(artistLinkUrl);
    }

    private static async Task<string?> TryResolveItunesArtistPageArtworkAsync(
        HttpClient client,
        string artistLinkUrl,
        int size,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(artistLinkUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var ogImage = MatchWithTimeout(
            html,
            "<meta\\s+property=\"og:image\"\\s+content=\"(?<url>[^\"]+)\"",
            RegexOptions.IgnoreCase);
        var raw = ogImage.Success
            ? WebUtility.HtmlDecode(ogImage.Groups["url"].Value)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || !IsLikelyUsableItunesArtistPageArtwork(raw))
        {
            raw = TryExtractSquareAppleArtistPageArtwork(html, artistLinkUrl, raw);
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (raw.Contains("mzstatic.com", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("{w}", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("{h}", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeArtworkUrl(raw, size);
        }

        return raw;
    }

    private static string? TryExtractSquareAppleArtistPageArtwork(string html, string artistLinkUrl, string socialArtwork)
    {
        if (Uri.TryCreate(artistLinkUrl, UriKind.Absolute, out var artistUri))
        {
            var artistId = artistUri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            if (long.TryParse(artistId, out _))
            {
                try
                {
                    using var data = AppleMusicCatalogService.ParseBrowsePage(html);
                    var portrait = FindArtistPortrait(data.RootElement, artistId);
                    if (!string.IsNullOrWhiteSpace(portrait)) return portrait;
                }
                catch (JsonException) { /* Pages without structured artist data can still provide their own social image. */ }
            }
        }

        // Older pages expose a square rendition of the social portrait. Bind it to that exact
        // image asset; scanning unrelated artist cards is how another artist's face was selected.
        var separator = socialArtwork.LastIndexOf('/');
        return separator < 0
            ? null
            : TryFindMatchingSquareAppleArtistArtwork(html, socialArtwork[..(separator + 1)]);
    }

    private static string? TryFindMatchingSquareAppleArtistArtwork(string html, string socialAsset)
    {
        var matches = Regex.Matches(
            html,
            "https://[^\\\"'\\s]+/image/thumb/AMCArtistImages[^\\\"'\\s]+/(?<width>\\d{2,5})x(?<height>\\d{2,5})[^\\\"'\\s]*\\.(?:jpg|jpeg|png|webp)",
            RegexOptions.IgnoreCase,
            RegexTimeout);
        foreach (Match match in matches)
        {
            if (!WebUtility.HtmlDecode(match.Value).StartsWith(socialAsset, StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(match.Groups["width"].Value, out var width)
                || !int.TryParse(match.Groups["height"].Value, out var height)
                || width <= 0
                || height <= 0
                || Math.Max(width, height) / (double)Math.Min(width, height) > 1.01d)
            {
                continue;
            }

            return WebUtility.HtmlDecode(match.Value);
        }

        return null;
    }

    private static string? FindArtistPortrait(JsonElement node, string artistId)
        => node.ValueKind switch
        {
            JsonValueKind.Object => FindArtistPortraitInObject(node, artistId),
            JsonValueKind.Array => FindArtistPortraitInArray(node, artistId),
            _ => null
        };

    private static string? FindArtistPortraitInObject(JsonElement node, string artistId)
    {
        var portrait = TryReadArtistPortrait(node, artistId);
        if (!string.IsNullOrWhiteSpace(portrait))
        {
            return portrait;
        }

        foreach (var property in node.EnumerateObject())
        {
            portrait = FindArtistPortrait(property.Value, artistId);
            if (!string.IsNullOrWhiteSpace(portrait))
            {
                return portrait;
            }
        }

        return null;
    }

    private static string? TryReadArtistPortrait(JsonElement node, string artistId)
    {
        if (TryReadItunesString(node, "id") != artistId
            || !node.TryGetProperty("contentDescriptor", out var descriptor)
            || TryReadItunesString(descriptor, "kind") != "artist")
        {
            return null;
        }

        foreach (var property in new[] { "circleArtwork", "artwork" })
        {
            if (!node.TryGetProperty(property, out var artwork)) continue;
            if (artwork.TryGetProperty("dictionary", out var dictionary)) artwork = dictionary;
            var url = TryReadItunesString(artwork, "url");
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }

        return null;
    }

    private static string? FindArtistPortraitInArray(JsonElement node, string artistId)
    {
        foreach (var item in node.EnumerateArray())
        {
            var portrait = FindArtistPortrait(item, artistId);
            if (!string.IsNullOrWhiteSpace(portrait))
            {
                return portrait;
            }
        }

        return null;
    }

    private static bool IsLikelyUsableItunesArtistPageArtwork(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var match = MatchWithTimeout(
            rawUrl,
            @"/(?<width>\d{2,5})x(?<height>\d{2,5})(?<suffix>[a-z]{0,8})\.[a-z0-9]+(?:$|\?)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return true;
        }

        if (!int.TryParse(match.Groups["width"].Value, out var width)
            || !int.TryParse(match.Groups["height"].Value, out var height)
            || width <= 0
            || height <= 0)
        {
            return true;
        }

        var longer = Math.Max(width, height);
        var shorter = Math.Min(width, height);
        if (shorter == 0 || (longer / (double)shorter) > 1.1d)
        {
            return false;
        }

        var suffix = match.Groups["suffix"].Value;
        return !suffix.Contains("cw", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string?> ResolveAppleArtistImageFromSongAsync(
        AppleMusicCatalogService appleCatalog,
        string? appleSongId,
        string storefront,
        int size,
        ILogger logger,
        CancellationToken cancellationToken,
        bool allowAlbumArtwork = false)
    {
        if (string.IsNullOrWhiteSpace(appleSongId))
        {
            return null;
        }

        var cacheKey = $"apple:artist-image-song:{storefront}:{appleSongId}:{size}:{allowAlbumArtwork}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        try
        {
            using var songDoc = await appleCatalog.GetSongAsync(appleSongId, storefront, DefaultLanguage, cancellationToken);
            var artistId = TryExtractPrimaryArtistId(songDoc.RootElement);
            if (string.IsNullOrWhiteSpace(artistId))
            {
                return null;
            }

            using var artistDoc = await appleCatalog.GetArtistAsync(artistId, storefront, DefaultLanguage, cancellationToken);
            var resolved = allowAlbumArtwork
                ? TryExtractArtwork(artistDoc.RootElement, null, null, size)
                : TryExtractArtistArtwork(artistDoc.RootElement, size);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                return null;
            }

            AppleArtworkCache.Set(cacheKey, resolved, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2),
                Size = 1
            });
            return resolved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Apple artist image lookup via song failed for {AppleSongId}", LogSanitizer.OneLine(appleSongId));
            }
            return null;
        }
    }

    public static (int Width, int Height, string SizeText) GetAppleArtworkDimensions(DeezSpoTagSettings settings)
    {
        var sizeText = settings.AppleArtworkSizeText;
        if (!IsValidArtworkSizeText(sizeText))
        {
            var fallback = settings.AppleArtworkSize > 0 ? settings.AppleArtworkSize : 1200;
            return (fallback, fallback, $"{fallback}x{fallback}");
        }

        var parts = sizeText.Split('x', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var width = int.Parse(parts[0]);
        var height = int.Parse(parts[1]);
        return (width, height, sizeText);
    }

    private static string? TryExtractPrimaryArtistId(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
        {
            return null;
        }

        var entry = dataArr[0];
        if (!entry.TryGetProperty("relationships", out var relationships)
            || relationships.ValueKind != JsonValueKind.Object
            || !relationships.TryGetProperty("artists", out var artists)
            || artists.ValueKind != JsonValueKind.Object
            || !artists.TryGetProperty("data", out var artistData)
            || artistData.ValueKind != JsonValueKind.Array
            || artistData.GetArrayLength() == 0)
        {
            return null;
        }

        var primary = artistData[0];
        if (!primary.TryGetProperty("id", out var artistIdElement))
        {
            return null;
        }

        return artistIdElement.ValueKind == JsonValueKind.String
            ? artistIdElement.GetString()
            : artistIdElement.ToString();
    }

    public static int GetAppleArtworkSize(DeezSpoTagSettings settings)
        => GetAppleArtworkDimensions(settings).Width;

    public static string GetAppleArtworkFormat(DeezSpoTagSettings settings)
    {
        var formats = GetArtworkOutputFormats(settings);
        return formats.Count == 1 && formats[0] is "png" or "webp"
            ? formats[0]
            : DefaultArtworkFormat;
    }

    public static IReadOnlyList<string> GetArtworkOutputFormats(DeezSpoTagSettings settings)
    {
        var configured = (settings.LocalArtworkFormat ?? DefaultArtworkFormat)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static format => format.ToLowerInvariant())
            .Where(static format => format is "jpg" or "png" or "webp")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (configured.Count == 0)
        {
            configured.Add(DefaultArtworkFormat);
        }

        return configured;
    }

    public static string BuildAppleArtworkUrl(string raw, string sizeText, int width, int height, string format)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        var normalized = raw;
        if (format is "png" or "webp")
        {
            var match = MatchWithTimeout(normalized, @"\{w\}x\{h\}");
            if (match.Success)
            {
                var parts = SplitWithTimeout(normalized, @"\{w\}x\{h\}");
                if (parts.Length == 2)
                {
                    normalized = parts[0] + "{w}x{h}"
                        + ReplaceWithTimeout(parts[1], @"\.[a-z0-9]+(?=$|\?)", $".{format}", RegexOptions.IgnoreCase);
                }
            }
        }

        normalized = NormalizeArtworkUrl(normalized, sizeText, width, height);
        if (format is "png" or "webp")
        {
            normalized = ReplaceWithTimeout(normalized, @"\.[a-z0-9]+(?=$|\?)", $".{format}", RegexOptions.IgnoreCase);
        }

        if (string.Equals(format, "original", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Replace("is1-ssl.mzstatic.com/image/thumb", "a5.mzstatic.com/us/r1000/0", StringComparison.OrdinalIgnoreCase);
            var lastSlash = normalized.LastIndexOf('/');
            if (lastSlash > 0)
            {
                normalized = normalized[..lastSlash];
            }
        }

        return normalized;
    }

    public static string? BuildAppleArtworkFallbackUrl(string raw, string sizeText, int width, int height, string format)
    {
        if (string.Equals(format, "webp", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedWebpFallback = NormalizeArtworkUrl(raw, sizeText, width, height);
            return ReplaceWithTimeout(normalizedWebpFallback, @"\.[a-z0-9]+(?=$|\?)", ".jpg", RegexOptions.IgnoreCase);
        }

        if (!string.Equals(format, "original", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var extension = GetAppleArtworkExtension(raw, format);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = "jpg";
        }

        var normalized = NormalizeArtworkUrl(raw, sizeText, width, height);
        if (!normalized.EndsWith($".{extension}", StringComparison.OrdinalIgnoreCase))
        {
            normalized = ReplaceWithTimeout(normalized, @"\.[a-z0-9]+$", $".{extension}", RegexOptions.IgnoreCase);
        }

        return normalized;
    }

    public static string GetAppleArtworkExtension(string raw, string format)
    {
        if (format is "png" or "webp")
        {
            return format;
        }

        var match = MatchWithTimeout(raw ?? string.Empty, @"\.([a-zA-Z0-9]+)(?:$|\?)");
        if (match.Success)
        {
            return match.Groups[1].Value.ToLowerInvariant();
        }

        return "jpg";
    }

    public static async Task<string?> DownloadAppleArtworkAsync(
        ImageDownloader downloader,
        AppleArtworkDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var rawUrl = request.RawUrl;
        var outputPath = request.OutputPath;
        var settings = request.Settings;
        var size = request.Size;
        var overwrite = request.Overwrite;
        var preferMaxQuality = request.PreferMaxQuality;
        var logger = request.Logger;

        var isRawItunesArtwork = IsRawItunesArtworkUrl(rawUrl);
        var sourceUrl = StripRawItunesArtworkMarker(rawUrl);

        if (isRawItunesArtwork)
        {
            return await DownloadRawItunesArtworkAsync(
                downloader,
                request,
                sourceUrl,
                cancellationToken);
        }

        var (_, _, sizeText) = GetAppleArtworkDimensions(settings);
        var pathExtension = Path.GetExtension(outputPath)?.TrimStart('.').ToLowerInvariant();
        var format = pathExtension is "jpg" or "png" or "webp"
            ? pathExtension
            : GetAppleArtworkFormat(settings);
        var effectiveSizeText = size > 0 ? $"{size}x{size}" : sizeText;
        var url = BuildAppleArtworkUrl(sourceUrl, effectiveSizeText, size, size, format);

        var downloaded = await downloader.DownloadImageAsync(
            url,
            outputPath,
            overwrite,
            preferMaxQuality,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(downloaded))
        {
            return downloaded;
        }

        var fallbackUrl = BuildAppleArtworkFallbackUrl(sourceUrl, effectiveSizeText, size, size, format);
        if (!string.IsNullOrWhiteSpace(fallbackUrl))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Apple artwork fallback URL: {Url}", fallbackUrl);
            }
            return await downloader.DownloadImageAsync(
                fallbackUrl,
                outputPath,
                overwrite,
                preferMaxQuality,
                cancellationToken);
        }

        return null;
    }

    private static async Task<string?> DownloadRawItunesArtworkAsync(
        ImageDownloader downloader,
        AppleArtworkDownloadRequest request,
        string sourceUrl,
        CancellationToken cancellationToken)
    {
        var (preferredWidth, preferredHeight, preferredSizeText) = ResolveRawItunesArtworkDimensions(
            sourceUrl,
            request.Settings,
            request.Size,
            request.Logger);
        var requestedExtension = ResolveRequestedStillArtworkExtension(request.OutputPath);
        var preferredUrl = ApplyRequestedStillArtworkExtension(
            NormalizeArtworkUrl(sourceUrl, preferredSizeText, preferredWidth, preferredHeight),
            requestedExtension);
        var effectivePath = request.OutputPath;

        if (request.Logger.IsEnabled(LogLevel.Debug))
        {
            request.Logger.LogDebug(
                "Downloading iTunes artwork with configured size preference: {Url} (target: {Path})",
                LogSanitizer.OneLine(preferredUrl),
                LogSanitizer.OneLine(effectivePath));
        }

        return await downloader.DownloadImageAsync(
            preferredUrl,
            effectivePath,
            request.Overwrite,
            request.PreferMaxQuality,
            cancellationToken);
    }

    private static (int Width, int Height, string SizeText) ResolveRawItunesArtworkDimensions(
        string sourceUrl,
        DeezSpoTagSettings settings,
        int size,
        ILogger logger)
    {
        var (preferredWidth, preferredHeight, preferredSizeText) = GetAppleArtworkDimensions(settings);
        if (!ShouldPreserveRawArtworkSize(sourceUrl, out var sourceWidth, out var sourceHeight))
        {
            return (preferredWidth, preferredHeight, preferredSizeText);
        }

        var requestedWidth = size > 0 ? size : preferredWidth;
        var requestedHeight = size > 0 ? size : preferredHeight;
        var safeWidth = sourceWidth > 0 ? Math.Min(requestedWidth, sourceWidth) : requestedWidth;
        var safeHeight = sourceHeight > 0 ? Math.Min(requestedHeight, sourceHeight) : requestedHeight;
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Apple raw artwork uses presentation crop suffix; clamping requested size to {Width}x{Height} for {Url}",
                safeWidth,
                safeHeight,
                sourceUrl);
        }

        return (safeWidth, safeHeight, $"{safeWidth}x{safeHeight}");
    }

    private static string ResolveRequestedStillArtworkExtension(string outputPath)
    {
        var requestedExtension = Path.GetExtension(outputPath).TrimStart('.');
        return string.Equals(requestedExtension, "png", StringComparison.OrdinalIgnoreCase)
            ? "png"
            : DefaultArtworkFormat;
    }

    private static string ApplyRequestedStillArtworkExtension(string url, string extension)
    {
        var normalizedExtension = string.Equals(extension, "png", StringComparison.OrdinalIgnoreCase)
            ? "png"
            : DefaultArtworkFormat;
        var match = MatchWithTimeout(
            url ?? string.Empty,
            @"\.(?<extension>jpg|jpeg|png|webp)(?<query>\?.*)?$",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return url ?? string.Empty;
        }

        var extensionGroup = match.Groups["extension"];
        return string.Concat(
            url.AsSpan(0, extensionGroup.Index - 1),
            ".",
            normalizedExtension,
            url.AsSpan(extensionGroup.Index + extensionGroup.Length));
    }

    private static bool ShouldPreserveRawArtworkSize(string sourceUrl, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!TryExtractArtworkDimensionSuffix(sourceUrl, out var suffix, out var extractedWidth, out var extractedHeight))
        {
            return false;
        }

        width = extractedWidth;
        height = extractedHeight;

        // Apple "ac"/"cw" variants are presentation-style assets. Upscaling those to
        // 5000x5000 can produce mostly blank canvases with a tiny cropped corner.
        return suffix.Contains("ac", StringComparison.OrdinalIgnoreCase)
            || suffix.Contains("cw", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractArtworkDimensionSuffix(string sourceUrl, out string suffix, out int width, out int height)
    {
        suffix = string.Empty;
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return false;
        }

        var match = MatchWithTimeout(
            sourceUrl,
            @"/(?<width>\d{2,5})x(?<height>\d{2,5})(?<suffix>[a-z]{0,8})\.[a-z0-9]+(?:$|\?)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        _ = int.TryParse(match.Groups["width"].Value, out width);
        _ = int.TryParse(match.Groups["height"].Value, out height);
        suffix = match.Groups["suffix"].Value;
        return !string.IsNullOrWhiteSpace(suffix);
    }

    public static bool IsRawItunesArtworkUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (rawUrl.Contains(RawItunesArtworkMarker, StringComparison.Ordinal))
        {
            return true;
        }

        if (rawUrl.Contains("{w}", StringComparison.OrdinalIgnoreCase)
            || rawUrl.Contains("{h}", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Host.Contains("mzstatic.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.AbsolutePath.Contains("/source/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!uri.AbsolutePath.Contains("/image/thumb/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return MatchWithTimeout(
            uri.AbsolutePath,
            @"/\d{2,5}x\d{2,5}[a-z]{0,8}\.[a-zA-Z0-9]+$",
            RegexOptions.IgnoreCase).Success;
    }

    private static string StripRawItunesArtworkMarker(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return rawUrl;
        }

        var markerIndex = rawUrl.IndexOf(RawItunesArtworkMarker, StringComparison.Ordinal);
        return markerIndex >= 0
            ? rawUrl[..markerIndex]
            : rawUrl;
    }

    public static string NormalizeArtworkUrl(string raw, string sizeText, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        var updated = raw
            .Replace("{w}x{h}", sizeText, StringComparison.OrdinalIgnoreCase)
            .Replace("{w}", width.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{h}", height.ToString(), StringComparison.OrdinalIgnoreCase);

        updated = ReplaceWithTimeout(updated, @"w=\d+", $"w={width}", RegexOptions.IgnoreCase);
        updated = ReplaceWithTimeout(updated, @"h=\d+", $"h={height}", RegexOptions.IgnoreCase);
        updated = ReplaceWithTimeout(updated, @"/\d{2,5}x\d{2,5}", $"/{sizeText}");
        updated = ReplaceWithTimeout(updated, @"\d{2,5}x\d{2,5}bb", $"{sizeText}bb", RegexOptions.IgnoreCase);

        return updated;
    }

    public static string NormalizeArtworkUrl(string raw, int size)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        var sizeText = size.ToString();
        var sizePair = $"{size}x{size}";

        var updated = raw
            .Replace("{w}x{h}", sizePair, StringComparison.OrdinalIgnoreCase)
            .Replace("{w}", sizeText, StringComparison.OrdinalIgnoreCase)
            .Replace("{h}", sizeText, StringComparison.OrdinalIgnoreCase);

        updated = ReplaceWithTimeout(updated, @"w=\d+", $"w={sizeText}", RegexOptions.IgnoreCase);
        updated = ReplaceWithTimeout(updated, @"h=\d+", $"h={sizeText}", RegexOptions.IgnoreCase);
        updated = ReplaceWithTimeout(updated, @"/\d{2,5}x\d{2,5}", $"/{sizePair}");
        updated = ReplaceWithTimeout(updated, @"\d{2,5}x\d{2,5}bb", $"{sizePair}bb", RegexOptions.IgnoreCase);

        return updated;
    }

    private static bool IsValidArtworkSizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Split('x', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        return int.TryParse(parts[0], out var width)
            && int.TryParse(parts[1], out var height)
            && width > 0
            && height > 0;
    }

    private static string? TryReadItunesString(JsonElement item, string propertyName)
    {
        return item.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string NormalizeLookupToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value
            .ToLowerInvariant()
            .Replace("&", " and ", StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal);
        normalized = ReplaceWithTimeout(normalized, @"[^\p{L}\p{N}\s]+", " ");
        normalized = ReplaceWithTimeout(normalized, @"\s+", " ").Trim();
        return normalized;
    }

    private static bool IsLikelySameArtist(string expected, string candidate)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (string.Equals(expected, candidate, StringComparison.Ordinal))
        {
            return true;
        }

        return expected.Contains(candidate, StringComparison.Ordinal)
            || candidate.Contains(expected, StringComparison.Ordinal);
    }

    private static bool IsExactArtistIdentity(string expected, string candidate)
        => !string.IsNullOrWhiteSpace(expected)
           && !string.IsNullOrWhiteSpace(candidate)
           && string.Equals(expected, candidate, StringComparison.Ordinal);

    public static async Task<AnimatedArtworkSaveResult> SaveAnimatedArtworkAsync(
        AppleMusicCatalogService appleCatalog,
        IHttpClientFactory httpClientFactory,
        AnimatedArtworkSaveRequest request,
        CancellationToken cancellationToken)
    {
        var outputDir = request.OutputDir;
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return new AnimatedArtworkSaveResult(
                Array.Empty<string>(),
                "invalid_request",
                "Animated artwork output directory is not configured.");
        }

        var existingPaths = await SaveExistingAnimatedArtworkVariantsAsync(
            request,
            request.Logger,
            cancellationToken);
        if (!request.OverwriteExisting && AreAllCanonicalAnimatedArtworkOutputsValid(request))
        {
            var leftoverRemoved = RemoveOldAnimatedArtworkFiles(request);
            await RegisterAnimatedArtworkArtifactsAsync(request, existingPaths, cancellationToken);
            return new AnimatedArtworkSaveResult(
                existingPaths,
                leftoverRemoved ? "existing_complete_cleaned" : "existing_complete",
                leftoverRemoved
                    ? "All requested animated artwork variants already exist; leftover files were removed."
                    : "All requested animated artwork variants already exist.");
        }

        var motion = await ResolveAnimatedArtworkUrlsAsync(
            appleCatalog,
            httpClientFactory,
            new AnimatedArtworkResolveRequest
            {
                AppleId = request.AppleId,
                Artist = request.Artist,
                Album = request.Album,
                Storefront = request.Storefront,
                MaxResolution = request.MaxResolution,
                Logger = request.Logger,
                CollectionType = request.CollectionType,
                CollectionId = request.CollectionId
            },
            cancellationToken);
        if (motion == null)
        {
            return new AnimatedArtworkSaveResult(
                existingPaths,
                "lookup_failed",
                "Apple animated artwork lookup did not return a usable resource.");
        }
        if (motion.NoArtwork)
        {
            return new AnimatedArtworkSaveResult(
                existingPaths,
                "no_animated_artwork",
                "The exact Apple catalog edition does not expose animated artwork.");
        }

        Directory.CreateDirectory(outputDir);
        var stems = ResolveAnimatedArtworkStems(request);
        var outputFormats = ResolveAnimatedArtworkFormats(request.OutputFormats);
        var maxSizeBytes = ResolveAnimatedArtworkMaxSizeBytes(request);
        var resolvedPaths = await SaveResolvedAnimatedArtworkVariantsAsync(
            request,
            motion,
            stems,
            outputFormats,
            maxSizeBytes,
            cancellationToken);
        var savedPaths = new List<string>(existingPaths);
        savedPaths.AddRange(resolvedPaths);

        var distinctSavedPaths = savedPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        await RegisterAnimatedArtworkArtifactsAsync(request, distinctSavedPaths, cancellationToken);
        await RegisterAnimatedArtworkConversionFailureAsync(
            request,
            motion,
            outputFormats,
            cancellationToken);
        RemoveOldAnimatedArtworkFiles(request);
        var expectedOutputPaths = new List<string>();
        if (request.SaveSquareVariant && !string.IsNullOrWhiteSpace(motion.SquareUrl))
        {
            expectedOutputPaths.AddRange(outputFormats.Select(format =>
                Path.Join(outputDir, $"{stems.Square}.{format}")));
        }
        if (request.SaveTallVariant && !string.IsNullOrWhiteSpace(motion.TallUrl))
        {
            expectedOutputPaths.AddRange(outputFormats.Select(format =>
                Path.Join(outputDir, $"{stems.Tall}.{format}")));
        }
        var conversionFailed = expectedOutputPaths.Any(path =>
        {
            var format = Path.GetExtension(path).TrimStart('.');
            return !IsValidAnimatedArtworkOutput(
                path,
                format,
                ResolveAnimatedArtworkOutputMaxSizeBytes(request));
        });
        return new AnimatedArtworkSaveResult(
            distinctSavedPaths,
            conversionFailed ? "conversion_failure" : "resolved",
            conversionFailed
                ? "One or more requested animated artwork variants could not be converted."
                : "Animated artwork was resolved and saved.");
    }

    private static async Task<List<string>> SaveResolvedAnimatedArtworkVariantsAsync(
        AnimatedArtworkSaveRequest request,
        AnimatedArtworkUrls motion,
        (string Square, string Tall) stems,
        IReadOnlyList<string> outputFormats,
        long maxSizeBytes,
        CancellationToken cancellationToken)
    {
        var outputDir = request.OutputDir;
        // Square and tall conversions are independent; run them concurrently. Peak ffmpeg
        // load stays bounded by AnimatedArtworkFfmpegGate, so this only overlaps the
        // network/CPU-idle time of one conversion with the encode of the other.
        var variantTasks = new List<Task<IReadOnlyList<string>>>();
        if (request.SaveSquareVariant && !string.IsNullOrWhiteSpace(motion.SquareUrl))
        {
            variantTasks.Add(SaveAnimatedArtworkVariantAsync(
                motion.SquareUrl,
                Path.Join(outputDir, stems.Square),
                outputFormats,
                maxSizeBytes,
                request.Logger,
                cancellationToken,
                request.OverwriteExisting));
        }

        if (request.SaveTallVariant && !string.IsNullOrWhiteSpace(motion.TallUrl))
        {
            variantTasks.Add(SaveAnimatedArtworkVariantAsync(
                motion.TallUrl,
                Path.Join(outputDir, stems.Tall),
                outputFormats,
                maxSizeBytes,
                request.Logger,
                cancellationToken,
                request.OverwriteExisting));
        }

        var savedPaths = new List<string>();
        foreach (var variantPaths in await Task.WhenAll(variantTasks))
        {
            savedPaths.AddRange(variantPaths);
        }

        return savedPaths;
    }

    private static async Task RegisterAnimatedArtworkArtifactsAsync(
        AnimatedArtworkSaveRequest request,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 0
            || string.IsNullOrWhiteSpace(request.CollectionType)
            || string.IsNullOrWhiteSpace(request.CollectionId))
        {
            return;
        }

        var validPaths = paths
            .Where(path =>
            {
                var format = Path.GetExtension(path).TrimStart('.');
                return IsValidAnimatedArtworkOutput(
                    path,
                    format,
                    ResolveAnimatedArtworkOutputMaxSizeBytes(request));
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (validPaths.Length == 0)
        {
            return;
        }

        var cacheKey = $"apple:motion:{request.CollectionType}:{request.CollectionId}:{request.MaxResolution}";
        try
        {
            await AppleAnimatedArtworkCache.SaveArtifactsAsync(cacheKey, validPaths, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            request.Logger.LogDebug(ex, "Persistent Apple animated artwork artifact cache write failed.");
        }
    }

    private static async Task RegisterAnimatedArtworkConversionFailureAsync(
        AnimatedArtworkSaveRequest request,
        AnimatedArtworkUrls motion,
        IReadOnlyCollection<string> outputFormats,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CollectionType)
            || string.IsNullOrWhiteSpace(request.CollectionId))
        {
            return;
        }

        var stems = ResolveAnimatedArtworkStems(request);
        var missingExpectedOutput = (request.SaveSquareVariant
                && !string.IsNullOrWhiteSpace(motion.SquareUrl)
                && outputFormats.Any(format => !IsValidAnimatedArtworkOutput(
                    Path.Join(request.OutputDir, $"{stems.Square}.{format}"),
                    format,
                    ResolveAnimatedArtworkMaxSizeBytes(request))))
            || (request.SaveTallVariant
                && !string.IsNullOrWhiteSpace(motion.TallUrl)
                && outputFormats.Any(format => !IsValidAnimatedArtworkOutput(
                    Path.Join(request.OutputDir, $"{stems.Tall}.{format}"),
                    format,
                    ResolveAnimatedArtworkMaxSizeBytes(request))));
        if (!missingExpectedOutput)
        {
            return;
        }

        var cacheKey = $"apple:motion:{request.CollectionType}:{request.CollectionId}:{request.MaxResolution}";
        try
        {
            await AppleAnimatedArtworkCache.SaveStatusAsync(
                new AppleAnimatedArtworkCache.ArtworkCacheResource(
                    cacheKey,
                    request.CollectionType,
                    request.CollectionId,
                    request.Storefront,
                    request.MaxResolution),
                "conversion_failure",
                TimeSpan.FromMinutes(15),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            request.Logger.LogDebug(ex, "Persistent Apple animated artwork conversion state write failed.");
        }
    }

    public static bool AreAllCanonicalAnimatedArtworkOutputsValid(AnimatedArtworkSaveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OutputDir) || !Directory.Exists(request.OutputDir))
        {
            return false;
        }

        var stems = ResolveAnimatedArtworkStems(request);
        var outputFormats = ResolveAnimatedArtworkFormats(request.OutputFormats);
        if (request.SaveSquareVariant)
        {
            var squarePaths = outputFormats
                .Select(format => Path.Join(request.OutputDir, $"{stems.Square}.{format}"))
                .ToList();
            if (!squarePaths.All(path => IsValidAnimatedArtworkOutput(
                    path,
                    Path.GetExtension(path).TrimStart('.'),
                    ResolveAnimatedArtworkMaxSizeBytes(request))))
            {
                return false;
            }
        }

        var tallPaths = outputFormats
            .Select(format => Path.Join(request.OutputDir, $"{stems.Tall}.{format}"))
            .ToList();
        if (!request.SaveTallVariant)
        {
            return true;
        }

        return !tallPaths.Any(File.Exists)
            || tallPaths.All(path => IsValidAnimatedArtworkOutput(
                path,
                Path.GetExtension(path).TrimStart('.'),
                ResolveAnimatedArtworkMaxSizeBytes(request)));
    }

    public static async Task<IReadOnlyList<string>> SaveExistingAnimatedArtworkVariantsAsync(
        AnimatedArtworkSaveRequest request,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var outputDir = request.OutputDir;
        if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
        {
            return Array.Empty<string>();
        }

        var stems = ResolveAnimatedArtworkStems(request);
        var outputFormats = ResolveAnimatedArtworkFormats(request.OutputFormats);
        var savedPaths = new List<string>();
        foreach (var variant in new[] { AnimatedArtworkSquareVariant, AnimatedArtworkTallVariant })
        {
            if (!IsAnimatedArtworkVariantEnabled(request, variant))
            {
                continue;
            }

            var outputBase = Path.Join(outputDir, ResolveAnimatedArtworkVariantStem(variant, stems));
            if (request.RenameExistingArtwork)
            {
                RenameRecognizedAnimatedArtworkFiles(
                    outputDir,
                    variant,
                    outputBase,
                    stems.Square,
                    stems.Tall,
                    request.OverwriteExisting,
                    logger);
            }

            savedPaths.AddRange(await SaveExistingAnimatedArtworkVariantOutputsAsync(
                outputBase,
                outputFormats,
                ResolveAnimatedArtworkMaxSizeBytes(request),
                logger,
                cancellationToken));
        }

        RemoveOldAnimatedArtworkFiles(request);
        return savedPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsAnimatedArtworkVariantEnabled(AnimatedArtworkSaveRequest request, string variant)
        => variant == AnimatedArtworkSquareVariant
            ? request.SaveSquareVariant
            : request.SaveTallVariant;

    private static string ResolveAnimatedArtworkVariantStem(string variant, (string Square, string Tall) stems)
        => variant == AnimatedArtworkSquareVariant ? stems.Square : stems.Tall;

    private static async Task<IReadOnlyList<string>> SaveExistingAnimatedArtworkVariantOutputsAsync(
        string outputBase,
        IReadOnlyList<string> outputFormats,
        long maxSizeBytes,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var savedPaths = new List<string>();
        var existingMp4 = $"{outputBase}.{AnimatedArtworkMp4}";
        if (File.Exists(existingMp4))
        {
            if (IsValidAnimatedArtworkOutput(existingMp4, AnimatedArtworkMp4, 0))
            {
                savedPaths.AddRange(await SaveAnimatedArtworkVariantAsync(
                    existingMp4,
                    outputBase,
                    outputFormats,
                    maxSizeBytes,
                    logger,
                    cancellationToken,
                    overwrite: false));
            }
            else
            {
                DeleteFileIfExists(existingMp4);
            }
        }

        foreach (var format in outputFormats)
        {
            var existingOutput = $"{outputBase}.{format}";
            if (IsValidAnimatedArtworkOutput(existingOutput, format, maxSizeBytes))
            {
                savedPaths.Add(existingOutput);
            }
            else if (File.Exists(existingOutput))
            {
                DeleteAnimatedArtworkOutput(existingOutput);
            }
        }

        return savedPaths;
    }

    private static void RenameRecognizedAnimatedArtworkFiles(
        string outputDir,
        string variant,
        string canonicalOutputBase,
        string squareStem,
        string tallStem,
        bool overwriteExisting,
        ILogger logger)
    {
        var wantTall = variant.Equals("tall", StringComparison.OrdinalIgnoreCase);
        foreach (var sourcePath in Directory.EnumerateFiles(outputDir).ToList())
        {
            var extension = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
            if (NormalizeAnimatedArtworkFormat(extension) == null)
            {
                continue;
            }

            var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
            if (!AnimatedArtworkNaming.IsRecognizedAnimatedStem(sourceStem, squareStem, tallStem))
            {
                continue;
            }

            var sourceIsTall = AnimatedArtworkNaming.IsTallStem(sourceStem, tallStem);
            if (sourceIsTall != wantTall)
            {
                continue;
            }

            var destinationPath = $"{canonicalOutputBase}.{extension}";
            if (string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            RenameOrReplaceAnimatedArtworkFile(sourcePath, destinationPath, overwriteExisting, logger);
        }
    }

    private static void RenameOrReplaceAnimatedArtworkFile(
        string sourcePath,
        string destinationPath,
        bool overwriteExisting,
        ILogger logger)
    {
        if (File.Exists(destinationPath))
        {
            if (FilesHaveSameContent(sourcePath, destinationPath)
                || overwriteExisting)
            {
                if (overwriteExisting && !FilesHaveSameContent(sourcePath, destinationPath))
                {
                    File.Copy(sourcePath, destinationPath, overwrite: true);
                }

                File.Delete(sourcePath);
                return;
            }

            logger.LogWarning(
                "Animated artwork rename skipped because destination already exists: {SourcePath} -> {DestinationPath}",
                LogSanitizer.OneLine(sourcePath),
                LogSanitizer.OneLine(destinationPath));
            return;
        }

        File.Move(sourcePath, destinationPath);
    }

    private static bool FilesHaveSameContent(string leftPath, string rightPath)
    {
        var leftInfo = new FileInfo(leftPath);
        var rightInfo = new FileInfo(rightPath);
        if (leftInfo.Length != rightInfo.Length)
        {
            return false;
        }

        using var left = File.OpenRead(leftPath);
        using var right = File.OpenRead(rightPath);
        return SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
    }

    public static int ResolveAnimatedArtworkMaxSizeMb(DeezSpoTagSettings settings)
        => NormalizeAnimatedArtworkMaxSizeMb(settings.AnimatedArtworkMaxSizeMb);

    private static int NormalizeAnimatedArtworkMaxSizeMb(int configured)
        => configured <= 0 ? DefaultAnimatedArtworkMaxSizeMb : Math.Min(configured, 200);

    private static long ResolveAnimatedArtworkMaxSizeBytes(AnimatedArtworkSaveRequest request)
        => (long)NormalizeAnimatedArtworkMaxSizeMb(request.MaxSizeMb) * 1024L * 1024L;

    private static long ResolveAnimatedArtworkOutputMaxSizeBytes(AnimatedArtworkSaveRequest request)
        // Square and tall variants share the same configured size budget.
        => ResolveAnimatedArtworkMaxSizeBytes(request);

    public static IReadOnlyList<string> ResolveAnimatedArtworkFormats(DeezSpoTagSettings settings)
        => ResolveAnimatedArtworkFormats((settings.AnimatedArtworkFormats ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static List<string> ResolveAnimatedArtworkFormats(IReadOnlyCollection<string>? formats)
    {
        var resolved = (formats ?? Array.Empty<string>())
            .Select(NormalizeAnimatedArtworkFormat)
            .Where(static format => !string.IsNullOrWhiteSpace(format))
            .Select(static format => format!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (resolved.Count == 0)
        {
            resolved.Add(AnimatedArtworkMp4);
        }

        return resolved;
    }

    private static string? NormalizeAnimatedArtworkFormat(string? format)
    {
        var normalized = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        return normalized switch
        {
            AnimatedArtworkMp4 => AnimatedArtworkMp4,
            AnimatedArtworkWebp => AnimatedArtworkWebp,
            AnimatedArtworkGif => AnimatedArtworkGif,
            _ => null
        };
    }

    private static async Task<IReadOnlyList<string>> SaveAnimatedArtworkVariantAsync(
        string inputPath,
        string outputPathWithoutExtension,
        IReadOnlyList<string> outputFormats,
        long maxSizeBytes,
        ILogger logger,
        CancellationToken cancellationToken,
        bool overwrite = false)
    {
        // Formats are independent conversions of the same source and run concurrently;
        // simultaneous ffmpeg processes remain bounded by AnimatedArtworkFfmpegGate.
        // The one exception is a format whose output path is the source file itself
        // (re-encoding an existing MP4 in place): that conversion replaces the source,
        // so it must run last, after every other format has finished reading it.
        var independentFormats = new List<string>();
        var aliasedFormats = new List<string>();
        foreach (var format in outputFormats)
        {
            var target = IsSameLocalFilePath(inputPath, $"{outputPathWithoutExtension}.{format}")
                ? aliasedFormats
                : independentFormats;
            target.Add(format);
        }

        var savedPaths = new List<string>();
        if (independentFormats.Count > 0)
        {
            var formatTasks = independentFormats
                .Select(format => SaveAnimatedArtworkVariantFormatAsync(
                    inputPath,
                    $"{outputPathWithoutExtension}.{format}",
                    format,
                    maxSizeBytes,
                    logger,
                    overwrite,
                    cancellationToken))
                .ToList();
            foreach (var savedPath in await Task.WhenAll(formatTasks))
            {
                if (!string.IsNullOrWhiteSpace(savedPath))
                {
                    savedPaths.Add(savedPath);
                }
            }
        }

        foreach (var format in aliasedFormats)
        {
            var savedPath = await SaveAnimatedArtworkVariantFormatAsync(
                inputPath,
                $"{outputPathWithoutExtension}.{format}",
                format,
                maxSizeBytes,
                logger,
                overwrite,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                savedPaths.Add(savedPath);
            }
        }

        return savedPaths;
    }

    /// <summary>
    /// True when both paths are local files denoting the same file. URL inputs (remote
    /// HLS) are never the same path as a local output, and must not be passed through
    /// <see cref="Path.GetFullPath(string)"/>.
    /// </summary>
    private static bool IsSameLocalFilePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left)
            || string.IsNullOrWhiteSpace(right)
            || left.Contains("://", StringComparison.Ordinal)
            || right.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static async Task<string?> SaveAnimatedArtworkVariantFormatAsync(
        string inputPath,
        string outputPath,
        string format,
        long maxSizeBytes,
        ILogger logger,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        // The input can be the output file itself (re-encoding an existing oversize MP4 in
        // place). Never delete it before converting: the conversion encodes into a
        // temporary candidate first and only replaces the output with a fitting result.
        var inputIsOutput = IsSameLocalFilePath(inputPath, outputPath);
        if (File.Exists(outputPath) && !overwrite)
        {
            if (IsValidAnimatedArtworkOutput(outputPath, format, maxSizeBytes))
            {
                DeleteAnimatedArtworkBudgetMarker(outputPath);
                return outputPath;
            }

            if (!inputIsOutput)
            {
                DeleteAnimatedArtworkOutput(outputPath);
            }
        }

        if (!inputIsOutput
            && format.Equals(AnimatedArtworkMp4, StringComparison.OrdinalIgnoreCase)
            && TryCopyAnimatedArtworkMp4(inputPath, outputPath, maxSizeBytes, logger, overwrite))
        {
            return outputPath;
        }

        if (!inputIsOutput && overwrite && File.Exists(outputPath))
        {
            try
            {
                File.Delete(outputPath);
                DeleteAnimatedArtworkBudgetMarker(outputPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Animated artwork overwrite delete failed for {Path}.", LogSanitizer.OneLine(outputPath));
                }
            }
        }

        var converted = await RunAnimatedArtworkConversionCoalescedAsync(
            inputPath,
            outputPath,
            format,
            maxSizeBytes,
            logger,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(converted))
        {
            return null;
        }

        if (IsValidAnimatedArtworkOutput(converted, format, maxSizeBytes))
        {
            return converted;
        }

        DeleteAnimatedArtworkOutput(converted);
        return null;
    }

    private static bool TryCopyAnimatedArtworkMp4(
        string inputPath,
        string outputPath,
        long maxSizeBytes,
        ILogger logger,
        bool overwrite = false)
    {
        try
        {
            if (!IsValidAnimatedArtworkOutput(inputPath, AnimatedArtworkMp4, 0))
            {
                return false;
            }

            var extension = Path.GetExtension(inputPath).TrimStart('.');
            if (!extension.Equals(AnimatedArtworkMp4, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }

            if (maxSizeBytes > 0 && new FileInfo(inputPath).Length > maxSizeBytes)
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Animated artwork {Output} is {ActualBytes} bytes and exceeds the {BudgetBytes} byte budget.",
                        LogSanitizer.OneLine(Path.GetFileName(outputPath)),
                        new FileInfo(inputPath).Length,
                        maxSizeBytes);
                }
                return false;
            }

            DeleteAnimatedArtworkBudgetMarker(outputPath);
            File.Copy(inputPath, outputPath, overwrite);
            return IsValidAnimatedArtworkOutput(outputPath, AnimatedArtworkMp4, maxSizeBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogDebug(ex, "Apple animated artwork MP4 copy failed.");
            return false;
        }
    }

    private static async Task<string?> RunAnimatedArtworkConversionCoalescedAsync(
        string inputPath,
        string outputPath,
        string format,
        long maxSizeBytes,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var lazy = AnimatedArtworkConversions.GetOrAdd(
            outputPath,
            conversionOutputPath => new Lazy<Task<string?>>(
                () => RunFfmpegAnimatedArtworkAsync(inputPath, conversionOutputPath, format, maxSizeBytes, logger, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value;
        }
        finally
        {
            AnimatedArtworkConversions.TryRemove(
                new KeyValuePair<string, Lazy<Task<string?>>>(outputPath, lazy));
        }
    }

    private static async Task<AnimatedArtworkUrls?> ResolveAnimatedArtworkUrlsAsync(
        AppleMusicCatalogService appleCatalog,
        IHttpClientFactory httpClientFactory,
        AnimatedArtworkResolveRequest request,
        CancellationToken cancellationToken)
    {
        var appleId = request.AppleId;
        var artist = request.Artist;
        var album = request.Album;
        var storefront = request.Storefront;
        var maxResolution = request.MaxResolution;
        var logger = request.Logger;
        var collectionType = request.CollectionType;
        var collectionId = request.CollectionId;

        var motionFromCollection = await TryResolveCollectionMotionWithCacheAsync(
            appleCatalog,
            httpClientFactory,
            new CollectionMotionCacheRequest
            {
                CollectionType = collectionType,
                CollectionId = collectionId,
                Storefront = storefront,
                MaxResolution = maxResolution,
                Logger = logger
            },
            cancellationToken);
        if (motionFromCollection != null)
        {
            return motionFromCollection;
        }

        var songId = IsCollectionType(collectionType)
                     && !string.IsNullOrWhiteSpace(collectionId)
                     && string.Equals(appleId, collectionId, StringComparison.OrdinalIgnoreCase)
            ? null
            : appleId;
        if (string.IsNullOrWhiteSpace(songId))
        {
            return null;
        }

        var songCacheKey = $"apple:motion:song:{songId}:{maxResolution}";
        if (AppleArtworkCache.TryGetValue(songCacheKey, out AnimatedArtworkUrls? cachedSongMotion) && cachedSongMotion != null)
        {
            return cachedSongMotion;
        }

        var motion = await ResolveAnimatedArtworkFromSongAsync(
            appleCatalog,
            httpClientFactory,
            new AnimatedArtworkFromSongRequest
            {
                SongId = songId,
                ExpectedArtist = artist,
                ExpectedAlbum = album,
                Storefront = storefront,
                MaxResolution = maxResolution,
                Logger = logger
            },
            cancellationToken);
        if (motion == null)
        {
            return null;
        }

        CacheArtworkValue(songCacheKey, motion, TimeSpan.FromMinutes(30));
        return motion;
    }

    private static async Task<AnimatedArtworkUrls?> TryResolveCollectionMotionWithCacheAsync(
        AppleMusicCatalogService appleCatalog,
        IHttpClientFactory httpClientFactory,
        CollectionMotionCacheRequest request,
        CancellationToken cancellationToken)
    {
        var collectionType = request.CollectionType;
        var collectionId = request.CollectionId;
        var storefront = request.Storefront;
        var maxResolution = request.MaxResolution;
        var logger = request.Logger;

        if (string.IsNullOrWhiteSpace(collectionType) || string.IsNullOrWhiteSpace(collectionId))
        {
            return null;
        }

        var cacheKey = $"apple:motion:{collectionType}:{collectionId}:{maxResolution}";
        if (AppleArtworkCache.TryGetValue(cacheKey, out AnimatedArtworkUrls? cachedMotion) && cachedMotion != null)
        {
            return cachedMotion;
        }

        try
        {
            var persistent = await AppleAnimatedArtworkCache.TryGetAsync(cacheKey, cancellationToken);
            if (persistent != null)
            {
                var cached = new AnimatedArtworkUrls(
                    persistent.Value.SquareUrl,
                    persistent.Value.TallUrl,
                    persistent.Value.Status.Equals("no_animated_artwork", StringComparison.OrdinalIgnoreCase));
                CacheArtworkValue(cacheKey, cached, TimeSpan.FromMinutes(30));
                return cached;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Persistent Apple animated artwork cache read failed.");
        }

        var lazyLookup = AnimatedArtworkLookups.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<AnimatedArtworkUrls?>>(
                () => TryResolveCollectionMotionAsync(
                    appleCatalog,
                    httpClientFactory,
                    new CollectionMotionResolveRequest
                    {
                        CollectionType = collectionType,
                        CollectionId = collectionId,
                        Storefront = storefront,
                        MaxResolution = maxResolution,
                        Logger = logger
                    },
                    cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));
        AnimatedArtworkUrls? motion;
        try
        {
            motion = await lazyLookup.Value;
        }
        finally
        {
            AnimatedArtworkLookups.TryRemove(
                new KeyValuePair<string, Lazy<Task<AnimatedArtworkUrls?>>>(cacheKey, lazyLookup));
        }

        if (motion != null)
        {
            CacheArtworkValue(cacheKey, motion, TimeSpan.FromMinutes(30));
            try
            {
                var resource = new AppleAnimatedArtworkCache.ArtworkCacheResource(
                    cacheKey,
                    collectionType,
                    collectionId,
                    storefront,
                    maxResolution);
                if (motion.NoArtwork)
                {
                    await AppleAnimatedArtworkCache.SaveNoArtworkAsync(resource, cancellationToken);
                }
                else
                {
                    await AppleAnimatedArtworkCache.SaveResolvedAsync(
                        resource,
                        motion.SquareUrl,
                        motion.TallUrl,
                        cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Persistent Apple animated artwork cache write failed.");
            }
        }

        return motion;
    }

    private static async Task<AnimatedArtworkUrls?> ResolveAnimatedArtworkFromSongAsync(
        AppleMusicCatalogService appleCatalog,
        IHttpClientFactory httpClientFactory,
        AnimatedArtworkFromSongRequest request,
        CancellationToken cancellationToken)
    {
        var songId = request.SongId;
        var expectedArtist = request.ExpectedArtist;
        var expectedAlbum = request.ExpectedAlbum;
        var storefront = request.Storefront;
        var maxResolution = request.MaxResolution;
        var logger = request.Logger;

        var albumId = await TryResolveAnimatedArtworkAlbumIdAsync(
            appleCatalog,
            songId,
            expectedArtist,
            expectedAlbum,
            storefront,
            logger,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(albumId))
        {
            return null;
        }

        var videos = await TryResolveAnimatedArtworkVideosAsync(
            appleCatalog,
            albumId,
            storefront,
            logger,
            cancellationToken);
        if (videos == null)
        {
            return null;
        }

        var squareUrl = await ExtractMotionVariantAsync(httpClientFactory, videos.Value.Square, maxResolution, cancellationToken);
        var tallUrl = await ExtractMotionVariantAsync(httpClientFactory, videos.Value.Tall, maxResolution, cancellationToken);
        if (string.IsNullOrWhiteSpace(squareUrl) && string.IsNullOrWhiteSpace(tallUrl))
        {
            return null;
        }

        return new AnimatedArtworkUrls(squareUrl, tallUrl);
    }

    private static async Task<string?> TryResolveAnimatedArtworkAlbumIdAsync(
        AppleMusicCatalogService appleCatalog,
        string songId,
        string? expectedArtist,
        string? expectedAlbum,
        string storefront,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var songDoc = await appleCatalog.GetSongAsync(songId, storefront, DefaultLanguage, cancellationToken);
            return ExtractAlbumId(songDoc.RootElement, expectedArtist, expectedAlbum);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Apple animated artwork song lookup failed.");
            return null;
        }
    }

    private static async Task<(string? Square, string? Tall)?> TryResolveAnimatedArtworkVideosAsync(
        AppleMusicCatalogService appleCatalog,
        string albumId,
        string storefront,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using var albumDoc = await appleCatalog.GetAlbumAsync(albumId, storefront, DefaultLanguage, cancellationToken);
            var videos = ExtractMotionVideos(albumDoc.RootElement);
            if (string.IsNullOrWhiteSpace(videos.Square) && string.IsNullOrWhiteSpace(videos.Tall))
            {
                return null;
            }

            return videos;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Apple animated artwork album lookup failed.");
            return null;
        }
    }

    private static bool IsCollectionType(string? collectionType)
    {
        if (string.IsNullOrWhiteSpace(collectionType))
        {
            return false;
        }

        return collectionType.Equals("album", StringComparison.OrdinalIgnoreCase)
            || collectionType.Equals("playlist", StringComparison.OrdinalIgnoreCase)
            || collectionType.Equals("station", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractAlbumId(JsonElement root, string? expectedArtist, string? expectedAlbum)
    {
        if (!root.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array || dataArr.GetArrayLength() == 0)
        {
            return null;
        }

        var data = dataArr[0];
        if (!IsSongMetadataCompatible(data, expectedArtist, expectedAlbum))
        {
            return null;
        }

        if (!data.TryGetProperty("relationships", out var rel) || rel.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!rel.TryGetProperty("albums", out var albums) || albums.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!albums.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array || dataEl.GetArrayLength() == 0)
        {
            return null;
        }

        return dataEl[0].TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
    }

    private static bool IsSongMetadataCompatible(JsonElement songData, string? expectedArtist, string? expectedAlbum)
    {
        var normalizedExpectedArtist = string.IsNullOrWhiteSpace(expectedArtist)
            ? string.Empty
            : NormalizeLookupToken(expectedArtist);
        var normalizedExpectedAlbum = string.IsNullOrWhiteSpace(expectedAlbum)
            ? string.Empty
            : NormalizeLookupToken(expectedAlbum);
        if (string.IsNullOrWhiteSpace(normalizedExpectedArtist) && string.IsNullOrWhiteSpace(normalizedExpectedAlbum))
        {
            return true;
        }

        if (!songData.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var candidateArtist = attrs.TryGetProperty(ArtistNameKey, out var artistEl) && artistEl.ValueKind == JsonValueKind.String
            ? NormalizeLookupToken(artistEl.GetString() ?? string.Empty)
            : string.Empty;
        var candidateAlbum = attrs.TryGetProperty(AlbumNameKey, out var albumEl) && albumEl.ValueKind == JsonValueKind.String
            ? NormalizeLookupToken(albumEl.GetString() ?? string.Empty)
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(normalizedExpectedArtist)
            && !IsLikelySameArtist(normalizedExpectedArtist, candidateArtist))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(normalizedExpectedAlbum)
            && !IsLikelySameArtist(normalizedExpectedAlbum, candidateAlbum))
        {
            return false;
        }

        return true;
    }

    private static (string? Square, string? Tall) ExtractMotionVideos(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array || dataArr.GetArrayLength() == 0)
        {
            return (null, null);
        }

        var data = dataArr[0];
        if (!data.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        return ExtractMotionVideosFromAttributes(attrs);
    }

    private static (string? Square, string? Tall) ExtractMotionVideosFromAttributes(JsonElement attrs)
    {
        var square = TryExtractNestedVideo(attrs, "editorialVideo", "motionDetailSquare")
            ?? TryExtractVideo(attrs, "motionSquareVideo1x1")
            ?? TryExtractVideo(attrs, "motionDetailSquare");
        var tall = TryExtractNestedVideo(attrs, "editorialVideo", "motionDetailTall")
            ?? TryExtractVideo(attrs, "motionTallVideo3x4")
            ?? TryExtractVideo(attrs, "motionDetailTall");
        return (square, tall);
    }

    private sealed class ItunesLookupContext
    {
        public string Term { get; init; } = string.Empty;
        public string NormalizedArtist { get; init; } = string.Empty;
        public string NormalizedAlbum { get; init; } = string.Empty;
        public bool AlbumRequested { get; init; }
    }

    private static ItunesLookupContext? BuildItunesLookupContext(string? title, string? artist, string? album)
    {
        var termParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(artist))
        {
            termParts.Add(artist);
        }
        if (!string.IsNullOrWhiteSpace(album))
        {
            termParts.Add(album);
        }
        if (termParts.Count == 0 && !string.IsNullOrWhiteSpace(title))
        {
            termParts.Add(title);
        }
        if (termParts.Count == 0)
        {
            return null;
        }

        var normalizedArtist = string.IsNullOrWhiteSpace(artist) ? string.Empty : NormalizeLookupToken(artist);
        var normalizedAlbum = string.IsNullOrWhiteSpace(album) ? string.Empty : NormalizeLookupToken(album);
        return new ItunesLookupContext
        {
            Term = string.Join(" ", termParts),
            NormalizedArtist = normalizedArtist,
            NormalizedAlbum = normalizedAlbum,
            AlbumRequested = !string.IsNullOrWhiteSpace(normalizedAlbum)
        };
    }

    private static string? SelectItunesArtworkRaw(
        JsonElement results,
        string normalizedArtist,
        string normalizedAlbum,
        bool albumRequested)
    {
        string? artistOnlyRaw = null;
        string? fallbackRaw = null;
        foreach (var entry in results.EnumerateArray().Where(HasItunesArtwork))
        {
            var raw = entry.GetProperty("artworkUrl100").GetString()!;
            fallbackRaw ??= raw;

            var (artistMatches, albumMatches) = EvaluateItunesCandidate(entry, normalizedArtist, normalizedAlbum);
            if (artistMatches && albumRequested && albumMatches)
            {
                return raw;
            }

            if (!albumRequested && artistMatches && string.IsNullOrWhiteSpace(artistOnlyRaw))
            {
                artistOnlyRaw = raw;
            }
        }

        if (albumRequested)
        {
            return null;
        }

        return artistOnlyRaw ?? fallbackRaw;
    }

    private static bool HasItunesArtwork(JsonElement entry)
    {
        return entry.TryGetProperty("artworkUrl100", out var art)
            && art.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(art.GetString());
    }

    private static (bool ArtistMatches, bool AlbumMatches) EvaluateItunesCandidate(
        JsonElement entry,
        string normalizedArtist,
        string normalizedAlbum)
    {
        var candidateArtist = TryReadItunesString(entry, ArtistNameKey)
            ?? TryReadItunesString(entry, "collectionArtistName");
        var candidateAlbum = TryReadItunesString(entry, "collectionName");
        var normalizedCandidateArtist = string.IsNullOrWhiteSpace(candidateArtist)
            ? string.Empty
            : NormalizeLookupToken(candidateArtist);
        var normalizedCandidateAlbum = string.IsNullOrWhiteSpace(candidateAlbum)
            ? string.Empty
            : NormalizeLookupToken(candidateAlbum);

        var artistMatches = string.IsNullOrWhiteSpace(normalizedArtist)
            || IsLikelySameArtist(normalizedArtist, normalizedCandidateArtist);
        var albumMatches = string.IsNullOrWhiteSpace(normalizedAlbum)
            || IsLikelySameArtist(normalizedAlbum, normalizedCandidateAlbum);
        return (artistMatches, albumMatches);
    }

    private static void CacheArtworkValue<T>(string cacheKey, T value, TimeSpan duration)
    {
        AppleArtworkCache.Set(cacheKey, value, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = duration,
            Size = 1
        });
    }

    private static string? TryExtractNestedVideo(JsonElement attrs, string containerProperty, string nestedProperty)
    {
        if (!attrs.TryGetProperty(containerProperty, out var container) || container.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return TryExtractVideo(container, nestedProperty);
    }

    private static string? TryExtractVideo(JsonElement container, string property)
    {
        if (!container.TryGetProperty(property, out var node) || node.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!node.TryGetProperty(VideoType, out var videoNode) || videoNode.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return videoNode.GetString();
    }

    private static async Task<AnimatedArtworkUrls?> TryResolveCollectionMotionAsync(
        AppleMusicCatalogService appleCatalog,
        IHttpClientFactory httpClientFactory,
        CollectionMotionResolveRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonDocument? doc = request.CollectionType.ToLowerInvariant() switch
            {
                "playlist" => await appleCatalog.GetPlaylistAsync(request.CollectionId, request.Storefront, DefaultLanguage, cancellationToken),
                "station" => await appleCatalog.GetStationAsync(request.CollectionId, request.Storefront, DefaultLanguage, cancellationToken),
                "album" => await appleCatalog.GetAlbumAsync(request.CollectionId, request.Storefront, DefaultLanguage, cancellationToken),
                _ => null
            };

            if (doc == null)
            {
                return null;
            }

            using (doc)
            {
                return await ResolveMotionFromCollectionDocumentAsync(
                    doc,
                    httpClientFactory,
                    request.MaxResolution,
                    cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            request.Logger.LogDebug(ex, "Apple animated artwork collection lookup failed.");
            var status = ex is HttpRequestException httpException
                && (httpException.StatusCode == HttpStatusCode.TooManyRequests
                    || httpException.StatusCode == HttpStatusCode.Forbidden)
                ? "rate_limited"
                : "transient_failure";
            var lifetime = status == "rate_limited" ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(15);
            var cacheKey = $"apple:motion:{request.CollectionType}:{request.CollectionId}:{request.MaxResolution}";
            try
            {
                await AppleAnimatedArtworkCache.SaveStatusAsync(
                    new AppleAnimatedArtworkCache.ArtworkCacheResource(
                        cacheKey,
                        request.CollectionType,
                        request.CollectionId,
                        request.Storefront,
                        request.MaxResolution),
                    status,
                    lifetime,
                    cancellationToken);
            }
            catch (Exception cacheException) when (cacheException is not OperationCanceledException)
            {
                request.Logger.LogDebug(cacheException, "Persistent Apple animated artwork failure state write failed.");
            }
            return null;
        }
    }

    private static async Task<AnimatedArtworkUrls?> ResolveMotionFromCollectionDocumentAsync(
        JsonDocument doc,
        IHttpClientFactory httpClientFactory,
        int maxResolution,
        CancellationToken cancellationToken)
    {
        if (!doc.RootElement.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array
            || dataArr.GetArrayLength() == 0)
        {
            return null;
        }

        var data = dataArr[0];
        if (!data.TryGetProperty(AttributesKey, out var attrs) || attrs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var (squareVideo, tallVideo) = ExtractMotionVideosFromAttributes(attrs);
        if (string.IsNullOrWhiteSpace(squareVideo) && string.IsNullOrWhiteSpace(tallVideo))
        {
            return new AnimatedArtworkUrls(null, null, NoArtwork: true);
        }

        var squareUrl = await ExtractMotionVariantAsync(httpClientFactory, squareVideo, maxResolution, cancellationToken);
        var tallUrl = await ExtractMotionVariantAsync(httpClientFactory, tallVideo, maxResolution, cancellationToken);
        return string.IsNullOrWhiteSpace(squareUrl) && string.IsNullOrWhiteSpace(tallUrl)
            ? null
            : new AnimatedArtworkUrls(squareUrl, tallUrl);
    }

    private static async Task<string?> ExtractMotionVariantAsync(
        IHttpClientFactory httpClientFactory,
        string? masterUrl,
        int maxResolution,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(masterUrl))
        {
            return null;
        }

        try
        {
            var client = httpClientFactory.CreateClient();
            var masterText = await client.GetStringAsync(masterUrl, cancellationToken);
            var master = AppleHlsManifestParser.ParseMaster(masterText, new Uri(masterUrl));
            var best = SelectVariantByResolution(master, maxResolution);
            return best?.Uri;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static AppleHlsVariantEntry? SelectVariantByResolution(AppleHlsMasterManifest master, int maxResolution)
    {
        if (master.Variants.Count == 0)
        {
            return null;
        }

        var ordered = master.Variants
            .OrderByDescending(v => v.AverageBandwidth > 0 ? v.AverageBandwidth : v.Bandwidth)
            .ToList();

        if (maxResolution <= 0)
        {
            return ordered.FirstOrDefault();
        }

        return ordered.FirstOrDefault(variant =>
            TryParseResolutionHeight(variant.Resolution, out var height) && height <= maxResolution);
    }

    private static bool TryParseResolutionHeight(string resolution, out int height)
    {
        height = 0;
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return false;
        }

        var parts = resolution.Split('x', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        return int.TryParse(parts[1], out height);
    }

    private static async Task<string?> RunFfmpegAnimatedArtworkAsync(
        string inputUrl,
        string outputPath,
        string format,
        long maxSizeBytes,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(FfmpegExecutable))
        {
            return null;
        }

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        var ladder = GetAnimatedArtworkEncodeLadder(format, maxSizeBytes);
        var probeContext = new AnimatedArtworkProbeContext(inputUrl, logger);
        var probesRemaining = AnimatedArtworkMaxEncodeProbes;
        var candidates = new AnimatedArtworkProbeCandidates();
        try
        {
            for (var index = 0; index < ladder.Count && probesRemaining > 0; index++)
            {
                // Reserve probes so earlier rungs can never drain the global cap before
                // the search reaches the final (emergency) rung: one probe per later
                // rung to walk down to it, plus the emergency reserve. The final rung
                // itself is granted its full per-rung budget so an encodable source
                // always ends with a fitting candidate when one exists at that geometry.
                var isLastRung = index == ladder.Count - 1;
                var probeAllowance = isLastRung
                    ? AnimatedArtworkMaxProbesPerRung
                    : Math.Clamp(
                        probesRemaining - ((ladder.Count - index - 2) + AnimatedArtworkEmergencyProbeReserve),
                        1,
                        AnimatedArtworkMaxProbesPerRung);
                var probe = await EncodeAnimatedArtworkRungAsync(
                    probeContext,
                    outputPath,
                    format,
                    ladder[index],
                    maxSizeBytes,
                    probeAllowance,
                    cancellationToken);
                probesRemaining -= probe.ProbeCount;
                ConsiderAnimatedArtworkProbe(candidates, probe);

                // The first geometry whose quality search fits the budget wins; the search
                // already maximized the encoder quality for that geometry.
                if (candidates.BestFittingPath != null)
                {
                    break;
                }
            }

            return FinalizeAnimatedArtworkConversion(
                outputPath,
                format,
                maxSizeBytes,
                candidates,
                logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "ffmpeg animated artwork conversion failed.");
            return null;
        }
        finally
        {
            DeleteFileIfExists(candidates.BestFittingPath);
            DeleteFileIfExists(candidates.BestEffortPath);
        }
    }

    private sealed class AnimatedArtworkProbeCandidates
    {
        public string? BestFittingPath { get; set; }
        public long BestFittingLength { get; set; } = -1L;
        public string? BestEffortPath { get; set; }
        public long BestEffortLength { get; set; } = long.MaxValue;
    }

    private static void ConsiderAnimatedArtworkProbe(
        AnimatedArtworkProbeCandidates candidates,
        AnimatedArtworkRungEncodeResult probe)
    {
        if (!string.IsNullOrWhiteSpace(probe.FittingPath))
        {
            var bestFittingLength = candidates.BestFittingLength;
            if (probe.FittingLength > bestFittingLength)
            {
                DeleteFileIfExists(candidates.BestFittingPath);
                candidates.BestFittingPath = probe.FittingPath;
                candidates.BestFittingLength = probe.FittingLength;
            }
            else
            {
                DeleteFileIfExists(probe.FittingPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(probe.OversizePath))
        {
            var bestEffortLength = candidates.BestEffortLength;
            if (probe.OversizeLength < bestEffortLength)
            {
                DeleteFileIfExists(candidates.BestEffortPath);
                candidates.BestEffortPath = probe.OversizePath;
                candidates.BestEffortLength = probe.OversizeLength;
            }
            else
            {
                DeleteFileIfExists(probe.OversizePath);
            }
        }
    }

    private static string? FinalizeAnimatedArtworkConversion(
        string outputPath,
        string format,
        long maxSizeBytes,
        AnimatedArtworkProbeCandidates candidates,
        ILogger logger)
    {
        // The configured budget is a hard cap: only a fitting candidate may become the
        // output. A best-effort oversize file must never be retained; when no rung fits,
        // the caller simply saves no artwork for this format (and any pre-existing invalid
        // output is removed by the caller's validity checks on the next pass).
        var chosenPath = candidates.BestFittingPath;
        if (chosenPath == null)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Animated artwork {Output} could not be encoded within the {BudgetBytes} byte budget; no file saved (smallest attempt: {SmallestAttempt}).",
                    LogSanitizer.OneLine(Path.GetFileName(outputPath)),
                    maxSizeBytes,
                    candidates.BestEffortLength == long.MaxValue
                        ? "no candidate could be encoded"
                        : $"{candidates.BestEffortLength} bytes");
            }

            return null;
        }

        if (File.Exists(outputPath))
        {
            if (IsValidAnimatedArtworkOutput(outputPath, format, maxSizeBytes))
            {
                return outputPath;
            }

            // Replace the invalid existing output (which may be the conversion source
            // itself, already fully decoded into the fitting candidate) with the result.
            DeleteAnimatedArtworkOutput(outputPath);
        }

        candidates.BestFittingPath = null;
        DeleteAnimatedArtworkBudgetMarker(outputPath);
        File.Move(chosenPath, outputPath);

        if (IsValidAnimatedArtworkOutput(outputPath, format, maxSizeBytes))
        {
            return outputPath;
        }

        DeleteAnimatedArtworkOutput(outputPath);
        return null;
    }

    private static void DeleteFileIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string AnimatedArtworkBudgetMarkerPath(string outputPath)
        => $"{outputPath}.{AnimatedArtworkBudgetMarkerSuffix}";

    private static void DeleteAnimatedArtworkBudgetMarker(string outputPath)
    {
        try
        {
            if (File.Exists(AnimatedArtworkBudgetMarkerPath(outputPath)))
            {
                File.Delete(AnimatedArtworkBudgetMarkerPath(outputPath));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The marker is a best-effort budget note next to the output file; failing to remove
            // it must not fail the download, so the cleanup error is deliberately ignored.
        }
    }

    private static void DeleteAnimatedArtworkOutput(string path)
    {
        DeleteFileIfExists(path);
        DeleteAnimatedArtworkBudgetMarker(path);
    }

    private static bool IsValidAnimatedArtworkOutput(string? path, string? format, long maxSizeBytes)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        var info = new FileInfo(path);
        if (info.Length <= 0)
        {
            return false;
        }

        if (maxSizeBytes > 0 && info.Length > maxSizeBytes)
        {
            // The configured budget is a hard cap: an oversize file is never a valid
            // output, regardless of any legacy budget marker beside it.
            return false;
        }

        var normalizedFormat = NormalizeAnimatedArtworkFormat(format);
        return normalizedFormat switch
        {
            AnimatedArtworkMp4 => IsLikelyMp4Container(path),
            AnimatedArtworkWebp => IsLikelyWebp(path),
            AnimatedArtworkGif => IsLikelyGif(path),
            _ => false
        };
    }

    private static bool IsHlsManifestFile(string path)
    {
        try
        {
            Span<byte> buffer = stackalloc byte[7];
            using var stream = File.OpenRead(path);
            var read = stream.Read(buffer);
            if (read < 7)
            {
                return false;
            }

            return System.Text.Encoding.ASCII.GetString(buffer).StartsWith("#EXTM3U", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsLikelyMp4Container(string path)
    {
        if (IsHlsManifestFile(path) || !TryReadFileHeader(path, 12, out var header))
        {
            return false;
        }

        return header[4] == (byte)'f'
            && header[5] == (byte)'t'
            && header[6] == (byte)'y'
            && header[7] == (byte)'p';
    }

    private static bool IsLikelyWebp(string path)
    {
        if (!TryReadFileHeader(path, 12, out var header))
        {
            return false;
        }

        return header[0] == (byte)'R'
            && header[1] == (byte)'I'
            && header[2] == (byte)'F'
            && header[3] == (byte)'F'
            && header[8] == (byte)'W'
            && header[9] == (byte)'E'
            && header[10] == (byte)'B'
            && header[11] == (byte)'P';
    }

    private static bool IsLikelyGif(string path)
    {
        if (!TryReadFileHeader(path, 6, out var header))
        {
            return false;
        }

        var signature = System.Text.Encoding.ASCII.GetString(header);
        return signature.Equals("GIF87a", StringComparison.Ordinal)
            || signature.Equals("GIF89a", StringComparison.Ordinal);
    }

    private static bool TryReadFileHeader(string path, int length, out byte[] header)
    {
        header = new byte[length];
        try
        {
            using var stream = File.OpenRead(path);
            var read = stream.Read(header);
            return read >= length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static ProcessStartInfo CreateAnimatedArtworkFfmpegStartInfo(string inputUrl)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-threads");
        startInfo.ArgumentList.Add("1");
        // Bound filter-graph threading too: scale/palette filters otherwise run on
        // multiple cores despite the process gate, which matters on NAS/Pi hosts.
        startInfo.ArgumentList.Add("-filter_threads");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-filter_complex_threads");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(inputUrl);
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(AnimatedArtworkEncodeDurationSeconds.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        return startInfo;
    }

    private sealed record AnimatedArtworkRungEncodeResult(
        string? FittingPath,
        long FittingLength,
        string? OversizePath,
        long OversizeLength,
        int ProbeCount);

    /// <summary>
    /// Encodes one ladder rung, bisecting the encoder knob (WebP quality, MP4 CRF or GIF fps)
    /// toward the largest output that still fits the size budget. Returns at most one fitting
    /// candidate and one oversize candidate; files that lose the search are deleted.
    /// </summary>
    private static async Task<AnimatedArtworkRungEncodeResult> EncodeAnimatedArtworkRungAsync(
        AnimatedArtworkProbeContext probeContext,
        string outputPath,
        string format,
        AnimatedArtworkEncodeRung rung,
        long maxSizeBytes,
        int probeBudget,
        CancellationToken cancellationToken)
    {
        var probes = 0;

        if (format.Equals(AnimatedArtworkMp4, StringComparison.OrdinalIgnoreCase)
            && rung.MaxWidth <= 0 && rung.Quality <= 0 && rung.Fps <= 0)
        {
            // Stream-copy rung: a single probe, there is no quality knob to search.
            var (copyPath, copyLength) = await EncodeAnimatedArtworkProbeAsync(
                probeContext, outputPath, format, rung, cancellationToken);
            probes++;
            return ClassifyAnimatedArtworkProbe(copyPath, copyLength, maxSizeBytes, probes);
        }

        return format.Equals(AnimatedArtworkMp4, StringComparison.OrdinalIgnoreCase)
            ? await EncodeMp4AnimatedArtworkRungAsync(
                probeContext, outputPath, rung, maxSizeBytes, probeBudget, cancellationToken)
            : await EncodeQualityAnimatedArtworkRungAsync(
                probeContext, outputPath, format, rung, maxSizeBytes, probeBudget, cancellationToken);
    }

    private static async Task<AnimatedArtworkRungEncodeResult> EncodeMp4AnimatedArtworkRungAsync(
        AnimatedArtworkProbeContext probeContext,
        string outputPath,
        AnimatedArtworkEncodeRung rung,
        long maxSizeBytes,
        int probeBudget,
        CancellationToken cancellationToken)
    {
        // Larger CRF values produce smaller files. Probe the best CRF first; when it is
        // oversize, predict the CRF that should land on the budget (x264 bitrate roughly
        // halves per +6 CRF) and refine by log-interpolation between the fitting and
        // oversize points. This reaches a near-budget fitting candidate in typically
        // 2-3 encodes instead of bisecting the whole CRF span, and always keeps the
        // largest fitting candidate seen.
        var crfTop = rung.Quality;
        var crfFloor = rung.Quality + AnimatedArtworkMp4CrfSpan;
        var probeLimit = Math.Min(probeBudget, AnimatedArtworkMaxProbesPerRung);
        var targetBytes = AnimatedArtworkTargetBytes(maxSizeBytes);
        var candidates = new AnimatedArtworkRungCandidates();
        var probedCrfs = new HashSet<int>();
        int? fitCrf = null;
        int? overCrf = null;
        var floorProbed = false;
        var probes = 0;
        int? nextCrf = crfTop;
        while (nextCrf.HasValue && probes < probeLimit)
        {
            var crf = nextCrf.Value;
            if (!probedCrfs.Add(crf))
            {
                break;
            }

            var (path, length) = await EncodeAnimatedArtworkProbeAsync(
                probeContext, outputPath, AnimatedArtworkMp4, rung with { Quality = crf }, cancellationToken);
            probes++;
            if (crf == crfFloor)
            {
                floorProbed = true;
            }

            var fits = path != null && (maxSizeBytes <= 0 || length <= maxSizeBytes);
            if (fits && length > candidates.FittingLength)
            {
                fitCrf = crf;
            }
            else if (path != null && !fits && length < candidates.OversizeLength)
            {
                overCrf = crf;
            }

            candidates.Consider(path, length, maxSizeBytes);

            if (candidates.FittingPath != null
                && AnimatedArtworkFitsAcceptably(candidates.FittingLength, maxSizeBytes))
            {
                break;
            }

            if (fitCrf.HasValue && overCrf.HasValue
                && Math.Abs(overCrf.Value - fitCrf.Value) <= AnimatedArtworkMp4CrfGranularity)
            {
                break;
            }

            if (candidates.FittingPath == null && !floorProbed && probes >= probeLimit - 1)
            {
                // Last probe allowed in this rung: spend it on the floor CRF so a fitting
                // candidate exists whenever this geometry can fit at all.
                nextCrf = crfFloor;
            }
            else if (fitCrf.HasValue && overCrf.HasValue)
            {
                var predicted = InterpolateAnimatedArtworkKnob(
                    fitCrf.Value, candidates.FittingLength, overCrf.Value, candidates.OversizeLength, targetBytes);
                var lo = Math.Min(fitCrf.Value, overCrf.Value);
                var hi = Math.Max(fitCrf.Value, overCrf.Value);
                nextCrf = hi - lo <= 1 ? null : Math.Clamp(predicted, lo + 1, hi - 1);
            }
            else if (overCrf.HasValue)
            {
                var predicted = PredictAnimatedArtworkKnob(
                    isMp4: true, overCrf.Value, candidates.OversizeLength, targetBytes, crfTop, crfFloor);
                if (predicted <= overCrf.Value)
                {
                    predicted = overCrf.Value + AnimatedArtworkMp4CrfGranularity;
                }

                nextCrf = Math.Clamp(predicted, crfTop, crfFloor);
            }
            else if (fitCrf.HasValue)
            {
                var predicted = PredictAnimatedArtworkKnob(
                    isMp4: true, fitCrf.Value, candidates.FittingLength, targetBytes, crfTop, crfFloor);
                if (predicted >= fitCrf.Value)
                {
                    predicted = fitCrf.Value - AnimatedArtworkMp4CrfGranularity;
                }

                nextCrf = Math.Clamp(predicted, crfTop, crfFloor);
            }
            else
            {
                nextCrf = floorProbed ? null : crfFloor;
            }
        }

        return candidates.ToResult(probes);
    }

    private static async Task<AnimatedArtworkRungEncodeResult> EncodeQualityAnimatedArtworkRungAsync(
        AnimatedArtworkProbeContext probeContext,
        string outputPath,
        string format,
        AnimatedArtworkEncodeRung rung,
        long maxSizeBytes,
        int probeBudget,
        CancellationToken cancellationToken)
    {
        // Higher knob values (WebP quality / GIF fps) produce larger files. Probe the top
        // knob first; when it is oversize, predict the knob that should land on the budget
        // (size is roughly proportional to quality/fps) and refine by log-interpolation
        // between the fitting and oversize points. This reaches a near-budget fitting
        // candidate in typically 2-3 encodes instead of bisecting the whole knob range,
        // and always keeps the largest fitting candidate seen.
        var isWebp = format.Equals(AnimatedArtworkWebp, StringComparison.OrdinalIgnoreCase);
        var (knobTop, knobFloor, granularity) = ResolveAnimatedArtworkQualityKnob(isWebp, rung);
        var probeLimit = Math.Min(probeBudget, AnimatedArtworkMaxProbesPerRung);
        var targetBytes = AnimatedArtworkTargetBytes(maxSizeBytes);
        var candidates = new AnimatedArtworkRungCandidates();
        var probedKnobs = new HashSet<int>();
        int? fitKnob = null;
        int? overKnob = null;
        var floorProbed = false;
        var probes = 0;
        int? nextKnob = knobTop;
        while (nextKnob.HasValue && probes < probeLimit)
        {
            var knob = nextKnob.Value;
            if (!probedKnobs.Add(knob))
            {
                break;
            }

            var probeRung = CreateAnimatedArtworkQualityRung(isWebp, rung, knob);
            var (path, length) = await EncodeAnimatedArtworkProbeAsync(
                probeContext, outputPath, format, probeRung, cancellationToken);
            probes++;
            if (knob == knobFloor)
            {
                floorProbed = true;
            }

            var fits = path != null && (maxSizeBytes <= 0 || length <= maxSizeBytes);
            if (fits && length > candidates.FittingLength)
            {
                fitKnob = knob;
            }
            else if (path != null && !fits && length < candidates.OversizeLength)
            {
                overKnob = knob;
            }

            candidates.Consider(path, length, maxSizeBytes);

            if (candidates.FittingPath != null
                && AnimatedArtworkFitsAcceptably(candidates.FittingLength, maxSizeBytes))
            {
                break;
            }

            if (fitKnob.HasValue && overKnob.HasValue
                && Math.Abs(overKnob.Value - fitKnob.Value) <= granularity)
            {
                break;
            }

            if (candidates.FittingPath == null && !floorProbed && probes >= probeLimit - 1)
            {
                // Last probe allowed in this rung: spend it on the floor knob so a fitting
                // candidate exists whenever this geometry can fit at all.
                nextKnob = knobFloor;
            }
            else if (fitKnob.HasValue && overKnob.HasValue)
            {
                var predicted = InterpolateAnimatedArtworkKnob(
                    fitKnob.Value, candidates.FittingLength, overKnob.Value, candidates.OversizeLength, targetBytes);
                var lo = Math.Min(fitKnob.Value, overKnob.Value);
                var hi = Math.Max(fitKnob.Value, overKnob.Value);
                nextKnob = hi - lo <= 1 ? null : Math.Clamp(predicted, lo + 1, hi - 1);
            }
            else if (overKnob.HasValue)
            {
                var predicted = PredictAnimatedArtworkKnob(
                    isMp4: false, overKnob.Value, candidates.OversizeLength, targetBytes, knobFloor, knobTop);
                if (predicted >= overKnob.Value)
                {
                    predicted = overKnob.Value - 1;
                }

                nextKnob = Math.Clamp(predicted, knobFloor, knobTop);
            }
            else if (fitKnob.HasValue)
            {
                var predicted = PredictAnimatedArtworkKnob(
                    isMp4: false, fitKnob.Value, candidates.FittingLength, targetBytes, knobFloor, knobTop);
                if (predicted <= fitKnob.Value)
                {
                    predicted = fitKnob.Value + 1;
                }

                nextKnob = Math.Clamp(predicted, knobFloor, knobTop);
            }
            else
            {
                nextKnob = floorProbed ? null : knobFloor;
            }
        }

        return candidates.ToResult(probes);
    }

    private static (int Top, int Floor, int Granularity) ResolveAnimatedArtworkQualityKnob(
        bool isWebp,
        AnimatedArtworkEncodeRung rung)
        => isWebp
            ? (rung.Quality, AnimatedArtworkWebpQualityFloor, AnimatedArtworkWebpQualityGranularity)
            : (rung.Fps, AnimatedArtworkGifFpsFloor, AnimatedArtworkGifFpsGranularity);

    private static AnimatedArtworkEncodeRung CreateAnimatedArtworkQualityRung(
        bool isWebp,
        AnimatedArtworkEncodeRung rung,
        int value)
        => isWebp ? rung with { Quality = value } : rung with { Fps = value };

    /// <summary>
    /// Tracks the largest fitting and smallest oversize probe of one rung, deleting
    /// losing candidates immediately so discarded encodes never accumulate on disk.
    /// </summary>
    private sealed class AnimatedArtworkRungCandidates
    {
        public string? FittingPath { get; private set; }

        public long FittingLength { get; private set; }

        public string? OversizePath { get; private set; }

        public long OversizeLength { get; private set; } = long.MaxValue;

        public void Consider(string? path, long length, long maxSizeBytes)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            if (maxSizeBytes <= 0 || length <= maxSizeBytes)
            {
                if (length > FittingLength)
                {
                    DeleteFileIfExists(FittingPath);
                    FittingPath = path;
                    FittingLength = length;
                }
                else
                {
                    DeleteFileIfExists(path);
                }
            }
            else if (length < OversizeLength)
            {
                DeleteFileIfExists(OversizePath);
                OversizePath = path;
                OversizeLength = length;
            }
            else
            {
                DeleteFileIfExists(path);
            }
        }

        public AnimatedArtworkRungEncodeResult ToResult(int probes)
            => new(FittingPath, FittingLength, OversizePath, OversizeLength == long.MaxValue ? 0 : OversizeLength, probes);
    }

    private static long AnimatedArtworkTargetBytes(long maxSizeBytes)
        => maxSizeBytes <= 0
            ? long.MaxValue
            : (long)(maxSizeBytes * AnimatedArtworkTargetBudgetFraction);

    private static bool AnimatedArtworkFitsAcceptably(long length, long maxSizeBytes)
        => maxSizeBytes <= 0 || length >= maxSizeBytes * AnimatedArtworkAcceptableBudgetFraction;

    /// <summary>
    /// Predicts the next encoder knob from one probed point. MP4 bitrate roughly halves
    /// per +6 CRF; WebP/GIF size is roughly proportional to the quality/fps knob.
    /// </summary>
    private static int PredictAnimatedArtworkKnob(
        bool isMp4,
        int fromKnob,
        long fromSize,
        long targetBytes,
        int knobMin,
        int knobMax)
    {
        if (fromSize <= 0 || targetBytes <= 0 || targetBytes == long.MaxValue)
        {
            return Math.Clamp(fromKnob, knobMin, knobMax);
        }

        var predicted = isMp4
            ? fromKnob + 6.0 * Math.Log2(fromSize / (double)targetBytes)
            : fromKnob * (targetBytes / (double)fromSize);
        return Math.Clamp((int)Math.Round(predicted), knobMin, knobMax);
    }

    /// <summary>
    /// Interpolates the knob predicted to land on the target size, assuming log(size) is
    /// linear in the knob between a fitting point and an oversize point.
    /// </summary>
    private static int InterpolateAnimatedArtworkKnob(
        int fitKnob,
        long fitSize,
        int overKnob,
        long overSize,
        long targetBytes)
    {
        if (fitSize <= 0 || overSize <= fitSize || targetBytes <= 0 || targetBytes == long.MaxValue)
        {
            return fitKnob;
        }

        var t = Math.Log(targetBytes / (double)fitSize) / Math.Log(overSize / (double)fitSize);
        t = Math.Clamp(t, 0.0, 1.0);
        return fitKnob + (int)Math.Round(t * (overKnob - fitKnob));
    }

    private static async Task<(string? Path, long Length)> EncodeAnimatedArtworkProbeAsync(
        AnimatedArtworkProbeContext probeContext,
        string outputPath,
        string format,
        AnimatedArtworkEncodeRung rung,
        CancellationToken cancellationToken)
    {
        var candidatePath = Path.Join(
            Path.GetDirectoryName(outputPath) ?? Path.GetTempPath(),
            $".{Path.GetFileNameWithoutExtension(outputPath)}.{Guid.NewGuid():N}.tmp{Path.GetExtension(outputPath)}");
        var probeSource = await probeContext.ResolveSourceAsync();
        long length;
        try
        {
            length = await RunSingleAnimatedArtworkEncodeAsync(
                probeSource,
                candidatePath,
                format,
                rung,
                probeContext.Logger,
                cancellationToken);
        }
        catch
        {
            // A cancelled/failed probe must not leave its (potentially oversize) temp
            // candidate behind in the artwork directory.
            DeleteFileIfExists(candidatePath);
            throw;
        }
        if (length <= 0)
        {
            DeleteFileIfExists(candidatePath);
            return (null, 0);
        }

        return (candidatePath, length);
    }

    private static AnimatedArtworkRungEncodeResult ClassifyAnimatedArtworkProbe(
        string? path,
        long length,
        long maxSizeBytes,
        int probes)
    {
        if (path == null)
        {
            return new AnimatedArtworkRungEncodeResult(null, 0, null, 0, probes);
        }

        if (maxSizeBytes <= 0 || length <= maxSizeBytes)
        {
            return new AnimatedArtworkRungEncodeResult(path, length, null, 0, probes);
        }

        return new AnimatedArtworkRungEncodeResult(null, 0, path, length, probes);
    }

    private sealed record AnimatedArtworkIntermediateEntry(string Path, DateTimeOffset CreatedUtc);

    /// <summary>
    /// Resolves the input for one encode probe. The first probe of a conversion reads the
    /// original source (URL or local file); later probes read a one-time fast-decode
    /// intermediate so repeated probes never re-fetch/re-decode the source. The intermediate
    /// is shared process-wide across formats working from the same source.
    /// </summary>
    private sealed class AnimatedArtworkProbeContext
    {
        private readonly string _inputUrl;
        private readonly ILogger _logger;
        private int _probes;
        private bool _intermediateFailed;

        public AnimatedArtworkProbeContext(string inputUrl, ILogger logger)
        {
            _inputUrl = inputUrl;
            _logger = logger;
        }

        public ILogger Logger => _logger;

        public async Task<string> ResolveSourceAsync()
        {
            var existing = TryGetAnimatedArtworkIntermediate(_inputUrl);
            if (existing != null)
            {
                return existing;
            }

            if (Interlocked.Increment(ref _probes) <= 1
                || _intermediateFailed
                || string.IsNullOrWhiteSpace(FfmpegExecutable))
            {
                return _inputUrl;
            }

            var created = await GetOrCreateAnimatedArtworkIntermediateAsync();
            if (created == null || !File.Exists(created.Path))
            {
                _intermediateFailed = true;
                return _inputUrl;
            }

            return created.Path;
        }

        private static string? TryGetAnimatedArtworkIntermediate(string inputUrl)
        {
            if (!AnimatedArtworkIntermediates.TryGetValue(inputUrl, out var lazy)
                || !lazy.Value.IsCompletedSuccessfully)
            {
                return null;
            }

            var entry = lazy.Value.Result;
            return entry != null && File.Exists(entry.Path) ? entry.Path : null;
        }

        private async Task<AnimatedArtworkIntermediateEntry?> GetOrCreateAnimatedArtworkIntermediateAsync()
        {
            var lazy = AnimatedArtworkIntermediates.GetOrAdd(
                _inputUrl,
                _ => new Lazy<Task<AnimatedArtworkIntermediateEntry?>>(
                    () => CreateAnimatedArtworkIntermediateAsync(),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            return await lazy.Value;
        }

        private static ProcessStartInfo CreateAnimatedArtworkIntermediateCopyStartInfo(string inputUrl, string intermediatePath)
        {
            var startInfo = CreateAnimatedArtworkFfmpegStartInfo(inputUrl);
            startInfo.ArgumentList.Add("-an");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("copy");
            startInfo.ArgumentList.Add(intermediatePath);
            return startInfo;
        }

        private static ProcessStartInfo CreateAnimatedArtworkIntermediateReencodeStartInfo(string inputUrl, string intermediatePath)
        {
            var startInfo = CreateAnimatedArtworkFfmpegStartInfo(inputUrl);
            startInfo.ArgumentList.Add("-an");
            startInfo.ArgumentList.Add("-c:v");
            startInfo.ArgumentList.Add("libx264");
            startInfo.ArgumentList.Add("-preset");
            startInfo.ArgumentList.Add("veryfast");
            startInfo.ArgumentList.Add("-crf");
            startInfo.ArgumentList.Add(AnimatedArtworkIntermediateCrf.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-pix_fmt");
            startInfo.ArgumentList.Add("yuv420p");
            startInfo.ArgumentList.Add(intermediatePath);
            return startInfo;
        }

        private async Task<bool> TryRunAnimatedArtworkIntermediateEncodeAsync(
            ProcessStartInfo startInfo,
            string intermediatePath,
            string description)
        {
            await AnimatedArtworkFfmpegGate.WaitAsync();
            try
            {
                var result = await RunAnimatedArtworkFfmpegProcessAsync(
                    startInfo,
                    _logger,
                    description,
                    CancellationToken.None);
                return result.Started
                    && !result.TimedOut
                    && result.ExitCode == 0
                    && File.Exists(intermediatePath)
                    && new FileInfo(intermediatePath).Length > 0;
            }
            finally
            {
                AnimatedArtworkFfmpegGate.Release();
            }
        }

        private async Task<AnimatedArtworkIntermediateEntry?> CreateAnimatedArtworkIntermediateAsync()
        {
            try
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(_inputUrl)));
                var intermediatePath = Path.Join(
                    Path.GetTempPath(),
                    $".deezspotag-motion-{hash[..24]}.mp4");
                DeleteFileIfExists(intermediatePath);

                // Preferred: a stream-copy remux. It costs one source fetch and no encode
                // CPU (important on NAS/Raspberry Pi hosts), and probes decode it exactly
                // as they would the re-encode fallback below.
                var copyStartInfo = CreateAnimatedArtworkIntermediateCopyStartInfo(_inputUrl, intermediatePath);
                if (await TryRunAnimatedArtworkIntermediateEncodeAsync(
                        copyStartInfo, intermediatePath, "animated artwork probe-source intermediate (stream copy)"))
                {
                    var copyEntry = new AnimatedArtworkIntermediateEntry(intermediatePath, DateTimeOffset.UtcNow);
                    EvictAnimatedArtworkIntermediates();
                    return copyEntry;
                }

                DeleteFileIfExists(intermediatePath);
                var reencodeStartInfo = CreateAnimatedArtworkIntermediateReencodeStartInfo(_inputUrl, intermediatePath);
                AnimatedArtworkIntermediateEntry? entry;
                if (!await TryRunAnimatedArtworkIntermediateEncodeAsync(
                        reencodeStartInfo, intermediatePath, "animated artwork probe-source intermediate"))
                {
                    DeleteFileIfExists(intermediatePath);
                    _logger.LogDebug("Animated artwork probe-source intermediate was not created.");
                    return null;
                }

                entry = new AnimatedArtworkIntermediateEntry(intermediatePath, DateTimeOffset.UtcNow);

                EvictAnimatedArtworkIntermediates();
                return entry;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Animated artwork probe-source intermediate creation failed.");
                return null;
            }
        }

        private static void EvictAnimatedArtworkIntermediates()
        {
            lock (AnimatedArtworkIntermediateLock)
            {
                while (AnimatedArtworkIntermediates.Count > AnimatedArtworkMaxIntermediateEntries)
                {
                    KeyValuePair<string, Lazy<Task<AnimatedArtworkIntermediateEntry?>>>? oldestKey = null;
                    AnimatedArtworkIntermediateEntry? oldestEntry = null;
                    foreach (var pair in AnimatedArtworkIntermediates)
                    {
                        if (!pair.Value.IsValueCreated
                            || !pair.Value.Value.IsCompletedSuccessfully
                            || pair.Value.Value.Result is not { } entry)
                        {
                            continue;
                        }

                        if (oldestEntry == null || entry.CreatedUtc < oldestEntry.CreatedUtc)
                        {
                            oldestKey = pair;
                            oldestEntry = entry;
                        }
                    }

                    if (oldestKey == null)
                    {
                        break;
                    }

                    if (AnimatedArtworkIntermediates.TryRemove(oldestKey.Value.Key, out var removed)
                        && removed.Value.IsCompletedSuccessfully
                        && removed.Value.Result != null)
                    {
                        DeleteFileIfExists(removed.Value.Result.Path);
                    }
                }
            }
        }
    }

    private static async Task<long> RunSingleAnimatedArtworkEncodeAsync(
        string inputUrl,
        string temporaryPath,
        string format,
        AnimatedArtworkEncodeRung rung,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await AnimatedArtworkFfmpegGate.WaitAsync(cancellationToken);
        try
        {
            return await RunSingleAnimatedArtworkEncodeGuardedAsync(
                inputUrl,
                temporaryPath,
                format,
                rung,
                logger,
                cancellationToken);
        }
        finally
        {
            AnimatedArtworkFfmpegGate.Release();
        }
    }

    private static async Task<long> RunSingleAnimatedArtworkEncodeGuardedAsync(
        string inputUrl,
        string temporaryPath,
        string format,
        AnimatedArtworkEncodeRung rung,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateAnimatedArtworkFfmpegStartInfo(inputUrl);
        AddAnimatedArtworkFfmpegArguments(startInfo, format, rung);
        if (rung.Fps > 0)
        {
            startInfo.ArgumentList.Add("-frames:v");
            startInfo.ArgumentList.Add(
                (Math.Min(rung.Fps, AnimatedArtworkMaxFps) * AnimatedArtworkEncodeDurationSeconds)
                .ToString(CultureInfo.InvariantCulture));
        }
        // Output-side thread bound complementing the input-side one in
        // CreateAnimatedArtworkFfmpegStartInfo, so peak CPU per process stays at one
        // core on low-power hosts regardless of filter/encoder threading defaults.
        startInfo.ArgumentList.Add("-threads");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add(temporaryPath);

        var result = await RunAnimatedArtworkFfmpegProcessAsync(
            startInfo,
            logger,
            $"format {format} at width {rung.MaxWidth}",
            cancellationToken);
        if (!result.Started || result.TimedOut)
        {
            DeleteFileIfExists(temporaryPath);
            return 0;
        }

        if (result.ExitCode != 0)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "ffmpeg animated artwork encode failed for {Format} at width {MaxWidth}: {Error}",
                    format,
                    rung.MaxWidth,
                    LogSanitizer.OneLine(result.StdError.Trim()));
            }
            return 0;
        }

        return File.Exists(temporaryPath) ? new FileInfo(temporaryPath).Length : 0;
    }

    private sealed record AnimatedArtworkFfmpegRunResult(
        bool Started,
        bool TimedOut,
        int ExitCode,
        string StdError);

    private static async Task<AnimatedArtworkFfmpegRunResult> RunAnimatedArtworkFfmpegProcessAsync(
        ProcessStartInfo startInfo,
        ILogger logger,
        string description,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AnimatedArtworkFfmpegTimeout);
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(ex, "Failed to start ffmpeg animated artwork process.");
            return new AnimatedArtworkFfmpegRunResult(false, false, 0, string.Empty);
        }

        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            KillAnimatedArtworkFfmpeg(process, logger);
            logger.LogWarning(
                ex,
                "ffmpeg animated artwork process timed out after {TimeoutSeconds}s ({Description}).",
                (int)AnimatedArtworkFfmpegTimeout.TotalSeconds,
                LogSanitizer.OneLine(description));
            return new AnimatedArtworkFfmpegRunResult(true, true, 0, string.Empty);
        }
        catch (OperationCanceledException)
        {
            KillAnimatedArtworkFfmpeg(process, logger);
            throw;
        }

        var stderr = await stderrTask;
        return new AnimatedArtworkFfmpegRunResult(true, false, process.ExitCode, stderr);
    }

    private static void KillAnimatedArtworkFfmpeg(Process process, ILogger logger)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(ex, "Failed to kill timed-out ffmpeg animated artwork process.");
        }
    }

    private static void AddAnimatedArtworkFfmpegArguments(
        ProcessStartInfo startInfo,
        string format,
        AnimatedArtworkEncodeRung rung)
    {
        switch (format)
        {
            case AnimatedArtworkMp4:
                if (rung.Quality <= 0)
                {
                    startInfo.ArgumentList.Add("-an");
                    startInfo.ArgumentList.Add("-c");
                    startInfo.ArgumentList.Add("copy");
                    startInfo.ArgumentList.Add("-movflags");
                    startInfo.ArgumentList.Add("+faststart");
                }
                else
                {
                    startInfo.ArgumentList.Add("-an");
                    startInfo.ArgumentList.Add("-vf");
                    startInfo.ArgumentList.Add($"fps={rung.Fps},{BuildAnimatedArtworkScaleFilter(rung.MaxWidth)}");
                    startInfo.ArgumentList.Add("-c:v");
                    startInfo.ArgumentList.Add("libx264");
                    startInfo.ArgumentList.Add("-preset");
                    startInfo.ArgumentList.Add("veryfast");
                    startInfo.ArgumentList.Add("-crf");
                    startInfo.ArgumentList.Add(rung.Quality.ToString(CultureInfo.InvariantCulture));
                    startInfo.ArgumentList.Add("-pix_fmt");
                    startInfo.ArgumentList.Add("yuv420p");
                    startInfo.ArgumentList.Add("-movflags");
                    startInfo.ArgumentList.Add("+faststart");
                }
                break;

            case AnimatedArtworkWebp:
                startInfo.ArgumentList.Add("-an");
                startInfo.ArgumentList.Add("-vf");
                startInfo.ArgumentList.Add($"fps={rung.Fps},{BuildAnimatedArtworkScaleFilter(rung.MaxWidth)}");
                startInfo.ArgumentList.Add("-loop");
                startInfo.ArgumentList.Add("0");
                startInfo.ArgumentList.Add("-c:v");
                startInfo.ArgumentList.Add("libwebp");
                startInfo.ArgumentList.Add("-quality");
                startInfo.ArgumentList.Add(rung.Quality.ToString(CultureInfo.InvariantCulture));
                // Effort 1 encodes roughly a third faster than the default effort 4 for a
                // few percent larger files, which the budget search absorbs by landing a
                // couple of quality points lower. Matters on NAS/Raspberry Pi hosts.
                startInfo.ArgumentList.Add("-compression_level");
                startInfo.ArgumentList.Add("1");
                break;

            case AnimatedArtworkGif:
                startInfo.ArgumentList.Add("-an");
                startInfo.ArgumentList.Add("-vf");
                startInfo.ArgumentList.Add(
                    $"fps={rung.Fps},{BuildAnimatedArtworkScaleFilter(rung.MaxWidth)},split[a][b];"
                    + "[a]palettegen=stats_mode=diff[p];"
                    + $"[b][p]paletteuse=dither={rung.GifDither}:diff_mode=rectangle");
                startInfo.ArgumentList.Add("-loop");
                startInfo.ArgumentList.Add("0");
                break;

            default:
                break;
        }
    }

    private static string BuildAnimatedArtworkScaleFilter(int maxWidth)
        => maxWidth <= 0
            ? "scale=iw:-2:flags=lanczos"
            : $"scale='min(iw,{maxWidth.ToString(CultureInfo.InvariantCulture)})':-2:flags=lanczos";

    private sealed record AnimatedArtworkEncodeRung(int MaxWidth, int Quality, int Fps, string GifDither = "none");

    private static IReadOnlyList<AnimatedArtworkEncodeRung> GetAnimatedArtworkEncodeLadder(string format, long maxSizeBytes)
    {
        // Geometry rungs step down only while no encode at that geometry fits the budget;
        // within a rung the quality knob (WebP quality / MP4 CRF / GIF fps) is predicted
        // and interpolated toward the budget. Top rungs start at the best quality the
        // format offers so a fitting top probe is already maximum quality, and the final
        // emergency rungs are sized so their floor encodes fit any supported budget
        // (minimum 1 MB) for an encodable source; probes are reserved in
        // RunFfmpegAnimatedArtworkAsync so the search always reaches them. The configured
        // budget is a hard cap: oversize candidates are never written to the output path.
        // Widths never upscale (scale='min(iw,…)'), so a wide top rung is safe for any source.
        var budgetedOutput = maxSizeBytes > 0;
        return format switch
        {
            AnimatedArtworkMp4 => budgetedOutput
                ?
                [
                    new AnimatedArtworkEncodeRung(0, 0, 0),
                    new AnimatedArtworkEncodeRung(960, 18, 12),
                    new AnimatedArtworkEncodeRung(800, 20, 12),
                    new AnimatedArtworkEncodeRung(640, 22, 10),
                    new AnimatedArtworkEncodeRung(512, 24, 10),
                    new AnimatedArtworkEncodeRung(400, 27, 8),
                    new AnimatedArtworkEncodeRung(320, 30, 6),
                    new AnimatedArtworkEncodeRung(240, 33, 5)
                ]
                :
                [
                    new AnimatedArtworkEncodeRung(0, 0, 0),
                    new AnimatedArtworkEncodeRung(960, 18, 12)
                ],
            AnimatedArtworkWebp => budgetedOutput
                ?
                [
                    new AnimatedArtworkEncodeRung(1200, 92, 12),
                    new AnimatedArtworkEncodeRung(960, 90, 10),
                    new AnimatedArtworkEncodeRung(800, 88, 10),
                    new AnimatedArtworkEncodeRung(640, 85, 8),
                    new AnimatedArtworkEncodeRung(512, 80, 8),
                    new AnimatedArtworkEncodeRung(400, 72, 6),
                    new AnimatedArtworkEncodeRung(320, 62, 6),
                    new AnimatedArtworkEncodeRung(240, 55, 5),
                    new AnimatedArtworkEncodeRung(160, 50, 4)
                ]
                :
                [new AnimatedArtworkEncodeRung(1200, 92, 12)],
            AnimatedArtworkGif => budgetedOutput
                ?
                [
                    new AnimatedArtworkEncodeRung(640, 0, 12, "bayer:bayer_scale=4"),
                    new AnimatedArtworkEncodeRung(512, 0, 10, "bayer:bayer_scale=4"),
                    new AnimatedArtworkEncodeRung(400, 0, 8, "bayer:bayer_scale=5"),
                    new AnimatedArtworkEncodeRung(320, 0, 8, "bayer:bayer_scale=5"),
                    new AnimatedArtworkEncodeRung(240, 0, 6, "none"),
                    new AnimatedArtworkEncodeRung(200, 0, 5, "none"),
                    new AnimatedArtworkEncodeRung(160, 0, 4, "none")
                ]
                :
                [new AnimatedArtworkEncodeRung(640, 0, 12, "bayer:bayer_scale=4")],
            _ => [new AnimatedArtworkEncodeRung(0, 0, 0)]
        };
    }

    private static string? ResolveExecutablePath(IEnumerable<string> candidates)
        => DownloadFileUtilities.ResolveExecutablePath(candidates, "DEEZSPOTAG_FFMPEG_PATH");

    internal static (string Square, string Tall) ResolveAnimatedArtworkStems(AnimatedArtworkSaveRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SquareFileName)
            || !string.IsNullOrWhiteSpace(request.TallFileName))
        {
            return (
                AnimatedArtworkNaming.ResolveSquareStem(request.SquareFileName),
                AnimatedArtworkNaming.ResolveTallStem(request.TallFileName));
        }

        var baseName = BuildAnimatedArtworkBaseName(request.BaseFileName, request.Artist, request.Album);
        return (baseName, $"{baseName}_tall");
    }

    private static bool RemoveOldAnimatedArtworkFiles(AnimatedArtworkSaveRequest request)
    {
        if (!request.RemoveOldArtwork
            || string.IsNullOrWhiteSpace(request.OutputDir)
            || !Directory.Exists(request.OutputDir))
        {
            return false;
        }

        var stems = ResolveAnimatedArtworkStems(request);
        var removed = false;
        foreach (var path in Directory.EnumerateFiles(request.OutputDir).ToList())
        {
            var extension = Path.GetExtension(path);
            if (!extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(path);
            if (stem.Contains(".tmp.", StringComparison.Ordinal)
                && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddHours(-1))
            {
                // Stale probe candidate leaked by an interrupted conversion (app exit
                // mid-encode). The age guard leaves candidates of any conversion still
                // running elsewhere untouched.
                try
                {
                    File.Delete(path);
                    removed = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (request.Logger.IsEnabled(LogLevel.Debug))
                    {
                        request.Logger.LogDebug(ex, "Animated artwork stale probe temp delete failed for {Path}.", LogSanitizer.OneLine(path));
                    }
                }

                continue;
            }

            if (!AnimatedArtworkNaming.IsRecognizedAnimatedStem(stem, stems.Square, stems.Tall)
                || AnimatedArtworkNaming.IsCurrentStem(stem, stems.Square, stems.Tall))
            {
                continue;
            }

            try
            {
                File.Delete(path);
                removed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (request.Logger.IsEnabled(LogLevel.Debug))
                {
                    request.Logger.LogDebug(ex, "Animated artwork leftover delete failed for {Path}.", LogSanitizer.OneLine(path));
                }
            }
        }

        removed |= RemoveOrphanedAnimatedArtworkBudgetMarkers(request.OutputDir, request.Logger, removed);
        return removed;
    }

    private static bool RemoveOrphanedAnimatedArtworkBudgetMarkers(string outputDir, ILogger logger, bool removed)
    {
        foreach (var markerPath in Directory.EnumerateFiles(outputDir, $"*.{AnimatedArtworkBudgetMarkerSuffix}").ToList())
        {
            var mediaPath = markerPath[..^("." + AnimatedArtworkBudgetMarkerSuffix).Length];
            if (File.Exists(mediaPath))
            {
                continue;
            }

            try
            {
                File.Delete(markerPath);
                removed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "Animated artwork budget marker delete failed for {Path}.", LogSanitizer.OneLine(markerPath));
                }
            }
        }

        return removed;
    }

    private static string BuildAnimatedArtworkBaseName(string? baseFileName, string? artist, string? album)
    {
        if (!string.IsNullOrWhiteSpace(baseFileName))
        {
            return SanitizeFileNameSegment(baseFileName.Trim());
        }

        var safeArtist = SanitizeFileNameSegment(string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist.Trim());
        var safeAlbum = SanitizeFileNameSegment(string.IsNullOrWhiteSpace(album) ? "Unknown Album" : album.Trim());
        return $"{safeArtist} - {safeAlbum}";
    }

    private static string SanitizeFileNameSegment(string value)
    {
        return DownloadFileUtilities.SanitizeFilename(value, UnknownValue);
    }

    private sealed record AnimatedArtworkUrls(string? SquareUrl, string? TallUrl, bool NoArtwork = false);
}
