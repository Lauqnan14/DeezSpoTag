using System.Text.RegularExpressions;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services.Audiomack;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// Audiomack browse surface for Home and Categories: market-aware trending
/// songs and top playlists (the browser timezone picks the market), market
/// hubs mirroring audiomack.com/playlists, in-app tracklists for
/// song/album/playlist links, and strict Deezer resolution for playback.
/// Audiomack audio is never streamed here; matched tracks play through the
/// existing Deezer stream path.
/// </summary>
[ApiController]
[Authorize]
[Route("api/audiomack")]
public sealed class AudiomackBrowseApiController(
    AudiomackApiClient audiomackClient,
    DeezSpoTagSettingsService settingsService,
    IMemoryCache cache,
    ITrackIdentityResolver trackIdentityResolver,
    ILogger<AudiomackBrowseApiController> logger) : ControllerBase
{
    private static readonly TimeSpan BrowseCacheTtl = TimeSpan.FromMinutes(30);
    // Homepage rows keep their last good snapshot for a day; the eight-hour freshness is
    // owned by AudiomackBrowseRefreshHostedService so a failed upstream refresh cannot empty
    // the homepage.
    private static readonly TimeSpan HomeBrowseRetention = TimeSpan.FromHours(24);
    private static readonly TimeSpan TracklistCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly Regex NumericIdRegex = new("^[0-9]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BrowseRefreshGates = new();

    [HttpGet("browse/trending")]
    public async Task<IActionResult> Trending([FromQuery] string? timeZone, CancellationToken cancellationToken, [FromQuery] bool refresh = false)
    {
        var market = ResolveMarket(timeZone);
        try
        {
            var songs = await LoadHomeTrendingAsync(market.CountryCode, cancellationToken, refresh).ConfigureAwait(false);
            return Ok(new
            {
                success = true,
                available = songs.Count > 0,
                country = market.CountryCode,
                marketSource = market.Source,
                timeZone = market.TimeZone,
                sections = new[]
                {
                    new
                    {
                        role = "trending",
                        title = "Trending Songs",
                        source = AudiomackApiClient.SourceName,
                        items = songs.Select(song => SongItem(song)).ToArray()
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack trending ({Country}) unavailable", market.CountryCode);
            return StatusCode(502, new { success = false, error = "Audiomack trending is unavailable." });
        }
    }

    [HttpGet("browse/playlists")]
    public async Task<IActionResult> TopPlaylists([FromQuery] string? timeZone, CancellationToken cancellationToken, [FromQuery] bool refresh = false)
    {
        var market = ResolveMarket(timeZone);
        try
        {
            var playlists = await LoadHomePlaylistsAsync(market.CountryCode, cancellationToken, refresh).ConfigureAwait(false);
            return Ok(new
            {
                success = true,
                available = playlists.Count > 0,
                country = market.CountryCode,
                marketSource = market.Source,
                timeZone = market.TimeZone,
                sections = new[]
                {
                    new
                    {
                        role = "top-playlists",
                        title = "Top Playlists",
                        source = AudiomackApiClient.SourceName,
                        items = playlists.Select(playlist => PlaylistItem(playlist)).ToArray()
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack top playlists ({Country}) unavailable", market.CountryCode);
            return StatusCode(502, new { success = false, error = "Audiomack playlists are unavailable." });
        }
    }

    [HttpGet("browse/categories")]
    public async Task<IActionResult> Categories([FromQuery] string? timeZone, CancellationToken cancellationToken, [FromQuery] bool refresh = false)
    {
        var market = ResolveMarket(timeZone);
        try
        {
            var hubs = await LoadHomeCategoriesAsync(market.CountryCode, cancellationToken, refresh).ConfigureAwait(false);
            var categories = hubs.Select(hub => new
            {
                id = hub.Id,
                name = hub.Title,
                title = hub.Title,
                tag = hub.Tag,
                coverUrl = hub.Image,
                image = hub.Image,
                source = AudiomackApiClient.SourceName,
                type = "browse-hub"
            }).ToArray();
            return Ok(new
            {
                success = true,
                available = categories.Length > 0,
                country = market.CountryCode,
                marketSource = market.Source,
                timeZone = market.TimeZone,
                categories
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack categories ({Country}) unavailable", market.CountryCode);
            return StatusCode(502, new { success = false, error = "Audiomack categories are unavailable." });
        }
    }

    [HttpGet("browse/hub")]
    public async Task<IActionResult> Hub([FromQuery] string? id, [FromQuery] string? timeZone, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || !NumericIdRegex.IsMatch(id))
        {
            return BadRequest(new { success = false, error = "Invalid Audiomack hub." });
        }
        var market = ResolveMarket(timeZone);
        try
        {
            var hub = await GetOrCreateAsync(
                $"audiomack:browse:hub:{id}:{market.CountryCode}",
                BrowseCacheTtl,
                ct => audiomackClient.GetBrowseHubAsync(id, ct),
                cancellationToken).ConfigureAwait(false);
            if (hub is null)
            {
                return NotFound(new { success = false, error = "Audiomack hub unavailable." });
            }
            return Ok(new
            {
                success = true,
                available = hub.Collections.Count > 0,
                country = market.CountryCode,
                marketSource = market.Source,
                timeZone = market.TimeZone,
                title = hub.Title,
                sections = hub.Collections.Select(collection => new
                {
                    title = collection.Title,
                    type = collection.Type,
                    items = collection.Items.Select(item => new
                    {
                        id = item.Id,
                        title = item.Title,
                        name = item.Title,
                        artist = item.Artist,
                        albumName = item.AlbumTitle ?? string.Empty,
                        album = item.AlbumTitle ?? string.Empty,
                        isrc = item.Isrc ?? string.Empty,
                        durationMs = item.DurationMs ?? 0,
                        duration = item.DurationMs is > 0 ? item.DurationMs.Value / 1000 : 0,
                        coverUrl = item.Image,
                        image = item.Image,
                        url = item.Url,
                        type = item.Type,
                        source = AudiomackApiClient.SourceName
                    }).ToArray()
                }).ToArray()
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack hub {HubId} unavailable", LogSanitizer.OneLine(id));
            return StatusCode(502, new { success = false, error = "Audiomack hub is unavailable." });
        }
    }

    [HttpGet("browse/genre")]
    public async Task<IActionResult> Genre([FromQuery] string? genre, [FromQuery] string? timeZone, CancellationToken cancellationToken)
    {
        var catalogGenre = AudiomackGenreCatalog.Find(genre);
        if (catalogGenre is null)
        {
            return BadRequest(new { success = false, error = "Unsupported Audiomack genre." });
        }

        var market = ResolveMarket(timeZone);
        try
        {
            var songsTask = GetOrCreateAsync(
                $"audiomack:browse:genre-songs:{catalogGenre.Slug}:{market.CountryCode}",
                BrowseCacheTtl,
                ct => audiomackClient.GetChartSongsAsync(catalogGenre.Slug, market.CountryCode, 20, ct),
                cancellationToken);
            var playlistsTask = GetOrCreateAsync(
                $"audiomack:browse:genre-playlists:{catalogGenre.Slug}:{market.CountryCode}",
                BrowseCacheTtl,
                ct => audiomackClient.GetChartPlaylistsAsync(catalogGenre.Slug, market.CountryCode, 12, ct),
                cancellationToken);
            var songs = await songsTask.ConfigureAwait(false);
            var playlists = await playlistsTask.ConfigureAwait(false);
            return Ok(new
            {
                success = true,
                available = songs.Count > 0 || playlists.Count > 0,
                country = market.CountryCode,
                marketSource = market.Source,
                timeZone = market.TimeZone,
                genre = catalogGenre.Slug,
                sections = new object[]
                {
                    new
                    {
                        role = "genre-trending",
                        title = $"{catalogGenre.DisplayName} Trending Songs",
                        source = AudiomackApiClient.SourceName,
                        items = songs.Select(song => SongItem(song)).ToArray()
                    },
                    new
                    {
                        role = "genre-playlists",
                        title = $"{catalogGenre.DisplayName} Top Playlists",
                        source = AudiomackApiClient.SourceName,
                        items = playlists.Select(playlist => PlaylistItem(playlist)).ToArray()
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack genre browse ({Genre}, {Country}) unavailable", catalogGenre.Slug, market.CountryCode);
            return StatusCode(502, new { success = false, error = "Audiomack genre content is unavailable." });
        }
    }

    [HttpGet("parse-link")]
    public IActionResult ParseLink([FromQuery] string? url)
    {
        if (!AudiomackIdNormalizer.TryParseAudiomackUrl(url, out var link))
        {
            return BadRequest(new
            {
                success = false,
                error = "Unsupported Audiomack link. Supported links are Audiomack song, album, and playlist URLs."
            });
        }

        return Ok(new
        {
            success = true,
            type = link.Type,
            id = link.Slug,
            externalUrl = link.CanonicalUrl,
            artistSlug = link.ArtistSlug,
            slug = link.Slug
        });
    }

    [HttpGet("tracklist")]
    public async Task<IActionResult> Tracklist(
        [FromQuery] string? type,
        [FromQuery] string? id,
        [FromQuery] string? externalUrl,
        CancellationToken cancellationToken)
    {
        var normalizedType = (type ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "track" => "song",
            "song" => "song",
            "album" => "album",
            "playlist" => "playlist",
            _ => string.Empty
        };
        if (normalizedType.Length == 0)
        {
            return BadRequest(new { available = false, error = "Unsupported Audiomack tracklist type." });
        }

        var cacheKey = $"audiomack:tracklist:{normalizedType}:{(externalUrl ?? id ?? string.Empty).Trim()}";
        try
        {
            var payload = await GetOrCreateAsync(
                cacheKey,
                TracklistCacheTtl,
                async ct =>
                {
                    var details = await LoadCollectionAsync(normalizedType, id, externalUrl, ct).ConfigureAwait(false);
                    return details is null ? null : BuildTracklistPayload(normalizedType, details);
                },
                cancellationToken).ConfigureAwait(false);
            if (payload is null)
            {
                return NotFound(new { available = false, error = "Audiomack content was not found." });
            }

            return Ok(payload);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return NotFound(new { available = false, error = "Audiomack content was not found." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { available = false, error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Audiomack tracklist ({Type}) unavailable", normalizedType);
            return StatusCode(502, new { available = false, error = "Audiomack tracklist is unavailable." });
        }
    }

    [HttpGet("resolve-deezer")]
    public async Task<IActionResult> ResolveDeezer(
        [FromQuery] string? url,
        [FromQuery] string? title,
        [FromQuery] string? artist,
        [FromQuery] string? album,
        [FromQuery] string? isrc,
        [FromQuery] int? durationMs,
        CancellationToken cancellationToken)
    {
        var resolvedTitle = NormalizeQueryValue(title);
        var resolvedArtist = NormalizeQueryValue(artist);
        var resolvedAlbum = NormalizeQueryValue(album);
        var resolvedIsrc = NormalizeQueryValue(isrc);
        var resolvedDurationMs = durationMs is > 0 ? durationMs : null;

        if ((resolvedTitle is null && resolvedArtist is null && resolvedIsrc is null)
            && AudiomackIdNormalizer.TryParseAudiomackUrl(url, out var link)
            && link.Type.Equals("song", StringComparison.Ordinal))
        {
            try
            {
                var song = await audiomackClient.GetSongAsync(link.ArtistSlug, link.Slug, cancellationToken).ConfigureAwait(false);
                if (song != null)
                {
                    resolvedTitle ??= song.Title;
                    resolvedArtist ??= song.Artist ?? song.UploaderName;
                    resolvedAlbum ??= song.Album;
                    resolvedIsrc ??= song.Isrc;
                    resolvedDurationMs ??= song.DurationSeconds is > 0 ? song.DurationSeconds * 1000 : null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Audiomack song hydration for Deezer resolve failed");
            }
        }

        if (resolvedTitle is null && resolvedArtist is null && resolvedIsrc is null)
        {
            return Ok(new { available = false, deezerId = string.Empty, deezerAlbumId = string.Empty, deezerAlbumTitle = string.Empty, deezerAlbumCoverUrl = string.Empty, reasonCode = "missing_metadata" });
        }

        try
        {
            var resolution = await trackIdentityResolver.ResolveAsync(
                new TrackIdentityResolutionRequest(
                    SourcePlatform: AudiomackApiClient.SourceName,
                    SourceUrl: url,
                    Title: resolvedTitle,
                    Artist: resolvedArtist,
                    Album: resolvedAlbum,
                    Isrc: resolvedIsrc,
                    DurationMs: resolvedDurationMs,
                    TargetPlatforms: new[] { "deezer" }),
                cancellationToken).ConfigureAwait(false);
            var deezerId = resolution.DeezerId?.Trim();
            if (string.IsNullOrWhiteSpace(deezerId) || !NumericIdRegex.IsMatch(deezerId))
            {
                return Ok(new { available = false, deezerId = string.Empty, deezerAlbumId = string.Empty, deezerAlbumTitle = string.Empty, deezerAlbumCoverUrl = string.Empty, reasonCode = "no_match" });
            }

            var deezerAlbumId = resolution.DeezerAlbumId?.Trim();
            if (string.IsNullOrWhiteSpace(deezerAlbumId) || !NumericIdRegex.IsMatch(deezerAlbumId))
            {
                deezerAlbumId = string.Empty;
            }

            return Ok(new
            {
                available = true,
                deezerId,
                deezerAlbumId,
                deezerAlbumTitle = NormalizeQueryValue(resolution.DeezerAlbumTitle) ?? string.Empty,
                deezerAlbumCoverUrl = NormalizeQueryValue(resolution.DeezerAlbumCoverUrl) ?? string.Empty,
                reasonCode = string.Empty
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Audiomack Deezer resolve failed");
            return Ok(new { available = false, deezerId = string.Empty, deezerAlbumId = string.Empty, deezerAlbumTitle = string.Empty, deezerAlbumCoverUrl = string.Empty, reasonCode = "resolver_unavailable" });
        }
    }

    private AudiomackMarketResolution ResolveMarket(string? timeZone)
    {
        var settings = settingsService.LoadSettings();
        return AudiomackMarketResolver.Resolve(timeZone, settings.DeezerCountry);
    }

    private async Task<AudiomackCollectionDetails?> LoadCollectionAsync(
        string normalizedType,
        string? id,
        string? externalUrl,
        CancellationToken cancellationToken)
    {
        var effectiveUrl = !string.IsNullOrWhiteSpace(externalUrl)
            ? externalUrl.Trim()
            : !string.IsNullOrWhiteSpace(id) && id.Trim().StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? id.Trim()
                : null;

        if (effectiveUrl is not null)
        {
            if (!AudiomackIdNormalizer.TryParseAudiomackUrl(effectiveUrl, out var link))
            {
                throw new ArgumentException("Unsupported Audiomack link. Supported links are Audiomack song, album, and playlist URLs.");
            }

            if (!link.Type.Equals(normalizedType, StringComparison.Ordinal))
            {
                throw new ArgumentException("Audiomack link type does not match the requested tracklist type.");
            }

            return normalizedType switch
            {
                "song" => await LoadSongCollectionBySlugsAsync(link, cancellationToken).ConfigureAwait(false),
                "album" => await audiomackClient.GetAlbumDetailsAsync(link.ArtistSlug, link.Slug, cancellationToken).ConfigureAwait(false),
                _ => await audiomackClient.GetPlaylistDetailsAsync(link.ArtistSlug, link.Slug, cancellationToken).ConfigureAwait(false)
            };
        }

        var trimmedId = id?.Trim() ?? string.Empty;
        if (trimmedId.Length == 0)
        {
            throw new ArgumentException("An Audiomack id or URL is required.");
        }

        return normalizedType switch
        {
            "song" => await LoadSongCollectionByIdAsync(trimmedId, cancellationToken).ConfigureAwait(false),
            "album" => await audiomackClient.GetAlbumByIdAsync(trimmedId, cancellationToken).ConfigureAwait(false),
            _ => await audiomackClient.GetPlaylistByIdAsync(trimmedId, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<AudiomackCollectionDetails?> LoadSongCollectionBySlugsAsync(
        AudiomackLinkInfo link,
        CancellationToken cancellationToken)
    {
        var song = await audiomackClient.GetSongAsync(link.ArtistSlug, link.Slug, cancellationToken).ConfigureAwait(false);
        return song is null ? null : SongCollection(song);
    }

    private async Task<AudiomackCollectionDetails?> LoadSongCollectionByIdAsync(
        string songId,
        CancellationToken cancellationToken)
    {
        var song = await audiomackClient.GetSongByIdAsync(songId, cancellationToken).ConfigureAwait(false);
        return song is null ? null : SongCollection(song);
    }

    private static AudiomackCollectionDetails SongCollection(AudiomackSongCandidate song)
        => new(
            Type: "song",
            Id: song.Id,
            Title: song.Title,
            ArtistName: song.Artist ?? song.UploaderName,
            ArtistSlug: song.ArtistSlug,
            Slug: song.UrlSlug,
            Genre: song.Genre,
            Image: song.ArtworkUrl,
            Url: AudiomackApiClient.BuildCanonicalSongUrl(song),
            Tracks: new[] { song });

    private static object BuildTracklistPayload(string normalizedType, AudiomackCollectionDetails details)
    {
        var isAlbumCollection = normalizedType == "album";
        var fallbackAlbum = isAlbumCollection ? details.Title : null;
        var fallbackAlbumId = isAlbumCollection ? details.Id : null;
        var fallbackAlbumSlug = isAlbumCollection ? details.Slug : null;
        var fallbackAlbumArtist = isAlbumCollection ? details.ArtistName : null;
        return new
        {
            available = true,
            title = details.Title ?? string.Empty,
            creator = new { name = details.ArtistName ?? "Audiomack" },
            cover_big = details.Image ?? string.Empty,
            cover_medium = details.Image ?? string.Empty,
            nb_tracks = details.Tracks.Count,
            source = AudiomackApiClient.SourceName,
            type = normalizedType,
            externalUrl = details.CanonicalUrl ?? string.Empty,
            tracks = details.Tracks.Select((track, index) => TrackItem(track, fallbackAlbum, fallbackAlbumId, fallbackAlbumSlug, fallbackAlbumArtist, index, details.Image)).ToArray()
        };
    }

    private static object SongItem(AudiomackSongCandidate song)
    {
        var artist = song.Artist ?? song.UploaderName ?? string.Empty;
        return new
        {
            id = song.Id ?? string.Empty,
            title = song.Title ?? string.Empty,
            name = song.Title ?? string.Empty,
            artist,
            artists = artist,
            albumName = song.Album ?? string.Empty,
            album = song.Album ?? string.Empty,
            audiomackAlbumId = song.AlbumId ?? string.Empty,
            audiomackAlbumSlug = song.AlbumSlug ?? string.Empty,
            albumArtist = song.AlbumArtist ?? string.Empty,
            coverUrl = song.ArtworkUrl ?? string.Empty,
            image = song.ArtworkUrl ?? string.Empty,
            url = AudiomackApiClient.BuildCanonicalSongUrl(song) ?? string.Empty,
            isrc = song.Isrc ?? string.Empty,
            duration = song.DurationSeconds ?? 0,
            durationMs = song.DurationSeconds is > 0 ? song.DurationSeconds * 1000 : 0,
            genre = song.Genre ?? string.Empty,
            source = AudiomackApiClient.SourceName,
            type = "track"
        };
    }

    private static object PlaylistItem(AudiomackPlaylistCandidate playlist)
        => new
        {
            id = playlist.Id ?? string.Empty,
            title = playlist.Title ?? string.Empty,
            name = playlist.Title ?? string.Empty,
            subtitle = playlist.ArtistName ?? string.Empty,
            artist = playlist.ArtistName ?? string.Empty,
            coverUrl = playlist.Image ?? string.Empty,
            image = playlist.Image ?? string.Empty,
            url = playlist.CanonicalUrl ?? string.Empty,
            genre = playlist.Genre ?? string.Empty,
            trackCount = playlist.TrackCount ?? 0,
            artistSlug = playlist.ArtistSlug ?? string.Empty,
            urlSlug = playlist.UrlSlug ?? string.Empty,
            source = AudiomackApiClient.SourceName,
            type = "playlist"
        };

    private static object TrackItem(
        AudiomackSongCandidate track,
        string? fallbackAlbum,
        string? fallbackAlbumId = null,
        string? fallbackAlbumSlug = null,
        string? fallbackAlbumArtist = null,
        int? position = null,
        string? fallbackCover = null)
    {
        var albumTitle = !string.IsNullOrWhiteSpace(track.Album) ? track.Album : fallbackAlbum ?? string.Empty;
        // Album payloads often carry no per-song artwork; without falling back
        // to the collection image every row renders thumbnail-less, unlike
        // every other source's tracklist.
        var cover = !string.IsNullOrWhiteSpace(track.ArtworkUrl)
            ? track.ArtworkUrl
            : fallbackCover ?? string.Empty;
        var explicitLyrics =
            string.Equals(track.Explicit?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(track.Explicit?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(track.Explicit?.Trim(), "1", StringComparison.Ordinal);
        return new
        {
            id = track.Id ?? string.Empty,
            title = track.Title ?? string.Empty,
            artist = new { name = track.Artist ?? track.UploaderName ?? string.Empty },
            // Audiomack album identity travels under audiomack_* keys: the plain
            // album.id slot is the Deezer album id the client fills in after a
            // Deezer match, and must never be seeded with an Audiomack id.
            album = new
            {
                audiomack_id = track.AlbumId ?? fallbackAlbumId ?? string.Empty,
                audiomack_slug = track.AlbumSlug ?? fallbackAlbumSlug ?? string.Empty,
                audiomack_artist = track.AlbumArtist ?? fallbackAlbumArtist ?? string.Empty,
                title = albumTitle,
                cover_medium = cover,
                cover_big = cover
            },
            link = AudiomackApiClient.BuildCanonicalSongUrl(track) ?? string.Empty,
            isrc = track.Isrc ?? string.Empty,
            explicit_lyrics = explicitLyrics,
            duration = track.DurationSeconds ?? 0,
            // Mirror Deezer album/playlist payloads so the shared tracklist
            // renders the same numbering (album design included) for Audiomack.
            track_position = position is { } p ? p + 1 : 0,
            source = AudiomackApiClient.SourceName
        };
    }

    private async Task<T> GetOrCreateAsync<T>(
        string key,
        TimeSpan ttl,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken,
        bool refresh = false,
        Func<T, bool>? validateResult = null,
        Action? onFetched = null)
    {
        bool IsUsable(T? value) => value is not null && (validateResult is null || validateResult(value));

        cache.TryGetValue(key, out T? observed);
        if (!refresh && IsUsable(observed))
        {
            return observed!;
        }

        // One upstream fetch per cache key even when several tabs or the refresh worker
        // arrive together. A failed refresh leaves the retained snapshot untouched.
        var gate = BrowseRefreshGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may already have refreshed while this one waited for the gate.
            if (cache.TryGetValue(key, out T? current)
                && IsUsable(current)
                && (!refresh || !ReferenceEquals(current, observed)))
            {
                return current!;
            }

            if (current is not null && !IsUsable(current))
            {
                cache.Remove(key);
            }

            var created = await factory(cancellationToken).ConfigureAwait(false);
            if (created is null || !IsUsable(created))
            {
                if (validateResult is not null)
                {
                    throw new InvalidOperationException("Audiomack browse response did not contain usable content.");
                }
                return created;
            }

            onFetched?.Invoke();
            cache.Set(key, created, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl });
            return created;
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<AudiomackSongCandidate>> LoadHomeTrendingAsync(
        string countryCode,
        CancellationToken cancellationToken,
        bool refresh)
    {
        var marketState = AudiomackHomeBrowseRegistry.Track(countryCode);
        try
        {
            return await GetOrCreateAsync(
                $"audiomack:browse:trending:{countryCode}",
                HomeBrowseRetention,
                ct => audiomackClient.GetChartSongsAsync(null, countryCode, 20, ct),
                cancellationToken,
                refresh,
                songs => songs.Count > 0,
                () => marketState.TrendingSchedule.MarkSucceeded(DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            marketState.TrendingSchedule.MarkFailed(DateTimeOffset.UtcNow);
            throw;
        }
    }

    private async Task<IReadOnlyList<AudiomackPlaylistCandidate>> LoadHomePlaylistsAsync(
        string countryCode,
        CancellationToken cancellationToken,
        bool refresh)
    {
        var marketState = AudiomackHomeBrowseRegistry.Track(countryCode);
        try
        {
            return await GetOrCreateAsync(
                $"audiomack:browse:playlists:{countryCode}",
                HomeBrowseRetention,
                ct => audiomackClient.GetChartPlaylistsAsync(null, countryCode, 12, ct),
                cancellationToken,
                refresh,
                playlists => playlists.Count > 0,
                () => marketState.PlaylistsSchedule.MarkSucceeded(DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            marketState.PlaylistsSchedule.MarkFailed(DateTimeOffset.UtcNow);
            throw;
        }
    }

    private async Task<IReadOnlyList<AudiomackHubTile>> LoadHomeCategoriesAsync(
        string countryCode,
        CancellationToken cancellationToken,
        bool refresh)
    {
        var marketState = AudiomackHomeBrowseRegistry.Track(countryCode);
        try
        {
            return await GetOrCreateAsync(
                $"audiomack:browse:hubs:{countryCode}",
                HomeBrowseRetention,
                ct => audiomackClient.GetBrowseHubsAsync(countryCode, ct),
                cancellationToken,
                refresh,
                hubs => hubs.Count > 0,
                () => marketState.CategoriesSchedule.MarkSucceeded(DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            marketState.CategoriesSchedule.MarkFailed(DateTimeOffset.UtcNow);
            throw;
        }
    }

    internal async Task RefreshHomeTrendingAsync(string countryCode, CancellationToken cancellationToken)
        => await LoadHomeTrendingAsync(countryCode, cancellationToken, refresh: true).ConfigureAwait(false);

    internal async Task RefreshHomePlaylistsAsync(string countryCode, CancellationToken cancellationToken)
        => await LoadHomePlaylistsAsync(countryCode, cancellationToken, refresh: true).ConfigureAwait(false);

    internal async Task RefreshHomeCategoriesAsync(string countryCode, CancellationToken cancellationToken)
        => await LoadHomeCategoriesAsync(countryCode, cancellationToken, refresh: true).ConfigureAwait(false);

    private static string? NormalizeQueryValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
