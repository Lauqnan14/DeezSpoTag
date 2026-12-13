using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Identity;
using System.Net;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Web.Services.Audiomack;

namespace DeezSpoTag.Web.Services.LinkMapping;

public sealed class DeezerLinkMappingService
{
    private const int DeezerSearchLimit = 4;
    private const double MinMetadataSearchScore = 0.30d;
    private const string TrackSearchType = "track";
    private const string AlbumSearchType = "album";
    private const string ArtistSearchType = "artist";
    private const string PlaylistSearchType = "playlist";
    private const string SongSourceType = "song";
    private const string ChannelSourceType = "channel";

    private readonly ITrackIdentityResolver _trackIdentityResolver;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AudiomackApiClient _audiomackClient;
    private readonly ILogger<DeezerLinkMappingService> _logger;

    public DeezerLinkMappingService(
        ITrackIdentityResolver trackIdentityResolver,
        IHttpClientFactory httpClientFactory,
        AudiomackApiClient audiomackClient,
        ILogger<DeezerLinkMappingService> logger)
    {
        _trackIdentityResolver = trackIdentityResolver;
        _httpClientFactory = httpClientFactory;
        _audiomackClient = audiomackClient;
        _logger = logger;
    }

    public async Task<DeezerLinkMappingResult> MapToDeezerAsync(string? url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return DeezerLinkMappingResult.Unavailable(ExternalLinkSource.Unknown, "URL is required.");
        }

        if (!TryNormalizeHttpUrl(url, out var normalizedUrl))
        {
            return DeezerLinkMappingResult.Unavailable(ExternalLinkSource.Unknown, "Invalid URL.");
        }

        var source = ExternalLinkClassifier.Classify(normalizedUrl);
        if (source != ExternalLinkSource.Deezer && IsPlaylistUrl(normalizedUrl))
        {
            return DeezerLinkMappingResult.Unavailable(
                source,
                "Playlist links are resolved per-track and must be opened using their source playlist flow.");
        }

        if (DeezerLinkParser.TryParse(normalizedUrl, out var directDeezer))
        {
            return DeezerLinkMappingResult.Success(source, directDeezer);
        }

        if (source == ExternalLinkSource.Audiomack)
        {
            var audiomackMapped = await TryMapAudiomackSongAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);
            if (audiomackMapped != null)
            {
                return DeezerLinkMappingResult.Success(source, audiomackMapped);
            }

            return DeezerLinkMappingResult.Unavailable(source, "No Deezer mapping found for this Audiomack link.");
        }

        PlatformLinkResult? mapped = null;
        try
        {
            mapped = await ResolveMappedIdentityAsync(normalizedUrl, source, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Central Deezer mapping failed for url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(normalizedUrl));
            }
        }

        if (DeezerLinkParser.TryParse(mapped?.DeezerUrl, out var mappedDeezer))
        {
            return DeezerLinkMappingResult.Success(source, mappedDeezer);
        }

        // SoundCloud is the one source whose central resolution is authoritative end to end, so the permissive
        // fallback below is withheld from it. Without this, hydrating a SoundCloud URL would be enough to arm
        // a Levenshtein search that accepts a 0.30 match, and a mapping the central resolver rejected on
        // purpose would be quietly rescued by an unrelated result. A miss stays a miss.
        if (!IsStrictlyResolvedSource(source))
        {
            var searchedDeezer = await TryMapByMetadataSearchAsync(normalizedUrl, source, mapped, cancellationToken);
            if (searchedDeezer != null)
            {
                return DeezerLinkMappingResult.Success(source, searchedDeezer);
            }
        }

        return DeezerLinkMappingResult.Unavailable(source, "No Deezer mapping found.");
    }

    /// <summary>
    /// Audiomack song links hydrate through the Audiomack API, then resolve to
    /// Deezer through the strict identity resolver (ISRC/title/artist/duration).
    /// Album and playlist links are collections: they resolve per-track in
    /// their source tracklist flow, never to a single Deezer item here.
    /// </summary>
    private async Task<DeezerLinkDescriptor?> TryMapAudiomackSongAsync(
        string normalizedUrl,
        CancellationToken cancellationToken)
    {
        if (!AudiomackIdNormalizer.TryParseAudiomackUrl(normalizedUrl, out var link)
            || !link.Type.Equals("song", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var song = await _audiomackClient.GetSongAsync(link.ArtistSlug, link.Slug, cancellationToken).ConfigureAwait(false);
            if (song == null)
            {
                return null;
            }

            var resolution = await _trackIdentityResolver.ResolveAsync(
                new TrackIdentityResolutionRequest(
                    SourcePlatform: "audiomack",
                    SourceUrl: normalizedUrl,
                    Title: song.Title,
                    Artist: string.IsNullOrWhiteSpace(song.Artist) ? song.UploaderName : song.Artist,
                    Album: song.Album,
                    Isrc: song.Isrc,
                    DurationMs: song.DurationSeconds is > 0 ? song.DurationSeconds * 1000 : null,
                    TargetPlatforms: new[] { "deezer" }),
                cancellationToken).ConfigureAwait(false);

            var deezerAlbumId = resolution.DeezerAlbumId?.Trim();
            if (string.IsNullOrWhiteSpace(deezerAlbumId) || !long.TryParse(deezerAlbumId, out _))
            {
                deezerAlbumId = null;
            }

            if (DeezerLinkParser.TryParse(resolution.DeezerUrl, out var descriptor))
            {
                return descriptor with { DeezerAlbumId = deezerAlbumId };
            }

            var deezerId = resolution.DeezerId?.Trim();
            return !string.IsNullOrWhiteSpace(deezerId) && long.TryParse(deezerId, out _)
                ? new DeezerLinkDescriptor("track", deezerId, $"https://www.deezer.com/track/{deezerId}", deezerAlbumId)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Audiomack Deezer mapping failed for url {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(normalizedUrl));
            }

            return null;
        }
    }

    private async Task<PlatformLinkResult?> ResolveMappedIdentityAsync(
        string normalizedUrl,
        ExternalLinkSource source,
        CancellationToken cancellationToken)
    {
        var resolution = await _trackIdentityResolver.ResolveAsync(
            new TrackIdentityResolutionRequest(
                SourcePlatform: SourceToPlatform(source),
                SourceUrl: normalizedUrl,
                Title: null,
                Artist: null,
                Album: null,
                Isrc: null,
                DurationMs: null,
                TargetPlatforms: new[] { "deezer", "spotify", "apple", "qobuz", "tidal", "amazon" }),
            cancellationToken);

        var mapped = new PlatformLinkResult
        {
            DeezerId = resolution.DeezerId,
            DeezerUrl = resolution.DeezerUrl,
            SpotifyId = resolution.SpotifyId,
            SpotifyUrl = resolution.SpotifyUrl,
            AppleMusicUrl = resolution.AppleUrl,
            QobuzUrl = resolution.QobuzUrl,
            TidalUrl = resolution.TidalUrl,
            AmazonUrl = resolution.AmazonUrl,
            Isrc = resolution.Isrc,
            SourceTitle = resolution.Title,
            SourceArtist = resolution.Artist,
            SourceType = SongSourceType
        };

        return mapped.HasAnyResolvedLink() || !string.IsNullOrWhiteSpace(mapped.Isrc)
            ? mapped
            : null;
    }

    private static string? SourceToPlatform(ExternalLinkSource source)
        => source switch
        {
            ExternalLinkSource.Deezer => "deezer",
            ExternalLinkSource.Spotify => "spotify",
            ExternalLinkSource.AppleMusic => "apple",
            ExternalLinkSource.Qobuz => "qobuz",
            ExternalLinkSource.Tidal => "tidal",
            // Tells the central resolver the source URL must be hydrated through SoundCloud before any target
            // platform is resolved. Without this arm the resolver receives a null platform, hydrates nothing,
            // and every target is reported unresolved.
            ExternalLinkSource.SoundCloud => "soundcloud",
            ExternalLinkSource.Audiomack => "audiomack",
            _ => null
        };

    /// <summary>
    ///     Sources for which the central identity resolver is the final word on Deezer mapping.
    /// </summary>
    /// <remarks>
    ///     For these the permissive title-similarity fallback is not consulted, because the central resolver
    ///     already tried the ISRC and then a strictly validated metadata search. Running the fallback
    ///     afterwards would amount to a third, weaker resolver able to overturn a deliberate rejection.
    /// </remarks>
    private static bool IsStrictlyResolvedSource(ExternalLinkSource source)
        => source is ExternalLinkSource.SoundCloud or ExternalLinkSource.Audiomack;

    private async Task<DeezerLinkDescriptor?> TryMapByMetadataSearchAsync(
        string normalizedUrl,
        ExternalLinkSource source,
        PlatformLinkResult? mapped,
        CancellationToken cancellationToken)
    {
        if (mapped == null
            || !TryBuildMetadataSearchRequest(normalizedUrl, mapped, out var searchType, out var query))
        {
            return null;
        }

        var candidate = await SearchBestDeezerCandidateAsync(searchType, query, cancellationToken);
        if (candidate == null)
        {
            return null;
        }

        if (DeezerLinkParser.TryParse(candidate.Url, out var descriptor))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Deezer metadata mapping matched {Source} to {DeezerUrl} using query \"{Query}\".",
                    source.ToClientValue(),
                    descriptor.Url,
                    query);
            }
            return descriptor;
        }

        return null;
    }

    private static bool TryBuildMetadataSearchRequest(
        string normalizedUrl,
        PlatformLinkResult mapped,
        out string searchType,
        out string query)
    {
        searchType = string.Empty;
        query = string.Empty;

        var sourceTitle = NormalizeWhitespace(mapped.SourceTitle);
        if (string.IsNullOrWhiteSpace(sourceTitle))
        {
            return false;
        }

        searchType = InferSearchType(normalizedUrl, mapped.SourceType);
        if (string.IsNullOrWhiteSpace(searchType))
        {
            return false;
        }

        var sourceArtist = NormalizeWhitespace(mapped.SourceArtist);
        query = searchType switch
        {
            TrackSearchType or AlbumSearchType or ArtistSearchType when !string.IsNullOrWhiteSpace(sourceArtist)
                => $"{sourceTitle} {sourceArtist}",
            _ => sourceTitle
        };

        return !string.IsNullOrWhiteSpace(query);
    }

    private static string InferSearchType(string normalizedUrl, string? sourceType)
    {
        if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.ToLowerInvariant();
            if (path.Contains("/playlist", StringComparison.Ordinal)
                || uri.Query.Contains("list=", StringComparison.OrdinalIgnoreCase))
            {
                return PlaylistSearchType;
            }

            if (path.Contains("/album", StringComparison.Ordinal))
            {
                return AlbumSearchType;
            }

            if (path.Contains("/artist", StringComparison.Ordinal)
                || path.Contains("/channel", StringComparison.Ordinal))
            {
                return ArtistSearchType;
            }

            if (path.Contains("/track", StringComparison.Ordinal)
                || path.Contains("/song", StringComparison.Ordinal)
                || uri.Query.Contains("v=", StringComparison.OrdinalIgnoreCase))
            {
                return TrackSearchType;
            }
        }

        var normalizedType = NormalizeWhitespace(sourceType).ToLowerInvariant();
        return normalizedType switch
        {
            SongSourceType or TrackSearchType => TrackSearchType,
            AlbumSearchType => AlbumSearchType,
            PlaylistSearchType => PlaylistSearchType,
            ArtistSearchType or ChannelSourceType => ArtistSearchType,
            _ => string.Empty
        };
    }

    private async Task<DeezerSearchCandidate?> SearchBestDeezerCandidateAsync(
        string searchType,
        string query,
        CancellationToken cancellationToken)
    {
        try
        {
            var url =
                $"https://api.deezer.com/search/{searchType}?q={WebUtility.UrlEncode(query)}&limit={DeezerSearchLimit}";
            using var client = _httpClientFactory.CreateClient();
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty("data", out var dataElement)
                || dataElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var normalizedQuery = NormalizeForSimilarity(query);
            var bestScore = 0d;
            DeezerSearchCandidate? best = null;

            foreach (var candidateElement in dataElement.EnumerateArray())
            {
                var candidate = TryBuildDeezerSearchCandidate(candidateElement, normalizedQuery);
                if (candidate != null && candidate.Score > bestScore)
                {
                    bestScore = candidate.Score;
                    best = candidate;
                }
            }

            if (best == null || best.Score < MinMetadataSearchScore)
            {
                return null;
            }

            return best;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Deezer metadata search mapping failed for query {Query}.", query);
            }
            return null;
        }
    }

    private static DeezerSearchCandidate? TryBuildDeezerSearchCandidate(JsonElement candidateElement, string normalizedQuery)
    {
        var urlCandidate = GetJsonString(candidateElement, "link");
        if (string.IsNullOrWhiteSpace(urlCandidate))
        {
            return null;
        }

        var title = ResolveCandidateTitle(candidateElement);
        var artist = candidateElement.TryGetProperty("artist", out var artistElement)
            ? GetJsonString(artistElement, "name")
            : string.Empty;
        var candidateText = NormalizeForSimilarity($"{title} {artist}");
        var score = TextMatchUtils.ComputeNormalizedSimilarity(normalizedQuery, candidateText);
        return new DeezerSearchCandidate(urlCandidate, score);
    }

    private static string ResolveCandidateTitle(JsonElement candidateElement)
    {
        var title = GetJsonString(candidateElement, "title");
        return string.IsNullOrWhiteSpace(title)
            ? GetJsonString(candidateElement, "name")
            : title;
    }

    private static string NormalizeWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return string.Join(" ", value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string NormalizeForSimilarity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var buffer = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer.Append(char.ToLowerInvariant(ch));
            }
            else if (char.IsWhiteSpace(ch))
            {
                buffer.Append(' ');
            }
        }

        return NormalizeWhitespace(buffer.ToString());
    }

    private static string GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool IsPlaylistUrl(string normalizedUrl)
    {
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.Contains("/playlist", StringComparison.Ordinal)
               || uri.Query.Contains("list=", StringComparison.OrdinalIgnoreCase)
               || path.Contains("/sets/", StringComparison.Ordinal) // SoundCloud
               || path.Contains("/mix/", StringComparison.Ordinal); // Tidal mix
    }

    private static bool TryNormalizeHttpUrl(string value, out string normalized)
    {
        normalized = string.Empty;

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalized = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
        return true;
    }

    private sealed record DeezerSearchCandidate(string Url, double Score);
}

public sealed record DeezerLinkMappingResult(
    bool Available,
    string Source,
    string DeezerType,
    string DeezerId,
    string DeezerUrl,
    string Reason)
{
    /// <summary>Deezer album containing the mapped track, when the resolver observed one.</summary>
    public string DeezerAlbumId { get; init; } = string.Empty;

    public static DeezerLinkMappingResult Success(ExternalLinkSource source, DeezerLinkDescriptor deezer)
        => new(
            Available: true,
            Source: source.ToClientValue(),
            DeezerType: deezer.Type,
            DeezerId: deezer.Id,
            DeezerUrl: deezer.Url,
            Reason: string.Empty)
        {
            DeezerAlbumId = deezer.DeezerAlbumId ?? string.Empty
        };

    public static DeezerLinkMappingResult Unavailable(ExternalLinkSource source, string reason)
        => new(
            Available: false,
            Source: source.ToClientValue(),
            DeezerType: string.Empty,
            DeezerId: string.Empty,
            DeezerUrl: string.Empty,
            Reason: reason);
}
