using DeezSpoTag.Integrations;
using DeezSpoTag.Core.Security;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeezSpoTag.Integrations.Navidrome;

public sealed class NavidromeApiClient
{
    private const int PlaylistWriteBatchSize = 100;
    private const string UpdatePlaylistMethod = "updatePlaylist";
    private const string ClientName = "DeezSpoTag";
    private const string ApiVersion = "1.16.1";
    private const string NativeAuthorizationHeader = "X-ND-Authorization";
    private const int DefaultHistoryPageSize = 500;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _jwtGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private JwtSession? _jwtSession;
    private readonly ILogger<NavidromeApiClient> _logger;

    public NavidromeApiClient(HttpClient httpClient, ILogger<NavidromeApiClient>? logger = null, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<NavidromeApiClient>.Instance;
    }

    public async Task<NavidromeSystemInfo?> PingAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<NavidromePingResponse>(
            serverUrl,
            username,
            password,
            "ping",
            Array.Empty<KeyValuePair<string, string?>>(),
            cancellationToken);
        return response?.SubsonicResponse?.Status is "ok"
            ? new NavidromeSystemInfo(
                response.SubsonicResponse.ServerVersion,
                response.SubsonicResponse.Type ?? "Navidrome")
            : null;
    }

    public async Task<List<NavidromeLibrary>> GetLibrariesAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<NavidromeMusicFoldersResponse>(
            serverUrl,
            username,
            password,
            "getMusicFolders",
            Array.Empty<KeyValuePair<string, string?>>(),
            cancellationToken);
        return response?.SubsonicResponse?.MusicFolders?.Folders?
            .Where(static folder => folder.Id.HasValue)
            .Select(static folder => new NavidromeLibrary(
                folder.Id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(folder.Name)
                    ? folder.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : folder.Name))
            .ToList() ?? new List<NavidromeLibrary>();
    }

    public async Task<List<NavidromeAudioTrack>> SearchTracksAsync(
        string serverUrl,
        string username,
        string password,
        string searchTerm,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return new List<NavidromeAudioTrack>();
        }

        var response = await SendAsync<NavidromeSearchResponse>(
            serverUrl,
            username,
            password,
            "search3",
            new[]
            {
                new KeyValuePair<string, string?>("query", searchTerm),
                new KeyValuePair<string, string?>("songCount", "25"),
                new KeyValuePair<string, string?>("albumCount", "0"),
                new KeyValuePair<string, string?>("artistCount", "0")
            },
            cancellationToken);
        return response?.SubsonicResponse?.SearchResult?.Songs?
            .Where(static song => !string.IsNullOrWhiteSpace(song.Id))
            .Select(static song => new NavidromeAudioTrack(
                song.Id!,
                song.Title ?? string.Empty,
                song.Artist ?? string.Empty,
                song.Duration.HasValue ? song.Duration.Value * 1000 : null,
                song.Path,
                song.MusicFolderId?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList() ?? new List<NavidromeAudioTrack>();
    }

    public async Task<List<NavidromeAudioTrack>> GetLibraryTracksAsync(
        string serverUrl,
        string username,
        string password,
        int offset,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || offset < 0
            || pageSize <= 0)
        {
            return [];
        }

        var token = await LoginNativeApiAsync(serverUrl, username, password, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            return [];
        }

        var page = await GetNativeSongsPageAsync(
            serverUrl,
            token,
            (offset, Math.Clamp(pageSize, 1, 500), "id", "ASC"),
            libraryId: null,
            cancellationToken,
            throwOnFailure: true);
        return MapNativeSongsToAudioTracks(page);
    }

    public async Task<List<NavidromeAudioTrack>> GetLibraryTracksAsync(
        string serverUrl,
        string nativeApiToken,
        int offset,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(nativeApiToken)
            || offset < 0
            || pageSize <= 0)
        {
            return [];
        }

        var page = await GetNativeSongsPageAsync(
            serverUrl,
            nativeApiToken,
            (offset, Math.Clamp(pageSize, 1, 500), "id", "ASC"),
            libraryId: null,
            cancellationToken,
            throwOnFailure: true);
        return MapNativeSongsToAudioTracks(page);
    }

    private static List<NavidromeAudioTrack> MapNativeSongsToAudioTracks(IEnumerable<NavidromeNativeSong> page)
        => page
            .Where(static song => !string.IsNullOrWhiteSpace(song.Id))
            .Select(song => new NavidromeAudioTrack(
                song.Id!,
                song.Title ?? string.Empty,
                song.Artist ?? string.Empty,
                song.Duration.HasValue ? (int)Math.Round(song.Duration.Value * 1000d) : null,
                ResolveNativeSongPath(song.LibraryPath, song.Path),
                song.LibraryId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                song.Size))
            .ToList();

    public Task<List<NavidromeHistoryItem>> GetPlayHistoryAsync(
        string serverUrl,
        string username,
        string password,
        DateTimeOffset? playedSinceUtc = null,
        int pageSize = DefaultHistoryPageSize,
        CancellationToken cancellationToken = default)
        => GetPlayHistoryInternalAsync(
            serverUrl,
            username,
            password,
            libraryId: null,
            playedSinceUtc,
            pageSize,
            cancellationToken);

    public Task<List<NavidromeHistoryItem>> GetPlayHistoryAsync(
        string serverUrl,
        string username,
        string password,
        string libraryId,
        DateTimeOffset? playedSinceUtc = null,
        int pageSize = DefaultHistoryPageSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(libraryId))
        {
            return Task.FromResult(new List<NavidromeHistoryItem>());
        }

        return GetPlayHistoryInternalAsync(
            serverUrl,
            username,
            password,
            libraryId.Trim(),
            playedSinceUtc,
            pageSize,
            cancellationToken);
    }

    private async Task<List<NavidromeHistoryItem>> GetPlayHistoryInternalAsync(
        string serverUrl,
        string username,
        string password,
        string? libraryId,
        DateTimeOffset? playedSinceUtc,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password))
        {
            return new List<NavidromeHistoryItem>();
        }

        var token = await LoginNativeApiAsync(serverUrl, username, password, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new List<NavidromeHistoryItem>();
        }

        var normalizedPageSize = Math.Clamp(pageSize, 1, 5000);
        var normalizedSinceUtc = playedSinceUtc?.ToUniversalTime();
        var history = new List<NavidromeHistoryItem>();
        var offset = 0;
        while (true)
        {
            var page = await GetNativeSongHistoryPageAsync(
                serverUrl,
                token,
                offset,
                normalizedPageSize,
                libraryId,
                cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            var reachedImportBoundary = AddHistoryPage(page, normalizedSinceUtc, libraryId, history);

            offset += normalizedPageSize;
            if (reachedImportBoundary || page.Count < normalizedPageSize)
            {
                break;
            }
        }

        return history;
    }

    private static bool AddHistoryPage(
        IReadOnlyList<NavidromeNativeSong> page,
        DateTimeOffset? normalizedSinceUtc,
        string? libraryId,
        List<NavidromeHistoryItem> history)
    {
        var reachedImportBoundary = false;
        foreach (var song in page)
        {
            if (!song.PlayDate.HasValue)
            {
                reachedImportBoundary = true;
                continue;
            }

            var playedAtUtc = song.PlayDate.Value.ToUniversalTime();
            if (normalizedSinceUtc.HasValue && playedAtUtc < normalizedSinceUtc.Value)
            {
                reachedImportBoundary = true;
                continue;
            }

            if (string.IsNullOrWhiteSpace(song.Id))
            {
                continue;
            }

            history.Add(new NavidromeHistoryItem(
                song.Id,
                song.Title ?? string.Empty,
                song.Artist ?? string.Empty,
                song.Duration.HasValue ? (int?)Math.Round(song.Duration.Value * 1000d) : null,
                ResolveNativeSongPath(song.LibraryPath, song.Path),
                playedAtUtc,
                song.PlayCount,
                song.LibraryId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? libraryId));
        }

        return reachedImportBoundary;
    }

    public async Task<List<NavidromeArtistSummary>> SearchArtistsAsync(
        string serverUrl,
        string username,
        string password,
        string searchTerm,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return new List<NavidromeArtistSummary>();
        }

        var response = await SendAsync<NavidromeSearchResponse>(
            serverUrl,
            username,
            password,
            "search3",
            new[]
            {
                new KeyValuePair<string, string?>("query", searchTerm),
                new KeyValuePair<string, string?>("songCount", "0"),
                new KeyValuePair<string, string?>("albumCount", "0"),
                new KeyValuePair<string, string?>("artistCount", "25")
            },
            cancellationToken,
            requireSuccessfulResponse);
        return response?.SubsonicResponse?.SearchResult?.Artists?
            .Where(static artist => !string.IsNullOrWhiteSpace(artist.Id))
            .Select(static artist => new NavidromeArtistSummary(
                artist.Id!,
                artist.Name ?? artist.Id!,
                artist.CoverArt))
            .ToList() ?? new List<NavidromeArtistSummary>();
    }

    public async Task<IReadOnlyList<string>> FindArtistIdsAsync(
        string serverUrl,
        string username,
        string password,
        string artistName,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        var normalizedArtistName = artistName?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedArtistName))
        {
            return Array.Empty<string>();
        }

        var artists = await SearchArtistsAsync(serverUrl, username, password, normalizedArtistName, cancellationToken, requireSuccessfulResponse);
        var exactMatches = artists
            .Where(artist => string.Equals(artist.Name.Trim(), normalizedArtistName, StringComparison.OrdinalIgnoreCase))
            .Select(artist => artist.Id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (exactMatches.Count > 0)
        {
            return exactMatches;
        }

        return artists
            .Select(artist => artist.Id.Trim())
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Album titles of a Navidrome artist (Subsonic getArtist) — used to verify that a
    /// name-searched server artist is really the library artist before pushing.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetArtistAlbumTitlesAsync(
        string serverUrl,
        string username,
        string password,
        string artistId,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(artistId))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var response = await SendSubsonicRequestAsync(
                new NavidromeTargetConnection(serverUrl, username, password), "getArtist",
                new[] { new KeyValuePair<string, string?>("id", artistId.Trim()) }, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (!requireSuccessfulResponse)
                {
                    return Array.Empty<string>();
                }

                throw new TargetLookupException(
                    $"Navidrome artist read failed with HTTP {(int)response.StatusCode} {response.StatusCode}.");
            }

            using var document = await System.Text.Json.JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return ReadArtistAlbumTitles(document.RootElement, requireSuccessfulResponse);
        }
        catch (TargetLookupException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!requireSuccessfulResponse)
            {
                return Array.Empty<string>();
            }

            throw new TargetLookupException("Navidrome artist read did not produce a usable response.", ex);
        }
    }

    private static IReadOnlyList<string> ReadArtistAlbumTitles(JsonElement root, bool requireSuccessfulResponse)
    {
        var albumContainer = root;
        if (albumContainer.TryGetProperty("subsonic-response", out var subsonic))
        {
            albumContainer = subsonic;
        }

        if (albumContainer.TryGetProperty("status", out var statusElement)
            && string.Equals(statusElement.GetString(), "failed", StringComparison.OrdinalIgnoreCase))
        {
            if (!requireSuccessfulResponse)
            {
                return Array.Empty<string>();
            }

            var errorText = albumContainer.TryGetProperty("error", out var errorElement)
                && errorElement.TryGetProperty("message", out var messageElement)
                ? messageElement.GetString()
                : null;
            throw new TargetLookupException(
                $"Navidrome reported an application error for getArtist: {(string.IsNullOrWhiteSpace(errorText) ? "the server did not describe the error." : errorText)}");
        }

        if (!albumContainer.TryGetProperty("artist", out var artist)
            || !artist.TryGetProperty("album", out var albums)
            || albums.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            if (!requireSuccessfulResponse)
            {
                return Array.Empty<string>();
            }

            throw new TargetLookupException("Navidrome artist listing did not contain an artist album list.");
        }

        return ReadAlbumTitles(albums);
    }

    private static IReadOnlyList<string> ReadAlbumTitles(JsonElement albums)
    {
        var titles = new List<string>();
        foreach (var album in albums.EnumerateArray())
        {
            var title = album.TryGetProperty("name", out var nameElement) ? nameElement.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(title) && album.TryGetProperty("title", out var titleElement))
            {
                title = titleElement.GetString()?.Trim();
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                titles.Add(title);
            }
        }

        return titles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<NavidromeArtistInfo?> GetArtistInfoAsync(
        string serverUrl,
        string username,
        string password,
        string artistId,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(artistId))
        {
            return null;
        }

        var response = await SendAsync<NavidromeArtistInfoResponse>(
            serverUrl,
            username,
            password,
            "getArtistInfo2",
            new[]
            {
                new KeyValuePair<string, string?>("id", artistId),
                new KeyValuePair<string, string?>("count", "0"),
                new KeyValuePair<string, string?>("includeNotPresent", "false")
            },
            cancellationToken,
            requireSuccessfulResponse);
        var info = response?.SubsonicResponse?.ArtistInfo;
        return info is null
            ? null
            : new NavidromeArtistInfo(
                info.Biography,
                info.SmallImageUrl,
                info.MediumImageUrl,
                info.LargeImageUrl,
                info.LastFmUrl,
                info.MusicBrainzId);
    }

    public async Task<List<NavidromePlaylistSummary>> GetPlaylistsAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistsResult(serverUrl, username, password, cancellationToken);
        return lookup.Status == TargetLookupStatus.Success
            ? lookup.Value!.ToList()
            : new List<NavidromePlaylistSummary>();
    }

    public async Task<TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>> GetPlaylistsResult(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password))
        {
            return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Missing();
        }

        try
        {
            using var response = await SendSubsonicRequestAsync(
                new NavidromeTargetConnection(serverUrl, username, password), "getPlaylists",
                Array.Empty<KeyValuePair<string, string?>>(), cancellationToken);
            var statusCode = (int)response.StatusCode;
            var classified = TargetLookupClassifier.FromHttpStatus(response.StatusCode);
            if (classified != TargetLookupStatus.Success)
            {
                return new TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>(classified, null, statusCode);
            }

            NavidromePlaylistsResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<NavidromePlaylistsResponse>(cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Unavailable(statusCode);
            }

            var subsonic = payload?.SubsonicResponse;
            if (subsonic is null)
            {
                return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Missing(statusCode);
            }

            if (!string.Equals(subsonic.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Unavailable(statusCode);
            }

            var playlists = subsonic.Playlists?.Playlists?
                .Where(static playlist => !string.IsNullOrWhiteSpace(playlist.Id))
                .Select(static playlist => new NavidromePlaylistSummary(
                    playlist.Id ?? throw new JsonException("Navidrome playlist is missing an ID."),
                    playlist.Name ?? playlist.Id ?? string.Empty,
                    playlist.SongCount,
                    playlist.Comment,
                    playlist.CoverArt))
                .ToList() ?? new List<NavidromePlaylistSummary>();
            return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Found(playlists, statusCode);
        }
        catch (Exception ex) when (TargetLookupClassifier.IsTransientTransport(ex, cancellationToken))
        {
            return TargetPlaylistLookup<IReadOnlyList<NavidromePlaylistSummary>>.Unavailable();
        }
    }

    public async Task<bool> StartScanAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<NavidromePingResponse>(
            serverUrl,
            username,
            password,
            "startScan",
            Array.Empty<KeyValuePair<string, string?>>(),
            cancellationToken);
        if (response?.SubsonicResponse?.Status is "ok")
        {
            return true;
        }

        var status = await SendAsync<NavidromeScanStatusResponse>(
            serverUrl,
            username,
            password,
            "getScanStatus",
            Array.Empty<KeyValuePair<string, string?>>(),
            cancellationToken);
        if (status?.SubsonicResponse?.ScanStatus?.Scanning == true)
        {
            return true;
        }

        var error = response?.SubsonicResponse?.Error?.Message
                    ?? status?.SubsonicResponse?.Error?.Message;
        if (!string.IsNullOrWhiteSpace(error))
        {
            _logger.LogWarning("Navidrome startScan failed: {Error}", error);
        }

        return false;
    }

    public async Task<bool?> IsScanRunningAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var status = await SendAsync<NavidromeScanStatusResponse>(
            serverUrl,
            username,
            password,
            "getScanStatus",
            Array.Empty<KeyValuePair<string, string?>>(),
            cancellationToken);
        if (status?.SubsonicResponse is null)
        {
            return null;
        }

        return status.SubsonicResponse.ScanStatus?.Scanning == true;
    }

    public async Task<string?> FindPlaylistIdByNameAsync(
        string serverUrl,
        string username,
        string password,
        string playlistName,
        CancellationToken cancellationToken = default)
    {
        var lookup = await FindPlaylistIdByNameResult(serverUrl, username, password, playlistName, cancellationToken);
        return lookup.Status == TargetLookupStatus.Success ? lookup.Value : null;
    }

    public async Task<TargetPlaylistLookup<string>> FindPlaylistIdByNameResult(
        string serverUrl,
        string username,
        string password,
        string playlistName,
        CancellationToken cancellationToken = default)
    {
        var playlists = await GetPlaylistsResult(serverUrl, username, password, cancellationToken);
        if (playlists.Status != TargetLookupStatus.Success)
        {
            return new TargetPlaylistLookup<string>(playlists.Status, null, playlists.HttpStatusCode);
        }

        var matches = (playlists.Value ?? Array.Empty<NavidromePlaylistSummary>())
            .Where(playlist => string.Equals(playlist.Name, playlistName, StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(playlist.Id))
            .ToList();
        if (matches.Count > 1)
        {
            _logger.LogWarning(
                "Navidrome playlist name {PlaylistName} is ambiguous; refusing to bind an arbitrary playlist.",
                LogSanitizer.OneLine(playlistName));
            return TargetPlaylistLookup<string>.Unavailable(playlists.HttpStatusCode);
        }

        return matches.Count == 0
            ? TargetPlaylistLookup<string>.Missing(playlists.HttpStatusCode)
            : TargetPlaylistLookup<string>.Found(matches[0].Id, playlists.HttpStatusCode);
    }

    public async Task<string?> CreateOrUpdatePlaylistAsync(
        NavidromeTargetConnection connection,
        string playlistName,
        IReadOnlyCollection<string> songIds,
        string? existingPlaylistId,
        bool appendMissingOnly,
        CancellationToken cancellationToken = default,
        string? playlistComment = null)
    {
        var (serverUrl, username, password) = connection;
        var targetIds = songIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        string? playlistId = null;
        if (!string.IsNullOrWhiteSpace(existingPlaylistId))
        {
            var existingLookup = await GetPlaylistResult(
                serverUrl,
                username,
                password,
                existingPlaylistId.Trim(),
                cancellationToken);
            if (existingLookup.Status == TargetLookupStatus.Transient)
            {
                return null;
            }

            if (existingLookup.Status == TargetLookupStatus.Success)
            {
                playlistId = existingPlaylistId.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(playlistId))
        {
            var nameLookup = await FindPlaylistIdByNameResult(
                serverUrl,
                username,
                password,
                playlistName,
                cancellationToken);
            if (nameLookup.Status == TargetLookupStatus.Transient)
            {
                return null;
            }

            playlistId = nameLookup.Status == TargetLookupStatus.Success ? nameLookup.Value : null;
        }

        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return await CreatePlaylistAsync(connection, playlistName, targetIds, playlistComment, cancellationToken);
        }

        var entriesLookup = await GetPlaylistEntriesResultAsync(serverUrl, username, password, playlistId, cancellationToken);
        if (entriesLookup.Status != TargetLookupStatus.Success || entriesLookup.Value is null)
        {
            return null;
        }

        var existingEntries = entriesLookup.Value;
        var (missingIds, removalIndexes) = PreparePlaylistChanges(existingEntries, targetIds, appendMissingOnly);
        targetIds = missingIds;

        if (removalIndexes.Count == 0 && targetIds.Count == 0)
        {
            return playlistId;
        }

        var firstUpdateBatch = targetIds.Take(PlaylistWriteBatchSize).ToList();
        var update = await SendAsync<NavidromePlaylistUpdateResponse>(
            serverUrl,
            username,
            password,
            UpdatePlaylistMethod,
            BuildPlaylistUpdateParameters(playlistId, playlistName, firstUpdateBatch, playlistComment, removalIndexes),
            cancellationToken);
        if (update?.SubsonicResponse?.Status is not "ok")
        {
            return null;
        }

        return await AppendPlaylistItemsInBatchesAsync(
            new NavidromeTargetConnection(serverUrl, username, password),
            playlistId,
            playlistName,
            targetIds.Skip(firstUpdateBatch.Count).ToList(),
            playlistComment,
            cancellationToken)
            ? playlistId
            : null;
    }

    private static (List<string> MissingIds, List<int> RemovalIndexes) PreparePlaylistChanges(
        IReadOnlyList<NavidromePlaylistEntry> existingEntries, List<string> targetIds, bool appendMissingOnly)
    {
        var removalIndexes = new List<int>();
        if (appendMissingOnly)
        {
            var currentIds = existingEntries
                .Select(static entry => entry.ItemId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            targetIds = targetIds.Where(id => !currentIds.Contains(id)).ToList();
        }
        else
        {
            var expected = targetIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < existingEntries.Count; index++)
            {
                var itemId = existingEntries[index].ItemId;
                if (string.IsNullOrWhiteSpace(itemId) || !expected.Contains(itemId) || !retained.Add(itemId))
                {
                    removalIndexes.Add(index);
                }
            }

            targetIds = targetIds.Where(id => !retained.Contains(id)).ToList();
        }

        return (targetIds, removalIndexes);
    }

    private async Task<bool> AppendPlaylistItemsInBatchesAsync(
        NavidromeTargetConnection connection,
        string playlistId,
        string playlistName,
        IReadOnlyList<string> songIds,
        string? playlistComment,
        CancellationToken cancellationToken)
    {
        var (serverUrl, username, password) = connection;
        for (var offset = 0; offset < songIds.Count; offset += PlaylistWriteBatchSize)
        {
            var batch = songIds.Skip(offset).Take(PlaylistWriteBatchSize).ToList();
            var update = await SendAsync<NavidromePlaylistUpdateResponse>(
                serverUrl,
                username,
                password,
                UpdatePlaylistMethod,
                BuildPlaylistUpdateParameters(playlistId, playlistName, batch, playlistComment),
                cancellationToken);
            if (update?.SubsonicResponse?.Status is not "ok")
            {
                return false;
            }
        }

        return true;
    }

    private async Task<string?> CreatePlaylistAsync(
        NavidromeTargetConnection connection,
        string playlistName,
        IReadOnlyList<string> targetIds,
        string? playlistComment,
        CancellationToken cancellationToken)
    {
        var (serverUrl, username, password) = connection;
        var firstBatch = targetIds.Take(PlaylistWriteBatchSize).ToList();
        var create = await SendAsync<NavidromePlaylistUpdateResponse>(
            serverUrl,
            username,
            password,
            "createPlaylist",
            BuildPlaylistParameters(null, playlistName, firstBatch),
            cancellationToken);
        if (create?.SubsonicResponse?.Status is not "ok")
        {
            return null;
        }

        var createdPlaylistId = !string.IsNullOrWhiteSpace(create.SubsonicResponse.Playlist?.Id)
            ? create.SubsonicResponse.Playlist.Id
            : await FindPlaylistIdByNameAsync(serverUrl, username, password, playlistName, cancellationToken);
        if (!string.IsNullOrWhiteSpace(createdPlaylistId)
            && !await AppendPlaylistItemsInBatchesAsync(
        new NavidromeTargetConnection(serverUrl, username, password),
        createdPlaylistId,
        playlistName,
        targetIds.Skip(firstBatch.Count).ToList(),
        playlistComment,
        cancellationToken))
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(createdPlaylistId)
            && !string.IsNullOrWhiteSpace(playlistComment))
        {
            await UpdatePlaylistMetadataAsync(
                serverUrl,
                username,
                password,
                createdPlaylistId,
                playlistName,
                playlistComment,
                cancellationToken);
        }

        return createdPlaylistId;
    }

    public async Task<bool> UpdatePlaylistMetadataAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        string playlistName,
        string? playlistComment,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return false;
        }

        var update = await SendAsync<NavidromePlaylistUpdateResponse>(
            serverUrl,
            username,
            password,
            UpdatePlaylistMethod,
            BuildPlaylistUpdateParameters(playlistId, playlistName, Array.Empty<string>(), playlistComment),
            cancellationToken);
        return update?.SubsonicResponse?.Status is "ok";
    }

    public async Task<string?> BuildCoverArtRequestUrlAsync(
        string serverUrl,
        string username,
        string password,
        string coverArtId,
        int size = 420,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || string.IsNullOrWhiteSpace(coverArtId))
        {
            return null;
        }

        var jwt = await GetSessionJwtAsync(new NavidromeTargetConnection(serverUrl, username, password), cancellationToken);
        return BuildUrl(
            serverUrl,
            "getCoverArt",
            username,
            jwt,
            [
                new KeyValuePair<string, string?>("id", coverArtId.Trim()),
                new KeyValuePair<string, string?>("size", Math.Clamp(size, 1, 2000).ToString(System.Globalization.CultureInfo.InvariantCulture))
            ]);
    }

    public async Task<bool> UpdatePlaylistImageFromFileAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        string imagePath,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return false;
        }

        return await UploadNativeImageAsync(
            new NavidromeTargetConnection(serverUrl, username, password),
            $"/api/playlist/{Uri.EscapeDataString(playlistId)}/image",
            imagePath,
            contentType,
            cancellationToken);
    }

    public async Task<bool> UpdateArtistImageFromFileAsync(
        NavidromeTargetConnection connection,
        string artistId,
        string imagePath,
        string? contentType = null,
        CancellationToken cancellationToken = default, bool requireSuccessfulResponse = false)
    {
        var (serverUrl, username, password) = connection;
        if (string.IsNullOrWhiteSpace(artistId))
        {
            return false;
        }

        return await UploadNativeImageAsync(
            new NavidromeTargetConnection(serverUrl, username, password),
            $"/api/artist/{Uri.EscapeDataString(artistId)}/image",
            imagePath,
            contentType,
            cancellationToken,
            requireSuccessfulResponse);
    }

    private async Task<bool> UploadNativeImageAsync(
        NavidromeTargetConnection connection,
        string path,
        string imagePath,
        string? contentType,
        CancellationToken cancellationToken, bool requireSuccessfulResponse = false)
    {
        var (serverUrl, username, password) = connection;
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || string.IsNullOrWhiteSpace(path)
            || string.IsNullOrWhiteSpace(imagePath)
            || !File.Exists(imagePath))
        {
            return false;
        }

        var token = await LoginNativeApiAsync(serverUrl, username, password, cancellationToken, requireSuccessfulResponse);
        if (string.IsNullOrWhiteSpace(token))
        {
            if (requireSuccessfulResponse) throw new TargetLookupException("Navidrome native login response returned no token.");
            return false;
        }

        try
        {
            await using var imageStream = File.OpenRead(imagePath);
            using var imageContent = new StreamContent(imageStream);
            imageContent.Headers.ContentType = new MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(contentType) ? ResolveImageContentType(imagePath) : contentType);
            using var multipart = new MultipartFormDataContent();
            multipart.Add(imageContent, "image", Path.GetFileName(imagePath));

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                BuildNativeUrl(serverUrl, path))
            {
                Content = multipart
            };
            request.Headers.TryAddWithoutValidation(NativeAuthorizationHeader, $"Bearer {token}");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (requireSuccessfulResponse) response.EnsureSuccessStatusCode();
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Navidrome image upload to {Path} failed with HTTP {Status}: {Body}",
                path,
                (int)response.StatusCode,
                body.Length > 300 ? body[..300] : body);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException ex) when (!requireSuccessfulResponse)
        {
            _logger.LogWarning(ex, "Navidrome image upload to {Path} failed: network error.", path);
            return false;
        }
        catch (IOException ex) when (!requireSuccessfulResponse)
        {
            _logger.LogWarning(ex, "Navidrome image upload to {Path} failed: could not read image.", path);
            return false;
        }
    }

    public async Task<List<NavidromePlaylistEntry>> GetPlaylistEntriesAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistEntriesResultAsync(serverUrl, username, password, playlistId, cancellationToken);
        return lookup.Value ?? new List<NavidromePlaylistEntry>();
    }

    /// <summary>
    /// Reads playlist entries while preserving the difference between a confirmed empty playlist
    /// and a failed read. Callers that delete stored evidence must use this overload.
    /// </summary>
    public async Task<TargetPlaylistLookup<List<NavidromePlaylistEntry>>> GetPlaylistEntriesResultAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistResult(serverUrl, username, password, playlistId, cancellationToken);
        if (lookup.Status != TargetLookupStatus.Success || lookup.Value is null)
        {
            return new TargetPlaylistLookup<List<NavidromePlaylistEntry>>(lookup.Status, null, lookup.HttpStatusCode);
        }

        if (!lookup.Value.HasCompleteEntries)
        {
            return TargetPlaylistLookup<List<NavidromePlaylistEntry>>.Unavailable(lookup.HttpStatusCode);
        }

        return TargetPlaylistLookup<List<NavidromePlaylistEntry>>.Found(
            lookup.Value.Entries?
                .Select(static entry => new NavidromePlaylistEntry(entry.ItemId))
                .ToList() ?? new List<NavidromePlaylistEntry>(),
            lookup.HttpStatusCode);
    }

    public async Task<NavidromePlaylistDetails?> GetPlaylistAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetPlaylistResult(serverUrl, username, password, playlistId, cancellationToken);
        return lookup.Status == TargetLookupStatus.Success ? lookup.Value : null;
    }

    /// <summary>
    /// Returns the playlist with its tracks, in playlist order. getPlaylist already returns
    /// the full song entries, so this costs the same single request as
    /// <see cref="GetPlaylistAsync"/> and does not fan out per track.
    /// </summary>
    public async Task<(NavidromePlaylistDetails? Playlist, IReadOnlyList<NavidromePlaylistTrack> Tracks)> GetPlaylistWithTracksAsync(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || string.IsNullOrWhiteSpace(playlistId))
        {
            return (null, Array.Empty<NavidromePlaylistTrack>());
        }

        var response = await SendAsync<NavidromePlaylistResponse>(
            serverUrl,
            username,
            password,
            "getPlaylist",
            new[] { new KeyValuePair<string, string?>("id", playlistId) },
            cancellationToken);
        var playlist = response?.SubsonicResponse?.Playlist;
        if (playlist is null || string.IsNullOrWhiteSpace(playlist.Id))
        {
            return (null, Array.Empty<NavidromePlaylistTrack>());
        }

        var tracks = playlist.Entries?
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Id))
            .Select(static entry => new NavidromePlaylistTrack(
                entry.Id!,
                string.IsNullOrWhiteSpace(entry.Title) ? "Unknown" : entry.Title,
                string.IsNullOrWhiteSpace(entry.Artist) ? "Unknown" : entry.Artist,
                entry.Duration.HasValue ? entry.Duration.Value * 1000 : null,
                entry.Path,
                entry.MusicFolderId?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList() ?? new List<NavidromePlaylistTrack>();

        if (!HasCompleteEntryList(
                playlist.SongCount, playlist.Entries is not null, playlist.Entries?.Count ?? 0, tracks.Count))
        {
            return (null, Array.Empty<NavidromePlaylistTrack>());
        }

        var details = new NavidromePlaylistDetails(
            playlist.Id,
            string.IsNullOrWhiteSpace(playlist.Name) ? playlist.Id : playlist.Name,
            playlist.Comment,
            playlist.SongCount ?? tracks.Count,
            tracks.Select(static track => new NavidromePlaylistEntry(track.Id)).ToList());
        return (details, tracks);
    }

    private static bool HasCompleteEntryList(int? songCount, bool hasEntryList, int suppliedCount, int validEntryCount)
    {
        if (!hasEntryList)
        {
            return songCount == 0;
        }

        return songCount is int expectedCount
            ? validEntryCount == expectedCount
            : validEntryCount == suppliedCount;
    }

    public async Task<TargetPlaylistLookup<NavidromePlaylistDetails>> GetPlaylistResult(
        string serverUrl,
        string username,
        string password,
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || string.IsNullOrWhiteSpace(playlistId))
        {
            return TargetPlaylistLookup<NavidromePlaylistDetails>.Missing();
        }

        try
        {
            using var response = await SendSubsonicRequestAsync(
                new NavidromeTargetConnection(serverUrl, username, password), "getPlaylist",
                new[] { new KeyValuePair<string, string?>("id", playlistId) }, cancellationToken);
            var statusCode = (int)response.StatusCode;
            var classified = TargetLookupClassifier.FromHttpStatus(response.StatusCode);
            if (classified != TargetLookupStatus.Success)
            {
                return new TargetPlaylistLookup<NavidromePlaylistDetails>(classified, null, statusCode);
            }

            NavidromePlaylistResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<NavidromePlaylistResponse>(cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                return TargetPlaylistLookup<NavidromePlaylistDetails>.Unavailable(statusCode);
            }

            var subsonic = payload?.SubsonicResponse;
            if (subsonic is null)
            {
                return TargetPlaylistLookup<NavidromePlaylistDetails>.Missing(statusCode);
            }

            if (!string.Equals(subsonic.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return subsonic.Error?.Code == 70
                    ? TargetPlaylistLookup<NavidromePlaylistDetails>.Missing(statusCode)
                    : TargetPlaylistLookup<NavidromePlaylistDetails>.Unavailable(statusCode);
            }

            var playlist = subsonic.Playlist;
            if (string.IsNullOrWhiteSpace(playlist?.Id))
            {
                return TargetPlaylistLookup<NavidromePlaylistDetails>.Missing(statusCode);
            }

            // A reported song count without the matching entry list is incomplete membership
            // evidence, not an empty playlist. The playlist identity itself is still usable for
            // lookups, so completeness is carried on the result instead of failing the lookup.
            var suppliedEntries = playlist.Entries;
            var validEntryCount = suppliedEntries?.Count(static entry => !string.IsNullOrWhiteSpace(entry.Id)) ?? 0;
            var hasCompleteEntries = HasCompleteEntryList(
                playlist.SongCount, suppliedEntries is not null, suppliedEntries?.Count ?? 0, validEntryCount);

            var entries = playlist.Entries?
                .Where(static entry => !string.IsNullOrWhiteSpace(entry.Id))
                .Select(static entry => new NavidromePlaylistEntry(entry.Id!))
                .ToList() ?? new List<NavidromePlaylistEntry>();
            return TargetPlaylistLookup<NavidromePlaylistDetails>.Found(
                new NavidromePlaylistDetails(
                    playlist.Id ?? throw new JsonException("Navidrome playlist is missing an ID."),
                    playlist.Name ?? playlist.Id ?? string.Empty,
                    playlist.Comment,
                    playlist.SongCount,
                    entries,
                    hasCompleteEntries),
                statusCode);
        }
        catch (Exception ex) when (TargetLookupClassifier.IsTransientTransport(ex, cancellationToken))
        {
            return TargetPlaylistLookup<NavidromePlaylistDetails>.Unavailable();
        }
    }

    public async Task<bool> ReplacePlaylistTracksInOrderAsync(
        NavidromeTargetConnection connection,
        string playlistId,
        string playlistName,
        string? playlistComment,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        var (serverUrl, username, password) = connection;
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password)
            || string.IsNullOrWhiteSpace(playlistId))
        {
            return false;
        }

        var initial = await GetPlaylistResult(serverUrl, username, password, playlistId, cancellationToken);
        if (initial.Status != TargetLookupStatus.Success || initial.Value is null || !initial.Value.HasCompleteEntries)
        {
            return false;
        }

        var orderedIds = trackIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .ToList();
        var currentIds = initial.Value.Entries.Select(static entry => entry.ItemId).ToList();
        if (currentIds.SequenceEqual(orderedIds, StringComparer.Ordinal))
        {
            return true;
        }

        // Remove highest indexes first so subsequent batches retain valid indexes.
        for (var lastIndex = currentIds.Count - 1; lastIndex >= 0; lastIndex -= PlaylistWriteBatchSize)
        {
            var firstIndex = Math.Max(0, lastIndex - PlaylistWriteBatchSize + 1);
            var indexes = Enumerable.Range(firstIndex, lastIndex - firstIndex + 1).ToList();
            var update = await SendAsync<NavidromePlaylistUpdateResponse>(
                serverUrl, username, password, UpdatePlaylistMethod,
                BuildPlaylistUpdateParameters(playlistId, playlistName, [], playlistComment, indexes),
                cancellationToken);
            if (update?.SubsonicResponse?.Status is not "ok")
            {
                return false;
            }
        }

        if (!await AppendPlaylistItemsInBatchesAsync(
            new NavidromeTargetConnection(serverUrl, username, password),
            playlistId,
            playlistName,
            orderedIds,
            playlistComment,
            cancellationToken))
        {
            return false;
        }

        var verified = await GetPlaylistResult(serverUrl, username, password, playlistId, cancellationToken);
        return verified.Status == TargetLookupStatus.Success
            && verified.Value is { HasCompleteEntries: true }
            && verified.Value.Entries.Select(static entry => entry.ItemId)
                .SequenceEqual(orderedIds, StringComparer.Ordinal) == true;
    }

    private async Task<T?> SendAsync<T>(
        string serverUrl,
        string username,
        string password,
        string method,
        IEnumerable<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken,
        bool requireSuccessfulResponse = false)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password))
        {
            if (requireSuccessfulResponse)
            {
                throw new TargetLookupException($"Navidrome {method} request is missing its connection details.");
            }

            return default;
        }

        HttpResponseMessage response;
        try
        {
            response = await SendSubsonicRequestAsync(
                new NavidromeTargetConnection(serverUrl, username, password), method, parameters, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (requireSuccessfulResponse)
            {
                throw new TargetLookupException($"Navidrome {method} request timed out.", ex);
            }

            return default;
        }
        catch (HttpRequestException ex)
        {
            if (requireSuccessfulResponse)
            {
                throw new TargetLookupException($"Navidrome {method} request could not be sent.", ex);
            }

            return default;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (requireSuccessfulResponse)
                {
                    throw new TargetLookupException(
                        $"Navidrome {method} request failed with HTTP {(int)response.StatusCode} {response.StatusCode}.");
                }

                return default;
            }

            return await ReadSubsonicResponseAsync<T>(response, method, cancellationToken, requireSuccessfulResponse);
        }
    }

    private static async Task<T?> ReadSubsonicResponseAsync<T>(
        HttpResponseMessage response, string method, CancellationToken cancellationToken, bool requireSuccessfulResponse)
    {
        T? payload;
        try
        {
            payload = await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
        }
        catch (JsonException ex)
        {
            if (requireSuccessfulResponse)
            {
                throw new TargetLookupException($"Navidrome {method} response was not valid JSON.", ex);
            }

            return default;
        }

        // A Subsonic application error can arrive with HTTP 200: only a strict caller treats the
        // envelope as untrustworthy evidence instead of an empty success.
        var subsonic = payload?.GetType().GetProperty("SubsonicResponse")?.GetValue(payload);
        var status = subsonic is NavidromeBaseResponse baseResponse ? baseResponse.Status : null;
        if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            if (requireSuccessfulResponse)
            {
                throw new TargetLookupException(
                    $"Navidrome reported an application error for {method}: {DescribeNavidromeError(payload)}.");
            }

            return default;
        }

        if (requireSuccessfulResponse && !string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
            throw new TargetLookupException($"Navidrome {method} response has no successful Subsonic envelope.");

        return payload;
    }

    /// <summary>Extracts the Subsonic error text from a parsed response, when present.</summary>
    private static string DescribeNavidromeError(object? payload)
    {
        var subsonic = payload?.GetType().GetProperty("SubsonicResponse")?.GetValue(payload);
        if (subsonic is null)
        {
            return "the server did not describe the error.";
        }

        var error = subsonic.GetType().GetProperty("Error")?.GetValue(subsonic);
        var message = error?.GetType().GetProperty("Message")?.GetValue(error) as string;
        return string.IsNullOrWhiteSpace(message)
            ? "the server did not describe the error."
            : message;
    }

    public async Task<string?> LoginNativeApiAsync(
        string serverUrl,
        string username,
        string password,
        CancellationToken cancellationToken, bool requireSuccessfulResponse = false)
    {
        try
        {
            return await RequestNativeJwtAsync(new NavidromeTargetConnection(serverUrl, username, password), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException) when (!requireSuccessfulResponse)
        {
            return null;
        }
    }

    private Task<List<NavidromeNativeSong>> GetNativeSongHistoryPageAsync(
        string serverUrl,
        string token,
        int offset,
        int pageSize,
        string? libraryId,
        CancellationToken cancellationToken)
        => GetNativeSongsPageAsync(
            serverUrl,
            token,
            (offset, pageSize, "playDate", "DESC"),
            libraryId,
            cancellationToken);

    private async Task<List<NavidromeNativeSong>> GetNativeSongsPageAsync(
        string serverUrl,
        string token,
        (int Offset, int PageSize, string Sort, string Order) pageRequest,
        string? libraryId,
        CancellationToken cancellationToken,
        bool throwOnFailure = false)
    {
        var (offset, pageSize, sort, order) = pageRequest;
        var queryParts = new List<string>
        {
            $"_start={offset}",
            $"_end={offset + pageSize}",
            $"_sort={Uri.EscapeDataString(sort)}",
            $"_order={Uri.EscapeDataString(order)}"
        };
        if (!string.IsNullOrWhiteSpace(libraryId))
        {
            queryParts.Add($"library_id={Uri.EscapeDataString(libraryId)}");
        }

        var query = string.Join("&", queryParts);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{BuildNativeUrl(serverUrl, "/api/song")}?{query}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(NativeAuthorizationHeader, $"Bearer {token}");

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (throwOnFailure) response.EnsureSuccessStatusCode();
                return new List<NavidromeNativeSong>();
            }

            var page = await response.Content.ReadFromJsonAsync<List<NavidromeNativeSong>>(
                cancellationToken: cancellationToken);
            if (throwOnFailure && page is null)
                throw new JsonException("Navidrome track listing did not contain a song array.");
            if (throwOnFailure && page!.Any(static song => string.IsNullOrWhiteSpace(song.Id)))
                throw new JsonException("Navidrome track listing contained an item without a track ID.");
            return page ?? new List<NavidromeNativeSong>();
        }
        catch (OperationCanceledException) when (!throwOnFailure && !cancellationToken.IsCancellationRequested)
        {
            return new List<NavidromeNativeSong>();
        }
        catch (HttpRequestException) when (!throwOnFailure)
        {
            return new List<NavidromeNativeSong>();
        }
        catch (JsonException) when (!throwOnFailure)
        {
            return new List<NavidromeNativeSong>();
        }
    }

    private static string? ResolveNativeSongPath(string? libraryPath, string? songPath)
    {
        if (string.IsNullOrWhiteSpace(songPath))
        {
            return null;
        }

        var normalizedSongPath = songPath.Trim();
        if (string.IsNullOrWhiteSpace(libraryPath)
            || normalizedSongPath.StartsWith("/", StringComparison.Ordinal)
            || normalizedSongPath.StartsWith('\\')
            || (normalizedSongPath.Length > 2 && char.IsLetter(normalizedSongPath[0]) && normalizedSongPath[1] == ':'))
        {
            return normalizedSongPath;
        }

        return $"{libraryPath.Trim().TrimEnd('/', '\\')}/{normalizedSongPath.TrimStart('/', '\\')}";
    }

    // Keep one bounded session per client. Credentials are fingerprinted, never retained in the cache key.
    private sealed record JwtSession(string CredentialsKey, string Token, DateTimeOffset ReuseUntil);

    private async Task<string> GetSessionJwtAsync(
        NavidromeTargetConnection connection, CancellationToken cancellationToken, string? rejectedToken = null)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            connection.Url.TrimEnd('/') + "\0" + connection.Username + "\0" + connection.Password)));
        await _jwtGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            if (_jwtSession is { } cached && cached.CredentialsKey == key
                && cached.Token != rejectedToken && cached.ReuseUntil > now)
                return cached.Token;

            _jwtSession = null;
            var token = await RequestNativeJwtAsync(connection, cancellationToken).ConfigureAwait(false);
            var reuseUntil = GetJwtReuseDeadline(token, _timeProvider.GetUtcNow());
            _jwtSession = new JwtSession(key, token, reuseUntil);
            return token;
        }
        finally
        {
            _jwtGate.Release();
        }
    }

    private async Task<string> RequestNativeJwtAsync(NavidromeTargetConnection connection, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            BuildNativeUrl(connection.Url, "/auth/login"),
            new { username = connection.Username, password = connection.Password }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        try
        {
            var login = await response.Content.ReadFromJsonAsync<NavidromeNativeLoginResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(login?.Token))
                throw new HttpRequestException("Navidrome login returned no session token.");
            return login.Token;
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("Navidrome login returned invalid JSON.", ex);
        }
    }

    private static DateTimeOffset GetJwtReuseDeadline(string token, DateTimeOffset now)
    {
        // This only schedules cache expiry; Navidrome verifies the token's signature and claims.
        var parts = token.Split('.');
        if (parts.Length != 3) return now;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!document.RootElement.TryGetProperty("exp", out var expiry) || !expiry.TryGetInt64(out var seconds))
                return now;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (expiresAt <= now) throw new HttpRequestException("Navidrome login returned an expired session token.");
            var boundedDeadline = now.AddMinutes(5);
            var safeExpiry = expiresAt.AddSeconds(-30);
            return safeExpiry < boundedDeadline ? safeExpiry : boundedDeadline;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentOutOfRangeException or InvalidOperationException)
        {
            // A token with no readable expiry can be used for this request, but is never cached.
            return now;
        }
    }

    private async Task<HttpResponseMessage> SendSubsonicRequestAsync(
        NavidromeTargetConnection connection, string method,
        IEnumerable<KeyValuePair<string, string?>> parameters, CancellationToken cancellationToken)
    {
        var token = await GetSessionJwtAsync(connection, cancellationToken).ConfigureAwait(false);
        var arguments = parameters.ToArray();
        var response = await _httpClient.GetAsync(
            BuildUrl(connection.Url, method, connection.Username, token, arguments), cancellationToken).ConfigureAwait(false);
        bool rejected;
        try
        {
            rejected = await IsJwtRejectionAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        if (!rejected) return response;

        // An explicit authentication rejection happens before the server operation executes.
        // Transport errors, timeouts, permission failures and ambiguous writes are never replayed.
        response.Dispose();
        token = await GetSessionJwtAsync(connection, cancellationToken, rejectedToken: token).ConfigureAwait(false);
        return await _httpClient.GetAsync(
            BuildUrl(connection.Url, method, connection.Username, token, arguments), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsJwtRejectionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) return true;
        if (!response.IsSuccessStatusCode) return false;
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("subsonic-response", out var envelope)
                && envelope.ValueKind == JsonValueKind.Object
                && envelope.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "failed"
                && envelope.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) && number == 40;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string BuildUrl(
        string serverUrl,
        string method,
        string username,
        string jwt,
        IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("u", username),
            new("jwt", jwt),
            new("v", ApiVersion),
            new("c", ClientName),
            new("f", "json")
        };
        query.AddRange(parameters.Where(static parameter => !string.IsNullOrWhiteSpace(parameter.Value)));
        var encoded = string.Join("&", query.Select(static item =>
            $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value ?? string.Empty)}"));
        return $"{serverUrl.TrimEnd('/')}/rest/{method}.view?{encoded}";
    }

    private static string BuildNativeUrl(string serverUrl, string path)
        => $"{serverUrl.TrimEnd('/')}/{path.TrimStart('/')}";

    private static List<KeyValuePair<string, string?>> BuildPlaylistParameters(
        string? playlistId,
        string playlistName,
        IReadOnlyCollection<string> songIds,
        string? playlistComment = null)
    {
        var parameters = new List<KeyValuePair<string, string?>>();
        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            parameters.Add(new KeyValuePair<string, string?>("playlistId", playlistId));
        }
        parameters.Add(new KeyValuePair<string, string?>("name", playlistName));
        parameters.Add(new KeyValuePair<string, string?>("comment", playlistComment));
        parameters.AddRange(songIds.Select(static id => new KeyValuePair<string, string?>("songId", id)));
        return parameters;
    }

    private static List<KeyValuePair<string, string?>> BuildPlaylistUpdateParameters(
        string playlistId,
        string playlistName,
        IReadOnlyCollection<string> songIdsToAdd,
        string? playlistComment = null,
        IReadOnlyCollection<int>? songIndexesToRemove = null)
    {
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("playlistId", playlistId),
            new("name", playlistName),
            new("comment", playlistComment)
        };
        if (songIndexesToRemove is { Count: > 0 })
        {
            parameters.AddRange(songIndexesToRemove
                .OrderByDescending(static index => index)
                .Select(static index => new KeyValuePair<string, string?>(
                    "songIndexToRemove",
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        parameters.AddRange(songIdsToAdd.Select(static id => new KeyValuePair<string, string?>("songIdToAdd", id)));
        return parameters;
    }

    private static string ResolveImageContentType(string imagePath)
    {
        return Path.GetExtension(imagePath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/jpeg"
        };
    }


}

public sealed record NavidromeSystemInfo(string? Version, string ServerName);
public sealed record NavidromeLibrary(string Id, string Name);
public sealed record NavidromeAudioTrack(
    string Id,
    string Title,
    string Artist,
    int? DurationMs,
    string? FilePath = null,
    string? LibraryId = null,
    long? SizeBytes = null);
public sealed record NavidromeHistoryItem(
    string ItemId,
    string Title,
    string Artist,
    int? DurationMs,
    string? FilePath,
    DateTimeOffset PlayedAtUtc,
    long PlayCount,
    string? LibraryId = null);
public sealed record NavidromeArtistSummary(string Id, string Name, string? CoverArt = null);
public sealed record NavidromeArtistInfo(
    string? Biography,
    string? SmallImageUrl,
    string? MediumImageUrl,
    string? LargeImageUrl,
    string? LastFmUrl,
    string? MusicBrainzId);
public sealed record NavidromePlaylistSummary(
    string Id,
    string Name,
    int? TrackCount,
    string? Comment = null,
    string? CoverArt = null);
public sealed record NavidromePlaylistDetails(
    string Id,
    string Name,
    string? Comment,
    int? TrackCount,
    IReadOnlyList<NavidromePlaylistEntry> Entries,
    bool HasCompleteEntries = true);
public sealed record NavidromePlaylistEntry(string ItemId);

/// <summary>
/// A playlist track with the metadata needed to render a tracklist row. The Subsonic
/// getPlaylist response already carries full song entries, so no per-track follow-up call
/// is needed.
/// </summary>
public sealed record NavidromePlaylistTrack(
    string Id,
    string Title,
    string Artist,
    int? DurationMs,
    string? FilePath = null,
    string? LibraryId = null);

file class NavidromeBaseResponse
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }
    [JsonPropertyName("version")]
    public string? ServerVersion { get; set; }
    [JsonPropertyName("type")]
    public string? Type { get; set; }
    [JsonPropertyName("error")]
    public NavidromeError? Error { get; set; }
}

file sealed class NavidromeError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

file sealed class NavidromePingResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromeBaseResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromeScanStatusResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromeScanStatusSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromeScanStatusSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("scanStatus")]
    public NavidromeScanStatus? ScanStatus { get; set; }
}

file sealed class NavidromeScanStatus
{
    [JsonPropertyName("scanning")]
    public bool Scanning { get; set; }
}

file sealed class NavidromeMusicFoldersResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromeMusicFoldersSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromeMusicFoldersSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("musicFolders")]
    public NavidromeMusicFoldersContainer? MusicFolders { get; set; }
}

file sealed class NavidromeMusicFoldersContainer
{
    [JsonPropertyName("musicFolder")]
    public List<NavidromeMusicFolder>? Folders { get; set; }
}

file sealed class NavidromeMusicFolder
{
    [JsonPropertyName("id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

file sealed class NavidromeNativeLoginResponse
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }
}

internal sealed class NavidromeNativeSong
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("artist")]
    public string? Artist { get; set; }
    [JsonPropertyName("duration")]
    public double? Duration { get; set; }
    [JsonPropertyName("path")]
    public string? Path { get; set; }
    [JsonPropertyName("libraryPath")]
    public string? LibraryPath { get; set; }
    [JsonPropertyName("libraryId")]
    public int? LibraryId { get; set; }
    [JsonPropertyName("playDate")]
    public DateTimeOffset? PlayDate { get; set; }
    [JsonPropertyName("playCount")]
    public long PlayCount { get; set; }
    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? Size { get; set; }
}

file sealed class NavidromeSearchResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromeSearchSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromeSearchSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("searchResult3")]
    public NavidromeSearchResult? SearchResult { get; set; }
}

file sealed class NavidromeSearchResult
{
    [JsonPropertyName("song")]
    public List<NavidromeSong>? Songs { get; set; }
    [JsonPropertyName("artist")]
    public List<NavidromeArtist>? Artists { get; set; }
}

file sealed class NavidromeArtistInfoResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromeArtistInfoSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromeArtistInfoSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("artistInfo2")]
    public NavidromeArtistInfoDto? ArtistInfo { get; set; }
}

file sealed class NavidromeArtistInfoDto
{
    [JsonPropertyName("biography")]
    public string? Biography { get; set; }
    [JsonPropertyName("smallImageUrl")]
    public string? SmallImageUrl { get; set; }
    [JsonPropertyName("mediumImageUrl")]
    public string? MediumImageUrl { get; set; }
    [JsonPropertyName("largeImageUrl")]
    public string? LargeImageUrl { get; set; }
    [JsonPropertyName("lastFmUrl")]
    public string? LastFmUrl { get; set; }
    [JsonPropertyName("musicBrainzId")]
    public string? MusicBrainzId { get; set; }
}

file sealed class NavidromePlaylistsResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromePlaylistsSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromePlaylistsSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("playlists")]
    public NavidromePlaylistsContainer? Playlists { get; set; }
}

file sealed class NavidromePlaylistsContainer
{
    [JsonPropertyName("playlist")]
    public List<NavidromePlaylist>? Playlists { get; set; }
}

file sealed class NavidromePlaylistResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromePlaylistSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromePlaylistUpdateResponse
{
    [JsonPropertyName("subsonic-response")]
    public NavidromePlaylistSubsonicResponse? SubsonicResponse { get; set; }
}

file sealed class NavidromePlaylistSubsonicResponse : NavidromeBaseResponse
{
    [JsonPropertyName("playlist")]
    public NavidromePlaylist? Playlist { get; set; }
}

file sealed class NavidromePlaylist
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("songCount")]
    public int? SongCount { get; set; }
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }
    [JsonPropertyName("coverArt")]
    public string? CoverArt { get; set; }
    [JsonPropertyName("entry")]
    public List<NavidromeSong>? Entries { get; set; }
}

file sealed class NavidromeSong
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("artist")]
    public string? Artist { get; set; }
    [JsonPropertyName("duration")]
    public int? Duration { get; set; }
    [JsonPropertyName("path")]
    public string? Path { get; set; }
    [JsonPropertyName("musicFolderId")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? MusicFolderId { get; set; }
    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? Size { get; set; }
}

file sealed class NavidromeArtist
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("name")]
    public string? Name { get; set; }
    [JsonPropertyName("coverArt")]
    public string? CoverArt { get; set; }
}
