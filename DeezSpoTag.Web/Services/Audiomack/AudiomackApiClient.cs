using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Security;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>
/// A song candidate parsed from Audiomack's web API. Field names follow
/// Audiomack's own JSON; every field is optional and parsed defensively
/// because the API is undocumented and shapes may drift.
/// </summary>
public sealed record AudiomackSongCandidate(
    string? Id,
    string? Title,
    string? Artist,
    string? Album,
    string? Genre,
    string? Mood,
    string? Isrc,
    string? Label,
    int? DurationSeconds,
    string? ArtworkUrl,
    string? ReleasedDate,
    string? Url,
    string? UrlSlug,
    string? ArtistSlug,
    string? UploaderName,
    string? AlbumId)
{
    /// <summary>Creator-set subgenres; empty when the payload omits them.</summary>
    public IReadOnlyList<string> Subgenres { get; init; } = Array.Empty<string>();

    /// <summary>Creator-set moods; empty when the payload omits them.</summary>
    public IReadOnlyList<string> Moods { get; init; } = Array.Empty<string>();

    /// <summary>Public-page user tags (slugs); empty when the payload omits them.</summary>
    public IReadOnlyList<string> UserTags { get; init; } = Array.Empty<string>();

    /// <summary>Public-page display tags; location chips use <c>-&gt;</c> and are not music.</summary>
    public IReadOnlyList<string> TagDisplay { get; init; } = Array.Empty<string>();

    /// <summary>Alternate artist list when the payload ships <c>artists: []</c>.</summary>
    public IReadOnlyList<string> Artists { get; init; } = Array.Empty<string>();

    /// <summary>Featured-credit string from the public song object.</summary>
    public string? Featuring { get; init; }

    /// <summary>Audiomack entity type (<c>song</c>, <c>audiobook</c>, <c>podcast</c>).</summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Audiomack's own uploader/artist id (<c>uploader.id</c>). Audiomack exposes a
    /// single artist entity on a track — the uploader — so this is the artist id and
    /// there is no separate album-artist id to capture; it is never derived from
    /// another provider's id.
    /// </summary>
    public string? UploaderId { get; init; }

    /// <summary>Song UPC (<c>upc</c>) — the barcode tag, when the payload carries one.</summary>
    public string? Upc { get; init; }

    /// <summary>Raw explicitness flag (<c>explicit</c>): Audiomack sends "yes"/"no".</summary>
    public string? Explicit { get; init; }

    /// <summary>Alternate typed-tags container: (name, audiomack-declared type). Null unless the payload uses it.</summary>
    public IReadOnlyList<(string Name, string? Type)>? TypedTags { get; init; }

    /// <summary>
    /// Audiomack album slug from the structured <c>album_details</c> object, when
    /// present. Many playlist/chart rows leave the flat <c>album</c> string blank
    /// while still carrying the linked album here.
    /// </summary>
    public string? AlbumSlug { get; init; }

    /// <summary>Album artist name from <c>album_details</c> (<c>artist</c>/<c>uploader_name</c>).</summary>
    public string? AlbumArtist { get; init; }

    /// <summary>Album artist slug from <c>album_details.uploader_url_slug</c>.</summary>
    public string? AlbumArtistSlug { get; init; }

    /// <summary>Album UPC from <c>album_details.upc</c>, when Audiomack carries one.</summary>
    public string? AlbumUpc { get; init; }

    public bool HasIdentity => !string.IsNullOrWhiteSpace(Id) || !string.IsNullOrWhiteSpace(Url);

    /// <summary>
    /// Parses a song object defensively. Unknown or reshaped fields degrade to null
    /// instead of throwing, so one odd result never breaks a run.
    /// </summary>
    public static AudiomackSongCandidate? FromJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var title = GetStringOrNull(element, "title");
        var id = GetNumberOrStringOrNull(element, "id") ?? GetStringOrNull(element, "music_id");
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var artist = GetStringOrNull(element, "artist");

        // Audiomack often leaves the flat `album` string blank on playlist/chart
        // rows while still linking the song to its album via the structured
        // `album_details` object (id/title/url_slug/uploader/upc). Read that
        // object (or an object-valued `album`) so the album title and Audiomack
        // album identity survive instead of rendering as Unknown downstream.
        var albumObject = GetAlbumObjectOrNull(element);
        var albumDetailsTitle = albumObject is { } albumElement
            ? GetStringOrNull(albumElement, "title") ?? GetStringOrNull(albumElement, "name")
            : null;
        var albumDetailsId = albumObject is { } albumIdElement
            ? GetNumberOrStringOrNull(albumIdElement, "id")
            : null;
        var albumDetailsSlug = albumObject is { } albumSlugElement
            ? GetStringOrNull(albumSlugElement, "url_slug")
            : null;
        var albumDetailsArtist = albumObject is { } albumArtistElement
            ? GetStringOrNull(albumArtistElement, "artist")
                ?? GetStringOrNull(albumArtistElement, "uploader_name")
                ?? GetNestedUploaderStringOrNull(albumArtistElement, "name")
            : null;
        var albumDetailsArtistSlug = albumObject is { } albumArtistSlugElement
            ? GetStringOrNull(albumArtistSlugElement, "uploader_url_slug")
                ?? GetNestedUploaderStringOrNull(albumArtistSlugElement, "url_slug")
            : null;
        var albumDetailsUpc = albumObject is { } albumUpcElement
            ? GetStringOrNull(albumUpcElement, "upc")
            : null;

        var uploaderName = null as string;
        var uploaderUrlSlug = null as string;
        var uploaderId = null as string;
        var uploaderLabel = null as string;
        var uploaderGenre = null as string;
        if (element.TryGetProperty("uploader", out var uploader) && uploader.ValueKind == JsonValueKind.Object)
        {
            uploaderName = GetStringOrNull(uploader, "name") ?? GetStringOrNull(uploader, "url_slug");
            uploaderUrlSlug = GetStringOrNull(uploader, "url_slug");
            uploaderId = GetNumberOrStringOrNull(uploader, "id");
            // The real captured payload carries the label on the uploader, not on the
            // song row, so without this fallback a fetched label was dropped.
            uploaderLabel = GetStringOrNull(uploader, "label") ?? GetStringOrNull(uploader, "label_name");
            uploaderGenre = GetNameOrStringOrNull(uploader, "genre");
        }

        return new AudiomackSongCandidate(
            Id: id,
            Title: title,
            Artist: artist,
            Album: albumDetailsTitle ?? GetNameOrStringOrNull(element, "album"),
            Genre: GetNameOrStringOrNull(element, "genre") ?? uploaderGenre,
            Mood: GetStringOrNullAny(element, "mood", "Mood"),
            Isrc: GetStringOrNull(element, "isrc") ?? GetStringOrNull(element, "isrcCode"),
            Label: GetStringOrNull(element, "label") ?? uploaderLabel,
            DurationSeconds: GetIntOrNull(element, "duration") ?? GetIntOrNull(element, "duration_seconds"),
            ArtworkUrl: GetHttpUrlOrNull(element, "image") ?? GetHttpUrlOrNull(element, "artwork") ?? GetHttpUrlOrNull(element, "artwork_url"),
            ReleasedDate: GetStringOrNull(element, "released_date")
                ?? GetStringOrNull(element, "released")
                ?? GetStringOrNull(element, "created_date")
                ?? GetNumberOrStringOrNull(element, "original_release_date"),
            Url: GetHttpUrlOrNull(element, "url")
                ?? GetHttpUrlOrNull(element, "full_url")
                ?? GetHttpUrlOrNull(element, "share_url")
                ?? GetLinkSelfOrNull(element),
            UrlSlug: GetStringOrNull(element, "url_slug"),
            ArtistSlug: GetStringOrNull(element, "artist_slug") ?? uploaderUrlSlug,
            UploaderName: uploaderName,
            AlbumId: GetNumberOrStringOrNull(element, "album_id") ?? albumDetailsId)
        {
            AlbumSlug = albumDetailsSlug,
            AlbumArtist = albumDetailsArtist,
            AlbumArtistSlug = albumDetailsArtistSlug,
            AlbumUpc = albumDetailsUpc,
            Subgenres = GetStringArrayOrNullAny(element, "subgenres", "subGenres"),
            Moods = GetStringArrayOrNullAny(element, "moods", "Moods"),
            // The signed API uses snake_case; the public page payload uses
            // camelCase (displayTags/userTags). Accept both so page enrichment
            // does not silently drop the only tag evidence a song carries.
            UserTags = GetCommaSeparatedOrEmptyAny(element, "usertags", "userTags"),
            TagDisplay = GetCommaSeparatedOrEmptyAny(element, "tagdisplay", "displayTags", "tagDisplay"),
            Artists = GetStringArrayOrNull(element, "artists"),
            Featuring = GetStringOrNull(element, "featuring"),
            ContentType = GetStringOrNull(element, "type"),
            UploaderId = uploaderId,
            Upc = GetStringOrNull(element, "upc"),
            Explicit = GetNumberOrStringOrNull(element, "explicit"),
            TypedTags = GetTypedTagsOrNull(element)
        };
    }

    private static IReadOnlyList<(string Name, string? Type)>? GetTypedTagsOrNull(JsonElement element)
    {
        if (!element.TryGetProperty("tags", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var output = new List<(string Name, string? Type)>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetStringOrNull(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var type = GetStringOrNull(item, "type");
            output.Add((name, type));
        }

        return output.Count > 0 ? output : null;
    }

    private static JsonElement? GetAlbumObjectOrNull(JsonElement element)
    {
        if (element.TryGetProperty("album_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            return details;
        }

        if (element.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
        {
            return album;
        }

        return null;
    }

    private static string? GetNestedUploaderStringOrNull(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty("uploader", out var uploader) && uploader.ValueKind == JsonValueKind.Object)
        {
            return GetStringOrNull(uploader, propertyName);
        }

        return null;
    }

    private static IReadOnlyList<string> GetStringArrayOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var output = new List<string>();
        foreach (var item in value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(item.GetString())))
        {
            output.Add(item.GetString()!.Trim());
        }

        return output;
    }

    private static string? GetStringOrNull(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim()
            : null;

    private static string? GetNameOrStringOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim();
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            return GetStringOrNull(value, "name")
                ?? GetStringOrNull(value, "slug")
                ?? GetStringOrNull(value, "title");
        }

        return null;
    }

    private static string? GetLinkSelfOrNull(JsonElement element)
    {
        if (!element.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetHttpUrlOrNull(links, "self");
    }

    private static string? GetStringOrNullAny(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var value = GetStringOrNull(element, propertyName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> GetStringArrayOrNullAny(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var values = GetStringArrayOrNull(element, propertyName);
            if (values.Count > 0)
            {
                return values;
            }
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> GetCommaSeparatedOrEmptyAny(JsonElement element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var values = GetCommaSeparatedOrEmpty(element, propertyName);
            if (values.Count > 0)
            {
                return values;
            }
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> GetCommaSeparatedOrEmpty(JsonElement element, string propertyName)
    {
        var raw = GetStringOrNull(element, propertyName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length > 0)
            .ToArray();
    }

    private static string? GetNumberOrStringOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString())
                ? null
                : value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static int? GetIntOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : int.TryParse(value.GetString(), out var parsed) ? parsed : null;
    }

    private static string? GetHttpUrlOrNull(JsonElement element, string propertyName)
    {
        var url = GetStringOrNull(element, propertyName);
        return url is not null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? url
            : null;
    }
}

/// <summary>An Audiomack artist resolved from the public search API.</summary>
public sealed record AudiomackArtistCandidate(long? Id, string UrlSlug, string Name, bool Verified);

/// <summary>Request body for the library "Edit Audiomack ID" action.</summary>
public sealed record AudiomackIdUpdateRequest(string AudiomackId);

/// <summary>
/// Minimal client for Audiomack's first-party web API (api.audiomack.com/v1).
/// Requests carry no cookies, no login and no user tokens: they are signed with
/// the same two-legged OAuth 1.0a HMAC-SHA1 identity the audiomack.com player
/// publishes in its own JavaScript bundle. That identity is discovered at
/// runtime by <see cref="AudiomackWebCredentialsProvider"/> (with last-known
/// values only as a bootstrap fallback), so an Audiomack-side rotation
/// self-heals instead of failing forever.
/// </summary>
public sealed class AudiomackApiClient
{
    public const string SourceName = "audiomack";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AudiomackWebCredentialsProvider _credentialsProvider;
    private readonly ILogger<AudiomackApiClient> _logger;

    public AudiomackApiClient(
        IHttpClientFactory httpClientFactory,
        AudiomackWebCredentialsProvider credentialsProvider,
        ILogger<AudiomackApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialsProvider = credentialsProvider;
        _logger = logger;
    }

    /// <summary>
    /// Searches Audiomack for an artist by name. Prefers the verified-artist
    /// result when its name matches; otherwise takes the first uploader whose
    /// name matches. Returns null when nothing matches confidently.
    /// </summary>
    public async Task<AudiomackArtistCandidate?> SearchArtistAsync(string? artistName, CancellationToken cancellationToken = default)
    {
        var query = artistName?.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        try
        {
            var credentials = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var candidate = await SearchOnceAsync(credentials, query, cancellationToken).ConfigureAwait(false);
            if (candidate != null)
            {
                return candidate;
            }

            // A rejected signature is indistinguishable from "no results" only via
            // the status code, so a 401 triggers one re-discovery + retry before
            // concluding the artist was not found.
            if (!_credentialsWasRejected)
            {
                return null;
            }

            _credentialsProvider.Invalidate();
            var refreshed = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            return await SearchOnceAsync(refreshed, query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Audiomack artist search failed ({ArtistName})", LogSanitizer.OneLine(query));
            return null;
        }
    }

    /// <summary>
    /// Searches Audiomack for songs. Results are parsed defensively: the API is
    /// undocumented, so unknown or reshaped fields degrade to null per field.
    /// </summary>
    public async Task<IReadOnlyList<AudiomackSongCandidate>> SearchSongsAsync(
        string? query,
        int limit,
        CancellationToken cancellationToken = default, bool strictErrors = false)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return Array.Empty<AudiomackSongCandidate>();
        }

        try
        {
            var credentials = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var songs = await SearchSongsOnceAsync(credentials, trimmed, limit, cancellationToken, strictErrors).ConfigureAwait(false);
            if (songs.Count > 0 || !_credentialsWasRejected)
            {
                return songs;
            }

            // A rejected signature surfaces as 401; re-discover once and retry before
            // concluding there were no results.
            _credentialsProvider.Invalidate();
            var refreshed = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var retry = await SearchSongsOnceAsync(refreshed, trimmed, limit, cancellationToken, strictErrors).ConfigureAwait(false);
            if (strictErrors && _credentialsWasRejected)
                throw new HttpRequestException("Audiomack rejected refreshed credentials.", null, System.Net.HttpStatusCode.Unauthorized);
            return retry;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !strictErrors)
        {
            _logger.LogWarning(ex, "Audiomack song search failed ({Query})", LogSanitizer.OneLine(trimmed));
            return Array.Empty<AudiomackSongCandidate>();
        }
    }

    private (HttpClient Client, CancellationTokenSource Timeout, string Url) CreateSearchRequest(
        AudiomackWebCredentials credentials,
        string query,
        string type,
        CancellationToken cancellationToken)
    {
        _credentialsWasRejected = false;
        var httpClient = _httpClientFactory.CreateClient();
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);
        var url = BuildSignedUrl(credentials, "search", new Dictionary<string, string>
        {
            ["q"] = query,
            ["type"] = type
        });
        return (httpClient, timeoutCts, url);
    }

    private async Task<IReadOnlyList<AudiomackSongCandidate>> SearchSongsOnceAsync(
        AudiomackWebCredentials credentials,
        string query,
        int limit,
        CancellationToken cancellationToken, bool strictErrors)
    {
        var request = CreateSearchRequest(credentials, query, "songs", cancellationToken);
        using var httpClient = request.Client;
        using var timeoutCts = request.Timeout;
        var url = request.Url;
        using var response = await httpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _credentialsWasRejected = true;
            return Array.Empty<AudiomackSongCandidate>();
        }

        if (!response.IsSuccessStatusCode)
        {
            if (strictErrors && response.StatusCode != System.Net.HttpStatusCode.NotFound)
                response.EnsureSuccessStatusCode();
            return Array.Empty<AudiomackSongCandidate>();
        }

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ParseSongSearchResponse(json, limit);
    }

    /// <summary>Fetches a song by its artist/song slugs (parsed from an embedded Audiomack URL).</summary>
    public async Task<AudiomackSongCandidate?> GetSongAsync(
        string artistSlug,
        string songSlug,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(artistSlug) || string.IsNullOrWhiteSpace(songSlug))
        {
            return null;
        }

        try
        {
            var credentials = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var song = await GetSongOnceAsync(credentials, artistSlug, songSlug, cancellationToken).ConfigureAwait(false);
            if (song != null || !_credentialsWasRejected)
            {
                return song;
            }

            _credentialsProvider.Invalidate();
            var refreshed = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            return await GetSongOnceAsync(refreshed, artistSlug, songSlug, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Audiomack song lookup failed ({ArtistSlug}/{SongSlug})", LogSanitizer.OneLine(artistSlug), LogSanitizer.OneLine(songSlug));
            return null;
        }
    }

    /// <summary>
    /// Public track page overlay: the signed search/song API often omits moods,
    /// subgenres and <c>tagdisplay</c>. The Next.js payload (and JSON-LD as a
    /// last resort) is anonymous and fills those gaps. Failure is non-fatal.
    /// </summary>
    public async Task<AudiomackSongCandidate?> GetPublicPageSongAsync(
        AudiomackSongCandidate expected,
        CancellationToken cancellationToken = default)
    {
        if (expected is null || !AudiomackIdNormalizer.TryGetSongIdentity(expected, out _, out var canonicalPath, out _) || canonicalPath is null)
        {
            return null;
        }

        try
        {
            var debugPath = AudiomackDebugPayload.ResolveOutputPath();
            var song = await AudiomackNextDataExtractor.FetchSongObjectAsync(
                _httpClientFactory, expected, debugPath, cancellationToken).ConfigureAwait(false);
            return song is null ? null : AudiomackSongCandidate.FromJson(song.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Audiomack public page overlay failed");
            return null;
        }
    }

    /// <summary>
    /// Top songs from Audiomack's weekly chart for one market, optionally
    /// narrowed to a genre. The chart honors an uppercase ISO country code;
    /// an unsupported code returns a global fallback payload whose total
    /// count dwarfs any real chart (200), which <see cref="ParseChartSongsResponse"/>
    /// rejects so callers never present global results as local ones.
    /// </summary>
    public async Task<IReadOnlyList<AudiomackSongCandidate>> GetChartSongsAsync(
        string? genreSlug,
        string countryCode,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(genreSlug)
            ? "chart/songs/weekly"
            : $"{genreSlug.Trim().ToLowerInvariant()}/chart/songs/weekly";
        var json = await GetSignedJsonAsync(path, new Dictionary<string, string>
        {
            ["country"] = countryCode,
            ["limit"] = Math.Clamp(limit, 1, 50).ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, cancellationToken).ConfigureAwait(false);
        return ParseChartSongsResponse(json, limit, out _);
    }

    /// <summary>Top playlists from Audiomack's weekly chart for one market, optionally narrowed to a genre.</summary>
    public async Task<IReadOnlyList<AudiomackPlaylistCandidate>> GetChartPlaylistsAsync(
        string? genreSlug,
        string countryCode,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(genreSlug)
            ? "chart/playlists/weekly"
            : $"{genreSlug.Trim().ToLowerInvariant()}/chart/playlists/weekly";
        var json = await GetSignedJsonAsync(path, new Dictionary<string, string>
        {
            ["country"] = countryCode,
            ["limit"] = Math.Clamp(limit, 1, 50).ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, cancellationToken).ConfigureAwait(false);
        var playlists = ParsePlaylistSearchResponse(json, limit, out var totalCount);
        // Same unsupported/invalid-country global fallback guard as songs.
        return totalCount > UnsupportedChartCountThreshold
            ? Array.Empty<AudiomackPlaylistCandidate>()
            : playlists;
    }

    /// <summary>Reads the same market-specific browse hubs as audiomack.com/playlists.</summary>
    public async Task<IReadOnlyList<AudiomackHubTile>> GetBrowseHubsAsync(
        string countryCode, CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync("geo-hubs/list-hubs",
            new Dictionary<string, string> { ["countryCode"] = countryCode }, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data");
        if (!string.Equals(data.GetProperty("country").GetString(), countryCode, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<AudiomackHubTile>();
        }
        return data.GetProperty("hubs").EnumerateArray()
            .Where(hub => !hub.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False)
            .Select(hub => new AudiomackHubTile(
                hub.GetProperty("id").ToString(),
                GetCollectionString(hub, "display_title") ?? string.Empty,
                GetCollectionString(hub, "tag") ?? string.Empty,
                GetCollectionHttpUrl(hub, "image_url") ?? string.Empty))
            .Where(hub => hub.Id.Length > 0 && hub.Title.Length > 0)
            .ToArray();
    }

    /// <summary>Hub collections retain Audiomack's own ordering and item types.</summary>
    public async Task<AudiomackHub?> GetBrowseHubAsync(string hubId, CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync("geo-hubs/get-hub",
            new Dictionary<string, string> { ["hubId"] = hubId }, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("hub", out var hub) || hub.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var collections = hub.GetProperty("collections").EnumerateArray()
            .Select(collection => new AudiomackHubCollection(
                GetCollectionString(collection, "display_title") ?? string.Empty,
                GetCollectionString(collection, "type") ?? string.Empty,
                collection.GetProperty("items").EnumerateArray()
                    .Select(ParseHubItem).Where(item => item is not null).Cast<AudiomackHubItem>().ToArray()))
            .Where(collection => collection.Items.Count > 0)
            .ToArray();
        return new AudiomackHub(GetCollectionString(hub, "display_title") ?? string.Empty, collections);
    }

    private static AudiomackHubItem? ParseHubItem(JsonElement item)
    {
        var type = GetCollectionString(item, "type") ?? string.Empty;
        if (type is not ("song" or "album" or "playlist"))
        {
            return null;
        }
        var id = item.TryGetProperty("id", out var value) ? value.ToString() : string.Empty;
        var title = GetCollectionString(item, "title") ?? string.Empty;
        if (id.Length == 0 || title.Length == 0)
        {
            return null;
        }
        var owner = type == "playlist" ? "artist" : "uploader";
        var artist = item.TryGetProperty(owner, out var artistElement) && artistElement.ValueKind == JsonValueKind.Object
            ? GetCollectionString(artistElement, "name") ?? string.Empty
            : GetCollectionString(item, "artist") ?? string.Empty;
        var artistSlug = item.TryGetProperty(owner, out artistElement) && artistElement.ValueKind == JsonValueKind.Object
            ? GetCollectionString(artistElement, "url_slug") : null;
        var slug = GetCollectionString(item, "url_slug");
        var url = artistSlug is not null && slug is not null
            ? $"https://audiomack.com/{Uri.EscapeDataString(artistSlug)}/{type}/{Uri.EscapeDataString(slug)}"
            : string.Empty;
        string? albumTitle = null;
        if (item.TryGetProperty("album_details", out var albumDetails) && albumDetails.ValueKind == JsonValueKind.Object)
        {
            albumTitle = GetCollectionString(albumDetails, "title") ?? GetCollectionString(albumDetails, "name");
        }
        albumTitle ??= item.TryGetProperty("album", out var albumValue) && albumValue.ValueKind == JsonValueKind.Object
            ? GetCollectionString(albumValue, "title") ?? GetCollectionString(albumValue, "name")
            : GetCollectionString(item, "album");
        int? durationMs = null;
        if (item.TryGetProperty("duration", out var durationValue))
        {
            var seconds = durationValue.ValueKind == JsonValueKind.Number && durationValue.TryGetInt32(out var n)
                ? n
                : int.TryParse(durationValue.GetString(), out var s) ? s : 0;
            durationMs = seconds > 0 ? seconds * 1000 : null;
        }
        return new AudiomackHubItem(id, title, type == "song" ? "track" : type,
            artist, GetCollectionHttpUrl(item, "image_base") ?? GetCollectionHttpUrl(item, "image") ?? string.Empty, url)
        {
            AlbumTitle = albumTitle,
            Isrc = GetCollectionString(item, "isrc"),
            DurationMs = durationMs
        };
    }

    /// <summary>Fetches a playlist with its ordered tracks by artist/playlist slugs.</summary>
    public async Task<AudiomackCollectionDetails?> GetPlaylistDetailsAsync(
        string artistSlug,
        string playlistSlug,
        CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync(
            $"playlist/{Uri.EscapeDataString(artistSlug)}/{Uri.EscapeDataString(playlistSlug)}",
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        return ParseCollectionDetailsResponse(json, "playlist");
    }

    /// <summary>Fetches a playlist with its ordered tracks by numeric id.</summary>
    public async Task<AudiomackCollectionDetails?> GetPlaylistByIdAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync(
            $"playlist/{Uri.EscapeDataString(playlistId)}",
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        return ParseCollectionDetailsResponse(json, "playlist");
    }

    /// <summary>Fetches an album with its ordered tracks by artist/album slugs.</summary>
    public async Task<AudiomackCollectionDetails?> GetAlbumDetailsAsync(
        string artistSlug,
        string albumSlug,
        CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync(
            $"music/album/{Uri.EscapeDataString(artistSlug)}/{Uri.EscapeDataString(albumSlug)}",
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        return ParseCollectionDetailsResponse(json, "album");
    }

    /// <summary>Fetches an album with its ordered tracks by numeric id.</summary>
    public async Task<AudiomackCollectionDetails?> GetAlbumByIdAsync(
        string albumId,
        CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync(
            $"music/{Uri.EscapeDataString(albumId)}",
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        var details = ParseCollectionDetailsResponse(json, "album");
        return details is not null && details.Type.Equals("album", StringComparison.OrdinalIgnoreCase)
            ? details
            : null;
    }

    /// <summary>Fetches a song by numeric id (the single-track form of the music endpoint).</summary>
    public async Task<AudiomackSongCandidate?> GetSongByIdAsync(
        string songId,
        CancellationToken cancellationToken = default)
    {
        var json = await GetSignedJsonAsync(
            $"music/{Uri.EscapeDataString(songId)}",
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        var song = ParseSongResponse(json);
        return song is not null
            && (song.ContentType is null || song.ContentType.Equals("song", StringComparison.OrdinalIgnoreCase))
            ? song
            : null;
    }

    /// <summary>
    /// Chart totals are a few hundred entries; Audiomack answers an
    /// unsupported or malformed country with a global payload counting every
    /// song on the platform. Anything above this bound is that fallback.
    /// </summary>
    private const int UnsupportedChartCountThreshold = 10000;

    internal static IReadOnlyList<AudiomackSongCandidate> ParseChartSongsResponse(
        string? json,
        int limit,
        out long? totalCount)
    {
        totalCount = TryReadChartCount(json);
        if (totalCount > UnsupportedChartCountThreshold)
        {
            return Array.Empty<AudiomackSongCandidate>();
        }

        return ParseSongSearchResponse(json, limit)
            .Where(song => song.ContentType is null
                || song.ContentType.Equals("song", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    internal static IReadOnlyList<AudiomackPlaylistCandidate> ParsePlaylistSearchResponse(
        string? json,
        int limit,
        out long? totalCount)
    {
        totalCount = TryReadChartCount(json);
        var playlists = new List<AudiomackPlaylistCandidate>();
        if (string.IsNullOrWhiteSpace(json) || limit <= 0)
        {
            return playlists;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                return playlists;
            }

            foreach (var item in results.EnumerateArray())
            {
                if (playlists.Count >= limit)
                {
                    break;
                }

                var candidate = AudiomackPlaylistCandidate.FromJson(item);
                if (candidate != null)
                {
                    playlists.Add(candidate);
                }
            }
        }
        catch (JsonException)
        {
            return Array.Empty<AudiomackPlaylistCandidate>();
        }

        return playlists;
    }

    internal static AudiomackCollectionDetails? ParseCollectionDetailsResponse(string? json, string expectedType)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Object)
            {
                root = results;
            }
            else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            var type = GetCollectionString(root, "type") ?? expectedType;
            var slug = GetCollectionString(root, "url_slug");
            string? artistName = null;
            string? artistSlug = null;
            foreach (var ownerProperty in new[] { "artist", "uploader" })
            {
                if (!root.TryGetProperty(ownerProperty, out var owner))
                {
                    continue;
                }

                if (owner.ValueKind == JsonValueKind.Object)
                {
                    artistName ??= GetCollectionString(owner, "name");
                    artistSlug ??= GetCollectionString(owner, "url_slug");
                }
                else if (owner.ValueKind == JsonValueKind.String)
                {
                    artistName ??= GetCollectionString(root, ownerProperty);
                }
            }

            var tracks = new List<AudiomackSongCandidate>();
            if (root.TryGetProperty("tracks", out var tracksElement) && tracksElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tracksElement.EnumerateArray())
                {
                    var track = AudiomackSongCandidate.FromJson(item);
                    if (track != null)
                    {
                        tracks.Add(track);
                    }
                }
            }

            if (tracks.Count == 0 && type.Equals("song", StringComparison.OrdinalIgnoreCase))
            {
                var song = AudiomackSongCandidate.FromJson(root);
                if (song != null)
                {
                    tracks.Add(song);
                }
            }

            var url = GetCollectionHttpUrl(root, "url");
            if (url is null
                && root.TryGetProperty("links", out var links)
                && links.ValueKind == JsonValueKind.Object)
            {
                url = GetCollectionHttpUrl(links, "self");
            }

            return new AudiomackCollectionDetails(
                Type: type.ToLowerInvariant(),
                Id: root.TryGetProperty("id", out var idElement)
                    ? idElement.ValueKind == JsonValueKind.Number ? idElement.GetRawText() : GetCollectionString(root, "id")
                    : null,
                Title: GetCollectionString(root, "title") ?? GetCollectionString(root, "name"),
                ArtistName: artistName,
                ArtistSlug: artistSlug,
                Slug: slug,
                Genre: GetCollectionString(root, "genre"),
                Image: GetCollectionHttpUrl(root, "image") ?? GetCollectionHttpUrl(root, "artwork"),
                Url: url,
                Tracks: tracks);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Canonical audiomack.com song URL for a candidate, from its own URL or artist/song slugs.</summary>
    internal static string? BuildCanonicalSongUrl(AudiomackSongCandidate candidate)
    {
        if (candidate is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(candidate.Url)
            && AudiomackIdNormalizer.TryParseAudiomackUrl(candidate.Url, out var link)
            && link.Type.Equals("song", StringComparison.Ordinal))
        {
            return link.CanonicalUrl;
        }

        var artistSlug = AudiomackIdNormalizer.Normalize(candidate.ArtistSlug);
        var songSlug = AudiomackIdNormalizer.Normalize(candidate.UrlSlug);
        return artistSlug is { Length: > 0 } && songSlug is { Length: > 0 }
            ? $"https://audiomack.com/{artistSlug}/song/{songSlug}"
            : null;
    }

    private static long? TryReadChartCount(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("count", out var count)
                && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt64(out var total))
            {
                return total;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static string? GetCollectionString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim()
            : null;

    private static string? GetCollectionHttpUrl(JsonElement element, string propertyName)
    {
        var url = GetCollectionString(element, propertyName);
        return url is not null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? url
            : null;
    }

    private async Task<string> GetSignedJsonAsync(
        string endpointPath,
        IReadOnlyDictionary<string, string> queryParameters,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var credentials = await _credentialsProvider.GetAsync(cancellationToken).ConfigureAwait(false);
            var (statusCode, body) = await GetSignedJsonOnceAsync(
                credentials, endpointPath, queryParameters, cancellationToken).ConfigureAwait(false);
            if (statusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                if (attempt == 0)
                {
                    _credentialsProvider.Invalidate();
                    continue;
                }

                throw new HttpRequestException(
                    "Audiomack rejected the web-player credentials.",
                    null,
                    System.Net.HttpStatusCode.Unauthorized);
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
            {
                throw new HttpRequestException(
                    $"Audiomack request failed for {endpointPath}.",
                    null,
                    statusCode);
            }

            return body ?? string.Empty;
        }

        throw new HttpRequestException(
            "Audiomack rejected the web-player credentials.",
            null,
            System.Net.HttpStatusCode.Unauthorized);
    }

    private async Task<(System.Net.HttpStatusCode StatusCode, string? Body)> GetSignedJsonOnceAsync(
        AudiomackWebCredentials credentials,
        string endpointPath,
        IReadOnlyDictionary<string, string> queryParameters,
        CancellationToken cancellationToken)
    {
        using var httpClient = _httpClientFactory.CreateClient();
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);

        var url = BuildSignedUrl(credentials, endpointPath, queryParameters);
        using var response = await httpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        var body = response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false)
            : null;
        return (response.StatusCode, body);
    }

    private async Task<AudiomackSongCandidate?> GetSongOnceAsync(
        AudiomackWebCredentials credentials,
        string artistSlug,
        string songSlug,
        CancellationToken cancellationToken)
    {
        _credentialsWasRejected = false;
        using var httpClient = _httpClientFactory.CreateClient();
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);

        // Audiomack's route is music/song/{artist}/{slug} (type segment before
        // the artist); music/{artist}/song/{slug} 404s at the Zend router.
        var url = BuildSignedUrl(credentials, $"music/song/{Uri.EscapeDataString(artistSlug)}/{Uri.EscapeDataString(songSlug)}", new Dictionary<string, string>());
        using var response = await httpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _credentialsWasRejected = true;
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ParseSongResponse(json);
    }

    internal static IReadOnlyList<AudiomackSongCandidate> ParseSongSearchResponse(string? json, int limit)
    {
        var songs = new List<AudiomackSongCandidate>();
        if (string.IsNullOrWhiteSpace(json) || limit <= 0)
        {
            return songs;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                return songs;
            }

            foreach (var item in results.EnumerateArray())
            {
                if (songs.Count >= limit)
                {
                    break;
                }

                var candidate = AudiomackSongCandidate.FromJson(item);
                if (candidate != null)
                {
                    songs.Add(candidate);
                }
            }
        }
        catch (JsonException)
        {
            return Array.Empty<AudiomackSongCandidate>();
        }

        return songs;
    }

    internal static AudiomackSongCandidate? ParseSongResponse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // Some endpoints wrap the payload in {"data": {...}} or {"results": {...}}.
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }
            else if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Object)
            {
                root = results;
            }

            return AudiomackSongCandidate.FromJson(root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool _credentialsWasRejected;

    private async Task<AudiomackArtistCandidate?> SearchOnceAsync(
        AudiomackWebCredentials credentials,
        string query,
        CancellationToken cancellationToken)
    {
        var request = CreateSearchRequest(credentials, query, "artists", cancellationToken);
        using var httpClient = request.Client;
        using var timeoutCts = request.Timeout;
        var url = request.Url;
        using var response = await httpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _credentialsWasRejected = true;
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ParseSearchResponse(json, query);
    }

    internal static AudiomackArtistCandidate? ParseSearchResponse(string? json, string expectedArtistName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using var _ = document;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("verified_artist", out var verified) && verified.ValueKind == JsonValueKind.Object)
        {
            var candidate = ToCandidate(verified, verified: true);
            if (candidate != null && NameMatches(candidate.Name, expectedArtistName))
            {
                return candidate;
            }
        }

        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("uploader", out var uploader)
                    || uploader.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var candidate = ToCandidate(uploader, verified: false);
                if (candidate != null && NameMatches(candidate.Name, expectedArtistName))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static AudiomackArtistCandidate? ToCandidate(JsonElement element, bool verified)
    {
        var slug = element.TryGetProperty("url_slug", out var slugElement) && slugElement.ValueKind == JsonValueKind.String
            ? slugElement.GetString()?.Trim()
            : null;
        var name = element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()?.Trim()
            : null;
        long? id = null;
        if (element.TryGetProperty("id", out var idElement))
        {
            // The API returns numeric ids for artist objects but string ids on uploaders.
            if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var numericId))
            {
                id = numericId;
            }
            else if (idElement.ValueKind == JsonValueKind.String && long.TryParse(idElement.GetString(), out var stringId))
            {
                id = stringId;
            }
        }

        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new AudiomackArtistCandidate(id, slug!, name!, verified);
    }

    /// <summary>Mirrors the artist-page parser's name tolerance: normalized equality or a prefix match on both sides (≥4 chars).</summary>
    internal static bool NameMatches(string? candidateName, string expectedArtistName)
    {
        if (string.IsNullOrWhiteSpace(candidateName) || string.IsNullOrWhiteSpace(expectedArtistName))
        {
            return false;
        }

        var expected = NormalizeName(expectedArtistName);
        var actual = NormalizeName(candidateName);
        if (expected.Length == 0 || actual.Length == 0)
        {
            return false;
        }

        if (string.Equals(expected, actual, StringComparison.Ordinal))
        {
            return true;
        }

        const int minimumNameLengthForPrefixMatch = 4;
        return expected.Length >= minimumNameLengthForPrefixMatch
            && actual.Length >= minimumNameLengthForPrefixMatch
            && (expected.StartsWith(actual, StringComparison.Ordinal) || actual.StartsWith(expected, StringComparison.Ordinal));
    }

    private static string NormalizeName(string value) =>
        new(value.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Builds the request URL with a two-legged OAuth 1.0a HMAC-SHA1 signature query, matching the Audiomack web player.</summary>
    internal static string BuildSignedUrl(AudiomackWebCredentials credentials, string endpointPath, IReadOnlyDictionary<string, string> queryParameters)
    {
        var baseUrl = credentials.ApiBaseUrl.TrimEnd('/') + "/" + endpointPath;
        var oauthParameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["oauth_consumer_key"] = credentials.ConsumerKey,
            ["oauth_nonce"] = Guid.NewGuid().ToString("N"),
            ["oauth_signature_method"] = "HMAC-SHA1",
            ["oauth_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["oauth_version"] = "1.0"
        };

        var signatureBaseParameters = new SortedDictionary<string, string>(oauthParameters, StringComparer.Ordinal);
        foreach (var parameter in queryParameters)
        {
            signatureBaseParameters[parameter.Key] = parameter.Value;
        }

        var parameterString = string.Join("&", signatureBaseParameters.Select(p => $"{Encode(p.Key)}={Encode(p.Value)}"));
        var signatureBaseString = string.Join("&", "GET", Encode(baseUrl), Encode(parameterString));
        using var hmac = new HMACSHA1(Encoding.ASCII.GetBytes($"{Encode(credentials.ConsumerSecret)}&"));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.ASCII.GetBytes(signatureBaseString)));
        oauthParameters["oauth_signature"] = signature;

        var query = string.Join("&", queryParameters.Select(p => $"{Encode(p.Key)}={Encode(p.Value)}"));
        var oauth = string.Join("&", oauthParameters.Select(p => $"{Encode(p.Key)}={Encode(p.Value)}"));
        // Never emit "?&" for parameter-less endpoints (song/playlist/album
        // lookups): Audiomack's verifier folds the empty parameter into the
        // signature base and rejects otherwise-valid requests (error 1003).
        var queryString = string.Join("&", new[] { query, oauth }.Where(part => part.Length > 0));
        return $"{baseUrl}?{queryString}";
    }

    // RFC 3986 percent-encoding (Uri.EscapeDataString matches the unreserved set OAuth 1.0a requires).
    private static string Encode(string value) => Uri.EscapeDataString(value);
}
