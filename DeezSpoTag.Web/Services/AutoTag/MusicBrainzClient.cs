using System.Net;
using System.Text.Json;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class MusicBrainzClient
{
    private const string MusicBrainzHost = "musicbrainz.org";

    private readonly HttpClient _httpClient;
    private readonly ILogger<MusicBrainzClient> _logger;
    private readonly AsyncLocal<bool> _requiredRefresh = new();

    internal async Task<T> RunRequiredAsync<T>(Func<Task<T>> operation)
    {
        var previous = _requiredRefresh.Value;
        _requiredRefresh.Value = true;
        try { return await operation(); }
        finally { _requiredRefresh.Value = previous; }
    }

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly SemaphoreSlim _rateLimiter = new(1, 1);
    private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;
    private int _backoffMs = 1000;

    public MusicBrainzClient(HttpClient httpClient, ILogger<MusicBrainzClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        if (_httpClient.BaseAddress == null)
        {
            _httpClient.BaseAddress = new UriBuilder(Uri.UriSchemeHttps, MusicBrainzHost)
            {
                Path = "ws/2/"
            }.Uri;
        }
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("DeezSpoTag/1.0 (MusicBrainz)");
        }

    }

    public async Task<RecordingSearchResults?> SearchAsync(string query, CancellationToken cancellationToken)
        => await SearchAsync(query, 100, cancellationToken);

    public async Task<RecordingSearchResults?> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var resolvedLimit = Math.Clamp(limit, 1, 100);
        var response = await GetAsync($"recording?query={Uri.EscapeDataString(query)}&limit={resolvedLimit}&fmt=json", cancellationToken);
        if (response == null)
        {
            return null;
        }

        return await DeserializeAsync<RecordingSearchResults>(response, cancellationToken);
    }

    public async Task<BrowseReleases?> GetReleasesAsync(string recordingId, CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maxPages = 3;
        BrowseReleases? combined = null;
        for (var page = 0; page < maxPages; page++)
        {
            var offset = page * pageSize;
            var path = $"release?recording={Uri.EscapeDataString(recordingId)}&inc=labels+isrcs+recordings+genres+tags+release-groups+media&limit={pageSize}&offset={offset}&fmt=json";
            var response = await GetAsync(path, cancellationToken);
            if (response == null)
            {
                break;
            }

            var pageResult = await DeserializeAsync<BrowseReleases>(response, cancellationToken);
            if (pageResult == null)
            {
                break;
            }

            combined ??= new BrowseReleases();
            combined.ReleaseCount = pageResult.ReleaseCount;
            combined.ReleaseOffset = offset;
            combined.Releases.AddRange(pageResult.Releases);
            if (pageResult.Releases.Count == 0
                || pageResult.Releases.Count < pageSize
                || combined.Releases.Count >= pageResult.ReleaseCount)
            {
                return combined;
            }
        }

        if (combined != null && combined.ReleaseCount > combined.Releases.Count
            && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "MusicBrainz release browse stopped after {Pages} pages ({Loaded} of {Total}) for recording {RecordingId}. Ranking the loaded releases.",
                maxPages,
                combined.Releases.Count,
                combined.ReleaseCount,
                recordingId);
        }

        return combined;
    }

    /// <summary>
    /// One Cover Art Archive lookup for a release whose <c>front</c> flag is false
    /// but whose archive still has images. Returns the URL of an image typed Front.
    /// Failure and a miss both return null so the caller leaves art empty.
    /// </summary>
    public async Task<string?> TryGetFrontCoverImageUrlAsync(string releaseId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(releaseId))
        {
            return null;
        }

        try
        {
            using var response = await _httpClient.GetAsync(
                $"https://coverartarchive.org/release/{Uri.EscapeDataString(releaseId.Trim())}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("images", out var images)
                || images.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var image in images.EnumerateArray())
            {
                if (!ImageTypesIncludeFront(image)
                    || !image.TryGetProperty("image", out var imageUrl)
                    || imageUrl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var url = imageUrl.GetString();
                if (!string.IsNullOrWhiteSpace(url))
                {
                    return url;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Cover Art Archive front lookup failed for {ReleaseId}.", releaseId);
            }

            return null;
        }
    }

    private static bool ImageTypesIncludeFront(JsonElement image)
    {
        if (!image.TryGetProperty("types", out var types) || types.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var type in types.EnumerateArray())
        {
            if (type.ValueKind == JsonValueKind.String
                && string.Equals(type.GetString(), "Front", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<Recording?> GetRecordingAsync(string recordingId, CancellationToken cancellationToken)
    {
        // Relationship subqueries surface the artist/work credits MusicBrainz knows for
        // the recording: composer, lyricist, performer (with instruments), conductor,
        // producer, engineer, mixer, remixer, arranger — the tags Picard derives too.
        // Aliases bring localized titles/names and alias-based title tolerance.
        var response = await GetAsync($"recording/{Uri.EscapeDataString(recordingId)}?inc=artists+releases+isrcs+artist-credits+artist-rels+work-rels+work-level-rels+aliases+genres&fmt=json", cancellationToken);
        if (response == null)
        {
            return null;
        }

        return await DeserializeAsync<Recording>(response, cancellationToken);
    }

    /// <summary>
    /// Searches artists by name.
    /// </summary>
    /// <remarks>
    /// The query is built as <c>artist:"name"</c> so the Lucene parser treats the
    /// whole artist name as one phrase. Without the field prefix and quoting, a
    /// multi-word name is split into separate terms and the search degrades into a
    /// loose match across unrelated artists.
    ///
    /// The caller must still confirm the artist by album overlap: this returns
    /// scored candidates, not a decision.
    /// </remarks>
    public async Task<ArtistSearchResults?> SearchArtistsAsync(
        string artistName,
        int limit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artistName))
        {
            return null;
        }

        var resolvedLimit = Math.Clamp(limit, 1, 100);
        var query = $"artist:\"{artistName.Trim()}\"";
        var response = await GetAsync(
            $"artist?query={Uri.EscapeDataString(query)}&limit={resolvedLimit}&fmt=json",
            cancellationToken);
        if (response == null)
        {
            return null;
        }

        return await DeserializeAsync<ArtistSearchResults>(response, cancellationToken);
    }

    /// <summary>
    /// Looks an artist up by MBID. Aliases are included so the caller can still
    /// confirm the name when the canonical one differs from what the library holds.
    /// </summary>
    public async Task<MusicBrainzArtist?> GetArtistAsync(string artistMbid, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artistMbid))
        {
            return null;
        }

        var response = await GetAsync(
            $"artist/{Uri.EscapeDataString(artistMbid.Trim())}?inc=aliases&fmt=json",
            cancellationToken);
        if (response == null)
        {
            return null;
        }

        return await DeserializeAsync<MusicBrainzArtist>(response, cancellationToken);
    }

    public async Task<Area?> GetAreaAsync(string areaId, CancellationToken cancellationToken)
    {
        var response = await GetAsync($"area/{Uri.EscapeDataString(areaId)}?fmt=json", cancellationToken);
        return response is null ? null : await DeserializeAsync<Area>(response, cancellationToken);
    }

    /// <summary>
    /// Lists an artist's release groups, which is the album-level catalogue used
    /// for the overlap cross-check.
    /// </summary>
    /// <remarks>
    /// Release groups rather than releases, because a library "album" is an
    /// album: comparing against individual releases would count one twelve-track
    /// release twelve times and inflate every overlap score.
    /// </remarks>
    public async Task<ReleaseGroupBrowseResults?> GetArtistReleaseGroupsAsync(
        string artistMbid,
        int limit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artistMbid))
        {
            return null;
        }

        var resolvedLimit = Math.Clamp(limit, 1, 100);
        var response = await GetAsync(
            $"release-group?artist={Uri.EscapeDataString(artistMbid.Trim())}&limit={resolvedLimit}&fmt=json",
            cancellationToken);
        if (response == null)
        {
            return null;
        }

        return await DeserializeAsync<ReleaseGroupBrowseResults>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage?> GetAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await WaitForRateLimitAsync(cancellationToken);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.GetAsync(path, cancellationToken);
            }
            catch (Exception ex) when (!_requiredRefresh.Value && attempt < 4 && ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "MusicBrainz request failed (attempt {Attempt}): {Detail}", attempt + 1, BuildExceptionDetail(ex));
                continue;
            }

            if (_requiredRefresh.Value && !response.IsSuccessStatusCode)
            {
                using (response) response.EnsureSuccessStatusCode();
            }
            if (response.StatusCode is HttpStatusCode.ServiceUnavailable or (HttpStatusCode)429)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds;
                Backoff(retryAfter.HasValue ? (int?)Math.Round(retryAfter.Value) : null);
                _logger.LogWarning("MusicBrainz rate limit hit, backing off.");
                continue;
            }

            ResetBackoff();
            response.EnsureSuccessStatusCode();
            return response;
        }

        return null;
    }

    private static string BuildExceptionDetail(Exception ex)
    {
        var inner = ex.InnerException;
        if (inner == null)
        {
            return ex.Message;
        }

        return $"{ex.Message} | inner: {inner.GetType().Name}: {inner.Message}";
    }

    private async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonSerializer.DeserializeAsync<T>(stream, _jsonOptions, cancellationToken);
        }
        catch (Exception ex) when (!_requiredRefresh.Value && ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MusicBrainz response deserialization failed.");
            return default;
        }
    }

    private async Task WaitForRateLimitAsync(CancellationToken cancellationToken)
    {
        await _rateLimiter.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_nextAllowed > now)
            {
                await Task.Delay(_nextAllowed - now, cancellationToken);
            }
            _nextAllowed = DateTimeOffset.UtcNow.AddSeconds(1);
        }
        finally
        {
            _rateLimiter.Release();
        }
    }

    private void Backoff(int? retryAfterSeconds)
    {
        var baseMs = retryAfterSeconds.HasValue ? retryAfterSeconds.Value * 1000 : _backoffMs;
        var jitter = Random.Shared.Next(0, 250);
        var next = Math.Min(baseMs + jitter, 30000);
        _backoffMs = Math.Min(next * 2, 30000);
        _nextAllowed = DateTimeOffset.UtcNow.AddMilliseconds(next);
    }

    private void ResetBackoff()
    {
        _backoffMs = 1000;
    }
}
