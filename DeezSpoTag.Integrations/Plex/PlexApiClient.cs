using DeezSpoTag.Integrations;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace DeezSpoTag.Integrations.Plex;

/// <summary>
/// Plex API client for interacting with Plex Media Server
/// Modified from Syncra functionality for DeezSpoTag integration
/// </summary>
public class PlexApiClient
{
    private const string ArtistType = "artist";
    private const string DirectoryElementName = "Directory";
    private const string RatingKeyAttributeName = "ratingKey";
    private const string TitleAttributeName = "title";
    private const string TrackElementName = "Track";
    private const string DurationAttributeName = "duration";
    private const string ThumbAttributeName = "thumb";
    private const string ParentThumbAttributeName = "parentThumb";
    private const int MaximumPlaylistUriLength = 6000;
    private const int PlaylistItemsPageSize = 200;
    private const int HistoryPageSize = 200;
    private const int DefaultHistoryItemLimit = 200;
    private readonly ILogger<PlexApiClient> _logger;
    private readonly HttpClient _httpClient;
    private sealed record SectionMediaRequest(
        string ServerUrl,
        string Token,
        string SectionKey,
        string PathSegment,
        int Offset,
        int Limit,
        string OperationLabel,
        bool SortByTitle);

    public PlexApiClient(ILogger<PlexApiClient> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;

        // Set default headers for Plex API
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/xml");
        _httpClient.DefaultRequestHeaders.Add("X-Plex-Client-Identifier", "DeezSpoTag");
        _httpClient.DefaultRequestHeaders.Add("X-Plex-Product", "DeezSpoTag");
        _httpClient.DefaultRequestHeaders.Add("X-Plex-Version", "1.0");
    }

    /// <summary>
    /// Test connection to Plex server
    /// </summary>
    public async Task<bool> TestConnectionAsync(string serverUrl, string token)
    {
        try
        {
            var identity = await GetIdentityAsync(serverUrl, token);
            if (identity is not null)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Successfully connected to Plex server at {ServerUrl}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(serverUrl));
                }
                return true;
            }

            _logger.LogWarning("Failed to connect to Plex server at {ServerUrl}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(serverUrl));
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error testing connection to Plex server at {ServerUrl}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(serverUrl));
            return false;
        }
    }

    public async Task<PlexIdentity?> GetIdentityAsync(string serverUrl, string token, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/identity?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Plex identity request failed for {ServerUrl}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(serverUrl), response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var container = doc.Root;
            if (container is null)
            {
                return null;
            }

            return new PlexIdentity
            {
                FriendlyName = container.Attribute("friendlyName")?.Value ?? string.Empty,
                MachineIdentifier = container.Attribute("machineIdentifier")?.Value ?? string.Empty,
                Version = container.Attribute("version")?.Value ?? string.Empty
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex identity from ServerUrl");
            return null;
        }
    }

    public async Task<PlexUserInfo?> GetUserInfoAsync(string token, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"https://plex.tv/users/account?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Plex account request failed: {StatusCode}", response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var user = doc.Root;
            if (user is null)
            {
                return null;
            }

            return new PlexUserInfo
            {
                Username = user.Attribute("username")?.Value ?? string.Empty,
                Email = user.Attribute("email")?.Value ?? string.Empty,
                Thumb = user.Attribute(ThumbAttributeName)?.Value ?? string.Empty
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex account info");
            return null;
        }
    }

    /// <summary>
    /// Get server information
    /// </summary>
    public async Task<PlexServerInfo?> GetServerInfoAsync()
    {
        try
        {
            // This would need server URL and token from configuration
            // For now, return placeholder data
            await Task.CompletedTask;
            return new PlexServerInfo
            {
                FriendlyName = "Plex Media Server",
                Version = "1.0.0",
                MachineIdentifier = "placeholder"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error getting Plex server info");
            return null;
        }
    }

    /// <summary>
    /// Get music libraries from Plex server
    /// </summary>
    public async Task<List<PlexLibrary>> GetMusicLibrariesAsync()
    {
        try
        {
            // This would make actual API call to get library sections
            // For now, return placeholder data
            await Task.CompletedTask;
            var libraries = new List<PlexLibrary>
            {
                new PlexLibrary
                {
                    Key = "1",
                    Title = "Music",
                    Type = ArtistType
                }
            };

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Retrieved {LibraryCount} music libraries from Plex", libraries.Count);
            }
            return libraries;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error getting music libraries from Plex");
            return new List<PlexLibrary>();
        }
    }

    /// <summary>
    /// Refresh a specific library section
    /// </summary>
    public async Task RefreshLibraryAsync(string libraryKey)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Refreshing Plex library section {LibraryKey}", libraryKey);
            }

            // This would make actual API call to refresh library
            // For now, just simulate the operation
            await Task.Delay(100);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully triggered refresh for library section {LibraryKey}", libraryKey);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw;
        }
    }

    public async Task<bool> RefreshLibraryAsync(string serverUrl, string token, string libraryKey, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token))
            {
                _logger.LogWarning("Skipping Plex refresh: server URL or token missing.");
                return false;
            }

            var encodedSection = Uri.EscapeDataString(libraryKey.Trim());
            var encodedToken = Uri.EscapeDataString(token);
            var url = $"{serverUrl.TrimEnd('/')}/library/sections/{encodedSection}/refresh?force=1&X-Plex-Token={encodedToken}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning(
                    "Failed to refresh Plex library {LibraryKey}: {StatusCode} {Reason} {Body}",
                    libraryKey,
                    (int)response.StatusCode,
                    response.ReasonPhrase,
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(body));
                return false;
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Triggered Plex library refresh for section {LibraryKey}", libraryKey);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error refreshing Plex library section {LibraryKey}", libraryKey);
            return false;
        }
    }

    /// <summary>Refreshes one music section for a single validated container directory.</summary>
    public async Task<bool> RefreshLibrarySectionAsync(
        string serverUrl,
        string token,
        string sectionKey,
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(sectionKey) || !IsValidPlexDirectory(directoryPath))
        {
            _logger.LogWarning("Skipping scoped Plex refresh: invalid section or directory.");
            return false;
        }

        try
        {
            var encodedSection = Uri.EscapeDataString(sectionKey.Trim());
            var encodedPath = Uri.EscapeDataString(directoryPath.Trim());
            var encodedToken = Uri.EscapeDataString(token);
            var url = $"{serverUrl.TrimEnd('/')}/library/sections/{encodedSection}/refresh"
                + $"?force=1&path={encodedPath}&X-Plex-Token={encodedToken}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Scoped Plex refresh failed for section {Section}: {Status}", sectionKey, (int)response.StatusCode);
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Scoped Plex refresh failed for section {Section}.", sectionKey);
            return false;
        }
    }

    private static bool IsValidPlexDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        var rooted = trimmed.StartsWith('/') || (trimmed.Length > 2 && trimmed[1] == ':');
        if (!rooted || trimmed.Length <= 1) return false;
        return trimmed.Split('/', '\\').All(segment => segment.Length == 0 || (segment != "." && segment != ".."));
    }

    public async Task<bool> RefreshMetadataAsync(string serverUrl, string token, string ratingKey, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey))
            {
                return false;
            }

            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(ratingKey.Trim())}/refresh?X-Plex-Token={Uri.EscapeDataString(token)}";
            using var response = await _httpClient.PutAsync(url, null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to refresh Plex metadata {RatingKey}: {StatusCode}", ratingKey, response.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error refreshing Plex metadata {RatingKey}", ratingKey);
            return false;
        }
    }

    public async Task<PlexMetadataParentKeys> GetMetadataParentKeysAsync(
        string serverUrl,
        string token,
        string ratingKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey))
            {
                return PlexMetadataParentKeys.Empty;
            }

            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(ratingKey.Trim())}?X-Plex-Token={Uri.EscapeDataString(token)}";
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load Plex metadata {RatingKey}: {StatusCode}", ratingKey, response.StatusCode);
                return PlexMetadataParentKeys.Empty;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                return PlexMetadataParentKeys.Empty;
            }

            return ParseMetadataParentKeys(XDocument.Parse(content));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error loading Plex metadata {RatingKey}", ratingKey);
            return PlexMetadataParentKeys.Empty;
        }
    }

    public async Task<string?> FindArtistRatingKeyAsync(string serverUrl, string token, string artistName, CancellationToken cancellationToken = default)
    {
        var location = await FindArtistLocationAsync(serverUrl, token, artistName, cancellationToken);
        return location?.RatingKey;
    }

    public async Task<IReadOnlyList<PlexArtistLocation>> FindArtistLocationsAsync(
        string serverUrl,
        string token,
        string artistName,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(artistName))
        {
            return Array.Empty<PlexArtistLocation>();
        }

        var targetName = NormalizeArtistTitle(artistName);
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return Array.Empty<PlexArtistLocation>();
        }
        var targetLoose = NormalizeArtistLoose(targetName);

        var sections = await GetMusicSectionKeysAsync(serverUrl, token, cancellationToken, requireSuccessfulResponse);
        if (sections.Count == 0)
        {
            // A successful-but-empty section listing is a valid absence when the server has no music
            // library; with a strict caller the empty listing has already been proven legitimate.
            return Array.Empty<PlexArtistLocation>();
        }

        var baseUrl = serverUrl.TrimEnd('/');
        var encodedArtist = Uri.EscapeDataString(artistName.Trim());
        var candidates = await CollectArtistCandidatesAsync(baseUrl, token, encodedArtist, (targetName, targetLoose), sections, cancellationToken, requireSuccessfulResponse);

        if (candidates.Count == 0)
        {
            _logger.LogWarning(
                "Plex artist match not found for '{ArtistName}' after querying {SectionCount} sections.",
                artistName,
                sections.Count);
            return Array.Empty<PlexArtistLocation>();
        }

        var ranked = candidates
            .OrderByDescending(item => item.Value.score)
            .ThenBy(item => item.Value.lengthDelta)
            .ToList();
        var bestScore = ranked[0].Value.score;
        var bestLoose = NormalizeArtistLoose(ranked[0].Value.title);
        var bestLengthDelta = ranked[0].Value.lengthDelta;

        var locations = ranked
            .Where(item => item.Value.score == bestScore
                           && item.Value.lengthDelta == bestLengthDelta
                           && string.Equals(
                               NormalizeArtistLoose(item.Value.title),
                               bestLoose,
                               StringComparison.OrdinalIgnoreCase))
            .Select(item => new PlexArtistLocation(item.Value.sectionKey, item.Key))
            .Distinct()
            .ToList();

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Resolved Plex artist '{ArtistName}' to {LocationCount} location(s) at score {Score}.",
                artistName,
                locations.Count,
                bestScore);
        }

        return locations;
    }

    public async Task<PlexArtistLocation?> FindArtistLocationAsync(
        string serverUrl,
        string token,
        string artistName,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        var matches = await FindArtistLocationsAsync(serverUrl, token, artistName, cancellationToken, requireSuccessfulResponse);
        return matches.Count > 0 ? matches[0] : null;
    }

    /// <summary>
    /// Album titles of a Plex artist (children directories) — used to verify that a
    /// name-searched server artist is really the library artist before pushing.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetArtistAlbumTitlesAsync(
        string serverUrl,
        string token,
        string ratingKey,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey))
        {
            return Array.Empty<string>();
        }

        var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(ratingKey.Trim())}/children?X-Plex-Token={Uri.EscapeDataString(token)}";
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(url, cancellationToken);
        }
        catch (Exception ex) when (!requireSuccessfulResponse && ex is not OperationCanceledException)
        {
            // Legacy callers accepted an unproven empty answer; strict callers classify the failure.
            _logger.LogDebug(ex, "Plex artist album titles fetch failed for ratingKey {RatingKey}.", ratingKey);
            return Array.Empty<string>();
        }

        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            response.Dispose();
            if (!requireSuccessfulResponse)
            {
                return Array.Empty<string>();
            }

            throw new TargetLookupException(
                $"Plex artist album titles read failed with HTTP {statusCode} {(System.Net.HttpStatusCode)statusCode}.");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        response.Dispose();
        XDocument doc;
        try
        {
            doc = System.Xml.Linq.XDocument.Parse(content);
        }
        catch (System.Xml.XmlException ex)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                // An empty 200 body can only be analysed when the caller accepted unproven answers.
                if (!requireSuccessfulResponse)
                {
                    return Array.Empty<string>();
                }

                throw new TargetLookupException("Plex artist album titles response was empty.");
            }

            if (!requireSuccessfulResponse)
            {
                return Array.Empty<string>();
            }

            throw new TargetLookupException("Plex artist album titles response was not valid XML.", ex);
        }

        ValidateArtistResponseEnvelope(doc, requireSuccessfulResponse);
        return doc.Descendants()
            .Where(element => string.Equals(element.Name.LocalName, "Directory", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Attribute("title")?.Value?.Trim())
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<PlexArtistMetadata?> GetArtistMetadataAsync(
        string serverUrl,
        string token,
        string ratingKey,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey))
        {
            return null;
        }

        var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(ratingKey)}?X-Plex-Token={Uri.EscapeDataString(token)}";
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(url, cancellationToken);
        }
        catch (Exception ex) when (!requireSuccessfulResponse && ex is not OperationCanceledException)
        {
            // Legacy callers accepted an unproven empty answer; strict callers classify the failure.
            _logger.LogDebug(ex, "Failed to read Plex artist metadata for {RatingKey}", ratingKey);
            return null;
        }

        PlexArtistMetadata? metadata;
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                if (!requireSuccessfulResponse)
                {
                    return null;
                }

                throw new TargetLookupException(
                    $"Plex artist metadata read failed with HTTP {(int)response.StatusCode} {response.StatusCode}.");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            XDocument doc;
            try
            {
                doc = XDocument.Parse(content);
            }
            catch (System.Xml.XmlException ex)
            {
                if (!requireSuccessfulResponse)
                {
                    return null;
                }

                throw new TargetLookupException(
                    $"Plex artist metadata for {ratingKey} was not valid XML.", ex);
            }

            ValidateArtistResponseEnvelope(doc, requireSuccessfulResponse);
            var artist = doc.Descendants()
                .FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, "Directory", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(element.Name.LocalName, "Artist", StringComparison.OrdinalIgnoreCase));
            if (artist is null)
            {
                if (requireSuccessfulResponse) throw new TargetLookupException("Plex artist metadata response has no artist.");
                return null;
            }

            metadata = new PlexArtistMetadata(
                artist.Attribute("ratingKey")?.Value ?? ratingKey,
                artist.Attribute("title")?.Value,
                artist.Attribute("thumb")?.Value,
                artist.Attribute("art")?.Value,
                artist.Attribute("summary")?.Value);
        }
        finally
        {
            response.Dispose();
        }

        return metadata;
    }

    /// <summary>
    /// Upload poster from a local file by sending raw image bytes directly to Plex.
    /// This is more reliable than the URL-based approach because Plex does not need
    /// network access back to the DeezSpoTag server.
    /// </summary>
    public async Task<bool> UpdateArtistPosterFromFileAsync(string serverUrl, string token, string ratingKey, string filePath, CancellationToken cancellationToken = default, bool requireSuccessfulResponse = false)
        => await UpdateArtistImageFromFileAsync(
            serverUrl,
            token,
            ratingKey,
            filePath,
            ("posters", "upload artist poster"),
            cancellationToken, requireSuccessfulResponse);

    /// <summary>
    /// Upload background art from a local file by sending raw image bytes directly to Plex.
    /// </summary>
    public async Task<bool> UpdateArtistArtFromFileAsync(string serverUrl, string token, string ratingKey, string filePath, CancellationToken cancellationToken = default, bool requireSuccessfulResponse = false)
        => await UpdateArtistImageFromFileAsync(
            serverUrl,
            token,
            ratingKey,
            filePath,
            ("arts", "upload artist art"),
            cancellationToken, requireSuccessfulResponse);

    private async Task<bool> UpdateArtistImageFromFileAsync(
        string serverUrl,
        string token,
        string ratingKey,
        string filePath,
        (string Endpoint, string Operation) media,
        CancellationToken cancellationToken, bool requireSuccessfulResponse)
    {
        var (mediaEndpoint, operation) = media;
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey) || !File.Exists(filePath))
        {
            return false;
        }

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(GetMimeTypeForFile(filePath));
        return await SendPlexRequestAsync(
            HttpMethod.Post,
            $"{serverUrl.TrimEnd('/')}/library/metadata/{ratingKey}/{mediaEndpoint}?X-Plex-Token={token}",
            operation,
            ratingKey,
            cancellationToken,
            content, requireSuccessfulResponse);
    }

    /// <summary>
    /// Fallback: upload poster via URL (requires Plex to reach the URL).
    /// </summary>
    public async Task<bool> UpdateArtistPosterAsync(string serverUrl, string token, string ratingKey, string imageUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey) || string.IsNullOrWhiteSpace(imageUrl))
        {
            return false;
        }

        return await SendPlexRequestAsync(
            HttpMethod.Post,
            $"{serverUrl.TrimEnd('/')}/library/metadata/{ratingKey}/posters?url={Uri.EscapeDataString(imageUrl)}&X-Plex-Token={token}",
            "update artist poster",
            ratingKey,
            cancellationToken);
    }

    /// <summary>
    /// Fallback: upload background art via URL (requires Plex to reach the URL).
    /// </summary>
    public async Task<bool> UpdateArtistArtAsync(string serverUrl, string token, string ratingKey, string imageUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ratingKey) || string.IsNullOrWhiteSpace(imageUrl))
        {
            return false;
        }

        return await SendPlexRequestAsync(
            HttpMethod.Post,
            $"{serverUrl.TrimEnd('/')}/library/metadata/{ratingKey}/arts?url={Uri.EscapeDataString(imageUrl)}&X-Plex-Token={token}",
            "update artist art",
            ratingKey,
            cancellationToken);
    }

    /// <summary>
    /// Update artist biography/summary via the library sections endpoint, which is the
    /// correct Plex API for mutating artist metadata fields.
    /// Requires both the section key (music library) and the artist rating key.
    /// </summary>
    public async Task<bool> UpdateArtistBiographyAsync(string serverUrl, string token, string sectionKey, string ratingKey, string biography, CancellationToken cancellationToken = default, bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(sectionKey) || string.IsNullOrWhiteSpace(ratingKey) ||
            string.IsNullOrWhiteSpace(biography))
        {
            return false;
        }

        // PUT /library/sections/{sectionKey}/all?type=8&id={ratingKey}&summary.value={bio}&summary.locked=1
        var url = $"{serverUrl.TrimEnd('/')}/library/sections/{sectionKey}/all" +
                  $"?type=8&id={Uri.EscapeDataString(ratingKey)}" +
                  $"&summary.value={Uri.EscapeDataString(biography)}&summary.locked=1" +
                  $"&X-Plex-Token={token}";
        using var response = await _httpClient.PutAsync(url, null, cancellationToken);
        if (requireSuccessfulResponse) response.EnsureSuccessStatusCode();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to update Plex biography for {RatingKey}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey), response.StatusCode);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Lock artist artwork fields in Plex so scans/agent refreshes do not overwrite manually pushed art.
    /// </summary>
    public async Task<bool> LockArtistArtworkAsync(
        string serverUrl,
        string token,
        string sectionKey,
        string ratingKey,
        bool lockPoster,
        bool lockBackground,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(sectionKey)
            || string.IsNullOrWhiteSpace(ratingKey)
            || (!lockPoster && !lockBackground))
        {
            return false;
        }

        var url = $"{serverUrl.TrimEnd('/')}/library/sections/{sectionKey}/all" +
                  $"?type=8&id={Uri.EscapeDataString(ratingKey)}";

        if (lockPoster)
        {
            url += "&thumb.locked=1";
        }

        if (lockBackground)
        {
            url += "&art.locked=1";
        }

        url += $"&X-Plex-Token={token}";
        var response = await _httpClient.PutAsync(url, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Failed to lock Plex artist artwork for {RatingKey} (poster={LockPoster} background={LockBackground}): {StatusCode}",
                ratingKey,
                lockPoster,
                lockBackground,
                response.StatusCode);
            return false;
        }

        return true;
    }

    private static string GetMimeTypeForFile(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "image/jpeg"
        };
    }

    private static string NormalizeArtistTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return string.Join(
            ' ',
            WebUtility.HtmlDecode(value)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string NormalizeArtistLoose(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var formD = WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(formD.Length);
        var previousWasSpace = false;
        foreach (var character in formD)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
                previousWasSpace = false;
                continue;
            }

            if (previousWasSpace)
            {
                continue;
            }

            builder.Append(' ');
            previousWasSpace = true;
        }

        return string.Join(' ', builder.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static int ScoreArtistCandidate(string targetName, string targetLoose, string? candidateTitle)
    {
        var normalizedCandidate = NormalizeArtistTitle(candidateTitle);
        if (string.IsNullOrWhiteSpace(normalizedCandidate))
        {
            return 0;
        }

        var candidateLoose = NormalizeArtistLoose(normalizedCandidate);
        if (string.Equals(normalizedCandidate, targetName, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }
        if (string.Equals(candidateLoose, targetLoose, StringComparison.OrdinalIgnoreCase))
        {
            return 975;
        }
        if (candidateLoose.StartsWith(targetLoose, StringComparison.OrdinalIgnoreCase) ||
            targetLoose.StartsWith(candidateLoose, StringComparison.OrdinalIgnoreCase))
        {
            return 900;
        }
        if (normalizedCandidate.StartsWith(targetName, StringComparison.OrdinalIgnoreCase) ||
            targetName.StartsWith(normalizedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return 850;
        }
        if (candidateLoose.Contains(targetLoose, StringComparison.OrdinalIgnoreCase) ||
            targetLoose.Contains(candidateLoose, StringComparison.OrdinalIgnoreCase))
        {
            return 800;
        }
        if (normalizedCandidate.Contains(targetName, StringComparison.OrdinalIgnoreCase) ||
            targetName.Contains(normalizedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return 760;
        }

        return 0;
    }

    private static void ValidateArtistResponseEnvelope(XDocument document, bool strict)
    {
        if (strict && document.Root?.Name.LocalName != "MediaContainer")
            throw new TargetLookupException("Plex artist response has no MediaContainer envelope.");
    }

    private async Task<List<string>> GetMusicSectionKeysAsync(
        string serverUrl,
        string token,
        CancellationToken cancellationToken,
        bool requireSuccessfulResponse = false)
    {
        var url = $"{serverUrl.TrimEnd('/')}/library/sections?X-Plex-Token={token}";
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(url, cancellationToken);
        }
        catch (Exception ex) when (!requireSuccessfulResponse && ex is not OperationCanceledException)
        {
            // Legacy callers accepted an unproven empty answer; strict callers classify the failure.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Plex music section listing failed.");
            }

            return new List<string>();
        }

        try
        {
            if (!response.IsSuccessStatusCode)
            {
                if (!requireSuccessfulResponse)
                {
                    return new List<string>();
                }

                throw new TargetLookupException(
                    $"Plex music section listing failed with HTTP {(int)response.StatusCode} {response.StatusCode}.");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            XDocument doc;
            if (requireSuccessfulResponse)
            {
                try
                {
                    doc = XDocument.Parse(content);
                }
                catch (System.Xml.XmlException ex)
                {
                    throw new TargetLookupException("Plex music section listing was not valid XML.", ex);
                }
            }
            else
            {
                // Legacy callers kept the raw parse failure, which their own error handling reports.
                doc = XDocument.Parse(content);
            }

            ValidateArtistResponseEnvelope(doc, requireSuccessfulResponse);
            var keys = doc.Descendants(DirectoryElementName)
                .Where(element =>
                    string.Equals(element.Attribute("type")?.Value, ArtistType, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(element.Attribute("type")?.Value, "music", StringComparison.OrdinalIgnoreCase))
                .Select(element => element.Attribute("key")?.Value)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key!)
                .ToList();

            return keys;
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<List<PlexTrack>> SearchTracksAsync(
        string serverUrl,
        string token,
        string query,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(query))
            {
                return new List<PlexTrack>();
            }

            var tracks = await SearchTracksInternalAsync(serverUrl, token, query, cancellationToken);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Found {TrackCount} Plex tracks for query: {Query}", tracks.Count, query);
            }
            return tracks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error searching Plex for tracks: {Query}", query);
            return new List<PlexTrack>();
        }
    }

    public async Task<List<PlexTrack>> GetLibraryTracksAsync(
        string serverUrl,
        string token,
        string sectionKey,
        int offset = 0,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(sectionKey))
        {
            return new List<PlexTrack>();
        }

        var normalizedOffset = Math.Max(offset, 0);
        var normalizedLimit = Math.Clamp(limit.GetValueOrDefault(500), 1, 500);
        var baseUrl = serverUrl.TrimEnd('/');
        var encodedSection = Uri.EscapeDataString(sectionKey.Trim());
        var url = $"{baseUrl}/library/sections/{encodedSection}/all?type=10&X-Plex-Token={Uri.EscapeDataString(token)}&X-Plex-Container-Start={normalizedOffset}&X-Plex-Container-Size={normalizedLimit}";
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Failed to load Plex tracks for section {SectionKey}: {StatusCode}",
                sectionKey,
                response.StatusCode);
            response.EnsureSuccessStatusCode();
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("Plex track listing returned an empty response.");
        }

        var doc = XDocument.Parse(content);
        if (doc.Root?.Name.LocalName != "MediaContainer")
            throw new InvalidOperationException("Plex track listing did not contain a MediaContainer.");
        var tracks = doc.Descendants(TrackElementName).Select(MapTrack).ToList();
        if (tracks.Any(static track => string.IsNullOrWhiteSpace(track.RatingKey)))
            throw new InvalidOperationException("Plex track listing contained an item without a track ID.");
        return tracks;

    }

    private async Task<Dictionary<string, (int score, int lengthDelta, string sectionKey, string title)>> CollectArtistCandidatesAsync(
        string baseUrl,
        string token,
        string encodedArtist,
        (string Name, string Loose) target,
        IReadOnlyList<string> sections,
        CancellationToken cancellationToken,
        bool requireSuccessfulResponse)
    {
        var candidates = new Dictionary<string, (int score, int lengthDelta, string sectionKey, string title)>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in BuildArtistCandidateQueries(baseUrl, token, encodedArtist, sections))
        {
            await CollectArtistCandidatesFromQueryAsync(query.url, query.sectionKeyHint, target, sections, candidates, cancellationToken, requireSuccessfulResponse);
        }

        return candidates;
    }

    private static IEnumerable<(string url, string? sectionKeyHint)> BuildArtistCandidateQueries(string baseUrl, string token, string encodedArtist, IReadOnlyList<string> sections)
    {
        yield return ($"{baseUrl}/search?query={encodedArtist}&type=8&X-Plex-Token={token}", null);
        yield return ($"{baseUrl}/library/search?query={encodedArtist}&type=8&X-Plex-Token={token}", null);

        foreach (var sectionKey in sections)
        {
            yield return ($"{baseUrl}/library/sections/{sectionKey}/all?type=8&title={encodedArtist}&X-Plex-Token={token}", sectionKey);
        }
    }

    private async Task CollectArtistCandidatesFromQueryAsync(
        string url,
        string? sectionKeyHint,
        (string Name, string Loose) target,
        IReadOnlyList<string> sections,
        Dictionary<string, (int score, int lengthDelta, string sectionKey, string title)> candidates,
        CancellationToken cancellationToken,
        bool requireSuccessfulResponse)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(url, cancellationToken);
        }
        catch (Exception ex) when (!requireSuccessfulResponse && ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Plex artist candidate query failed: {Url}", url);
            }

            return;
        }

        try
        {
            if (!response.IsSuccessStatusCode)
            {
                if (!requireSuccessfulResponse)
                {
                    return;
                }

                throw new TargetLookupException(
                    $"Plex artist candidate query failed with HTTP {(int)response.StatusCode} {response.StatusCode}.");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                if (!requireSuccessfulResponse)
                {
                    return;
                }

                throw new TargetLookupException("Plex artist candidate query returned an empty response.");
            }

            var doc = ParseArtistCandidateDocument(content, requireSuccessfulResponse);
            if (doc is null)
            {
                return;
            }

            ValidateArtistResponseEnvelope(doc, requireSuccessfulResponse);
            foreach (var candidate in EnumerateArtistCandidates(doc, target.Name, target.Loose, sections, sectionKeyHint)
                .Where(candidate => !candidates.TryGetValue(candidate.ratingKey, out var existing) ||
                    candidate.score > existing.score ||
                    (candidate.score == existing.score && candidate.lengthDelta < existing.lengthDelta)))
            {
                candidates[candidate.ratingKey] = (candidate.score, candidate.lengthDelta, candidate.sectionKey, candidate.title);
            }
        }
        finally
        {
            response.Dispose();
        }
    }

    private static XDocument? ParseArtistCandidateDocument(string content, bool requireSuccessfulResponse)
    {
        try
        {
            return XDocument.Parse(content);
        }
        catch (System.Xml.XmlException ex)
        {
            if (!requireSuccessfulResponse)
            {
                return null;
            }

            throw new TargetLookupException("Plex artist candidate response was not valid XML.", ex);
        }

    }

    private static IEnumerable<(string ratingKey, int score, int lengthDelta, string sectionKey, string title)> EnumerateArtistCandidates(
        XDocument doc,
        string targetName,
        string targetLoose,
        IReadOnlyList<string> sections,
        string? sectionKeyHint)
    {
        foreach (var directory in doc.Descendants(DirectoryElementName))
        {
            if (!IsArtistDirectory(directory))
            {
                continue;
            }

            var ratingKey = directory.Attribute(RatingKeyAttributeName)?.Value;
            if (string.IsNullOrWhiteSpace(ratingKey))
            {
                continue;
            }

            var title = directory.Attribute(TitleAttributeName)?.Value ?? string.Empty;
            var score = ScoreArtistCandidate(targetName, targetLoose, title);
            if (score <= 0)
            {
                continue;
            }

            var normalizedCandidate = NormalizeArtistLoose(title);
            var lengthDelta = Math.Abs(normalizedCandidate.Length - targetLoose.Length);
            var sectionKey = ResolveArtistSectionKey(directory, sections, sectionKeyHint);
            yield return (ratingKey, score, lengthDelta, sectionKey, title);
        }
    }

    private static bool IsArtistDirectory(XElement directory)
    {
        var type = directory.Attribute("type")?.Value;
        return string.Equals(type, ArtistType, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(type, "music", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveArtistSectionKey(XElement directory, IReadOnlyList<string> sections, string? sectionKeyHint)
    {
        var sectionKey = directory.Attribute("librarySectionID")?.Value;
        if (!string.IsNullOrWhiteSpace(sectionKey) && sections.Contains(sectionKey))
        {
            return sectionKey;
        }

        if (!string.IsNullOrWhiteSpace(sectionKeyHint) && sections.Contains(sectionKeyHint))
        {
            return sectionKeyHint;
        }

        return sections[0];
    }

    private async Task<List<PlexTrack>> SearchTracksInternalAsync(string serverUrl, string token, string query, CancellationToken cancellationToken)
    {
        var tracksByRatingKey = new Dictionary<string, PlexTrack>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in BuildTrackSearchEndpoints(serverUrl, token, query))
        {
            var trackDoc = await TryLoadTrackSearchDocumentAsync(endpoint, cancellationToken);
            if (trackDoc is null)
            {
                continue;
            }

            AddSearchTracks(trackDoc, tracksByRatingKey);
            if (tracksByRatingKey.Count > 0)
            {
                break;
            }
        }

        return tracksByRatingKey.Values.ToList();
    }

    private static IEnumerable<string> BuildTrackSearchEndpoints(string serverUrl, string token, string query)
    {
        var baseUrl = serverUrl.TrimEnd('/');
        var encodedQuery = Uri.EscapeDataString(query.Trim());
        yield return $"{baseUrl}/library/search?query={encodedQuery}&type=10&X-Plex-Token={token}";
        yield return $"{baseUrl}/hubs/search?query={encodedQuery}&type=10&limit=30&includeExternalMedia=0&X-Plex-Token={token}";
        yield return $"{baseUrl}/search?type=10&query={encodedQuery}&X-Plex-Token={token}";
    }

    private async Task<XDocument?> TryLoadTrackSearchDocumentAsync(string endpoint, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(endpoint, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Plex track search endpoint failed {Endpoint}: {StatusCode}", endpoint, response.StatusCode);
                }
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            try
            {
                return XDocument.Parse(content);
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Plex search XML parse failed for endpoint {Endpoint}", endpoint);
                }
                return null;
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Plex track search request timed out for endpoint {Endpoint}", endpoint);
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Plex track search request failed for endpoint {Endpoint}", endpoint);
            }
            return null;
        }
    }

    private static void AddSearchTracks(XDocument doc, Dictionary<string, PlexTrack> tracksByRatingKey)
    {
        foreach (var mapped in doc.Descendants(TrackElementName).Select(MapTrack))
        {
            var dedupeKey = GetTrackDedupeKey(mapped);
            if (!tracksByRatingKey.ContainsKey(dedupeKey))
            {
                tracksByRatingKey[dedupeKey] = mapped;
            }
        }
    }

    private static PlexTrack MapTrack(XElement track)
    {
        return new PlexTrack
        {
            RatingKey = track.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty,
            Key = track.Attribute("key")?.Value ?? string.Empty,
            Title = track.Attribute(TitleAttributeName)?.Value ?? string.Empty,
            Artist = track.Attribute("grandparentTitle")?.Value ?? string.Empty,
            Album = track.Attribute("parentTitle")?.Value ?? string.Empty,
            DurationMs = ParseLong(track.Attribute(DurationAttributeName)?.Value),
            FilePath = NormalizeTrackFilePath(track.Descendants("Part").FirstOrDefault()?.Attribute("file")?.Value),
            SizeBytes = ParseLong(track.Descendants("Part").FirstOrDefault()?.Attribute("size")?.Value) is > 0
                ? ParseLong(track.Descendants("Part").FirstOrDefault()?.Attribute("size")?.Value)
                : null
        };
    }

    private static PlexMetadataParentKeys ParseMetadataParentKeys(XDocument doc)
    {
        var track = doc.Descendants(TrackElementName).FirstOrDefault();
        if (track == null)
        {
            return PlexMetadataParentKeys.Empty;
        }

        return new PlexMetadataParentKeys(
            track.Attribute("parentRatingKey")?.Value,
            track.Attribute("grandparentRatingKey")?.Value);
    }

    private static string GetTrackDedupeKey(PlexTrack track)
    {
        return string.IsNullOrWhiteSpace(track.RatingKey)
            ? $"{track.Title}::{track.Artist}::{track.Album}"
            : track.RatingKey;
    }

    public async Task<List<PlexPlaylist>> GetPlaylistsAsync(string serverUrl, string token, CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistsResult(serverUrl, token, cancellationToken);
        return lookup.Status == TargetLookupStatus.Success
            ? lookup.Value!.ToList()
            : new List<PlexPlaylist>();
    }

    public async Task<TargetPlaylistLookup<IReadOnlyList<PlexPlaylist>>> GetPlaylistsResult(
        string serverUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/playlists?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            var statusCode = (int)response.StatusCode;
            var classified = TargetLookupClassifier.FromHttpStatus(response.StatusCode);
            if (classified != TargetLookupStatus.Success)
            {
                _logger.LogWarning("Failed to load Plex playlists: {StatusCode}", response.StatusCode);
                return new TargetPlaylistLookup<IReadOnlyList<PlexPlaylist>>(classified, null, statusCode);
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var playlistElements = doc.Descendants("Playlist").ToList();
            if (playlistElements.Count == 0)
            {
                playlistElements = doc.Descendants(DirectoryElementName)
                    .Where(el => string.Equals(el.Attribute("type")?.Value, "playlist", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var playlists = new List<PlexPlaylist>();
            foreach (var element in playlistElements)
            {
                playlists.Add(ParsePlaylist(element, serverUrl, token));
            }

            return TargetPlaylistLookup<IReadOnlyList<PlexPlaylist>>.Found(playlists, statusCode);
        }
        catch (Exception ex) when (TargetLookupClassifier.IsTransientTransport(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Transient error retrieving Plex playlists");
            return TargetPlaylistLookup<IReadOnlyList<PlexPlaylist>>.Unavailable();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex playlists");
            return TargetPlaylistLookup<IReadOnlyList<PlexPlaylist>>.Unavailable();
        }
    }

    public async Task<List<PlexLibrarySection>> GetLibrarySectionsAsync(string serverUrl, string token, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/library/sections?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load Plex library sections: {StatusCode}", response.StatusCode);
                return new List<PlexLibrarySection>();
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var sections = new List<PlexLibrarySection>();
            foreach (var directory in doc.Descendants(DirectoryElementName))
            {
                var key = directory.Attribute("key")?.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var refreshing = directory.Attribute("refreshing")?.Value;
                var locations = directory.Elements("Location")
                    .Select(location => location.Attribute("path")?.Value ?? string.Empty)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                sections.Add(new PlexLibrarySection
                {
                    Key = key,
                    Title = directory.Attribute(TitleAttributeName)?.Value ?? string.Empty,
                    Type = directory.Attribute("type")?.Value ?? string.Empty,
                    Refreshing = string.Equals(refreshing, "1", StringComparison.Ordinal)
                                 || string.Equals(refreshing, "true", StringComparison.OrdinalIgnoreCase),
                    Locations = locations
                });
            }

            return sections;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex library sections");
            return new List<PlexLibrarySection>();
        }
    }

    public async Task<bool?> IsMusicLibraryRefreshingAsync(
        string serverUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            var encodedToken = Uri.EscapeDataString(token);
            var url = $"{serverUrl.TrimEnd('/')}/library/sections?X-Plex-Token={encodedToken}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to read Plex scan status: {StatusCode}", response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var sawMusicSection = false;
            foreach (var directory in doc.Descendants(DirectoryElementName))
            {
                var type = directory.Attribute("type")?.Value ?? string.Empty;
                var title = directory.Attribute(TitleAttributeName)?.Value ?? string.Empty;
                if (!string.Equals(type, ArtistType, StringComparison.OrdinalIgnoreCase)
                    || title.Contains("audiobook", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                sawMusicSection = true;
                var refreshing = directory.Attribute("refreshing")?.Value;
                if (string.Equals(refreshing, "1", StringComparison.Ordinal)
                    || string.Equals(refreshing, "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return sawMusicSection ? false : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading Plex scan status");
            return null;
        }
    }

    public async Task<List<PlexMediaItem>> GetLibraryMediaItemsAsync(
        string serverUrl,
        string token,
        string sectionKey,
        int offset = 0,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(sectionKey))
        {
            return new List<PlexMediaItem>();
        }

        var normalizedOffset = Math.Max(offset, 0);
        var normalizedLimit = Math.Clamp(limit.GetValueOrDefault(200), 1, 500);
        return await FetchSectionMediaItemsAsync(
            new SectionMediaRequest(
                ServerUrl: serverUrl,
                Token: token,
                SectionKey: sectionKey,
                PathSegment: "all",
                Offset: normalizedOffset,
                Limit: normalizedLimit,
                OperationLabel: "media items",
                SortByTitle: true),
            cancellationToken);
    }

    public async Task<List<PlexMediaItem>> GetLibraryRecentlyAddedMediaItemsAsync(
        string serverUrl,
        string token,
        string sectionKey,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(sectionKey))
        {
            return new List<PlexMediaItem>();
        }

        var normalizedLimit = Math.Clamp(limit.GetValueOrDefault(100), 1, 500);
        return await FetchSectionMediaItemsAsync(
            new SectionMediaRequest(
                ServerUrl: serverUrl,
                Token: token,
                SectionKey: sectionKey,
                PathSegment: "recentlyAdded",
                Offset: 0,
                Limit: normalizedLimit,
                OperationLabel: "recently-added media items",
                SortByTitle: false),
            cancellationToken);
    }

    private async Task<List<PlexMediaItem>> FetchSectionMediaItemsAsync(
        SectionMediaRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = BuildSectionItemsUrl(
                request.ServerUrl,
                request.Token,
                request.SectionKey,
                request.PathSegment,
                request.Offset,
                request.Limit);
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to load Plex {OperationLabel} for section {SectionKey}: {StatusCode}",
                    request.OperationLabel,
                    request.SectionKey,
                    response.StatusCode);
                return new List<PlexMediaItem>();
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var items = ParsePlexMediaItems(doc, request.ServerUrl, request.Token);
            if (request.SortByTitle)
            {
                return items
                    .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return items;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed reading Plex {OperationLabel} for section {SectionKey}", request.OperationLabel, request.SectionKey);
            return new List<PlexMediaItem>();
        }
    }

    private static string BuildSectionItemsUrl(
        string serverUrl,
        string token,
        string sectionKey,
        string pathSegment,
        int offset,
        int limit)
    {
        var encodedSection = Uri.EscapeDataString(sectionKey.Trim());
        return $"{serverUrl.TrimEnd('/')}/library/sections/{encodedSection}/{pathSegment}?X-Plex-Token={Uri.EscapeDataString(token)}&X-Plex-Container-Start={offset}&X-Plex-Container-Size={limit}";
    }

    private static List<PlexMediaItem> ParsePlexMediaItems(XDocument doc, string serverUrl, string token)
    {
        var mediaById = new Dictionary<string, PlexMediaItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in doc.Descendants("Video"))
        {
            var type = node.Attribute("type")?.Value ?? string.Empty;
            if (!string.Equals(type, "movie", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var mapped = MapPlexMediaItem(node, type, serverUrl, token);
            if (!string.IsNullOrWhiteSpace(mapped.Id))
            {
                mediaById[mapped.Id] = mapped;
            }
        }

        foreach (var node in doc.Descendants(DirectoryElementName))
        {
            var type = node.Attribute("type")?.Value ?? string.Empty;
            if (!string.Equals(type, "show", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "series", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var mapped = MapPlexMediaItem(node, "show", serverUrl, token);
            if (!string.IsNullOrWhiteSpace(mapped.Id))
            {
                mediaById[mapped.Id] = mapped;
            }
        }

        return mediaById.Values.ToList();
    }

    public async Task<List<PlexSeasonItem>> GetShowSeasonsAsync(
        string serverUrl,
        string token,
        string showId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(showId))
        {
            return new List<PlexSeasonItem>();
        }

        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(showId.Trim())}/children?X-Plex-Token={Uri.EscapeDataString(token)}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to load Plex seasons for show {ShowId}: {StatusCode}",
                    showId,
                    response.StatusCode);
                return new List<PlexSeasonItem>();
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var seasons = new List<PlexSeasonItem>();

            foreach (var node in doc.Descendants(DirectoryElementName))
            {
                var type = node.Attribute("type")?.Value ?? string.Empty;
                if (!string.Equals(type, "season", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var seasonId = node.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(seasonId))
                {
                    continue;
                }

                var thumb = node.Attribute(ThumbAttributeName)?.Value
                            ?? node.Attribute("art")?.Value
                            ?? node.Attribute(ParentThumbAttributeName)?.Value
                            ?? string.Empty;

                seasons.Add(new PlexSeasonItem
                {
                    Id = seasonId,
                    Title = node.Attribute(TitleAttributeName)?.Value ?? string.Empty,
                    SeasonNumber = ParseNullableInt(node.Attribute("index")?.Value),
                    ImageUrl = ToAbsoluteUrl(serverUrl, token, thumb)
                });
            }

            return seasons
                .OrderBy(item => item.SeasonNumber ?? int.MaxValue)
                .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed reading Plex seasons for show {ShowId}", showId);
            return new List<PlexSeasonItem>();
        }
    }

    public async Task<List<PlexEpisodeItem>> GetSeasonEpisodesAsync(
        string serverUrl,
        string token,
        string seasonId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(seasonId))
        {
            return new List<PlexEpisodeItem>();
        }

        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(seasonId.Trim())}/children?X-Plex-Token={Uri.EscapeDataString(token)}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to load Plex episodes for season {SeasonId}: {StatusCode}",
                    seasonId,
                    response.StatusCode);
                return new List<PlexEpisodeItem>();
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var episodes = new List<PlexEpisodeItem>();

            foreach (var node in doc.Descendants("Video"))
            {
                var type = node.Attribute("type")?.Value ?? string.Empty;
                if (!string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var episodeId = node.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(episodeId))
                {
                    continue;
                }

                var thumb = node.Attribute(ThumbAttributeName)?.Value
                            ?? node.Attribute("art")?.Value
                            ?? node.Attribute(ParentThumbAttributeName)?.Value
                            ?? node.Attribute("grandparentThumb")?.Value
                            ?? string.Empty;

                episodes.Add(new PlexEpisodeItem
                {
                    Id = episodeId,
                    Title = node.Attribute(TitleAttributeName)?.Value ?? string.Empty,
                    SeasonNumber = ParseNullableInt(node.Attribute("parentIndex")?.Value),
                    EpisodeNumber = ParseNullableInt(node.Attribute("index")?.Value),
                    Year = ParseNullableInt(node.Attribute("year")?.Value),
                    ImageUrl = ToAbsoluteUrl(serverUrl, token, thumb)
                });
            }

            return episodes
                .OrderBy(item => item.SeasonNumber ?? int.MaxValue)
                .ThenBy(item => item.EpisodeNumber ?? int.MaxValue)
                .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed reading Plex episodes for season {SeasonId}", seasonId);
            return new List<PlexEpisodeItem>();
        }
    }

    private static PlexMediaItem MapPlexMediaItem(
        XElement node,
        string type,
        string serverUrl,
        string token)
    {
        var ratingKey = node.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty;
        var title = node.Attribute(TitleAttributeName)?.Value ?? string.Empty;
        var year = ParseInt(node.Attribute("year")?.Value);
        var thumb = node.Attribute(ThumbAttributeName)?.Value
                    ?? node.Attribute("art")?.Value
                    ?? node.Attribute(ParentThumbAttributeName)?.Value
                    ?? node.Attribute("grandparentThumb")?.Value
                    ?? string.Empty;
        var imageUrl = ToAbsoluteUrl(serverUrl, token, thumb);

        return new PlexMediaItem
        {
            Id = ratingKey,
            Type = type,
            Title = title,
            Year = year,
            ImageUrl = imageUrl
        };
    }
    public async Task<PlexPlaylist?> GetPlaylistAsync(string serverUrl, string token, string playlistId, CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistResult(serverUrl, token, playlistId, cancellationToken);
        return lookup.Status == TargetLookupStatus.Success ? lookup.Value : null;
    }

    public async Task<TargetPlaylistLookup<PlexPlaylist>> GetPlaylistResult(
        string serverUrl,
        string token,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{serverUrl.TrimEnd('/')}/playlists/{playlistId}?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            var statusCode = (int)response.StatusCode;
            var classified = TargetLookupClassifier.FromHttpStatus(response.StatusCode);
            if (classified != TargetLookupStatus.Success)
            {
                _logger.LogWarning("Failed to load Plex playlist {PlaylistId}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId), response.StatusCode);
                return new TargetPlaylistLookup<PlexPlaylist>(classified, null, statusCode);
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var element = doc.Descendants("Playlist").FirstOrDefault()
                          ?? doc.Descendants(DirectoryElementName).FirstOrDefault(el =>
                              string.Equals(el.Attribute("type")?.Value, "playlist", StringComparison.OrdinalIgnoreCase));
            if (element is null)
            {
                return TargetPlaylistLookup<PlexPlaylist>.Missing(statusCode);
            }

            return TargetPlaylistLookup<PlexPlaylist>.Found(ParsePlaylist(element, serverUrl, token), statusCode);
        }
        catch (Exception ex) when (TargetLookupClassifier.IsTransientTransport(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Transient error retrieving Plex playlist {PlaylistId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId));
            return TargetPlaylistLookup<PlexPlaylist>.Unavailable();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex playlist {PlaylistId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId));
            return TargetPlaylistLookup<PlexPlaylist>.Unavailable();
        }
    }

    public async Task<List<PlexPlaylistTrack>> GetPlaylistItemsAsync(string serverUrl, string token, string playlistId, CancellationToken cancellationToken = default)
        => (await GetPlaylistItemsDetailedAsync(serverUrl, token, playlistId, cancellationToken)).Tracks;

    public Task<PlexPlaylistItemsResult> GetPlaylistItemsDetailedAsync(
        string serverUrl,
        string token,
        PlexPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        return GetPlaylistItemsDetailedAsync(
            serverUrl,
            token,
            playlist.Id,
            cancellationToken,
            string.IsNullOrWhiteSpace(playlist.Key) ? null : playlist.Key);
    }

    public async Task<PlexPlaylistItemsResult> GetPlaylistItemsDetailedAsync(
        string serverUrl,
        string token,
        string playlistId,
        CancellationToken cancellationToken = default,
        string? playlistItemsPath = null)
    {
        try
        {
            return await LoadPlaylistItemsFromPathAsync(
                serverUrl,
                token,
                playlistId,
                playlistItemsPath,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex playlist items for {PlaylistId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId));
            return PlexPlaylistItemsResult.Failed(
                new List<PlexPlaylistTrack>(),
                null,
                null,
                "Plex playlist items request failed before tracks could be loaded.");
        }
    }

    private async Task<PlexPlaylistItemsResult> LoadPlaylistItemsFromPathAsync(
        string serverUrl,
        string token,
        string playlistId,
        string? playlistItemsPath,
        CancellationToken cancellationToken)
    {
        var tracks = new List<PlexPlaylistTrack>();
        string? lastEndpoint = null;
        var offset = 0;
        while (true)
        {
            var url = BuildPlaylistItemsUrl(serverUrl, token, playlistId, playlistItemsPath, offset);
            lastEndpoint = SanitizePlexEndpoint(url);
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load Plex playlist items for {PlaylistId}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId), response.StatusCode);
                return PlexPlaylistItemsResult.Failed(
                    tracks,
                    (int)response.StatusCode,
                    lastEndpoint,
                    $"Plex playlist items request failed with HTTP {(int)response.StatusCode}.");
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var pageTracks = ParsePlaylistTracks(doc, serverUrl, token);
            tracks.AddRange(pageTracks);
            offset += PlaylistItemsPageSize;

            var totalSize = ParseInt(doc.Root?.Attribute("totalSize")?.Value);
            if (pageTracks.Count < PlaylistItemsPageSize
                || (totalSize > 0 && tracks.Count >= totalSize))
            {
                return PlexPlaylistItemsResult.Ok(tracks, lastEndpoint);
            }
        }
    }

    private static string BuildPlaylistItemsUrl(
        string serverUrl,
        string token,
        string playlistId,
        string? playlistItemsPath,
        int offset)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(playlistItemsPath)
            ? $"/playlists/{Uri.EscapeDataString(playlistId)}/items"
            : NormalizePlexRelativePath(playlistItemsPath);
        var separator = normalizedPath.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{serverUrl.TrimEnd('/')}{normalizedPath}{separator}X-Plex-Token={token}&X-Plex-Container-Start={offset}&X-Plex-Container-Size={PlaylistItemsPageSize}";
    }

    private static string NormalizePlexRelativePath(string value)
    {
        var normalized = value.Trim();
        var pluginMarker = "com.plexapp.plugins.library";
        var pluginIndex = normalized.IndexOf(pluginMarker, StringComparison.OrdinalIgnoreCase);
        if (pluginIndex >= 0)
        {
            normalized = normalized[(pluginIndex + pluginMarker.Length)..];
        }
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var absolute))
        {
            normalized = absolute.PathAndQuery;
        }
        var queryIndex = normalized.IndexOf('?');
        var path = queryIndex >= 0 ? normalized[..queryIndex] : normalized;
        var query = queryIndex >= 0 ? normalized[queryIndex..] : string.Empty;
        if (!path.StartsWith('/'))
        {
            path = new UriBuilder { Path = path }.Uri.AbsolutePath;
        }
        return path.Contains("..", StringComparison.Ordinal) ? new UriBuilder().Uri.AbsolutePath : path + query;
    }

    private static string SanitizePlexEndpoint(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }
        var query = uri.Query
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(static part => !part.StartsWith("X-Plex-Token=", StringComparison.OrdinalIgnoreCase));
        var sanitizedQuery = string.Join('&', query);
        return sanitizedQuery.Length == 0
            ? uri.AbsolutePath
            : $"{uri.AbsolutePath}?{sanitizedQuery}";
    }

    private static List<PlexPlaylistTrack> ParsePlaylistTracks(XDocument doc, string serverUrl, string token)
    {
        var tracks = new List<PlexPlaylistTrack>();
        foreach (var track in doc.Descendants(TrackElementName))
        {
            var part = track.Descendants("Part").FirstOrDefault();
            var partKey = part?.Attribute("key")?.Value;
            var filePath = part?.Attribute("file")?.Value;
            var streamUrl = partKey != null ? BuildPlexUrl(serverUrl, token, partKey) : null;
            tracks.Add(new PlexPlaylistTrack
            {
                Id = track.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty,
                PlaylistItemId = track.Attribute("playlistItemID")?.Value ?? string.Empty,
                Title = track.Attribute(TitleAttributeName)?.Value ?? string.Empty,
                Artist = track.Attribute("grandparentTitle")?.Value ?? string.Empty,
                Album = track.Attribute("parentTitle")?.Value ?? string.Empty,
                DurationMs = ParseLong(track.Attribute(DurationAttributeName)?.Value),
                CoverUrl = ToAbsoluteUrl(serverUrl, token,
                    track.Attribute(ThumbAttributeName)?.Value ??
                    track.Attribute(ParentThumbAttributeName)?.Value ??
                    track.Attribute("grandparentThumb")?.Value),
                StreamUrl = streamUrl,
                FilePath = NormalizeTrackFilePath(filePath)
            });
        }

        return tracks;
    }

    public async Task<PlexTrackMetadata?> GetTrackMetadataAsync(
        string serverUrl,
        string token,
        string ratingKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ratingKey))
            {
                return null;
            }

            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{ratingKey}?X-Plex-Token={token}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load Plex metadata {RatingKey}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey), response.StatusCode);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            var track = doc.Descendants(TrackElementName).FirstOrDefault();
            if (track is null)
            {
                return null;
            }

            var metadata = new PlexTrackMetadata
            {
                RatingKey = track.Attribute(RatingKeyAttributeName)?.Value ?? ratingKey,
                UserRating = ParseInt(track.Attribute("userRating")?.Value),
                AlbumUserRating = ParseInt(track.Attribute("parentUserRating")?.Value),
                ArtistUserRating = ParseInt(track.Attribute("grandparentUserRating")?.Value),
                LastViewedAtUtc = ParseUnixTime(track.Attribute("lastViewedAt")?.Value)
            };

            metadata.Genres = track.Descendants("Genre")
                .Select(el => el.Attribute("tag")?.Value)
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            metadata.Moods = track.Descendants("Mood")
                .Select(el => el.Attribute("tag")?.Value)
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return metadata;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex metadata for {RatingKey}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey));
            return null;
        }
    }

    public async Task<PlexItemAvailability> CheckTrackAvailabilityAsync(
        string serverUrl,
        string token,
        string ratingKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ratingKey))
        {
            return PlexItemAvailability.Missing;
        }

        try
        {
            using var response = await _httpClient.GetAsync(
                $"{serverUrl.TrimEnd('/')}/library/metadata/{Uri.EscapeDataString(ratingKey)}?X-Plex-Token={token}",
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return PlexItemAvailability.Present;
            }

            return response.StatusCode == HttpStatusCode.NotFound
                ? PlexItemAvailability.Missing
                : PlexItemAvailability.Unknown;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(
                ex,
                "Unable to validate Plex track identity {RatingKey}.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey));
            return PlexItemAvailability.Unknown;
        }
    }

    public async Task<List<string>> GetSonicallySimilarRatingKeysAsync(
        string serverUrl,
        string token,
        string ratingKey,
        int limit,
        double? maxDistance = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ratingKey))
            {
                return new List<string>();
            }

            var url = $"{serverUrl.TrimEnd('/')}/library/metadata/{ratingKey}/similar?X-Plex-Token={token}&limit={limit}";
            if (maxDistance.HasValue && maxDistance.Value > 0)
            {
                url += $"&maxDistance={maxDistance.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            }
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load Plex similar tracks {RatingKey}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey), response.StatusCode);
                return new List<string>();
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(content);
            return doc.Descendants(TrackElementName)
                .Select(el => el.Attribute(RatingKeyAttributeName)?.Value)
                .Where(val => !string.IsNullOrWhiteSpace(val))
                .Select(val => val!)
                .Distinct()
                .Take(limit)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex similar tracks for {RatingKey}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(ratingKey));
            return new List<string>();
        }
    }

    public sealed record PlaylistUpsertOptions(
        string? ExistingTitlePrefix = null,
        bool AppendMissingOnly = false,
        string? ExistingPlaylistId = null);

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Playlist upsert retains explicit validation and branch flow for append/replace safety.")]
    public async Task<PlexPlaylistUpsertResult> CreateOrUpdatePlaylistAsync(
        string serverUrl,
        string token,
        string machineIdentifier,
        string playlistName,
        IReadOnlyList<string> ratingKeys,
        PlaylistUpsertOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (ratingKeys.Count == 0
            || string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(machineIdentifier)
            || string.IsNullOrWhiteSpace(playlistName))
        {
            return PlexPlaylistUpsertResult.Failed();
        }

        var normalizedServerUrl = serverUrl.Trim();
        var normalizedToken = token.Trim();
        var normalizedMachineIdentifier = machineIdentifier.Trim();
        var normalizedPlaylistName = playlistName.Trim();
        var normalizedRatingKeys = ratingKeys
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalizedRatingKeys.Count == 0)
        {
            return PlexPlaylistUpsertResult.Failed();
        }

        var existingTitlePrefix = options?.ExistingTitlePrefix;
        var appendMissingOnly = options?.AppendMissingOnly ?? false;
        var forcedPlaylistId = string.IsNullOrWhiteSpace(options?.ExistingPlaylistId)
            ? null
            : options.ExistingPlaylistId.Trim();

        TargetPlaylistLookup<PlexPlaylist>? existingLookup = null;
        string? playlistId = null;
        if (!string.IsNullOrWhiteSpace(forcedPlaylistId))
        {
            existingLookup = await GetPlaylistResult(
                normalizedServerUrl,
                normalizedToken,
                forcedPlaylistId,
                cancellationToken);
            if (existingLookup.Status == TargetLookupStatus.Transient)
            {
                _logger.LogWarning(
                    "Plex playlist upsert preflight was transient for {PlaylistId}; not recreating playlist {PlaylistName}.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(forcedPlaylistId),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(normalizedPlaylistName));
                return new PlexPlaylistUpsertResult(forcedPlaylistId, Complete: false);
            }

            if (existingLookup.Status == TargetLookupStatus.Success)
            {
                playlistId = forcedPlaylistId;
            }
        }

        if (string.IsNullOrWhiteSpace(playlistId))
        {
            var nameLookup = await GetPlaylistsResult(normalizedServerUrl, normalizedToken, cancellationToken);
            if (nameLookup.Status == TargetLookupStatus.Transient)
            {
                _logger.LogWarning(
                    "Plex playlist name lookup was transient for {PlaylistName}; not creating a replacement.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(normalizedPlaylistName));
                return new PlexPlaylistUpsertResult(forcedPlaylistId, Complete: false);
            }

            playlistId = nameLookup.Status == TargetLookupStatus.Success
                ? FindMatchingPlaylistId(nameLookup.Value ?? Array.Empty<PlexPlaylist>(), normalizedPlaylistName, existingTitlePrefix)
                : null;
        }

        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return await CreatePlaylistAsync(
                normalizedServerUrl,
                normalizedToken,
                normalizedMachineIdentifier,
                normalizedPlaylistName,
                normalizedRatingKeys,
                cancellationToken);
        }

        if (existingLookup?.Status != TargetLookupStatus.Success)
        {
            existingLookup = await GetPlaylistResult(
                normalizedServerUrl,
                normalizedToken,
                playlistId,
                cancellationToken);
            if (existingLookup.Status == TargetLookupStatus.Transient)
            {
                return new PlexPlaylistUpsertResult(playlistId, Complete: false);
            }

            if (existingLookup.Status == TargetLookupStatus.NotFound)
            {
                return await CreatePlaylistAsync(
                    normalizedServerUrl,
                    normalizedToken,
                    normalizedMachineIdentifier,
                    normalizedPlaylistName,
                    normalizedRatingKeys,
                    cancellationToken);
            }
        }

        var updated = await ReconcilePlaylistItemsAsync(
            normalizedServerUrl,
            normalizedToken,
            normalizedMachineIdentifier,
            playlistId,
            normalizedRatingKeys,
            appendMissingOnly,
            cancellationToken);
        return new PlexPlaylistUpsertResult(playlistId, updated);
    }

    private async Task<bool> ReconcilePlaylistItemsAsync(
        string serverUrl,
        string token,
        string machineIdentifier,
        string playlistId,
        IReadOnlyList<string> normalizedRatingKeys,
        bool appendMissingOnly,
        CancellationToken cancellationToken)
    {
        var existingResult = await GetPlaylistItemsDetailedAsync(serverUrl, token, playlistId, cancellationToken);
        if (!existingResult.Success)
        {
            return false;
        }
        var existingItems = existingResult.Tracks;
        var existingRatingKeys = existingItems
            .Select(item => item.Id)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = normalizedRatingKeys
            .Where(value => !string.IsNullOrWhiteSpace(value) && !existingRatingKeys.Contains(value))
            .ToList();
        if (pending.Count > 0
            && !await AddPlaylistItemsInRequestsAsync(
                serverUrl,
                token,
                machineIdentifier,
                playlistId,
                pending,
                cancellationToken))
        {
            return false;
        }

        if (appendMissingOnly)
        {
            return await VerifyPlaylistItemsAsync(
                serverUrl,
                token,
                playlistId,
                normalizedRatingKeys,
                requireExactOrder: false,
                cancellationToken);
        }

        var afterAddResult = await GetPlaylistItemsDetailedAsync(serverUrl, token, playlistId, cancellationToken);
        if (!afterAddResult.Success)
        {
            return false;
        }
        var afterAdd = afterAddResult.Tracks;
        var expectedSet = normalizedRatingKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var playlistItemId in afterAdd.Where(item =>
                     !expectedSet.Contains(item.Id) || !retained.Add(item.Id)).Select(item => item.PlaylistItemId))
        {
            if (string.IsNullOrWhiteSpace(playlistItemId)
                || !await RemovePlaylistItemAsync(serverUrl, token, playlistId, playlistItemId, cancellationToken))
            {
                return false;
            }
        }

        return await ReorderPlaylistItemsAsync(
            serverUrl,
            token,
            playlistId,
            normalizedRatingKeys,
            cancellationToken);
    }

    private static string? FindMatchingPlaylistId(
        IReadOnlyList<PlexPlaylist> existing,
        string playlistName,
        string? existingTitlePrefix)
    {
        var match = string.IsNullOrWhiteSpace(existingTitlePrefix)
            ? existing.FirstOrDefault(p => string.Equals(p.Title, playlistName, StringComparison.OrdinalIgnoreCase))
            : existing.FirstOrDefault(p => p.Title.StartsWith(existingTitlePrefix, StringComparison.OrdinalIgnoreCase));
        return match?.Id;
    }

    private async Task<PlexPlaylistUpsertResult> CreatePlaylistAsync(
        string serverUrl,
        string token,
        string machineIdentifier,
        string playlistName,
        IReadOnlyList<string> ratingKeys,
        CancellationToken cancellationToken)
    {
        var requests = BuildPlaylistItemRequests(machineIdentifier, ratingKeys);
        var firstRequest = requests.FirstOrDefault();
        if (firstRequest == null)
        {
            return PlexPlaylistUpsertResult.Failed();
        }
        var createUrl = $"{serverUrl.TrimEnd('/')}/playlists?X-Plex-Token={token}&type=audio&title={Uri.EscapeDataString(playlistName)}&smart=0";
        var uri = BuildPlaylistUri(machineIdentifier, firstRequest);
        createUrl += $"&uri={Uri.EscapeDataString(uri)}";
        var response = await _httpClient.PostAsync(createUrl, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to create Plex playlist {PlaylistName}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistName), response.StatusCode);
            return PlexPlaylistUpsertResult.Failed();
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var doc = XDocument.Parse(content);
        var playlistId = doc.Descendants("Playlist").FirstOrDefault()?.Attribute(RatingKeyAttributeName)?.Value;
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return PlexPlaylistUpsertResult.Failed();
        }

        var complete = await ReconcilePlaylistItemsAsync(
            serverUrl,
            token,
            machineIdentifier,
            playlistId,
            ratingKeys,
            appendMissingOnly: false,
            cancellationToken);
        return new PlexPlaylistUpsertResult(playlistId, complete);
    }

    public async Task UpdatePlaylistMetadataAsync(
        string serverUrl,
        string token,
        string playlistId,
        string? title,
        string? summary,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return;
        }

        var url = $"{serverUrl.TrimEnd('/')}/playlists/{playlistId}?X-Plex-Token={token}";
        if (!string.IsNullOrWhiteSpace(title))
        {
            url += $"&title={Uri.EscapeDataString(title)}";
        }
        if (!string.IsNullOrWhiteSpace(summary))
        {
            url += $"&summary={Uri.EscapeDataString(summary)}";
        }

        var response = await _httpClient.PutAsync(url, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to update Plex playlist metadata for {PlaylistId}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId), response.StatusCode);
        }
    }

    public async Task<bool> UpdatePlaylistPosterAsync(
        string serverUrl,
        string token,
        string playlistId,
        string posterUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId) || string.IsNullOrWhiteSpace(posterUrl))
        {
            return false;
        }

        return await SendPlexRequestAsync(
            HttpMethod.Post,
            $"{serverUrl.TrimEnd('/')}/library/metadata/{playlistId}/posters?X-Plex-Token={token}&url={Uri.EscapeDataString(posterUrl)}",
            "update playlist poster",
            playlistId,
            cancellationToken);
    }

    public async Task<bool> UpdatePlaylistPosterFromUrlAsync(
        string serverUrl,
        string token,
        string playlistId,
        string posterUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(playlistId)
            || string.IsNullOrWhiteSpace(posterUrl))
        {
            return false;
        }

        try
        {
            var response = await _httpClient.GetAsync(posterUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to download playlist poster for {PlaylistId}: {StatusCode}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId), response.StatusCode);
                return false;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0)
            {
                return false;
            }

            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = response.Content.Headers.ContentType
                ?? new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");

            var uploaded = await SendPlexRequestAsync(
                HttpMethod.Post,
                $"{serverUrl.TrimEnd('/')}/library/metadata/{playlistId}/posters?X-Plex-Token={token}",
                "upload playlist poster",
                playlistId,
                cancellationToken,
                content);
            if (!uploaded)
            {
                return false;
            }

            return await VerifyPlaylistPosterAsync(
                serverUrl,
                token,
                playlistId,
                bytes,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to refresh Plex playlist poster for {PlaylistId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId));
            return false;
        }
    }

    public async Task<bool> UpdatePlaylistPosterFromFileAsync(
        string serverUrl,
        string token,
        string playlistId,
        string posterPath,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(playlistId)
            || string.IsNullOrWhiteSpace(posterPath)
            || !File.Exists(posterPath))
        {
            return false;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(posterPath, cancellationToken);
            if (bytes.Length == 0)
            {
                return false;
            }

            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType);

            var uploaded = await SendPlexRequestAsync(
                HttpMethod.Post,
                $"{serverUrl.TrimEnd('/')}/library/metadata/{playlistId}/posters?X-Plex-Token={token}",
                "upload playlist poster",
                playlistId,
                cancellationToken,
                content);
            return uploaded
                && await VerifyPlaylistPosterAsync(
                    serverUrl,
                    token,
                    playlistId,
                    bytes,
                    cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to refresh Plex playlist poster for {PlaylistId} from local file {PosterPath}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId), DeezSpoTag.Core.Security.LogSanitizer.OneLine(posterPath));
            return false;
        }
    }

    public async Task<bool> VerifyPlaylistPosterFromFileAsync(
        string serverUrl,
        string token,
        string playlistId,
        string posterPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(posterPath) || !File.Exists(posterPath))
        {
            return false;
        }

        var expectedBytes = await File.ReadAllBytesAsync(posterPath, cancellationToken);
        return expectedBytes.Length > 0
            && await VerifyPlaylistPosterAsync(serverUrl, token, playlistId, expectedBytes, cancellationToken);
    }

    private async Task<bool> VerifyPlaylistPosterAsync(
        string serverUrl,
        string token,
        string playlistId,
        byte[] expectedBytes,
        CancellationToken cancellationToken)
    {
        var playlist = await GetPlaylistAsync(serverUrl, token, playlistId, cancellationToken);
        if (string.IsNullOrWhiteSpace(playlist?.CoverUrl))
        {
            return false;
        }

        var separator = playlist.CoverUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        using var verifyResponse = await _httpClient.GetAsync(
            $"{playlist.CoverUrl}{separator}v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            cancellationToken);
        if (!verifyResponse.IsSuccessStatusCode)
        {
            return false;
        }

        var storedBytes = await verifyResponse.Content.ReadAsByteArrayAsync(cancellationToken);
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(expectedBytes),
            SHA256.HashData(storedBytes));
    }

    private async Task<bool> AddPlaylistItemsAsync(
        string serverUrl,
        string token,
        string machineIdentifier,
        string playlistId,
        IReadOnlyList<string> ratingKeys,
        CancellationToken cancellationToken)
    {
        var uri = BuildPlaylistUri(machineIdentifier, ratingKeys);
        return await SendPlexRequestAsync(
            HttpMethod.Put,
            $"{serverUrl.TrimEnd('/')}/playlists/{playlistId}/items?X-Plex-Token={token}&uri={Uri.EscapeDataString(uri)}",
            "add playlist items",
            playlistId,
            cancellationToken);
    }

    private async Task<bool> AddPlaylistItemsInRequestsAsync(
        string serverUrl,
        string token,
        string machineIdentifier,
        string playlistId,
        IReadOnlyList<string> ratingKeys,
        CancellationToken cancellationToken)
    {
        foreach (var requestKeys in BuildPlaylistItemRequests(machineIdentifier, ratingKeys))
        {
            if (!await AddPlaylistItemsAsync(serverUrl, token, machineIdentifier, playlistId, requestKeys, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private static List<List<string>> BuildPlaylistItemRequests(
        string machineIdentifier,
        IReadOnlyList<string> ratingKeys)
    {
        var requests = new List<List<string>>();
        var current = new List<string>();
        foreach (var ratingKey in ratingKeys)
        {
            current.Add(ratingKey);
            if (Uri.EscapeDataString(BuildPlaylistUri(machineIdentifier, current)).Length <= MaximumPlaylistUriLength)
            {
                continue;
            }

            current.RemoveAt(current.Count - 1);
            if (current.Count > 0)
            {
                requests.Add(current);
            }
            current = [ratingKey];
        }

        if (current.Count > 0)
        {
            requests.Add(current);
        }
        return requests;
    }

    private async Task<bool> RemovePlaylistItemAsync(
        string serverUrl,
        string token,
        string playlistId,
        string playlistItemId,
        CancellationToken cancellationToken)
        => await SendPlexRequestAsync(
            HttpMethod.Delete,
            $"{serverUrl.TrimEnd('/')}/playlists/{Uri.EscapeDataString(playlistId)}/items/{Uri.EscapeDataString(playlistItemId)}?X-Plex-Token={token}",
            "remove playlist item",
            playlistId,
            cancellationToken);

    private async Task<bool> ReorderPlaylistItemsAsync(
        string serverUrl,
        string token,
        string playlistId,
        IReadOnlyList<string> expectedRatingKeys,
        CancellationToken cancellationToken)
    {
        var itemsResult = await GetPlaylistItemsDetailedAsync(serverUrl, token, playlistId, cancellationToken);
        if (!itemsResult.Success)
        {
            return false;
        }
        var items = itemsResult.Tracks;
        if (items.Select(static item => item.Id).SequenceEqual(expectedRatingKeys, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var byRatingKey = items
            .Where(static item => !string.IsNullOrWhiteSpace(item.PlaylistItemId))
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        string? previousPlaylistItemId = null;
        foreach (var ratingKey in expectedRatingKeys)
        {
            if (!byRatingKey.TryGetValue(ratingKey, out var item))
            {
                return false;
            }

            var after = previousPlaylistItemId ?? "0";
            if (!await SendPlexRequestAsync(
                    HttpMethod.Put,
                    $"{serverUrl.TrimEnd('/')}/playlists/{Uri.EscapeDataString(playlistId)}/items/{Uri.EscapeDataString(item.PlaylistItemId)}/move?X-Plex-Token={token}&after={Uri.EscapeDataString(after)}",
                    "move playlist item",
                    playlistId,
                    cancellationToken))
            {
                return false;
            }
            previousPlaylistItemId = item.PlaylistItemId;
        }

        return await VerifyPlaylistItemsAsync(
            serverUrl,
            token,
            playlistId,
            expectedRatingKeys,
            requireExactOrder: true,
            cancellationToken);
    }

    private async Task<bool> VerifyPlaylistItemsAsync(
        string serverUrl,
        string token,
        string playlistId,
        IReadOnlyList<string> expectedRatingKeys,
        bool requireExactOrder,
        CancellationToken cancellationToken)
    {
        var actualResult = await GetPlaylistItemsDetailedAsync(serverUrl, token, playlistId, cancellationToken);
        if (!actualResult.Success)
        {
            return false;
        }
        var actualRatingKeys = actualResult.Tracks
            .Select(static item => item.Id)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .ToList();
        if (requireExactOrder)
        {
            if (actualRatingKeys.SequenceEqual(expectedRatingKeys, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }

            _logger.LogWarning(
                "Plex playlist write verification failed for {PlaylistId}: expected ordered count {ExpectedCount}, actual count {ActualCount}.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId),
                expectedRatingKeys.Count,
                actualRatingKeys.Count);
            return false;
        }

        var actualSet = actualRatingKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingCount = expectedRatingKeys.Count(value => !actualSet.Contains(value));
        if (missingCount == 0)
        {
            return true;
        }

        _logger.LogWarning(
            "Plex playlist append verification failed for {PlaylistId}: missing {MissingCount}/{ExpectedCount} appended item(s).",
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistId),
            missingCount,
            expectedRatingKeys.Count);
        return false;
    }

    private async Task<bool> SendPlexRequestAsync(
        HttpMethod method,
        string url,
        string operation,
        string entityId,
        CancellationToken cancellationToken,
        HttpContent? content = null, bool requireSuccessfulResponse = false)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = content
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (requireSuccessfulResponse) response.EnsureSuccessStatusCode();
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        var normalizedFailure = response.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => "auth_denied",
            System.Net.HttpStatusCode.NotFound => "playlist_not_found",
            System.Net.HttpStatusCode.Conflict => "playlist_integrity_conflict",
            _ => "request_failed"
        };
        _logger.LogWarning(
            "Plex request failed for {Operation} {EntityId}: {StatusCode} ({FailureType})",
            operation,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(entityId),
            response.StatusCode,
            normalizedFailure);
        return false;
    }

    private static string BuildPlaylistUri(string machineIdentifier, IReadOnlyList<string> ratingKeys)
    {
        var items = string.Join(",", ratingKeys);
        return $"server://{machineIdentifier}/com.plexapp.plugins.library/library/metadata/{items}";
    }
    public Task<List<PlexHistoryItem>> GetHistoryAsync(
        string serverUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        return GetHistoryInternalAsync(
            serverUrl,
            token,
            viewedSinceUtc: null,
            maxItems: DefaultHistoryItemLimit,
            requestedSectionKeys: null,
            cancellationToken);
    }

    public Task<List<PlexHistoryItem>> GetHistoryAsync(
        string serverUrl,
        string token,
        DateTimeOffset? viewedSinceUtc,
        CancellationToken cancellationToken = default)
    {
        return GetHistoryInternalAsync(
            serverUrl,
            token,
            viewedSinceUtc,
            maxItems: null,
            requestedSectionKeys: null,
            cancellationToken);
    }

    public Task<List<PlexHistoryItem>> GetHistoryAsync(
        string serverUrl,
        string token,
        string librarySectionId,
        DateTimeOffset? viewedSinceUtc = null,
        CancellationToken cancellationToken = default)
    {
        return GetHistoryAsync(
            serverUrl,
            token,
            new[] { librarySectionId },
            viewedSinceUtc,
            cancellationToken);
    }

    public Task<List<PlexHistoryItem>> GetHistoryAsync(
        string serverUrl,
        string token,
        IReadOnlyCollection<string> librarySectionIds,
        DateTimeOffset? viewedSinceUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(librarySectionIds);
        return GetHistoryInternalAsync(
            serverUrl,
            token,
            viewedSinceUtc,
            maxItems: viewedSinceUtc.HasValue ? null : DefaultHistoryItemLimit,
            requestedSectionKeys: librarySectionIds,
            cancellationToken);
    }

    private async Task<List<PlexHistoryItem>> GetHistoryInternalAsync(
        string serverUrl,
        string token,
        DateTimeOffset? viewedSinceUtc,
        int? maxItems,
        IReadOnlyCollection<string>? requestedSectionKeys,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token))
            {
                return [];
            }

            var baseUrl = serverUrl.TrimEnd('/');
            List<string> musicSectionKeys;
            if (requestedSectionKeys is not null)
            {
                musicSectionKeys = requestedSectionKeys
                    .Where(static key => !string.IsNullOrWhiteSpace(key))
                    .Select(static key => key.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (musicSectionKeys.Count == 0)
                {
                    return [];
                }
            }
            else
            {
                var sections = await GetLibrarySectionsAsync(baseUrl, token, cancellationToken);
                musicSectionKeys = sections
                    .Where(static section =>
                        string.Equals(section.Type, ArtistType, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(section.Type, "music", StringComparison.OrdinalIgnoreCase))
                    .Select(static section => section.Key)
                    .Where(static key => !string.IsNullOrWhiteSpace(key))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            // The supported endpoint contains every media type. Restricting by each
            // music section prevents recent video plays from hiding audio history.
            var sectionFilters = musicSectionKeys.Count > 0
                ? musicSectionKeys.Cast<string?>().ToList()
                : [null];
            var primary = await LoadPagedHistoryAsync(
                baseUrl,
                token,
                "/status/sessions/history/all",
                sectionFilters,
                viewedSinceUtc,
                maxItems,
                cancellationToken);
            if (primary.EndpointAvailable)
            {
                return primary.Items;
            }

            // Older servers exposed the collection without the /all suffix.
            var legacy = await LoadPagedHistoryAsync(
                baseUrl,
                token,
                "/status/sessions/history",
                sectionFilters,
                viewedSinceUtc,
                maxItems,
                cancellationToken);
            if (legacy.EndpointAvailable)
            {
                return legacy.Items;
            }

            _logger.LogWarning("Plex playback-history endpoints are not available on the configured server.");
            return [];
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Plex history request timed out.");
            return new List<PlexHistoryItem>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrieving Plex history");
            return new List<PlexHistoryItem>();
        }
    }

    private async Task<PlexHistoryLoadResult> LoadPagedHistoryAsync(
        string baseUrl,
        string token,
        string endpoint,
        IReadOnlyList<string?> sectionFilters,
        DateTimeOffset? viewedSinceUtc,
        int? maxItems,
        CancellationToken cancellationToken)
    {
        var items = new List<PlexHistoryItem>();
        foreach (var sectionKey in sectionFilters)
        {
            var offset = 0;
            while (!maxItems.HasValue || items.Count < maxItems.Value)
            {
                var requestedSize = GetHistoryPageSize(maxItems, items.Count);
                var url = BuildHistoryUrl(baseUrl, endpoint, sectionKey, viewedSinceUtc);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
                request.Headers.TryAddWithoutValidation("X-Plex-Container-Start", offset.ToString(CultureInfo.InvariantCulture));
                request.Headers.TryAddWithoutValidation("X-Plex-Container-Size", requestedSize.ToString(CultureInfo.InvariantCulture));
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new PlexHistoryLoadResult(false, []);
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Failed to load Plex history from {Endpoint}: {StatusCode}",
                        endpoint,
                        response.StatusCode);
                    return new PlexHistoryLoadResult(true, items);
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var doc = XDocument.Parse(content);
                var root = doc.Root;
                var pageElements = root?.Elements().ToList() ?? [];
                AddHistoryPageItems(pageElements, sectionKey, maxItems, items);

                var totalSize = ParseInt(root?.Attribute("totalSize")?.Value);
                offset += requestedSize;
                if (IsHistoryPageComplete(pageElements.Count, totalSize, offset, requestedSize))
                {
                    break;
                }
            }
        }

        return new PlexHistoryLoadResult(true, items);
    }

    private static int GetHistoryPageSize(int? maxItems, int count)
        => maxItems.HasValue ? Math.Min(HistoryPageSize, maxItems.Value - count) : HistoryPageSize;

    private static bool IsHistoryPageComplete(int count, int totalSize, int offset, int requestedSize)
        => count == 0 || (totalSize > 0 && offset >= totalSize)
            || (totalSize == 0 && count < requestedSize);

    private static void AddHistoryPageItems(
        IReadOnlyList<XElement> pageElements, string? sectionKey, int? maxItems, List<PlexHistoryItem> items)
    {
        foreach (var track in pageElements.Where(static element => element.Name.LocalName == TrackElementName))
        {
            var part = track.Descendants("Part").FirstOrDefault();
            items.Add(new PlexHistoryItem
            {
                RatingKey = track.Attribute(RatingKeyAttributeName)?.Value ?? string.Empty,
                Title = track.Attribute(TitleAttributeName)?.Value ?? string.Empty,
                Artist = track.Attribute("grandparentTitle")?.Value ?? string.Empty,
                Album = track.Attribute("parentTitle")?.Value ?? string.Empty,
                ViewedAtUtc = ParseUnixTime(track.Attribute("viewedAt")?.Value),
                DurationMs = ParseLong(track.Attribute(DurationAttributeName)?.Value),
                FilePath = part?.Attribute("file")?.Value,
                LibrarySectionId = track.Attribute("librarySectionID")?.Value ?? sectionKey
            });
            if (maxItems.HasValue && items.Count >= maxItems.Value)
            {
                break;
            }
        }

    }

    private static string BuildHistoryUrl(
        string baseUrl,
        string endpoint,
        string? sectionKey,
        DateTimeOffset? viewedSinceUtc)
    {
        var query = new List<string> { "sort=viewedAt%3Adesc" };
        if (!string.IsNullOrWhiteSpace(sectionKey))
        {
            query.Add($"librarySectionID={Uri.EscapeDataString(sectionKey)}");
        }
        if (viewedSinceUtc.HasValue)
        {
            query.Add($"viewedAt%3E={viewedSinceUtc.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}");
        }

        return $"{baseUrl}{endpoint}?{string.Join('&', query)}";
    }

    private sealed record PlexHistoryLoadResult(bool EndpointAvailable, List<PlexHistoryItem> Items);
    private static PlexPlaylist ParsePlaylist(XElement element, string serverUrl, string token)
    {
        return new PlexPlaylist
        {
            Id = element.Attribute(RatingKeyAttributeName)?.Value
                     ?? element.Attribute("key")?.Value
                     ?? string.Empty,
            Key = element.Attribute("key")?.Value ?? string.Empty,
            Content = element.Attribute("content")?.Value ?? string.Empty,
            Title = element.Attribute(TitleAttributeName)?.Value ?? string.Empty,
            Summary = element.Attribute("summary")?.Value ?? string.Empty,
            TrackCount = ParseInt(element.Attribute("leafCount")?.Value),
            DurationMs = ParseLong(element.Attribute(DurationAttributeName)?.Value),
            UpdatedAt = ParseUnixTime(element.Attribute("updatedAt")?.Value),
            PlaylistType = element.Attribute("playlistType")?.Value
                           ?? element.Attribute("type")?.Value
                           ?? string.Empty,
            Smart = ParseBoolean(element.Attribute("smart")?.Value),
            LibrarySectionId = element.Attribute("librarySectionID")?.Value
                               ?? element.Attribute("librarySectionId")?.Value
                               ?? string.Empty,
            CoverUrl = ToAbsoluteUrl(serverUrl, token,
                element.Attribute(ThumbAttributeName)?.Value ??
                element.Attribute("composite")?.Value)
        };
    }

    private static int ParseInt(string? value)
    {
        return int.TryParse(value, out var parsed) ? parsed : 0;
    }

    private static bool ParseBoolean(string? value)
        => string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static int? ParseNullableInt(string? value)
    {
        return int.TryParse(value, out var parsed) ? parsed : null;
    }

    private static long ParseLong(string? value)
    {
        return long.TryParse(value, out var parsed) ? parsed : 0;
    }

    private static DateTimeOffset? ParseUnixTime(string? value)
    {
        if (!long.TryParse(value, out var parsed) || parsed <= 0)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(parsed);
    }

    private static string NormalizeTrackFilePath(string? value)
    {
        var path = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(path, UriKind.Absolute, out var fileUri)
            && fileUri.IsFile)
        {
            return fileUri.LocalPath;
        }

        return path;
    }

    private static string? ToAbsoluteUrl(string serverUrl, string token, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            value = value["file://".Length..];
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute))
        {
            if (string.Equals(absolute.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            {
                return BuildPlexUrl(serverUrl, token, absolute.AbsolutePath);
            }

            return AppendToken(absolute.ToString(), token);
        }

        var normalized = value.StartsWith('/') ? value : "/" + value;
        return BuildPlexUrl(serverUrl, token, normalized);
    }

    private static string BuildPlexUrl(string serverUrl, string token, string path)
    {
        var baseUrl = serverUrl.TrimEnd('/');
        var normalized = path.StartsWith('/') ? path : "/" + path;
        return AppendToken(baseUrl + normalized, token);
    }

    private static string AppendToken(string url, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return url;
        }

        var separator = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{url}{separator}X-Plex-Token={Uri.EscapeDataString(token)}";
    }
}

public sealed record PlexArtistLocation(string SectionKey, string RatingKey);
public sealed record PlexArtistMetadata(string RatingKey, string? Title, string? Thumb, string? Art, string? Summary);

/// <summary>
/// Plex server information
/// </summary>
public class PlexServerInfo
{
    public string FriendlyName { get; set; } = "";
    public string Version { get; set; } = "";
    public string MachineIdentifier { get; set; } = "";
}

public class PlexIdentity
{
    public string FriendlyName { get; set; } = "";
    public string Version { get; set; } = "";
    public string MachineIdentifier { get; set; } = "";
}

public class PlexUserInfo
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string Thumb { get; set; } = "";
}

/// <summary>
/// Plex library section
/// </summary>
public class PlexLibrary
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
}

/// <summary>
/// Plex track information
/// </summary>
public class PlexTrack
{
    public string RatingKey { get; set; } = "";
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }
    public string FilePath { get; set; } = "";
    public long? SizeBytes { get; set; }
}

public class PlexPlaylist
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string Content { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public int TrackCount { get; set; }
    public long DurationMs { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string PlaylistType { get; set; } = "";
    public bool Smart { get; set; }
    public string LibrarySectionId { get; set; } = "";
    public string? CoverUrl { get; set; }
}

public sealed record PlexPlaylistItemsResult(
    bool Success,
    List<PlexPlaylistTrack> Tracks,
    int? StatusCode,
    string? Endpoint,
    string? Error)
{
    public static PlexPlaylistItemsResult Ok(List<PlexPlaylistTrack> tracks, string? endpoint)
        => new(true, tracks, null, endpoint, null);

    public static PlexPlaylistItemsResult Failed(
        List<PlexPlaylistTrack> tracks,
        int? statusCode,
        string? endpoint,
        string error)
        => new(false, tracks, statusCode, endpoint, error);
}

public class PlexLibrarySection
{
    public IReadOnlyList<string> Locations { get; set; } = Array.Empty<string>();
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Refreshing { get; set; }
}

public sealed record PlexMetadataParentKeys(string? AlbumRatingKey, string? ArtistRatingKey)
{
    public static PlexMetadataParentKeys Empty { get; } = new(null, null);
}

public class PlexHistoryItem
{
    public string RatingKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public DateTimeOffset? ViewedAtUtc { get; set; }
    public long DurationMs { get; set; }
    public string? FilePath { get; set; }
    public string? LibrarySectionId { get; set; }
}

public class PlexPlaylistTrack
{
    public string Id { get; set; } = "";
    public string PlaylistItemId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }
    public string? CoverUrl { get; set; }
    public string? StreamUrl { get; set; }
    public string? FilePath { get; set; }
}

public sealed record PlexPlaylistUpsertResult(string? PlaylistId, bool Complete)
{
    public static PlexPlaylistUpsertResult Failed() => new(null, false);
}

public enum PlexItemAvailability
{
    Unknown,
    Present,
    Missing
}

public sealed class PlexMediaItem
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? ImageUrl { get; set; }
}

public sealed class PlexSeasonItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public int? SeasonNumber { get; set; }
    public string? ImageUrl { get; set; }
}

public sealed class PlexEpisodeItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? Year { get; set; }
    public string? ImageUrl { get; set; }
}

public sealed class PlexTrackMetadata
{
    public string RatingKey { get; set; } = "";
    public int? UserRating { get; set; }
    public int? AlbumUserRating { get; set; }
    public int? ArtistUserRating { get; set; }
    public DateTimeOffset? LastViewedAtUtc { get; set; }
    public List<string> Genres { get; set; } = new();
    public List<string> Moods { get; set; } = new();
}
