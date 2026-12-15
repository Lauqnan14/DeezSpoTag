using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models.Qobuz;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DeezSpoTag.Integrations.Qobuz;

public interface IQobuzApiClient
{
    Task<QobuzAutosuggestResponse?> SearchAutosuggestAsync(string store, string query, CancellationToken cancellationToken);
    Task<QobuzCatalogSearchResponse?> SearchCatalogAsync(string query, int limit, int offset, CancellationToken cancellationToken);
    Task<List<int>> GetAlbumPageTrackIdsAsync(string albumUrl, CancellationToken cancellationToken);
    Task<List<QobuzTrack>> GetAlbumPageTracksAsync(string albumUrl, CancellationToken cancellationToken);
    Task<QobuzArtist?> GetArtistAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken);
    Task<QobuzArtist?> GetArtistRequiredAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken)
        => throw new NotSupportedException("Strict Qobuz artist results are not supported by this client.");
    Task<QobuzTrackSearchResponse?> SearchTracksAsync(string query, int limit, int offset, CancellationToken cancellationToken);
    Task<QobuzAlbumSearchResponse?> SearchAlbumsAsync(string query, int limit, int offset, CancellationToken cancellationToken);
    Task<QobuzArtistSearchResponse?> SearchArtistsAsync(string query, int limit, int offset, CancellationToken cancellationToken);
    Task<QobuzTrack?> GetTrackAsync(int trackId, CancellationToken cancellationToken);
}

/// <summary>
/// Qobuz's public search API validates a per-request signature derived from the app secret
/// published in the official web bundle: md5(route label + sorted "keyvalue" params +
/// request_ts + app_secret). A bare x-app-id request is what the edge now scores as
/// bot-like, which is why unsigned searches degrade into intermittent 403s. Static and
/// dependency-free so transport tests can pin it against precomputed literals.
/// </summary>
public static class QobuzRequestSigner
{
    /// <summary>"catalog/search" → "catalogsearch": the route label used by the canonical form.</summary>
    public static string NormalizeRoute(string routePath)
        => (routePath ?? string.Empty).Trim().Trim('/').Replace("/", string.Empty);

    public static string BuildSignature(
        string routePath,
        IEnumerable<KeyValuePair<string, string>> args,
        string requestTs,
        string appSecret)
    {
        var method = NormalizeRoute(routePath);
        var concat = string.Concat((args ?? [])
            .Where(static kv => kv.Key is not ("app_id" or "request_ts" or "request_sig"))
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => $"{kv.Key}{kv.Value}"));
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{method}{concat}{requestTs}{appSecret}")))
            .ToLowerInvariant();
    }

    /// <summary>The complete query string for a signed search request: sorted args plus app_id, request_ts and request_sig.</summary>
    public static string BuildSignedQuery(
        string routePath,
        IEnumerable<KeyValuePair<string, string>> args,
        string appId,
        string appSecret,
        string requestTs)
    {
        var values = (args ?? [])
            .Select(static kv => new KeyValuePair<string, string>(kv.Key, kv.Value ?? string.Empty))
            .ToList();
        var signature = BuildSignature(routePath, values, requestTs, appSecret);
        var pairs = values
            .GroupBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static group => group.First())
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")
            .ToList();
        pairs.Add($"app_id={Uri.EscapeDataString(appId)}");
        pairs.Add($"request_ts={Uri.EscapeDataString(requestTs)}");
        pairs.Add($"request_sig={Uri.EscapeDataString(signature)}");
        return string.Join("&", pairs);
    }

    /// <summary>
    /// The app_id/app_secret pair from the official web bundle script. The bundle rotates
    /// periodically, so this is refreshed from <c>open.qobuz.com</c>'s main.js at runtime
    /// (see <see cref="QobuzApiClient"/>) instead of being pinned in configuration.
    /// </summary>
    public static (string AppId, string AppSecret)? ParseSearchCredentialsFromMainJs(string? javaScript)
    {
        var match = SearchCredentialRegex.Match(javaScript ?? string.Empty);
        return match.Success
            ? (match.Groups["appId"].Value, match.Groups["appSecret"].Value)
            : null;
    }

    /// <summary>The bundle script URL referenced by the bootstrap page, resolved against the open.qobuz.com origin.</summary>
    public static string? ExtractMainJsScriptUrl(string? pageHtml)
    {
        var match = MainJsScriptRegex.Match(pageHtml ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }

        var source = match.Groups[1].Value;
        return source.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? source
            : new Uri(new Uri(SearchCredentialOrigin), source).ToString();
    }

    private const string SearchCredentialOrigin = "https://open.qobuz.com";

    private static readonly Regex MainJsScriptRegex = new(
        "<script[^>]+src=\"([^\"]*/js/main\\.js)\"", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly Regex SearchCredentialRegex = new(
        "app_id:\"(?<appId>\\d{9})\",app_secret:\"(?<appSecret>[a-f0-9]{32})\"", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
}

public sealed class QobuzApiClient : IQobuzApiClient
{
    private static readonly Regex AlbumTrackIdRegex = new("data-track=\"(?<id>\\d+)\"", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex AlbumTrackBlockRegex = new(
        "data-track=\"(?<id>\\d+)\"(?:(?!<div class=\"track(?:\\s|\")).)*?data-track-v2=\"(?<metadata>[^\"]+)\"(?:(?!<div class=\"track(?:\\s|\")).)*?<span class=\"track__item track__item--duration\">(?<duration>[^<]+)</span>",
        RegexOptions.Compiled | RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));
    /// <summary>
    /// In-memory, credential-free origin hint from a native Retry-After. It does NOT survive a
    /// process restart; durable recovery stays with the retry schedule.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> OriginCooldownUntil =
        new(StringComparer.OrdinalIgnoreCase);

    // A 403 (edge/WAF denial such as Akamai "Access Denied") or a header-less 429 carries no
    // provider-advertised instant, but it is still an origin-wide refusal: cool the origin down
    // for one bounded probe interval instead of letting every queued item and sibling search
    // route re-issue the same doomed requests until the retry budget burns out.
    private static readonly TimeSpan DefaultOriginCooldown = TimeSpan.FromMinutes(5);

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly QobuzApiConfig _config;
    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // The signed search pair, bootstrapped from the official web bundle (see QobuzRequestSigner).
    // Cached with a bounded lifetime and invalidated on a 403 so a rotated pair re-bootstraps
    // instead of leaving every subsequent search pinned to a retired secret.
    private (string AppId, string AppSecret)? _searchCredentials;
    private DateTimeOffset _searchCredentialsLoadedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _searchCredentialsUnavailableUntil = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _searchCredentialsGate = new(1, 1);
    private static readonly TimeSpan SearchCredentialLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan SearchCredentialBootstrapRetryDelay = TimeSpan.FromMinutes(10);

    public QobuzApiClient(HttpClient httpClient, IMemoryCache cache, IOptions<QobuzApiConfig> options)
    {
        _httpClient = httpClient;
        _cache = cache;
        _config = options.Value;

        if (_httpClient.BaseAddress == null)
        {
            _httpClient.BaseAddress = new Uri(_config.BaseUrl);
        }

        if (_httpClient.DefaultRequestHeaders.Accept.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }

    public async Task<QobuzAutosuggestResponse?> SearchAutosuggestAsync(string store, string query, CancellationToken cancellationToken)
    {
        ThrowIfOriginCoolingDown();
        var resolvedStore = QobuzStoreManager.NormalizeStore(store, _config.DefaultStore);
        var url = $"/v4/{resolvedStore}/catalog/search/autosuggest?q={Uri.EscapeDataString(query)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("x-requested-with", "XMLHttpRequest");

        using var response = await SendWithOriginGateAsync(request, cancellationToken);
        EnsureSuccessWithRetryAfter(response);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<QobuzAutosuggestResponse>(stream, _serializerOptions, cancellationToken);
    }

    public async Task<QobuzCatalogSearchResponse?> SearchCatalogAsync(
        string query,
        int limit,
        int offset,
        CancellationToken cancellationToken)
    {
        ThrowIfOriginCoolingDown();
        var url = await BuildSignedSearchUrlAsync(
            "catalog/search", SearchArgs(query, limit, offset), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("x-app-id", _config.AppId);

        using var response = await SendWithOriginGateAsync(request, cancellationToken);
        // Preserve a failed catalogue request as a failure; an empty result must only come from
        // a successful answer that really contained no tracks.
        EnsureSuccessWithRetryAfter(response);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<QobuzCatalogSearchResponse>(stream, _serializerOptions, cancellationToken);
    }

    public async Task<List<int>> GetAlbumPageTrackIdsAsync(string albumUrl, CancellationToken cancellationToken)
    {
        var html = await GetQobuzPageHtmlAsync(albumUrl, cancellationToken);
        if (string.IsNullOrWhiteSpace(html))
        {
            return new List<int>();
        }

        return ParseAlbumPageTrackIds(html);
    }

    public async Task<List<QobuzTrack>> GetAlbumPageTracksAsync(string albumUrl, CancellationToken cancellationToken)
    {
        var html = await GetQobuzPageHtmlAsync(albumUrl, cancellationToken);
        if (string.IsNullOrWhiteSpace(html))
        {
            return new List<QobuzTrack>();
        }

        return ParseAlbumPageTracks(html);
    }

    private async Task<string?> GetQobuzPageHtmlAsync(string albumUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(albumUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host.Equals("qobuz.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".qobuz.com", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return await _httpClient.GetStringAsync(uri, cancellationToken);
    }

    private static List<int> ParseAlbumPageTrackIds(string html)
    {
        var trackIds = new List<int>();
        foreach (var trackId in AlbumTrackIdRegex.Matches(html)
            .Cast<Match>()
            .Select(static match => int.TryParse(match.Groups["id"].Value, out var parsedTrackId) ? parsedTrackId : (int?)null)
            .Where(static parsedTrackId => parsedTrackId.HasValue)
            .Select(static parsedTrackId => parsedTrackId.GetValueOrDefault()))
        {
            trackIds.Add(trackId);
        }

        return trackIds.Distinct().ToList();
    }

    private static List<QobuzTrack> ParseAlbumPageTracks(string html)
    {
        var tracks = new List<QobuzTrack>();
        foreach (var groups in AlbumTrackBlockRegex.Matches(html).Select(static match => match.Groups))
        {
            if (!int.TryParse(groups["id"].Value, out var trackId))
            {
                continue;
            }

            var track = ParseAlbumTrackMetadata(groups["metadata"].Value);
            if (track == null)
            {
                continue;
            }

            if (track.Id > 0 && track.Id != trackId) continue;
            track.Id = track.Id > 0 ? track.Id : trackId;
            track.Duration = ParseDurationSeconds(groups["duration"].Value);
            tracks.Add(track);
        }

        return tracks
            .Where(static track => track.Id > 0)
            .GroupBy(static track => track.Id)
            .Select(static group => group.First())
            .ToList();
    }

    private static QobuzTrack? ParseAlbumTrackMetadata(string encodedMetadata)
    {
        var metadata = WebUtility.HtmlDecode(encodedMetadata);
        if (string.IsNullOrWhiteSpace(metadata))
        {
            return null;
        }

        using var document = JsonDocument.Parse(metadata);
        var root = document.RootElement;
        var trackId = ReadInt32(root, "item_id");
        var title = ReadString(root, "item_name");
        if (trackId <= 0 && string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var artistName = ReadString(root, "item_brand");
        var albumTitle = ReadString(root, "item_category");
        var albumArtists = string.IsNullOrWhiteSpace(artistName)
            ? new List<QobuzArtist>()
            : [new QobuzArtist { Name = artistName }];
        var track = new QobuzTrack
        {
            Id = trackId,
            Title = title,
            Performer = string.IsNullOrWhiteSpace(artistName) ? null : new QobuzArtist { Name = artistName },
            Album = string.IsNullOrWhiteSpace(albumTitle)
                ? null
                : new QobuzAlbum
                {
                    Title = albumTitle,
                    Artists = albumArtists
                }
        };

        ApplyVariantQuality(track, ReadString(root, "item_variant_max"));
        return track;
    }

    private static void ApplyVariantQuality(QobuzTrack track, string? variant)
    {
        if (string.IsNullOrWhiteSpace(variant))
        {
            return;
        }

        var bitDepthMatch = Regex.Match(variant, @"(?<bits>\d+)\s*-?\s*bits?", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
        if (bitDepthMatch.Success && int.TryParse(bitDepthMatch.Groups["bits"].Value, out var bitDepth))
        {
            track.MaximumBitDepth = bitDepth;
            track.HiRes = bitDepth >= 24;
        }

        var sampleRateMatch = Regex.Match(variant, @"(?<rate>\d+(?:\.\d+)?)\s*k\s*hz", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
        if (sampleRateMatch.Success && double.TryParse(sampleRateMatch.Groups["rate"].Value, out var sampleRate))
        {
            track.MaximumSamplingRate = sampleRate;
        }
    }

    private static int ParseDurationSeconds(string duration)
    {
        var parts = duration.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], out var minutes)
            && int.TryParse(parts[1], out var seconds))
        {
            return (minutes * 60) + seconds;
        }

        if (parts.Length == 3
            && int.TryParse(parts[0], out var hours)
            && int.TryParse(parts[1], out minutes)
            && int.TryParse(parts[2], out seconds))
        {
            return (hours * 3600) + (minutes * 60) + seconds;
        }

        return 0;
    }

    private static string? ReadString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int ReadInt32(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out var result)
            ? result
            : 0;
    }

    public Task<QobuzArtist?> GetArtistAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken)
        => GetArtistCoreAsync(artistId, store, offset, limit, cancellationToken, required: false);

    public Task<QobuzArtist?> GetArtistRequiredAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken)
        => GetArtistCoreAsync(artistId, store, offset, limit, cancellationToken, required: true);

    private async Task<QobuzArtist?> GetArtistCoreAsync(int artistId, string store, int offset, int limit, CancellationToken cancellationToken, bool required)
    {
        var resolvedStore = QobuzStoreManager.NormalizeStore(store, _config.DefaultStore);
        var zone = QobuzStoreManager.GetZone(resolvedStore);
        var url = $"/api.json/0.2/artist/get?artist_id={artistId}&extra=albums_with_last_release&limit={limit}&offset={offset}&zone={zone}&store={resolvedStore}";
        var cookies = await GetStoreCookiesAsync(resolvedStore, cancellationToken);

        async Task<QobuzArtist?> SendAsync(bool attachCookies)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("x-app-id", _config.AppId);
            if (attachCookies && !string.IsNullOrWhiteSpace(cookies))
            {
                request.Headers.TryAddWithoutValidation("cookie", cookies);
            }

            using var response = await SendWithOriginGateAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (required && response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<QobuzArtist>(stream, _serializerOptions, cancellationToken);
            if (required && (result is null || result.Id != artistId))
                throw new InvalidDataException("Qobuz returned no verifiable artist profile.");
            return result;
        }

        // The public artist/get endpoint works without store cookies; send them when
        // available but never abort because the discover-page scrape failed.
        var artist = await SendAsync(attachCookies: true);
        if (!required && artist is null && !string.IsNullOrWhiteSpace(cookies))
        {
            // Stale cached cookies can trigger 401/403; retry once without them.
            _cache.Remove($"qobuz_store_cookie_{resolvedStore}");
            artist = await SendAsync(attachCookies: false);
        }

        return artist;
    }

    public async Task<QobuzTrackSearchResponse?> SearchTracksAsync(string query, int limit, int offset, CancellationToken cancellationToken)
    {
        var url = await BuildSignedSearchUrlAsync("track/search", SearchArgs(query, limit, offset), cancellationToken);
        return await GetAsync<QobuzTrackSearchResponse>(url, cancellationToken);
    }

    public async Task<QobuzAlbumSearchResponse?> SearchAlbumsAsync(string query, int limit, int offset, CancellationToken cancellationToken)
    {
        var url = await BuildSignedSearchUrlAsync("album/search", SearchArgs(query, limit, offset), cancellationToken);
        return await GetAsync<QobuzAlbumSearchResponse>(url, cancellationToken);
    }

    public async Task<QobuzArtistSearchResponse?> SearchArtistsAsync(string query, int limit, int offset, CancellationToken cancellationToken)
    {
        var url = await BuildSignedSearchUrlAsync("artist/search", SearchArgs(query, limit, offset), cancellationToken);
        return await GetAsync<QobuzArtistSearchResponse>(url, cancellationToken);
    }

    public async Task<QobuzTrack?> GetTrackAsync(int trackId, CancellationToken cancellationToken)
    {
        var url = $"/api.json/0.2/track/get?track_id={trackId}";
        return await GetAsync<QobuzTrack>(url, cancellationToken, requireSuccess: true);
    }

    /// <summary>
    /// A failed native response stays a failure, carrying its native Retry-After instant as a
    /// controlled exception metadata key. No response body or prose is parsed here.
    /// </summary>
    private string OriginKey => _httpClient.BaseAddress?.Host ?? "qobuz";

    /// <summary>
    /// Bounds simultaneous Qobuz catalogue work per origin. Basis: one saved-plan walk resolves
    /// up to six engines concurrently, Qobuz appears at two qualities, and one discovery fans out
    /// to three authoritative routes. Four permits let that legitimate fan-out proceed while
    /// stopping unrelated queue items from multiplying requests against a single host.
    /// </summary>
    private const int MaxConcurrentQobuzRequestsPerOrigin = 4;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> OriginGates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks the origin cooldown immediately before every dispatch (including after waiting for
    /// a permit) so a throttle observed while queued cannot cause another avoidable request.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithOriginGateAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ThrowIfOriginCoolingDown();
        var gate = OriginGates.GetOrAdd(OriginKey,
            static _ => new SemaphoreSlim(MaxConcurrentQobuzRequestsPerOrigin));
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfOriginCoolingDown();
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private static Dictionary<string, string> SearchArgs(string query, int limit, int offset)
        => new(StringComparer.Ordinal)
        {
            ["query"] = query,
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture)
        };

    /// <summary>
    /// Builds a signed search URL. Credentials resolve in order: an explicitly configured app
    /// secret, the pair bootstrapped from the official web bundle, then the shipped pair baked
    /// into the client. Signing is therefore unconditional — the shipped pair matches today's
    /// bundle, and the bootstrap exists so a server-side rotation self-heals instead of
    /// degrading every search into the unsigned shape the edge scores as bot-like.
    /// </summary>
    private async Task<string> BuildSignedSearchUrlAsync(
        string routePath,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var (appId, appSecret) = await ResolveSearchCredentialsAsync(cancellationToken);
        var requestTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            .ToString(CultureInfo.InvariantCulture);
        var query = QobuzRequestSigner.BuildSignedQuery(routePath, args, appId, appSecret, requestTs);
        return $"/api.json/0.2/{routePath.Trim('/')}?{query}";
    }

    private async Task<(string AppId, string AppSecret)> ResolveSearchCredentialsAsync(CancellationToken cancellationToken)
    {
        // A configured secret is authoritative: deployments can pin the pair without reaching
        // the web. A 403 still invalidates the cached pair; the configured pair is simply
        // re-cached (it stays authoritative until someone changes configuration).
        if (!string.IsNullOrWhiteSpace(_config.SearchAppSecret)
            && !string.IsNullOrWhiteSpace(_config.AppId))
        {
            return (_config.AppId, _config.SearchAppSecret);
        }

        if (_searchCredentials is { } cached
            && DateTimeOffset.UtcNow - _searchCredentialsLoadedAt < SearchCredentialLifetime)
        {
            return cached;
        }

        if (DateTimeOffset.UtcNow < _searchCredentialsUnavailableUntil)
        {
            return ShippedSearchCredentials;
        }

        await _searchCredentialsGate.WaitAsync(cancellationToken);
        try
        {
            if (_searchCredentials is { } rechecked
                && DateTimeOffset.UtcNow - _searchCredentialsLoadedAt < SearchCredentialLifetime)
            {
                return rechecked;
            }

            try
            {
                var page = await _httpClient.GetStringAsync(SearchCredentialBootstrapPageUrl, cancellationToken);
                var scriptUrl = QobuzRequestSigner.ExtractMainJsScriptUrl(page)
                    ?? throw new InvalidOperationException(
                        "Qobuz search credentials bootstrap page did not reference the app bundle script.");
                var script = await _httpClient.GetStringAsync(scriptUrl, cancellationToken);
                var credentials = QobuzRequestSigner.ParseSearchCredentialsFromMainJs(script)
                    ?? throw new InvalidOperationException(
                        "Qobuz search credentials were not found in the app bundle script.");
                _searchCredentials = credentials;
                _searchCredentialsLoadedAt = DateTimeOffset.UtcNow;
                return credentials;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Bootstrap is a rotation-recovery aid, not a hard dependency: when the bundle
                // page is unreachable or reshaped, keep signing with the shipped pair and retry
                // the bootstrap after a bounded delay instead of per search call.
                _searchCredentialsUnavailableUntil = DateTimeOffset.UtcNow.Add(SearchCredentialBootstrapRetryDelay);
                return ShippedSearchCredentials;
            }
        }
        finally
        {
            _searchCredentialsGate.Release();
        }
    }

    private void ThrowIfOriginCoolingDown()
    {
        if (OriginCooldownUntil.TryGetValue(OriginKey, out var until) && until > DateTimeOffset.UtcNow)
        {
            var ex = new HttpRequestException(
                "Qobuz catalogue origin cooling down; deferring without another HTTP request.",
                null, System.Net.HttpStatusCode.TooManyRequests);
            ex.Data["ProviderRetryAfterUtc"] = until;
            // No HTTP request was dispatched. The key must match
            // FallbackFailureClassifier.ProviderDeferredBeforeRequest so the scheduler can defer
            // without consuming one of the user's retry attempts.
            ex.Data["ProviderDeferredBeforeRequest"] = true;
            throw ex;
        }
    }

    private const string SearchCredentialBootstrapPageUrl = "https://open.qobuz.com/track/1";

    /// <summary>The pair currently published by the official web bundle (verified 2026-12-14). Signing
    /// with it is the app's floor; the bootstrap refreshes it when Qobuz rotates.</summary>
    private static readonly (string AppId, string AppSecret) ShippedSearchCredentials =
        ("712109809", "589be88e4538daea11f509d29e4a23b1");

    private void EnsureSuccessWithRetryAfter(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        try
        {
            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException ex)
        {
            var retryAfter = response.Headers.RetryAfter;
            DateTimeOffset? until = retryAfter switch
            {
                { Delta: { } delta } => DateTimeOffset.UtcNow + delta,
                { Date: { } date } => date,
                _ => null
            };
            // An origin-wide refusal without an advertised instant (403 edge denial, or a
            // header-less 429) still cools the origin down for one probe interval; the
            // advertised instant below also spaces the durable queue retry instead of the
            // configured 3-second floor.
            var originRefused = response.StatusCode is System.Net.HttpStatusCode.Forbidden
                or System.Net.HttpStatusCode.TooManyRequests;
            // A forbidden search answer is also the one signal that the cached signed pair may
            // have been rotated out on the server side: drop it so the next search re-bootstraps
            // the current pair from the official web bundle instead of repeating the refusal.
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _searchCredentials = null;
                _searchCredentialsLoadedAt = DateTimeOffset.MinValue;
            }
            until ??= originRefused ? DateTimeOffset.UtcNow + DefaultOriginCooldown : null;
            if (until.HasValue)
            {
                if (!ex.Data.Contains("ProviderRetryAfterUtc"))
                {
                    ex.Data["ProviderRetryAfterUtc"] = until.Value;
                }

                if (originRefused)
                {
                    // Never let a shorter advertised instant pull an active cooldown forward.
                    var candidate = until.Value;
                    if (!OriginCooldownUntil.TryGetValue(OriginKey, out var active) || candidate > active)
                    {
                        OriginCooldownUntil[OriginKey] = candidate;
                    }
                }
            }
            throw;
        }
    }

    // A non-success response is an operational failure, never an empty search result. If it is
    // swallowed into null, QobuzMetadataService counts the source as a successful empty lookup
    // and a 403/429/5xx masquerades as "no such recording".
    private async Task<T?> GetAsync<T>(string url, CancellationToken cancellationToken, bool requireSuccess = true)
    {
        ThrowIfOriginCoolingDown();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("x-app-id", _config.AppId);
        using var response = await SendWithOriginGateAsync(request, cancellationToken);
        if (requireSuccess) EnsureSuccessWithRetryAfter(response);
        if (!response.IsSuccessStatusCode)
        {
            return default;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, _serializerOptions, cancellationToken);
    }


    private async Task<string?> GetStoreCookiesAsync(string store, CancellationToken cancellationToken)
    {
        var cacheKey = $"qobuz_store_cookie_{store}";
        if (_cache.TryGetValue<string>(cacheKey, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var response = await _httpClient.GetAsync($"/{store}/discover", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (!response.Headers.TryGetValues("set-cookie", out var cookies))
        {
            return null;
        }

        var cookieHeader = string.Join("; ", cookies);
        if (string.IsNullOrWhiteSpace(cookieHeader))
        {
            return null;
        }

        _cache.Set(cacheKey, cookieHeader, TimeSpan.FromMinutes(_config.CookieCacheMinutes));
        return cookieHeader;
    }
}
