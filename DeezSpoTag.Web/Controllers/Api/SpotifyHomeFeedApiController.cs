using DeezSpoTag.Services.Utils;
using DeezSpoTag.Web.Hubs;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

[ApiController]
[LocalApiAuthorize]
[Route("api/spotify/home-feed")]
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]
public sealed class SpotifyHomeFeedApiController : ControllerBase
{
    private const string ArtistType = "artist";
    private const string AlbumType = "album";
    private const string TrackType = "track";
    private const string PlaylistType = "playlist";
    private const string EpisodeType = "episode";
    private const string ShowType = "show";
    private const string StationType = "station";
    private const string SectionType = "section";
    private const string SectionItemsKey = "sectionItems";
    private const string ItemsKey = "items";
    private const string ContentKey = "content";
    private const string DataKey = "data";
    private const string HomeKey = "home";
    private const string GreetingKey = "greeting";
    private const string TextKey = "text";
    private const string UriKey = "uri";
    private const string IdKey = "id";
    private const string TypeKey = "type";
    private const string NameKey = "name";
    private const string DescriptionKey = "description";
    private const string ArtistsKey = "artists";
    private const string AlbumKey = "album";
    private const string CoverArtKey = "coverArt";
    private const string AlbumOfTrackKey = "albumOfTrack";
    private const string ProfileKey = "profile";
    private const string TitleKey = "title";
    private const string TransformedLabelKey = "transformedLabel";
    private const string CardRepresentationKey = "cardRepresentation";
    private static readonly string[] BrowseRootKeys = ["browseV2", "browse", "browseAll", "browseStart"];
    private const string SubtitleKey = "subtitle";
    private const string TotalKey = "total";
    private const string FollowersKey = "followers";
    private const string TrackCountKey = "trackCount";
    private const string VisualsKey = "visuals";
    private const string AvatarImageKey = "avatarImage";
    private const string ImageKey = "image";
    private const string ImagesKey = "images";
    private const string SectionContainerKey = "sectionContainer";
    private const string SectionsKey = "sections";
    private const string PublicKey = "public";
    private const string CollaborativeKey = "collaborative";
    private const string SpotifySource = "spotify";
    private const string SourcesKey = "sources";
    private const string UrlKey = "url";
    private const string TotalMillisecondsKey = "totalMilliseconds";
    private const string DefaultCacheKey = "default";
    private const string TrendingSongsTitle = "Trending songs";
    private const string PopularRadioTitle = "Popular radio";
    private const string PopularRadiosTitle = "Popular radios";
    private const string MadeForYouTitle = "Made for you";
    private const string FallbackMadeForYouSectionUri = "spotify:section:0JQ5DAUnp4wcj0bCb3wh3S";
    private const string DefaultMusicBrowseCategoryId = "0JQ5DAqbMKFSi39LMRT0Cy";
    private const string FallbackPopularRadioSectionUri = "spotify:section:0JQ5DAnM3wGh0gz1MXnu4h";
    private const string ErrorBrowseDisabled = "Spotify browse disabled.";
    private const string ErrorCategoryIdRequired = "Category id is required.";
    private const string ErrorCategoryPlaylistsUnavailable = "Spotify category playlists unavailable.";
    private const int BrowseCategoryFullPageLimit = 50;
    private const int BrowseCategoryFullMaxItems = 500;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly bool SpotifyBrowseEnabled = ReadSpotifyBrowseEnabled();
    private static readonly HashSet<string> SupportedHomeItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ArtistType,
        AlbumType,
        TrackType,
        PlaylistType,
        StationType,
        EpisodeType,
        ShowType
    };
    private const string TrendingSongsSectionUri = "spotify:section:0JQ5DB5E8N831KzFzsBBQ2";
    private readonly SpotifyPathfinderMetadataClient _pathfinderClient;
    private readonly DeezSpoTag.Services.Settings.ISettingsService _settingsService;
    private readonly SpotifyBlobService _blobService;
    private readonly PlatformAuthService _platformAuthService;
    private readonly SpotifyUserAuthStore _userAuthStore;
    private readonly ISpotifyUserContextAccessor _userContext;
    private readonly IHubContext<CrossDeviceSyncHub>? _updateHub;
    private readonly ILogger<SpotifyHomeFeedApiController> _logger;
    private readonly IWebHostEnvironment _hostEnvironment;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Stamp, object Item)> BrowseCategoryCache
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Stamp, IReadOnlyList<object> Items, int Total)> BrowseCategoryPlaylistsCache
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object BrowseCategoriesLock = new();
    private static (DateTimeOffset Stamp, List<object> Categories)? BrowseCategoriesCache;
    private static readonly object FeedCacheLock = new();
    private static readonly object TrendingBackfillLock = new();
    private static readonly TimeSpan TrendingBackfillCooldown = TimeSpan.FromMinutes(5);
    private static DateTimeOffset TrendingBackfillRetryAfterUtc = DateTimeOffset.MinValue;
    private static readonly Dictionary<string, (DateTimeOffset Stamp, string Greeting, List<object> Sections)> HomeFeedCache
        = new(StringComparer.OrdinalIgnoreCase);
    // Refresh/backfill coordinators are keyed by the resolved (user/account) cache key so page
    // requests and the scheduled worker share one refresh per account without ever borrowing
    // another account's context.
    private static readonly ConcurrentDictionary<string, HomeFeedRefreshCoordinator> HomeFeedRefreshCoordinators
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TrendingBackfillCoordinator> TrendingBackfillCoordinators
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SupplementalCoordinator> SupplementalCoordinators
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly CancellationTokenSource SupplementalShutdownSource = new();
    internal static CancellationToken SupplementalShutdownToken => SupplementalShutdownSource.Token;
    internal static void CancelSupplementalWorkOnShutdown()
    {
        try
        {
            SupplementalShutdownSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Shutdown already disposed the source; no background work can remain.
        }
    }
    private static readonly object PopularRadioCacheLock = new();
    private static (DateTimeOffset Stamp, object Section)? PopularRadioSectionCache;
    private static readonly TimeSpan DefaultHomeFeedCacheTtl = TimeSpan.FromMinutes(15);
    private const int PersistedHomeFeedFormatVersion = 1;
    private const string PersistedHomeFeedFilePrefix = "home-feed-persisted-";
    private static readonly JsonSerializerOptions PersistedHomeFeedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    private static volatile bool PersistedHomeFeedEnabled = true;
    private static readonly TimeSpan PopularRadioCacheTtl = TimeSpan.FromMinutes(20);
    private static readonly string[] PersonalSectionKeywords =
    {
        "favorites", "favourites", "liked songs", "your top playlists", "your top playlist",
        "your playlists", "loved tracks", "your library", "your episodes", "your shows"
    };
    private static readonly string[] PersonalItemKeywords =
    {
        "liked songs", "loved tracks", "favorites", "favourites", "your library",
        "your top playlists", "your top playlist", "your playlist", "your playlists",
        "your episodes", "your shows", "my playlist", "my playlists"
    };
    private static string ReplaceWithTimeout(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
        => Regex.Replace(input, pattern, replacement, options, RegexTimeout);

    private sealed record HomeFeedSelection(
        bool Success,
        string Greeting,
        List<object> Sections,
        int WebplayerCount,
        int FallbackCount,
        JsonDocument? WebplayerDocument,
        DateTimeOffset AssembledAt);

    private sealed class HomeFeedRefreshCoordinator
    {
        public Task<HomeFeedSelection>? RefreshTask { get; set; }
    }

    private sealed class TrendingBackfillCoordinator
    {
        public Task? BackfillTask { get; set; }
    }

    private sealed class SupplementalCoordinator
    {
        public Task? Task { get; set; }
    }

    // Property names intentionally match the reflection-based section/item readers below so a
    // restored feed can be fed through the exact same mapping pipeline as a freshly built one.
    private sealed class PersistedHomeFeedEnvelope
    {
        public int Version { get; set; }
        public string CacheKey { get; set; } = string.Empty;
        public DateTimeOffset FetchedAtUtc { get; set; }
        public string Greeting { get; set; } = string.Empty;
        public List<PersistedHomeSection> Sections { get; set; } = new();
    }

    private sealed class PersistedHomeSection
    {
        public string title { get; set; } = string.Empty;
        public string uri { get; set; } = string.Empty;
        public string layout { get; set; } = "row";
        public string pagePath { get; set; } = string.Empty;
        public bool hasMore { get; set; }
        public bool preserveAllItems { get; set; }
        public List<PersistedHomeItem> items { get; set; } = new();
    }

    private sealed class PersistedHomeItem
    {
        public string source { get; set; } = SpotifySource;
        public string id { get; set; } = string.Empty;
        public string uri { get; set; } = string.Empty;
        public string type { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public string? artists { get; set; }
        public string? subtitle { get; set; }
        public string? description { get; set; }
        public string? coverUrl { get; set; }
        public string? albumName { get; set; }
        public int? durationMs { get; set; }
        public string? sourceUrl { get; set; }
        public string? isrc { get; set; }
        public string? deezerId { get; set; }
        public int? trackCount { get; set; }
        public int? followers { get; set; }
        public bool? @public { get; set; }
        public bool collaborative { get; set; }
        public string? image { get; set; }
    }

    private sealed record BrowseCategoryPlaylistsResult(
        bool Success,
        IReadOnlyList<object> Items,
        int Total,
        bool Cached,
        bool ContainsFullList = false,
        string? Error = null);

    private sealed record TrendingBrowseCandidate(string? Id, string? Uri, string Name);

    private sealed record HomeItemIdentity(string ItemType, string ItemId, string Uri);

    private sealed record HomeItemMetadata(
        string? CoverUrl = null,
        string? Artists = null,
        string? Description = null,
        string? AlbumId = null,
        string? AlbumName = null,
        int? DurationMs = null,
        int? TrackCount = null,
        int? Followers = null,
        bool? IsPublic = null,
        bool? Collaborative = null);

    private static bool ReadSpotifyBrowseEnabled()
    {
        var value = Environment.GetEnvironmentVariable("DEEZSPOTAG_SPOTIFY_BROWSE_ENABLED");
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public SpotifyHomeFeedApiController(
        SpotifyHomeFeedCollaborators collaborators,
        ILogger<SpotifyHomeFeedApiController> logger,
        IWebHostEnvironment hostEnvironment,
        IHubContext<CrossDeviceSyncHub>? updateHub)
    {
        _pathfinderClient = collaborators.PathfinderClient;
        _settingsService = collaborators.SettingsService;
        _blobService = collaborators.BlobService;
        _platformAuthService = collaborators.PlatformAuthService;
        _userAuthStore = collaborators.UserAuthStore;
        _userContext = collaborators.UserContextAccessor;
        _updateHub = updateHub;
        _logger = logger;
        _hostEnvironment = hostEnvironment;
    }

    [HttpGet]
    public async Task<IActionResult> GetHomeFeed([FromQuery] string? timeZone, [FromQuery] bool debug, CancellationToken cancellationToken = default)
    {
        try
        {
            var requestSw = Stopwatch.StartNew();
            _logger.LogInformation("Spotify home feed requested. tz=TimeZone");
            var authSw = Stopwatch.StartNew();
            var cacheKey = await ResolveHomeFeedCacheKeyAsync();
            LogFeedStage("account-context", authSw, "success", 1);
            var settings = _settingsService.LoadSettings();
            PersistedHomeFeedEnabled = settings.SpotifyHomeFeedCacheEnabled;
            var restoreSw = Stopwatch.StartNew();
            var restored = settings.SpotifyHomeFeedCacheEnabled && RestoreHomeFeedIntoMemory(cacheKey);
            LogFeedStage("cache-restore", restoreSw, restored ? "success" : "miss", restored ? 1 : 0);
            var cacheTtl = ResolveHomeFeedCacheTtl(settings);
            if (settings.SpotifyHomeFeedCacheEnabled &&
                TryGetFreshHomeFeedCache(cacheKey, cacheTtl, out var cachedFeed))
            {
                var cachedSections = ServeCachedHomeFeed(cacheKey, cachedFeed);
                LogFeedStage("initial-response", requestSw, "cached", cachedSections.Count);
                return Ok(new
                {
                    success = true,
                    greeting = cachedFeed.Greeting,
                    sections = cachedSections,
                    cached = true,
                    accountKey = cacheKey
                });
            }
            if (ShouldServeStaleWhileRefreshing(settings, cacheKey, out var staleFeed))
            {
                _ = CoordinateHomeFeedRefreshAsync(cacheKey, timeZone, settings.SpotifyHomeFeedCacheEnabled, CancellationToken.None);
                var staleSections = ServeCachedHomeFeed(cacheKey, staleFeed);
                LogFeedStage("initial-response", requestSw, "stale", staleSections.Count);
                return Ok(new
                {
                    success = true,
                    greeting = staleFeed.Greeting,
                    sections = staleSections,
                    cached = true,
                    stale = true,
                    accountKey = cacheKey
                });
            }
            var homeFeed = await CoordinateHomeFeedRefreshAsync(cacheKey, timeZone, settings.SpotifyHomeFeedCacheEnabled, cancellationToken);
            var finalSections = homeFeed.Sections;
            var greeting = homeFeed.Greeting;
            var success = finalSections.Count > 0;

            if (settings.SpotifyHomeFeedCacheEnabled && success)
            {
                StoreHomeFeedCache(cacheKey, greeting, finalSections);
            }

            LogFeedStage("initial-response", requestSw, success ? "success" : "empty", finalSections.Count);
            var response = new
            {
                success,
                greeting,
                sections = finalSections,
                accountKey = cacheKey,
                warning = success ? null : "Spotify web-player auth unavailable or returned empty feed.",
                diagnostics = debug && homeFeed.WebplayerDocument != null ? BuildHomeFeedDiagnostics(homeFeed.WebplayerDocument) : null,
                sectionDiagnostics = debug
                    ? BuildHomeFeedSectionDiagnostics(homeFeed, finalSections)
                    : null,
                authDiagnostics = _hostEnvironment.IsDevelopment()
                    ? await BuildHomeFeedAuthDiagnosticsAsync(cancellationToken)
                    : null
            };

            return Ok(response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify home feed fetch failed.");
            return StatusCode(502, new { success = false, error = "Spotify home feed failed." });
        }
    }

    [HttpGet("sections")]
    public async Task<IActionResult> GetHomeFeedSections([FromQuery] string? timeZone, CancellationToken cancellationToken = default, [FromQuery] bool refresh = false)
    {
        try
        {
            var requestSw = Stopwatch.StartNew();
            var authSw = Stopwatch.StartNew();
            var cacheKey = await ResolveHomeFeedCacheKeyAsync();
            LogFeedStage("account-context", authSw, "success", 1);
            var settings = _settingsService.LoadSettings();
            PersistedHomeFeedEnabled = settings.SpotifyHomeFeedCacheEnabled;
            var restoreSw = Stopwatch.StartNew();
            var restored = settings.SpotifyHomeFeedCacheEnabled && RestoreHomeFeedIntoMemory(cacheKey);
            LogFeedStage("cache-restore", restoreSw, restored ? "success" : "miss", restored ? 1 : 0);
            if (!refresh && settings.SpotifyHomeFeedCacheEnabled &&
                TryGetFreshHomeFeedCache(cacheKey, ResolveHomeFeedCacheTtl(settings), out var cachedFeed))
            {
                var cachedSections = ServeCachedHomeFeed(cacheKey, cachedFeed);
                var mapped = await MapHomeSectionsAsync(cachedSections, cancellationToken);
                LogFeedStage("initial-response", requestSw, "cached", mapped.Count);
                return Ok(new { success = mapped.Count > 0, sections = mapped, cached = true, accountKey = cacheKey });
            }
            if (!refresh && ShouldServeStaleWhileRefreshing(settings, cacheKey, out var staleFeed))
            {
                _ = CoordinateHomeFeedRefreshAsync(cacheKey, timeZone, settings.SpotifyHomeFeedCacheEnabled, CancellationToken.None);
                var mappedStale = await MapHomeSectionsAsync(ServeCachedHomeFeed(cacheKey, staleFeed), cancellationToken);
                LogFeedStage("initial-response", requestSw, "stale", mappedStale.Count);
                return Ok(new { success = mappedStale.Count > 0, sections = mappedStale, cached = true, stale = true, accountKey = cacheKey });
            }

            var homeFeed = await CoordinateHomeFeedRefreshAsync(cacheKey, timeZone, settings.SpotifyHomeFeedCacheEnabled, cancellationToken);
            var sections = homeFeed.Sections;
            if (!homeFeed.Success || sections.Count == 0)
            {
                // Explicit revalidation must not clear useful content: fall back to the last
                // successful feed while the browser waits for a replacement to succeed.
                if (TryGetHomeFeedCache(cacheKey, out var fallback))
                {
                    var mappedFallback = await MapHomeSectionsAsync(fallback.Sections, cancellationToken);
                    LogFeedStage("initial-response", requestSw, "fallback", mappedFallback.Count);
                    return Ok(new { success = mappedFallback.Count > 0, sections = mappedFallback, cached = true, stale = true, accountKey = cacheKey });
                }
            }

            var mappedSections = await MapHomeSectionsAsync(sections, cancellationToken);
            LogFeedStage("initial-response", requestSw, homeFeed.Success ? "success" : "empty", mappedSections.Count);
            return Ok(new { success = mappedSections.Count > 0, sections = mappedSections, accountKey = cacheKey });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify home sections mapping failed.");
            return StatusCode(502, new { success = false, error = "Spotify home sections failed." });
        }
    }

    [HttpPost("cache/clear")]
    public IActionResult ClearHomeFeedCache()
    {
        ClearRuntimeAndPersistedCaches();

        return Ok(new { success = true });
    }

    [HttpPost("clear-cache")]
    public IActionResult ClearHomeFeedCacheLegacy()
        => ClearHomeFeedCache();

    public static void ClearRuntimeAndPersistedCaches()
    {
        lock (FeedCacheLock)
        {
            HomeFeedCache.Clear();
        }

        HomeFeedRefreshCoordinators.Clear();
        TrendingBackfillCoordinators.Clear();

        BrowseCategoryCache.Clear();
        BrowseCategoryPlaylistsCache.Clear();
        lock (BrowseCategoriesLock)
        {
            BrowseCategoriesCache = null;
        }

        TryDeleteHomeFeedCache();
        TryDeleteBrowseCategoriesCache();
        lock (PopularRadioCacheLock)
        {
            PopularRadioSectionCache = null;
        }
    }

    private static void StoreBrowseCategoriesCache(List<object> categories)
    {
        lock (BrowseCategoriesLock)
        {
            BrowseCategoriesCache = (DateTimeOffset.UtcNow, categories);
        }
    }

    [HttpGet("browse")]
    public async Task<IActionResult> GetBrowseCategories([FromQuery] bool refresh = false, [FromQuery] bool debug = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SpotifyBrowseEnabled)
            {
                return StatusCode(404, new { success = false, error = ErrorBrowseDisabled });
            }

            var settings = _settingsService.LoadSettings();
            var browseCacheTtl = TimeSpan.FromMinutes(Math.Clamp(settings.SpotifyBrowseCacheMinutes, 1, 1440));
            _logger.LogInformation("Spotify browse categories requested.");
            if (!refresh && TryGetFreshBrowseCategoriesCache(browseCacheTtl, out var cachedCategories))
            {
                return Ok(new { success = true, categories = cachedCategories });
            }

            var doc = await _pathfinderClient.FetchBrowseAllWithBlobAsync(cancellationToken);
            if (doc is null)
            {
                return Ok(BuildUnavailableBrowseCategoriesResponse(debug));
            }

            var parsed = ParseBrowseCategories(doc);
            var categories = MapBrowseCategories(parsed);

            StoreBrowseCategoriesCache(categories);
            if (debug)
            {
                return Ok(BuildBrowseCategoriesDebugResponse(categories, doc));
            }
            return Ok(new { success = true, categories });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify browse categories fetch failed.");
            return Ok(BuildBrowseCategoriesErrorResponse(ex, debug));
        }
    }

    private static object BuildUnavailableBrowseCategoriesResponse(bool debug)
    {
        return debug
            ? new
            {
                success = false,
                error = "Spotify browse categories unavailable.",
                categories = Array.Empty<object>(),
                debug = "pathfinder=unavailable"
            }
            : new { success = false, error = "Spotify browse categories unavailable.", categories = Array.Empty<object>() };
    }

    private static List<object> MapBrowseCategories(IEnumerable<object> parsed)
    {
        return parsed.Select(MapBrowseCategory).ToList();
    }

    private static object MapBrowseCategory(object category)
    {
        var type = category.GetType();
        return new
        {
            id = type.GetProperty("id")?.GetValue(category),
            uri = type.GetProperty("uri")?.GetValue(category),
            name = type.GetProperty("name")?.GetValue(category),
            image_url = type.GetProperty("imageUrl")?.GetValue(category),
            background_color = type.GetProperty("backgroundColor")?.GetValue(category),
            section = type.GetProperty("section")?.GetValue(category)
        };
    }

    private static object BuildBrowseCategoriesDebugResponse(List<object> categories, JsonDocument doc)
    {
        return new
        {
            success = true,
            categories,
            debug = new
            {
                categoryCount = categories.Count,
                shape = BuildBrowseShapeSummary(doc),
                diagnostics = BuildBrowseDiagnostics(doc)
            }
        };
    }

    private static object BuildBrowseCategoriesErrorResponse(Exception ex, bool debug)
    {
        return debug
            ? new { success = false, error = ex.Message, categories = Array.Empty<object>(), debug = ex.ToString() }
            : new { success = false, error = ex.Message, categories = Array.Empty<object>() };
    }

    [HttpGet("browse/resolve")]
    public async Task<IActionResult> ResolveBrowseCategory([FromQuery] string? id, [FromQuery] string? uri, [FromQuery] bool refresh = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SpotifyBrowseEnabled)
            {
                return StatusCode(404, new { success = false, error = ErrorBrowseDisabled });
            }

            var settings = _settingsService.LoadSettings();
            var browseCacheTtl = TimeSpan.FromMinutes(Math.Clamp(settings.SpotifyBrowseCacheMinutes, 1, 1440));
            var categoryId = ResolveBrowseCategoryId(id, uri);
            if (string.IsNullOrWhiteSpace(categoryId))
            {
                return BadRequest(new { success = false, error = ErrorCategoryIdRequired });
            }

            var now = DateTimeOffset.UtcNow;
            if (!refresh && BrowseCategoryCache.TryGetValue(categoryId, out var cached) &&
                now - cached.Stamp <= browseCacheTtl)
            {
                return Ok(new { success = true, item = cached.Item, cached = true });
            }

            var pageUri = BuildBrowsePageUri(categoryId, uri);
            if (string.IsNullOrWhiteSpace(pageUri))
            {
                return Ok(new { success = false, error = "Spotify browse category unavailable." });
            }

            var pageDoc = await _pathfinderClient.FetchBrowsePageWithBlobAsync(pageUri, 0, 10, 0, 10, cancellationToken);
            if (pageDoc is null)
            {
                return Ok(new { success = false, error = "Spotify browse category unavailable." });
            }

            var (playlistDoc, _) = await FetchFirstPlaylistSectionAsync(pageDoc, 0, 1, cancellationToken);
            if (playlistDoc is null)
            {
                return Ok(new { success = false, error = ErrorCategoryPlaylistsUnavailable });
            }

            var items = ParseBrowsePlaylistItems(playlistDoc);
            if (items.Count == 0)
            {
                return Ok(new { success = false, error = "No playlists available for this category." });
            }

            var item = items[0];
            BrowseCategoryCache[categoryId] = (DateTimeOffset.UtcNow, item);
            return Ok(new { success = true, item });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify browse category resolve failed.");
            return StatusCode(502, new { success = false, error = "Spotify browse category resolve failed." });
        }
    }

    [HttpGet("browse/category")]
    public async Task<IActionResult> GetBrowseCategory(
        [FromQuery] string? categoryId,
        [FromQuery] string? uri,
        [FromQuery] bool refresh = false,
        [FromQuery] bool all = false,
        [FromQuery] int offset = 0,
        [FromQuery] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SpotifyBrowseEnabled)
            {
                return StatusCode(404, new { success = false, error = ErrorBrowseDisabled });
            }

            var settings = _settingsService.LoadSettings();
            var browseCacheTtl = TimeSpan.FromMinutes(Math.Clamp(settings.SpotifyBrowseCacheMinutes, 1, 1440));
            var resolvedId = ResolveBrowseCategoryId(categoryId, uri);
            if (string.IsNullOrWhiteSpace(resolvedId))
            {
                return BadRequest(new { success = false, error = ErrorCategoryIdRequired });
            }

            if (!refresh && TryGetFreshBrowseCategoryPlaylistsCache(resolvedId, browseCacheTtl, out var cachedPlaylists))
            {
                return Ok(BuildCachedBrowseCategoryResponse(cachedPlaylists.Items, cachedPlaylists.Total, all, offset, limit));
            }

            offset = Math.Max(offset, 0);
            limit = all ? BrowseCategoryFullPageLimit : Math.Clamp(limit, 1, BrowseCategoryFullPageLimit);
            var result = all
                ? await FetchAllBrowseCategoryPlaylistsAsync(resolvedId, uri, cancellationToken)
                : await FetchBrowseCategoryPlaylistsAsync(resolvedId, uri, offset, limit, cancellationToken);
            if (!result.Success)
            {
                return Ok(new { success = false, error = result.Error ?? ErrorCategoryPlaylistsUnavailable });
            }

            if (offset == 0 && result.Items.Count > 0)
            {
                BrowseCategoryCache[resolvedId] = (DateTimeOffset.UtcNow, result.Items[0]);
            }

            return Ok(BuildBrowseCategoryResponse(result, all, offset, limit, result.Cached));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify browse category fetch failed.");
            return StatusCode(502, new { success = false, error = "Spotify browse category failed." });
        }
    }

    private static IReadOnlyList<object> ResolveBrowseItems(
        BrowseCategoryPlaylistsResult result,
        bool all,
        int offset,
        int limit)
    {
        if (!result.ContainsFullList)
        {
            return result.Items;
        }

        return all
            ? result.Items.ToList()
            : result.Items.Skip(offset).Take(limit).ToList();
    }

    private static object BuildBrowseCategoryResponse(
        BrowseCategoryPlaylistsResult result,
        bool all,
        int offset,
        int limit,
        bool cached)
    {
        var items = ResolveBrowseItems(result, all, offset, limit);
        return new
        {
            success = true,
            items,
            offset = all ? 0 : offset,
            limit = all ? items.Count : limit,
            total = result.Total,
            cached
        };
    }

    private static object BuildCachedBrowseCategoryResponse(
        IReadOnlyList<object> cachedItems,
        int total,
        bool all,
        int offset,
        int limit)
    {
        var items = all
            ? cachedItems.ToList()
            : cachedItems.Skip(offset).Take(limit).ToList();
        return new
        {
            success = true,
            items,
            offset = all ? 0 : offset,
            limit = all ? items.Count : limit,
            total,
            cached = true
        };
    }

    public sealed record SpotifyBrowseBatchRequest(
        IReadOnlyList<string> CategoryIds,
        int Limit = 20,
        int BatchSize = 3,
        int DelayMs = 1200,
        bool Refresh = false);

    [HttpPost("browse/batch")]
    public async Task<IActionResult> GetBrowseCategoriesBatch(
        [FromBody] SpotifyBrowseBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SpotifyBrowseEnabled)
            {
                return StatusCode(404, new { success = false, error = ErrorBrowseDisabled });
            }

            if (request?.CategoryIds == null || request.CategoryIds.Count == 0)
            {
                return BadRequest(new { success = false, error = "Category ids are required." });
            }

            var settings = _settingsService.LoadSettings();
            var browseCacheTtl = TimeSpan.FromMinutes(Math.Clamp(settings.SpotifyBrowseCacheMinutes, 1, 1440));
            var limit = Math.Clamp(request.Limit, 1, 50);
            var batchSize = Math.Clamp(request.BatchSize, 1, 10);
            var delayMs = Math.Clamp(request.DelayMs, 0, 5000);

            var now = DateTimeOffset.UtcNow;
            var results = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var ids = request.CategoryIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (var i = 0; i < ids.Count; i += batchSize)
            {
                var batch = ids.Skip(i).Take(batchSize).ToList();
                foreach (var id in batch)
                {
                    var result = await ResolveBrowseBatchCategoryAsync(id, request.Refresh, browseCacheTtl, now, limit, cancellationToken);
                    results[id] = result;
                }

                if (delayMs > 0 && i + batchSize < ids.Count)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }
            }

            return Ok(new { success = true, results });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify browse batch fetch failed.");
            return StatusCode(502, new { success = false, error = "Spotify browse batch failed." });
        }
    }

    public static bool HasCachedHomeFeed()
    {
        lock (FeedCacheLock)
        {
            return HomeFeedCache.Count > 0;
        }
    }

    private static bool TryGetFreshHomeFeedCache(
        string cacheKey,
        TimeSpan maxAge,
        out (DateTimeOffset Stamp, string Greeting, List<object> Sections) cache)
    {
        lock (FeedCacheLock)
        {
            if (HomeFeedCache.TryGetValue(cacheKey, out cache) &&
                DateTimeOffset.UtcNow - cache.Stamp <= maxAge)
            {
                return true;
            }
        }

        cache = default;
        return false;
    }

    private static TimeSpan ResolveHomeFeedCacheTtl(DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings)
    {
        if (!settings.SpotifyHomeFeedAutoRefreshEnabled)
        {
            return DefaultHomeFeedCacheTtl;
        }

        var refreshHours = Math.Clamp(settings.SpotifyHomeFeedAutoRefreshHours, 2, 24);
        return TimeSpan.FromHours(refreshHours) + TimeSpan.FromMinutes(15);
    }

    private static void StoreHomeFeedCache(
        string cacheKey,
        string? greeting,
        List<object> sections)
        => StoreHomeFeedCache(cacheKey, greeting, sections, DateTimeOffset.UtcNow);

    private static void StoreHomeFeedCache(
        string cacheKey,
        string? greeting,
        List<object> sections,
        DateTimeOffset stamp)
    {
        var normalizedGreeting = greeting ?? string.Empty;
        lock (FeedCacheLock)
        {
            HomeFeedCache[cacheKey] = (stamp, normalizedGreeting, sections);
        }

        PersistHomeFeed(cacheKey, stamp, normalizedGreeting, sections);
    }

    private static bool RestoreHomeFeedIntoMemory(string cacheKey)
    {
        if (!TryRestorePersistedHomeFeed(cacheKey, out var restored))
        {
            return false;
        }

        lock (FeedCacheLock)
        {
            if (!HomeFeedCache.ContainsKey(cacheKey))
            {
                HomeFeedCache[cacheKey] = restored;
            }
        }

        return true;
    }

    private static string ResolvePersistedHomeFeedPath(string cacheKey)
    {
        var directory = Path.Join(ResolveHomeFeedCacheRoot(), SpotifySource);
        return Path.Join(directory, PersistedHomeFeedFilePrefix + SpotifyHomeFeedCacheKey.Sanitize("default", cacheKey) + ".json");
    }

    private static bool TryRestorePersistedHomeFeed(
        string cacheKey,
        out (DateTimeOffset Stamp, string Greeting, List<object> Sections) feed)
    {
        feed = default;
        try
        {
            var path = ResolvePersistedHomeFeedPath(cacheKey);
            if (!System.IO.File.Exists(path))
            {
                return false;
            }

            var envelope = JsonSerializer.Deserialize<PersistedHomeFeedEnvelope>(
                System.IO.File.ReadAllText(path), PersistedHomeFeedJsonOptions);
            if (envelope is null
                || envelope.Version != PersistedHomeFeedFormatVersion
                || !string.Equals(envelope.CacheKey, cacheKey, StringComparison.Ordinal)
                || envelope.Sections is null
                || envelope.Sections.Count == 0)
            {
                return false;
            }

            var sections = envelope.Sections.Cast<object>().ToList();
            feed = (envelope.FetchedAtUtc, envelope.Greeting ?? string.Empty, sections);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static void PersistHomeFeed(
        string cacheKey,
        DateTimeOffset stamp,
        string greeting,
        IEnumerable<object> sections)
    {
        if (!PersistedHomeFeedEnabled)
        {
            return;
        }

        try
        {
            var envelope = new PersistedHomeFeedEnvelope
            {
                Version = PersistedHomeFeedFormatVersion,
                CacheKey = cacheKey,
                FetchedAtUtc = stamp,
                Greeting = greeting ?? string.Empty,
                Sections = sections.Select(ToPersistedSection)
                    .Where(section => section.items.Count > 0)
                    .ToList()
            };
            if (envelope.Sections.Count == 0)
            {
                return;
            }

            var path = ResolvePersistedHomeFeedPath(cacheKey);
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(envelope, PersistedHomeFeedJsonOptions);
            var temp = Path.Join(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                System.IO.File.WriteAllText(temp, json, new UTF8Encoding(false));
                System.IO.File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (System.IO.File.Exists(temp))
                {
                    System.IO.File.Delete(temp);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Persistence is best-effort: a corrupt or unwritable cache must never fail a request.
        }
    }

    private static PersistedHomeSection ToPersistedSection(object section)
    {
        var items = TryGetAnonymousItems(section) ?? new List<object>();
        return new PersistedHomeSection
        {
            title = TryGetAnonymousTitle(section) ?? string.Empty,
            uri = TryGetAnonymousUri(section) ?? string.Empty,
            layout = TryGetAnonymousString(section, "layout") ?? "row",
            pagePath = TryGetAnonymousString(section, "pagePath") ?? string.Empty,
            hasMore = TryGetAnonymousBool(section, "hasMore") ?? false,
            preserveAllItems = TryGetAnonymousBool(section, "__preserveAllItems") == true
                               || TryGetAnonymousBool(section, "preserveAllItems") == true,
            items = items.Select(ToPersistedItem).Where(item => !string.IsNullOrWhiteSpace(item.name)).ToList()
        };
    }

    private static PersistedHomeItem ToPersistedItem(object item)
        => new()
        {
            source = TryGetAnonymousString(item, "source") ?? SpotifySource,
            id = TryGetAnonymousString(item, IdKey) ?? string.Empty,
            uri = TryGetAnonymousString(item, UriKey) ?? string.Empty,
            type = TryGetAnonymousString(item, TypeKey) ?? string.Empty,
            name = TryGetAnonymousString(item, NameKey) ?? TryGetAnonymousString(item, TitleKey) ?? string.Empty,
            artists = TryGetAnonymousString(item, ArtistsKey),
            subtitle = TryGetAnonymousString(item, SubtitleKey),
            description = TryGetAnonymousString(item, DescriptionKey),
            coverUrl = TryGetAnonymousString(item, "coverUrl"),
            albumName = TryGetAnonymousString(item, "albumName"),
            durationMs = TryGetAnonymousInt(item, "durationMs"),
            sourceUrl = TryGetAnonymousString(item, "sourceUrl"),
            isrc = TryGetAnonymousString(item, "isrc"),
            deezerId = TryGetAnonymousString(item, "deezerId"),
            trackCount = TryGetAnonymousInt(item, TrackCountKey),
            followers = TryGetAnonymousInt(item, FollowersKey),
            @public = TryGetAnonymousBool(item, PublicKey),
            collaborative = TryGetAnonymousBool(item, CollaborativeKey) ?? false,
            image = TryGetAnonymousString(item, "image")
        };

    private static object BuildHomeFeedSectionDiagnostics(HomeFeedSelection homeFeed, List<object> finalSections)
    {
        return new
        {
            webplayerCount = homeFeed.WebplayerCount,
            pathfinderCount = 0,
            finalCount = finalSections.Count,
            fallbackCount = homeFeed.FallbackCount,
            pathfinderEnabled = false,
            webplayerTitles = ExtractSectionTitles(homeFeed.WebplayerCount > 0 ? homeFeed.Sections : Array.Empty<object>()),
            pathfinderTitles = Array.Empty<string>(),
            finalTitles = ExtractSectionTitles(finalSections),
            webplayerDuplicates = FindDuplicateTitles(homeFeed.WebplayerCount > 0 ? homeFeed.Sections : Array.Empty<object>()),
            pathfinderDuplicates = Array.Empty<string>(),
            fallbackDuplicates = Array.Empty<string>(),
            webplayerSummary = SummarizeSections(homeFeed.WebplayerCount > 0 ? homeFeed.Sections : Array.Empty<object>(), "webplayer"),
            pathfinderSummary = Array.Empty<object>(),
            fallbackSummary = Array.Empty<object>(),
            finalSummary = SummarizeSections(finalSections, "final")
        };
    }

    private static bool TryGetFreshBrowseCategoriesCache(TimeSpan ttl, out List<object> categories)
    {
        lock (BrowseCategoriesLock)
        {
            if (BrowseCategoriesCache.HasValue &&
                DateTimeOffset.UtcNow - BrowseCategoriesCache.Value.Stamp <= ttl)
            {
                categories = BrowseCategoriesCache.Value.Categories;
                return true;
            }
        }

        categories = new List<object>();
        return false;
    }

    private static bool TryGetFreshBrowseCategoryPlaylistsCache(
        string categoryId,
        TimeSpan ttl,
        out (DateTimeOffset Stamp, IReadOnlyList<object> Items, int Total) cache)
    {
        if (BrowseCategoryPlaylistsCache.TryGetValue(categoryId, out cache) &&
            DateTimeOffset.UtcNow - cache.Stamp <= ttl)
        {
            return true;
        }

        cache = default;
        return false;
    }

    private async Task<BrowseCategoryPlaylistsResult> FetchBrowseCategoryPlaylistsAsync(
        string categoryId,
        string? uri,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        var pageUri = BuildBrowsePageUri(categoryId, uri);
        if (string.IsNullOrWhiteSpace(pageUri))
        {
            return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
        }

        var pageDoc = await _pathfinderClient.FetchBrowsePageWithBlobAsync(pageUri, 0, 20, 0, 20, cancellationToken);
        if (pageDoc is null)
        {
            return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
        }

        var (playlistDoc, containsFullList) = await FetchFirstPlaylistSectionAsync(pageDoc, offset, limit, cancellationToken);
        if (playlistDoc is null)
        {
            return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
        }

        var items = DeduplicateBrowseItems(ParseBrowsePlaylistItems(playlistDoc));
        var total = containsFullList
            ? items.Count
            : (TryGetBrowseTotal(playlistDoc.RootElement) ?? items.Count);

        if (containsFullList)
        {
            BrowseCategoryPlaylistsCache[categoryId] = (DateTimeOffset.UtcNow, items, total);
        }

        return new BrowseCategoryPlaylistsResult(true, items, total, false, containsFullList);
    }

    private async Task<BrowseCategoryPlaylistsResult> FetchAllBrowseCategoryPlaylistsAsync(
        string categoryId,
        string? uri,
        CancellationToken cancellationToken)
    {
        var pageUri = BuildBrowsePageUri(categoryId, uri);
        if (string.IsNullOrWhiteSpace(pageUri))
        {
            return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
        }

        var pageDoc = await _pathfinderClient.FetchBrowsePageWithBlobAsync(
            pageUri,
            0,
            BrowseCategoryFullPageLimit,
            0,
            BrowseCategoryFullPageLimit,
            cancellationToken);
        if (pageDoc is null)
        {
            return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
        }

        var directItems = DeduplicateBrowseItems(ParseBrowsePlaylistItems(pageDoc));
        if (directItems.Count > 0)
        {
            var directTotal = Math.Max(TryGetBrowseTotal(pageDoc.RootElement) ?? directItems.Count, directItems.Count);
            if (directItems.Count >= directTotal)
            {
                BrowseCategoryPlaylistsCache[categoryId] = (DateTimeOffset.UtcNow, directItems, directTotal);
                return new BrowseCategoryPlaylistsResult(true, directItems, directTotal, false, true);
            }
        }

        var sectionUris = FindUrisByPrefix(pageDoc.RootElement, "spotify:section:");
        foreach (var sectionUri in sectionUris)
        {
            var fetched = await FetchBrowseSectionPlaylistPagesAsync(
                sectionUri,
                BrowseCategoryFullPageLimit,
                BrowseCategoryFullMaxItems,
                cancellationToken);
            if (fetched.Items.Count == 0)
            {
                continue;
            }

            BrowseCategoryPlaylistsCache[categoryId] = (DateTimeOffset.UtcNow, fetched.Items, fetched.Total);
            return new BrowseCategoryPlaylistsResult(true, fetched.Items, fetched.Total, false, true);
        }

        return new BrowseCategoryPlaylistsResult(false, Array.Empty<object>(), 0, false, false, ErrorCategoryPlaylistsUnavailable);
    }

    private async Task<(IReadOnlyList<object> Items, int Total)> FetchBrowseSectionPlaylistPagesAsync(
        string sectionUri,
        int pageLimit,
        int maxItems,
        CancellationToken cancellationToken)
    {
        var collected = new List<object>();
        var total = 0;
        var offset = 0;

        while (offset < maxItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sectionDoc = await _pathfinderClient.FetchBrowseSectionWithBlobAsync(
                sectionUri,
                offset,
                pageLimit,
                cancellationToken);
            if (sectionDoc is null)
            {
                break;
            }

            var pageItems = DeduplicateBrowseItems(ParseBrowsePlaylistItems(sectionDoc));
            if (pageItems.Count == 0)
            {
                break;
            }

            collected.AddRange(pageItems);
            collected = DeduplicateBrowseItems(collected);
            total = Math.Max(total, TryGetBrowseTotal(sectionDoc.RootElement) ?? collected.Count);
            if (collected.Count >= total || pageItems.Count < pageLimit || collected.Count >= maxItems)
            {
                break;
            }

            offset += pageLimit;
        }

        if (collected.Count > maxItems)
        {
            collected = collected.Take(maxItems).ToList();
        }

        return (collected, Math.Max(total, collected.Count));
    }

    private async Task<object> ResolveBrowseBatchCategoryAsync(
        string id,
        bool refresh,
        TimeSpan ttl,
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        if (!refresh &&
            BrowseCategoryPlaylistsCache.TryGetValue(id, out var cached) &&
            now - cached.Stamp <= ttl)
        {
            return new
            {
                success = true,
                items = cached.Items,
                total = cached.Total,
                cached = true
            };
        }

        var result = await FetchBrowseCategoryPlaylistsAsync(id, null, 0, limit, cancellationToken);
        return result.Success
            ? new
            {
                success = true,
                items = result.Items,
                total = result.Total,
                cached = result.Cached
            }
            : new
            {
                success = false,
                error = result.Error ?? ErrorCategoryPlaylistsUnavailable
            };
    }

    private async Task<HomeFeedSelection> FetchSelectedHomeFeedAsync(
        string? timeZone,
        CancellationToken cancellationToken,
        string cacheKey)
    {
        // Only the two main feeds are on the initial-response critical path. Supplemental
        // hydration keeps all of its existing logic but runs through the background coordinator.
        var modernSw = Stopwatch.StartNew();
        var legacySw = Stopwatch.StartNew();
        var blobTask = _pathfinderClient.FetchHomeFeedWithBlobAsync(timeZone, cancellationToken);
        var legacyTask = _pathfinderClient.FetchHomeFeedLegacyWithBlobAsync(timeZone, cancellationToken);
        await Task.WhenAll(blobTask, legacyTask);

        var blobDoc = await blobTask;
        var legacyDoc = await legacyTask;
        LogFeedStage("modern-feed", modernSw, blobDoc is null ? "empty" : "success", blobDoc is null ? 0 : 1);
        LogFeedStage("legacy-feed", legacySw, legacyDoc is null ? "empty" : "success", legacyDoc is null ? 0 : 1);
        var blobResult = blobDoc == null
            ? (Success: false, Greeting: string.Empty, Sections: new List<object>())
            : ParseHomeFeed(blobDoc);
        var legacyResult = legacyDoc == null
            ? (Success: false, Greeting: string.Empty, Sections: new List<object>())
            : ParseHomeFeed(legacyDoc);
        var selectedSections = blobResult.Sections.Count > 0 ? blobResult.Sections : legacyResult.Sections;
        selectedSections = MergeMissingPopularRadioSection(selectedSections, legacyResult.Sections);
        var greeting = !string.IsNullOrWhiteSpace(blobResult.Greeting) ? blobResult.Greeting : legacyResult.Greeting ?? string.Empty;
        var success = blobResult.Success || legacyResult.Success;
        var baselineStamp = DateTimeOffset.UtcNow;

        if (success && selectedSections.Count > 0)
        {
            ScheduleSupplementalHydration(cacheKey, timeZone, selectedSections, greeting ?? string.Empty, baselineStamp);
        }

        return new HomeFeedSelection(
            success,
            greeting ?? string.Empty,
            selectedSections,
            blobResult.Sections.Count,
            legacyResult.Sections.Count,
            blobDoc,
            baselineStamp);
    }

    private void LogFeedStage(string stage, Stopwatch stopwatch, string outcome, int count)
    {
        _logger.LogInformation(
            "Spotify home feed stage={Stage} elapsedMs={ElapsedMs} outcome={Outcome} count={Count}",
            stage,
            stopwatch.ElapsedMilliseconds,
            outcome,
            count);
    }

    private void ScheduleSupplementalHydration(
        string cacheKey,
        string? timeZone,
        IReadOnlyList<object> mainSections,
        string greeting,
        DateTimeOffset baselineStamp)
    {
        var coordinator = SupplementalCoordinators.GetOrAdd(cacheKey, _ => new SupplementalCoordinator());
        lock (coordinator)
        {
            if (coordinator.Task is not null && !coordinator.Task.IsCompleted)
            {
                return;
            }

            coordinator.Task = RunSupplementalHydrationAsync(cacheKey, timeZone, mainSections.ToList(), greeting, baselineStamp, coordinator);
        }
    }

    private async Task RunSupplementalHydrationAsync(
        string cacheKey,
        string? timeZone,
        List<object> selectedSections,
        string greeting,
        DateTimeOffset baselineStamp,
        SupplementalCoordinator coordinator)
    {
        var total = Stopwatch.StartNew();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(SupplementalShutdownToken);
            linked.CancelAfter(TimeSpan.FromMinutes(2));
            var cancellationToken = linked.Token;

            var trendingSw = Stopwatch.StartNew();
            var trending = await TryFetchTrendingSongsSectionAsync(cancellationToken);
            LogFeedStage("trending", trendingSw, trending is null ? "empty" : "success", trending is null ? 0 : 1);

            var popularSw = Stopwatch.StartNew();
            selectedSections = await EnsurePopularRadioSectionAsync(selectedSections, timeZone, cancellationToken);
            LogFeedStage("popular-radio-hydration", popularSw, "success", selectedSections.Count);

            var madeForYouSw = Stopwatch.StartNew();
            var hydrated = await EnsureMadeForYouSectionAsync(selectedSections, timeZone, cancellationToken);
            LogFeedStage("made-for-you-hydration", madeForYouSw, "success", hydrated.Count);

            var finalSections = AddTrendingSection(hydrated, trending);
            if (finalSections.Count == 0)
            {
                LogFeedStage("supplemental", total, "empty", 0);
                return;
            }

            var stamp = MergeSupplementalIntoCache(cacheKey, finalSections, baselineStamp);
            if (stamp.HasValue)
            {
                await PublishSupplementalUpdateAsync(cacheKey, finalSections);
            }
            LogFeedStage("supplemental", total, "success", finalSections.Count);
        }
        catch (OperationCanceledException)
        {
            LogFeedStage("supplemental", total, "cancelled", 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFeedStage("supplemental", total, "failed", 0);
            _logger.LogWarning(ex, "Spotify home feed supplemental hydration failed.");
        }
        finally
        {
            SupplementalCoordinators.TryRemove(
                new KeyValuePair<string, SupplementalCoordinator>(cacheKey, coordinator));
        }
    }

    private static DateTimeOffset? MergeSupplementalIntoCache(
        string cacheKey,
        List<object> sections,
        DateTimeOffset baselineStamp)
    {
        DateTimeOffset stamp;
        string greeting;
        lock (FeedCacheLock)
        {
            if (!HomeFeedCache.TryGetValue(cacheKey, out var current) || current.Stamp > baselineStamp)
            {
                return null;
            }

            stamp = DateTimeOffset.UtcNow;
            greeting = current.Greeting;
            HomeFeedCache[cacheKey] = (stamp, greeting, sections);
        }

        PersistHomeFeed(cacheKey, stamp, greeting, sections);
        return stamp;
    }

    private async Task PublishSupplementalUpdateAsync(string cacheKey, List<object> sections)
    {
        if (_updateHub is null)
        {
            return;
        }

        try
        {
            var mapped = await MapHomeSectionsAsync(sections, CancellationToken.None);
            // Target the exact per-account group established by CrossDeviceSyncHub on connect.
            // Another account's browser is never a recipient of this payload.
            await _updateHub.Clients
                .Group(CrossDeviceSyncHub.SpotifyHomeFeedGroupPrefix + cacheKey)
                .SendAsync("spotifyHomeFeedUpdated", new
                {
                    accountKey = cacheKey,
                    fetchedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    sections = mapped
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Spotify home feed update could not be published.");
        }
    }

    private static List<object> MergeMissingPopularRadioSection(IReadOnlyList<object> primarySections, IReadOnlyList<object> legacySections)
    {
        var merged = primarySections.ToList();
        if (ContainsSectionTitle(merged, PopularRadioTitle) || ContainsSectionTitle(merged, PopularRadiosTitle))
        {
            return merged;
        }

        foreach (var section in legacySections.Where(section =>
            (TitleMatches(section, PopularRadioTitle) || TitleMatches(section, PopularRadiosTitle)) &&
            (TryGetAnonymousItems(section)?.Count ?? 0) > 0))
        {
            merged.Add(section);
            break;
        }

        if (!ContainsSectionTitle(merged, PopularRadioTitle) && !ContainsSectionTitle(merged, PopularRadiosTitle) &&
            TryBuildPopularRadioSectionFromFanSections(primarySections) is { } synthesized)
        {
            merged.Add(synthesized);
        }

        return merged;
    }

    private async Task<List<object>> EnsurePopularRadioSectionAsync(
        IReadOnlyList<object> sections,
        string? timeZone,
        CancellationToken cancellationToken)
    {
        var merged = sections.ToList();
        var existingIndex = FindPopularRadioSectionIndex(merged);
        var existingCount = existingIndex >= 0
            ? (TryGetAnonymousItems(merged[existingIndex])?.Count ?? 0)
            : 0;

        if (existingIndex >= 0 && existingCount > 10)
        {
            return merged;
        }

        var hydratedSection = await TryFetchPopularRadioSectionFromBrowseAsync(timeZone, cancellationToken);
        if (hydratedSection is null)
        {
            return merged;
        }

        if (existingIndex >= 0)
        {
            merged[existingIndex] = hydratedSection;
            return merged;
        }

        merged.Add(hydratedSection);
        return merged;
    }

    private async Task<object?> TryFetchPopularRadioSectionFromBrowseAsync(string? timeZone, CancellationToken cancellationToken)
    {
        if (!SpotifyBrowseEnabled)
        {
            return null;
        }

        if (TryGetCachedPopularRadioSection(out var cached))
        {
            return cached;
        }

        var pageUri = await TryResolveMusicBrowsePageUriAsync(cancellationToken);
        var sectionSnapshot = await TryResolvePopularRadioBrowseSectionAsync(pageUri, cancellationToken);
        if (string.IsNullOrWhiteSpace(sectionSnapshot.SectionUri))
        {
            return null;
        }

        var hydratedItems = await FetchPopularRadioHydratedItemsAsync(
            sectionSnapshot.SectionUri,
            timeZone,
            cancellationToken);

        if (hydratedItems.Count == 0)
        {
            hydratedItems.AddRange(sectionSnapshot.InlineItems);
        }

        if (hydratedItems.Count == 0)
        {
            return null;
        }

        hydratedItems = DeduplicatePopularRadioItems(hydratedItems);

        var normalizedSection = new
        {
            uri = sectionSnapshot.SectionUri,
            title = PopularRadioTitle,
            __preserveAllItems = true,
            preserveAllItems = true,
            items = hydratedItems
        };

        CachePopularRadioSection(normalizedSection);
        return normalizedSection;
    }

    private async Task<(string SectionUri, List<object> InlineItems)> TryResolvePopularRadioBrowseSectionAsync(
        string? pageUri,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pageUri))
        {
            return (string.Empty, new List<object>());
        }

        var pageDoc = await _pathfinderClient.FetchBrowsePageWithBlobAsync(pageUri, 0, 50, 0, 50, cancellationToken);
        var pageSections = pageDoc is null ? new List<object>() : ParseBrowsePageSections(pageDoc);
        var popularRadioSection = pageSections.FirstOrDefault(section =>
            IsPopularRadioTitle(TryGetAnonymousTitle(section)));
        var sectionUri = popularRadioSection is null
            ? string.Empty
            : (TryGetAnonymousString(popularRadioSection, UriKey) ?? string.Empty);
        if (string.IsNullOrWhiteSpace(sectionUri))
        {
            sectionUri = FallbackPopularRadioSectionUri;
        }

        return (
            sectionUri,
            ExtractInlinePopularRadioItems(popularRadioSection));
    }

    private async Task<List<object>> FetchPopularRadioHydratedItemsAsync(
        string sectionUri,
        string? timeZone,
        CancellationToken cancellationToken)
    {
        var hydratedItems = new List<object>();
        var homeSectionDoc = await _pathfinderClient.FetchHomeSectionWithBlobAsync(sectionUri, timeZone, 0, 60, cancellationToken);
        AppendMappedBrowseItems(homeSectionDoc, hydratedItems);

        var sectionDoc = await _pathfinderClient.FetchBrowseSectionWithBlobAsync(sectionUri, 0, 60, cancellationToken);
        AppendMappedBrowseItems(sectionDoc, hydratedItems);

        return hydratedItems;
    }

    private static void AppendMappedBrowseItems(JsonDocument? sourceDoc, List<object> target)
    {
        if (sourceDoc is null)
        {
            return;
        }

        var sourceItems = ParseBrowsePlaylistItems(sourceDoc);
        foreach (var mapped in sourceItems
            .Select(MapBrowsePlaylistToHomeRawItem)
            .Where(mapped => mapped is not null))
        {
            target.Add(mapped!);
        }
    }

    private static List<object> ExtractInlinePopularRadioItems(object? popularRadioSection)
    {
        if (popularRadioSection is null)
        {
            return new List<object>();
        }

        var inlineItems = TryGetAnonymousItems(popularRadioSection);
        if (inlineItems is null || inlineItems.Count == 0)
        {
            return new List<object>();
        }

        return inlineItems.Where(item => item is not null).ToList()!;
    }

    private static List<object> DeduplicatePopularRadioItems(List<object> hydratedItems)
    {
        return hydratedItems
            .Where(item => item is not null)
            .GroupBy(
                item => TryGetAnonymousString(item, UriKey) ?? $"{TryGetAnonymousString(item, TypeKey)}:{TryGetAnonymousString(item, IdKey)}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private async Task<string?> TryResolveMusicBrowsePageUriAsync(CancellationToken cancellationToken)
    {
        var browseDoc = await _pathfinderClient.FetchBrowseAllWithBlobAsync(cancellationToken);
        if (browseDoc is not null)
        {
            var categories = ParseBrowseCategories(browseDoc);
            var musicCategory = categories.FirstOrDefault(category =>
            {
                var name = TryGetAnonymousString(category, NameKey);
                if (string.IsNullOrWhiteSpace(name))
                {
                    return false;
                }

                return string.Equals(name.Trim(), "Music", StringComparison.OrdinalIgnoreCase);
            });

            if (musicCategory is not null)
            {
                var categoryId = TryGetAnonymousString(musicCategory, IdKey);
                var categoryUri = TryGetAnonymousString(musicCategory, UriKey);
                var categoryPageUri = BuildBrowsePageUri(categoryId, categoryUri);
                if (!string.IsNullOrWhiteSpace(categoryPageUri))
                {
                    return categoryPageUri;
                }
            }
        }

        return BuildBrowsePageUri(DefaultMusicBrowseCategoryId, null);
    }

    private static int FindPopularRadioSectionIndex(List<object> sections)
    {
        for (var i = 0; i < sections.Count; i++)
        {
            if (IsPopularRadioTitle(TryGetAnonymousTitle(sections[i])))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsPopularRadioTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var normalized = title.Trim();
        return string.Equals(normalized, PopularRadioTitle, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, PopularRadiosTitle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMadeForYouTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        return string.Equals(title.Trim(), MadeForYouTitle, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<object>> EnsureMadeForYouSectionAsync(
        List<object> sections,
        string? timeZone,
        CancellationToken cancellationToken)
    {
        var existing = sections.Where(section => IsMadeForYouTitle(TryGetAnonymousTitle(section))).ToList();
        if (existing.Count == 0)
        {
            return sections;
        }

        // The header the web player sends owns the real shelf uri. The one-item fragments that
        // follow carry their own per-fragment section uris, so only the header counts here.
        var sectionUri = existing
            .Where(section => (TryGetAnonymousItems(section)?.Count ?? 0) == 0)
            .Select(section => TryGetAnonymousString(section, UriKey) ?? string.Empty)
            .FirstOrDefault(uri => uri.StartsWith("spotify:section:", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(sectionUri))
        {
            sectionUri = FallbackMadeForYouSectionUri;
        }

        var hydratedItems = new List<object>();
        var homeSectionDoc = await _pathfinderClient.FetchHomeSectionWithBlobAsync(sectionUri, timeZone, 0, 60, cancellationToken);
        AppendMappedBrowseItems(homeSectionDoc, hydratedItems);

        var browseSectionDoc = await _pathfinderClient.FetchBrowseSectionWithBlobAsync(sectionUri, 0, 60, cancellationToken);
        AppendMappedBrowseItems(browseSectionDoc, hydratedItems);

        return MergeMadeForYouSections(sections, hydratedItems);
    }

    private static List<object> MergeMadeForYouSections(List<object> sections, List<object> hydratedItems)
    {
        var madeForYou = sections.Where(section => IsMadeForYouTitle(TryGetAnonymousTitle(section))).ToList();
        if (madeForYou.Count == 0)
        {
            return sections;
        }

        // Only the hydrated section defines this shelf. The one-item "Made for you" fragments in
        // the feed are separate sections - their cards are mixes and stations that do not appear
        // in the Made For You carousel - so they are dropped rather than merged in. Both fetches
        // can return the same shelf, so dedupe across them.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<object>();
        foreach (var item in hydratedItems)
        {
            var uri = TryGetAnonymousString(item, UriKey);
            if (!string.IsNullOrWhiteSpace(uri) && !seen.Add(uri))
            {
                continue;
            }

            merged.Add(item);
        }

        // A shelf we could not load is not a shelf. Drop the fragments rather than render a row
        // of unrelated mixes and stations under the Made For You heading.
        if (merged.Count == 0)
        {
            return sections.Where(section => !IsMadeForYouTitle(TryGetAnonymousTitle(section))).ToList();
        }

        // One row, no "Show more": the web player gates these behind a section page we do not
        // link to, and the client only draws the button when both hasMore and pagePath are set.
        var mergedSection = new
        {
            uri = FallbackMadeForYouSectionUri,
            title = MadeForYouTitle,
            layout = "row",
            pagePath = string.Empty,
            hasMore = false,
            items = merged
        };

        var result = new List<object>();
        var inserted = false;
        foreach (var section in sections)
        {
            if (IsMadeForYouTitle(TryGetAnonymousTitle(section)))
            {
                if (!inserted)
                {
                    result.Add(mergedSection);
                    inserted = true;
                }

                continue;
            }

            result.Add(section);
        }

        return result;
    }

    private static object? MapBrowsePlaylistToHomeRawItem(object? browseItem)
    {
        if (browseItem is null)
        {
            return null;
        }

        var uri = TryGetAnonymousString(browseItem, UriKey);
        var (itemType, itemId) = TryParseSpotifyUri(uri);
        if (string.IsNullOrWhiteSpace(itemId) ||
            !string.Equals(itemType, PlaylistType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = TryGetAnonymousString(browseItem, NameKey);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var coverUrl = TryGetAnonymousString(browseItem, "imageUrl");
        var description = TryGetAnonymousString(browseItem, DescriptionKey);
        string? artists = null;
        int? trackCount = null;
        int? followers = null;
        bool? publicFlag = null;
        bool? collaborative = null;
        string? albumId = null;
        string? albumName = null;
        int? durationMs = null;

        return new
        {
            id = itemId,
            uri = uri ?? $"spotify:{PlaylistType}:{itemId}",
            type = PlaylistType,
            name,
            artists,
            description,
            coverUrl,
            trackCount,
            followers,
            @public = publicFlag,
            collaborative,
            albumId,
            albumName,
            durationMs
        };
    }

    private static bool TryGetCachedPopularRadioSection(out object? section)
    {
        lock (PopularRadioCacheLock)
        {
            if (PopularRadioSectionCache is { } cached &&
                DateTimeOffset.UtcNow - cached.Stamp <= PopularRadioCacheTtl)
            {
                section = cached.Section;
                return true;
            }
        }

        section = null;
        return false;
    }

    private static void CachePopularRadioSection(object section)
    {
        lock (PopularRadioCacheLock)
        {
            PopularRadioSectionCache = (DateTimeOffset.UtcNow, section);
        }
    }

    private static List<object> AddTrendingSection(IReadOnlyList<object> sections, object? trendingSection)
    {
        if (trendingSection == null || ContainsSectionTitle(sections, TrendingSongsTitle))
        {
            return sections.ToList();
        }

        var updated = new List<object> { trendingSection };
        updated.AddRange(sections);
        return updated;
    }

    private static bool ShouldServeStaleWhileRefreshing(
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string cacheKey,
        out (DateTimeOffset Stamp, string Greeting, List<object> Sections) staleFeed)
    {
        // A disabled cache or disabled automatic refresh must not silently keep serving an
        // expired feed; only the configured automatic-refresh path serves stale content.
        if (!settings.SpotifyHomeFeedCacheEnabled || !settings.SpotifyHomeFeedAutoRefreshEnabled)
        {
            staleFeed = default;
            return false;
        }

        return TryGetHomeFeedCache(cacheKey, out staleFeed);
    }

    private static bool TryGetHomeFeedCache(
        string cacheKey,
        out (DateTimeOffset Stamp, string Greeting, List<object> Sections) cache)
    {
        lock (FeedCacheLock)
        {
            return HomeFeedCache.TryGetValue(cacheKey, out cache);
        }
    }

    private List<object> ServeCachedHomeFeed(
        string cacheKey,
        (DateTimeOffset Stamp, string Greeting, List<object> Sections) cachedFeed)
    {
        // Return the cached rows immediately. Filling a missing Trending Songs section uses the
        // existing provider fetch and cooldown, but never holds up this response.
        EnsureTrendingSectionInBackground(cacheKey, cachedFeed.Sections);
        return cachedFeed.Sections.ToList();
    }

    private void EnsureTrendingSectionInBackground(
        string cacheKey,
        List<object> sections)
    {
        if (ContainsSectionTitle(sections, TrendingSongsTitle) || IsTrendingBackfillCoolingDown())
        {
            return;
        }

        var coordinator = TrendingBackfillCoordinators.GetOrAdd(cacheKey, _ => new TrendingBackfillCoordinator());
        lock (coordinator)
        {
            if (coordinator.BackfillTask is not null && !coordinator.BackfillTask.IsCompleted)
            {
                return;
            }

            StartTrendingBackfillCooldown();
            // An async method (not Task.Run) flows the caller's ExecutionContext, so the ambient
            // per-request Spotify account context is preserved for this account's cache key only.
            // Task.Yield makes the scheduling itself non-blocking for the HTTP response path.
            coordinator.BackfillTask = RunTrendingBackfillAsync(cacheKey, coordinator);
        }
    }

    private async Task RunTrendingBackfillAsync(string cacheKey, TrendingBackfillCoordinator coordinator)
    {
        try
        {
            await Task.Yield();
            var trending = await TryFetchTrendingSongsSectionAsync(CancellationToken.None);
            if (trending is not null)
            {
                MergeTrendingIntoCache(cacheKey, trending);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify Trending Songs backfill failed.");
        }
        finally
        {
            TrendingBackfillCoordinators.TryRemove(
                new KeyValuePair<string, TrendingBackfillCoordinator>(cacheKey, coordinator));
        }
    }

    private static void MergeTrendingIntoCache(string cacheKey, object trendingSection)
    {
        lock (FeedCacheLock)
        {
            if (!HomeFeedCache.TryGetValue(cacheKey, out var current)
                || ContainsSectionTitle(current.Sections, TrendingSongsTitle))
            {
                return;
            }

            HomeFeedCache[cacheKey] = (
                DateTimeOffset.UtcNow,
                current.Greeting,
                AddTrendingSection(current.Sections, trendingSection));
        }
    }

    private Task<HomeFeedSelection> CoordinateHomeFeedRefreshAsync(
        string cacheKey,
        string? timeZone,
        bool cacheEnabled,
        CancellationToken cancellationToken)
    {
        var coordinator = HomeFeedRefreshCoordinators.GetOrAdd(cacheKey, _ => new HomeFeedRefreshCoordinator());
        lock (coordinator)
        {
            if (coordinator.RefreshTask is null || coordinator.RefreshTask.IsCompleted)
            {
                // The shared task uses CancellationToken.None so it survives the originating HTTP
                // request; page requests and the worker await the same per-key task.
                var refresh = FetchAndCacheHomeFeedAsync(cacheKey, timeZone, cacheEnabled);
                coordinator.RefreshTask = refresh;
                _ = CleanupHomeFeedRefreshAsync(cacheKey, coordinator, refresh);
            }

            return coordinator.RefreshTask.WaitAsync(cancellationToken);
        }
    }

    private async Task<HomeFeedSelection> FetchAndCacheHomeFeedAsync(
        string cacheKey,
        string? timeZone,
        bool cacheEnabled)
    {
        var feed = await FetchSelectedHomeFeedAsync(timeZone, CancellationToken.None, cacheKey);
        // Failed or empty refreshes never replace useful cached content.
        if (cacheEnabled && feed.Success && feed.Sections.Count > 0)
        {
            // Use the assembly stamp so deferred supplemental work can safely identify this
            // exact feed generation when it merges its hydrated sections back into the cache.
            StoreHomeFeedCache(cacheKey, feed.Greeting, feed.Sections, feed.AssembledAt);
        }

        return feed;
    }

    private async Task CleanupHomeFeedRefreshAsync(
        string cacheKey,
        HomeFeedRefreshCoordinator coordinator,
        Task<HomeFeedSelection> refresh)
    {
        try
        {
            await refresh.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify home feed refresh task faulted.");
        }

        HomeFeedRefreshCoordinators.TryRemove(
            new KeyValuePair<string, HomeFeedRefreshCoordinator>(cacheKey, coordinator));
    }

    private static bool IsTrendingBackfillCoolingDown()
    {
        lock (TrendingBackfillLock)
        {
            return DateTimeOffset.UtcNow < TrendingBackfillRetryAfterUtc;
        }
    }

    private static void StartTrendingBackfillCooldown()
    {
        lock (TrendingBackfillLock)
        {
            TrendingBackfillRetryAfterUtc = DateTimeOffset.UtcNow.Add(TrendingBackfillCooldown);
        }
    }

    private static string? ResolveBrowseCategoryId(string? id, string? uri)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            return id.Trim();
        }

        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        if (Uri.TryCreate(uri, UriKind.Absolute, out var absolute))
        {
            var segments = absolute.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                return segments[^1];
            }
        }

        if (uri.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = uri.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                return parts[^1];
            }
        }

        return null;
    }

    private static (bool Success, string Greeting, List<object> Sections) ParseHomeFeed(JsonDocument doc)
    {
        if (!doc.RootElement.TryGetProperty(DataKey, out var dataElement) ||
            !dataElement.TryGetProperty(HomeKey, out var homeElement) ||
            homeElement.ValueKind != JsonValueKind.Object)
        {
            return (false, string.Empty, new List<object>());
        }

        var greeting = TryGetString(homeElement, GreetingKey, TextKey) ?? string.Empty;
        var sections = new List<object>();

        var sectionCandidates = TryGetSectionItemsElement(homeElement, out var sectionItemsElement)
            ? sectionItemsElement.EnumerateArray()
            : FindSectionCandidates(homeElement);

        foreach (var sectionItem in sectionCandidates)
        {
            if (!sectionItem.TryGetProperty(DataKey, out var sectionData) || sectionData.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var title = TryGetString(sectionData, TitleKey, TransformedLabelKey)
                        ?? TryGetString(sectionData, TitleKey, TextKey);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var sectionUri = TryGetString(sectionItem, UriKey) ?? string.Empty;
            var items = ParseSectionItems(sectionItem);

            if (items.Count > 0)
            {
                sections.Add(new { uri = sectionUri, title, items });
                continue;
            }

            // The web player models "Made For You" as a header that owns a spotify:section: uri
            // and carries no inline items; the cards live in that section and in the fragments
            // that follow it. Keep the header so it can be hydrated, then merged into one row.
            if (IsMadeForYouTitle(title) &&
                sectionUri.StartsWith("spotify:section:", StringComparison.OrdinalIgnoreCase))
            {
                sections.Add(new { uri = sectionUri, title, items = new List<object>() });
            }
        }

        return (true, greeting, sections);
    }

    private static List<object> ParseSectionItems(JsonElement sectionItem)
    {
        var items = new List<object>();

        if (!sectionItem.TryGetProperty(SectionItemsKey, out var sectionItems) ||
            sectionItems.ValueKind != JsonValueKind.Object ||
            !sectionItems.TryGetProperty(ItemsKey, out var itemsElement) ||
            itemsElement.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var item in itemsElement.EnumerateArray())
        {
            if (!TryGetContentData(item, out var contentData))
            {
                continue;
            }

            var candidates = ExpandContentCandidates(contentData);
            var identity = TryResolveHomeItemIdentity(item, candidates);
            if (identity is null)
            {
                continue;
            }

            var name = TryGetStringFromCandidates(candidates, "name")
                       ?? TryGetStringFromCandidates(candidates, TitleKey)
                       ?? TryGetStringFromCandidates(candidates, "episodeName")
                       ?? TryGetStringFromCandidates(candidates, ProfileKey, NameKey)
                       ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var metadata = BuildHomeItemMetadata(identity.ItemType, contentData, candidates);
            items.Add(new
            {
                id = identity.ItemId,
                uri = identity.Uri,
                type = identity.ItemType,
                name,
                artists = metadata.Artists,
                description = metadata.Description,
                coverUrl = metadata.CoverUrl,
                trackCount = metadata.TrackCount,
                followers = metadata.Followers,
                @public = metadata.IsPublic,
                collaborative = metadata.Collaborative,
                albumId = metadata.AlbumId,
                albumName = metadata.AlbumName,
                durationMs = metadata.DurationMs
            });
        }

        return items;
    }

    private static bool TryGetContentData(JsonElement item, out JsonElement contentData)
    {
        contentData = default;
        return item.TryGetProperty(ContentKey, out var content) &&
               content.ValueKind == JsonValueKind.Object &&
               content.TryGetProperty(DataKey, out contentData) &&
               contentData.ValueKind == JsonValueKind.Object;
    }

    private static HomeItemIdentity? TryResolveHomeItemIdentity(JsonElement item, IEnumerable<JsonElement> candidates)
    {
        var uri = TryResolveHomeItemUri(item, candidates);
        var (itemType, itemId) = TryParseSpotifyUri(uri);

        if (string.IsNullOrWhiteSpace(itemType) || string.IsNullOrWhiteSpace(itemId))
        {
            itemId = TryGetStringFromCandidates(candidates, IdKey)
                     ?? TryGetStringAtFromCandidates(candidates, ProfileKey, IdKey)
                     ?? TryGetStringAtFromCandidates(candidates, ProfileKey, DataKey, IdKey);
            itemType = NormalizeHomeItemType(
                TryGetStringFromCandidates(candidates, TypeKey)
                ?? TryGetStringFromCandidates(candidates, "__typename"));

            if (!string.IsNullOrWhiteSpace(itemType) &&
                SupportedHomeItemTypes.Contains(itemType) &&
                string.IsNullOrWhiteSpace(uri) &&
                !string.IsNullOrWhiteSpace(itemId))
            {
                uri = $"spotify:{itemType}:{itemId}";
            }
        }

        return string.IsNullOrWhiteSpace(itemType) || string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(uri)
            ? null
            : new HomeItemIdentity(itemType, itemId, uri);
    }

    private static string? TryResolveHomeItemUri(JsonElement item, IEnumerable<JsonElement> candidates)
    {
        return TryGetString(item, UriKey)
               ?? TryGetStringFromCandidates(candidates, UriKey)
               ?? TryGetStringAtFromCandidates(candidates, ProfileKey, UriKey)
               ?? TryGetStringAtFromCandidates(candidates, ProfileKey, DataKey, UriKey);
    }

    private static (string? ItemType, string? ItemId) TryParseSpotifyUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return (null, null);
        }

        var uriParts = uri.Split(':', StringSplitOptions.RemoveEmptyEntries);
        return uriParts.Length >= 3 ? (uriParts[1], uriParts[2]) : (null, null);
    }

    private static string? NormalizeHomeItemType(string? itemType)
    {
        if (string.IsNullOrWhiteSpace(itemType))
        {
            return null;
        }

        var normalized = itemType.Trim().ToLowerInvariant();
        if (normalized.Contains(EpisodeType, StringComparison.OrdinalIgnoreCase))
        {
            return EpisodeType;
        }

        if (normalized.Contains(ShowType, StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("podcast", StringComparison.OrdinalIgnoreCase))
        {
            return ShowType;
        }

        return normalized;
    }

    private static HomeItemMetadata BuildHomeItemMetadata(
        string itemType,
        JsonElement contentData,
        IEnumerable<JsonElement> candidates)
    {
        if (string.Equals(itemType, TrackType, StringComparison.OrdinalIgnoreCase))
        {
            return BuildTrackMetadata(contentData, candidates);
        }

        if (string.Equals(itemType, AlbumType, StringComparison.OrdinalIgnoreCase))
        {
            return new HomeItemMetadata(
                CoverUrl: TryGetStringAtFromCandidates(candidates, CoverArtKey, SourcesKey, 0, UrlKey),
                Artists: ExtractArtistsFromItems(contentData, ArtistsKey, ItemsKey)
                    ?? TryGetStringAtFromCandidates(candidates, ArtistsKey, 0, NameKey)
                    ?? TryGetStringFromCandidates(candidates, ArtistType, NameKey));
        }

        if (string.Equals(itemType, PlaylistType, StringComparison.OrdinalIgnoreCase))
        {
            return BuildPlaylistMetadata(candidates);
        }

        if (string.Equals(itemType, ArtistType, StringComparison.OrdinalIgnoreCase))
        {
            return new HomeItemMetadata(
                CoverUrl: TryGetStringAtFromCandidates(candidates, VisualsKey, AvatarImageKey, SourcesKey, 0, UrlKey)
                    ?? TryGetStringAtFromCandidates(candidates, AvatarImageKey, SourcesKey, 0, UrlKey)
                    ?? FindFirstImageUrl(contentData));
        }

        if (string.Equals(itemType, EpisodeType, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(itemType, ShowType, StringComparison.OrdinalIgnoreCase))
        {
            return new HomeItemMetadata(
                CoverUrl: TryGetStringAtFromCandidates(candidates, CoverArtKey, SourcesKey, 0, UrlKey)
                    ?? TryGetStringAtFromCandidates(candidates, "coverImage", SourcesKey, 0, UrlKey)
                    ?? TryGetStringAtFromCandidates(candidates, ImageKey, SourcesKey, 0, UrlKey)
                    ?? TryGetStringAtFromCandidates(candidates, VisualsKey, AvatarImageKey, SourcesKey, 0, UrlKey)
                    ?? FindFirstImageUrl(contentData),
                Artists: TryGetStringFromCandidates(candidates, "publisher")
                    ?? TryGetStringFromCandidates(candidates, "show", "name")
                    ?? TryGetStringFromCandidates(candidates, "podcast", "name"),
                Description: TryGetStringFromCandidates(candidates, DescriptionKey),
                DurationMs: TryGetIntAt(contentData, "duration", TotalMillisecondsKey)
                    ?? TryGetIntAt(contentData, "episodeDuration", TotalMillisecondsKey));
        }

        if (string.Equals(itemType, StationType, StringComparison.OrdinalIgnoreCase))
        {
            return new HomeItemMetadata(CoverUrl: TryGetStringAtFromCandidates(candidates, ImageKey, SourcesKey, 0, UrlKey));
        }

        return new HomeItemMetadata();
    }

    private static HomeItemMetadata BuildTrackMetadata(JsonElement contentData, IEnumerable<JsonElement> candidates)
    {
        var albumId = TryParseSpotifyUri(TryGetStringFromCandidates(candidates, AlbumOfTrackKey, UriKey)).ItemId;
        return new HomeItemMetadata(
            CoverUrl: TryGetStringAtFromCandidates(candidates, AlbumOfTrackKey, CoverArtKey, SourcesKey, 0, UrlKey),
            Artists: ExtractArtistsFromItems(contentData, ArtistsKey, ItemsKey)
                ?? ExtractArtistsFromItems(contentData, "firstArtist", ItemsKey),
            AlbumId: albumId,
            AlbumName: TryGetStringFromCandidates(candidates, AlbumOfTrackKey, NameKey),
            DurationMs: TryGetIntAt(contentData, "duration", TotalMillisecondsKey)
                ?? TryGetIntAt(contentData, "trackDuration", TotalMillisecondsKey));
    }

    private static HomeItemMetadata BuildPlaylistMetadata(IEnumerable<JsonElement> candidates)
    {
        return new HomeItemMetadata(
            CoverUrl: TryGetStringAtFromCandidates(candidates, ImagesKey, ItemsKey, 0, SourcesKey, 0, UrlKey),
            Artists: TryGetStringFromCandidates(candidates, "ownerV2", DataKey, "name"),
            Description: TryGetStringAtFromCandidates(candidates, CardRepresentationKey, SubtitleKey, TransformedLabelKey)
                ?? TryGetStringAtFromCandidates(candidates, CardRepresentationKey, SubtitleKey, TextKey)
                ?? TryGetStringAtFromCandidates(candidates, SubtitleKey, TransformedLabelKey)
                ?? TryGetStringAtFromCandidates(candidates, SubtitleKey, TextKey)
                ?? TryGetStringFromCandidates(candidates, DescriptionKey),
            TrackCount: TryGetIntAtFromCandidates(candidates, "tracks", TotalKey)
                ?? TryGetIntAtFromCandidates(candidates, TrackCountKey)
                ?? TryGetIntAtFromCandidates(candidates, "totalTracks")
                ?? TryGetIntAtFromCandidates(candidates, "attributes", TrackCountKey)
                ?? TryGetIntAtFromCandidates(candidates, "attributes", "totalTracks")
                ?? TryGetIntAtFromCandidates(candidates, "metrics", "tracks")
                ?? TryGetIntAtFromCandidates(candidates, "metadata", TrackCountKey),
            Followers: TryGetIntAtFromCandidates(candidates, FollowersKey, TotalKey)
                ?? TryGetIntAtFromCandidates(candidates, "followersCount")
                ?? TryGetIntAtFromCandidates(candidates, "metrics", FollowersKey)
                ?? TryGetIntAtFromCandidates(candidates, "metadata", FollowersKey)
                ?? TryGetIntAtFromCandidates(candidates, "ownerV2", DataKey, FollowersKey),
            IsPublic: TryGetBoolAtFromCandidates(candidates, PublicKey)
                ?? TryGetBoolAtFromCandidates(candidates, "isPublic"),
            Collaborative: TryGetBoolAtFromCandidates(candidates, CollaborativeKey)
                ?? TryGetBoolAtFromCandidates(candidates, "isCollaborative"));
    }

    private static bool TryGetSectionItemsElement(JsonElement homeElement, out JsonElement sectionItemsElement)
    {
        sectionItemsElement = default;
        return homeElement.TryGetProperty(SectionContainerKey, out var sectionContainer) &&
               sectionContainer.ValueKind == JsonValueKind.Object &&
               sectionContainer.TryGetProperty(SectionsKey, out var sectionsElement) &&
               sectionsElement.ValueKind == JsonValueKind.Object &&
               sectionsElement.TryGetProperty(ItemsKey, out sectionItemsElement) &&
               sectionItemsElement.ValueKind == JsonValueKind.Array;
    }

    private static IEnumerable<JsonElement> FindSectionCandidates(JsonElement root)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.ValueKind == JsonValueKind.Object)
            {
                if (current.TryGetProperty(SectionItemsKey, out var sectionItems) &&
                    sectionItems.ValueKind == JsonValueKind.Object &&
                    sectionItems.TryGetProperty(ItemsKey, out var itemsElement) &&
                    itemsElement.ValueKind == JsonValueKind.Array)
                {
                    yield return current;
                }

                foreach (var prop in current.EnumerateObject())
                {
                    stack.Push(prop.Value);
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in current.EnumerateArray())
                {
                    stack.Push(item);
                }
            }
        }
    }

    private static List<object> ParseBrowseCategories(JsonDocument doc)
    {
        if (!TryGetBrowseItems(doc, out var itemsElement))
        {
            return new List<object>();
        }

        var categories = new List<object>();
        foreach (var section in itemsElement.EnumerateArray())
        {
            if (!TryGetBrowseCategorySection(section, out var sectionTitle, out var sectionItemList))
            {
                continue;
            }

            foreach (var category in sectionItemList.EnumerateArray()
                .Select(item => TryBuildBrowseCategory(sectionTitle, item))
                .Where(category => category is not null))
            {
                categories.Add(category!);
            }
        }

        return categories;
    }

    private static List<object> ParseBrowsePageSections(JsonDocument doc)
    {
        if (!doc.RootElement.TryGetProperty(DataKey, out var dataElement) || dataElement.ValueKind != JsonValueKind.Object)
        {
            return new List<object>();
        }

        if (!TryResolveBrowseData(dataElement, out var browseData))
        {
            return new List<object>();
        }

        if (!TryResolveBrowseSections(browseData, out var itemsElement))
        {
            return new List<object>();
        }

        var sections = new List<object>();
        foreach (var sectionItem in itemsElement.EnumerateArray())
        {
            if (!sectionItem.TryGetProperty(DataKey, out var sectionData) || sectionData.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var title = TryGetString(sectionData, TitleKey, TransformedLabelKey)
                        ?? TryGetString(sectionData, TitleKey, "text");
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var sectionUri = TryGetString(sectionItem, "uri") ?? string.Empty;
            var items = ParseSectionItems(sectionItem);
            if (items.Count == 0)
            {
                continue;
            }

            sections.Add(new { uri = sectionUri, title, items });
        }

        return sections;
    }

    private static bool TryGetBrowseItems(JsonDocument doc, out JsonElement itemsElement)
    {
        itemsElement = default;
        return doc.RootElement.TryGetProperty(DataKey, out var dataElement)
               && dataElement.ValueKind == JsonValueKind.Object
               && TryResolveBrowseData(dataElement, out var browseData)
               && TryResolveBrowseSections(browseData, out itemsElement);
    }

    private static bool TryGetBrowseCategorySection(JsonElement section, out string? sectionTitle, out JsonElement sectionItems)
    {
        sectionTitle = null;
        sectionItems = default;

        if (!section.TryGetProperty(DataKey, out var sectionData) || sectionData.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        sectionTitle = TryGetString(sectionData, TitleKey, TransformedLabelKey)
                       ?? TryGetString(sectionData, TitleKey, "text");
        return section.TryGetProperty(SectionItemsKey, out var sectionItemsNode)
               && sectionItemsNode.ValueKind == JsonValueKind.Object
               && sectionItemsNode.TryGetProperty(ItemsKey, out sectionItems)
               && sectionItems.ValueKind == JsonValueKind.Array;
    }

    private static object? TryBuildBrowseCategory(string? sectionTitle, JsonElement item)
    {
        if (!TryGetContentData(item, out var contentData))
        {
            return null;
        }

        var candidates = ExpandContentCandidates(contentData).ToArray();
        var uri = TryGetStringFromCandidates(candidates, "uri")
                  ?? TryGetString(item, "uri")
                  ?? string.Empty;
        var name = ResolveBrowseCategoryName(candidates);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new
        {
            id = ResolveBrowseCategoryIdFromCandidates(candidates, uri),
            uri,
            name,
            imageUrl = ResolveBrowseCategoryImageUrl(candidates, contentData),
            backgroundColor = TryGetStringAtFromCandidates(candidates, CardRepresentationKey, "backgroundColor", "hex"),
            section = sectionTitle
        };
    }

    private static string ResolveBrowseCategoryName(IEnumerable<JsonElement> candidates)
    {
        return TryGetStringAtFromCandidates(candidates, CardRepresentationKey, TitleKey, TransformedLabelKey)
               ?? TryGetStringAtFromCandidates(candidates, CardRepresentationKey, TitleKey, "text")
               ?? TryGetStringAtFromCandidates(candidates, TitleKey, TransformedLabelKey)
               ?? TryGetStringAtFromCandidates(candidates, TitleKey, "text")
               ?? TryGetStringFromCandidates(candidates, "name")
               ?? string.Empty;
    }

    private static string ResolveBrowseCategoryIdFromCandidates(IEnumerable<JsonElement> candidates, string uri)
    {
        var categoryId = TryGetStringFromCandidates(candidates, "id")
                         ?? TryGetStringFromCandidates(candidates, "categoryId")
                         ?? TryGetStringFromCandidates(candidates, "category_id")
                         ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(categoryId) || string.IsNullOrWhiteSpace(uri))
        {
            return categoryId;
        }

        var parts = uri.Split(':', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : string.Empty;
    }

    private static string? ResolveBrowseCategoryImageUrl(IEnumerable<JsonElement> candidates, JsonElement contentData)
    {
        return TryGetStringAtFromCandidates(candidates, CardRepresentationKey, "artwork", SourcesKey, 0, UrlKey)
               ?? TryGetStringAtFromCandidates(candidates, ImageKey, SourcesKey, 0, UrlKey)
               ?? TryGetStringAtFromCandidates(candidates, ImagesKey, ItemsKey, 0, SourcesKey, 0, UrlKey)
               ?? TryGetStringAtFromCandidates(candidates, CoverArtKey, SourcesKey, 0, UrlKey)
               ?? TryGetStringAtFromCandidates(candidates, "visuals", "avatarImage", SourcesKey, 0, UrlKey)
               ?? FindFirstImageUrl(contentData);
    }

    private static IEnumerable<JsonElement> ExpandContentCandidates(JsonElement contentData)
        => SpotifyContentCandidates.Expand(contentData);

    private static string? TryGetStringFromCandidates(IEnumerable<JsonElement> candidates, params string[] path)
        => SpotifyContentCandidates.FirstString(candidates, candidate => TryGetString(candidate, path));

    private static string? TryGetStringAtFromCandidates(IEnumerable<JsonElement> candidates, params object[] path)
        => SpotifyContentCandidates.FirstString(candidates, candidate => TryGetStringAt(candidate, path));

    private static int? TryGetIntAtFromCandidates(IEnumerable<JsonElement> candidates, params object[] path)
        => SpotifyContentCandidates.FirstValue(candidates, candidate => TryGetIntAt(candidate, path));

    private static bool? TryGetBoolAtFromCandidates(IEnumerable<JsonElement> candidates, params object[] path)
        => SpotifyContentCandidates.FirstValue(candidates, candidate => TryGetBoolAt(candidate, path));

    private static List<object> BuildHomeFeedDiagnostics(JsonDocument doc)
    {
        var results = new List<object>();
        if (!doc.RootElement.TryGetProperty(DataKey, out var dataElement) ||
            !dataElement.TryGetProperty("home", out var homeElement) ||
            homeElement.ValueKind != JsonValueKind.Object)
        {
            return results;
        }

        if (!homeElement.TryGetProperty(SectionContainerKey, out var sectionContainer) ||
            sectionContainer.ValueKind != JsonValueKind.Object ||
            !sectionContainer.TryGetProperty(SectionsKey, out var sectionsElement) ||
            sectionsElement.ValueKind != JsonValueKind.Object ||
            !sectionsElement.TryGetProperty(ItemsKey, out var sectionItemsElement) ||
            sectionItemsElement.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var sectionItem in sectionItemsElement.EnumerateArray())
        {
            var title = TryGetString(sectionItem, DataKey, TitleKey, TransformedLabelKey)
                        ?? TryGetString(sectionItem, DataKey, TitleKey, "text")
                        ?? string.Empty;
            var details = DescribeHomeFeedSectionItems(sectionItem);

            results.Add(new
            {
                title,
                details.ItemsCount,
                details.ItemKeys,
                details.ContentKeys,
                details.ContentDataKeys,
                details.ContentDataInnerKeys
            });
        }

        return results;
    }

    private sealed record HomeFeedSectionDiagnosticDetails(
        int ItemsCount,
        string? ItemKeys,
        string? ContentKeys,
        string? ContentDataKeys,
        string? ContentDataInnerKeys);

    private static HomeFeedSectionDiagnosticDetails DescribeHomeFeedSectionItems(JsonElement sectionItem)
    {
        if (!TryGetProperty(sectionItem, SectionItemsKey, out var sectionItems)
            || !TryGetProperty(sectionItems, ItemsKey, out var itemsElement)
            || itemsElement.ValueKind != JsonValueKind.Array)
        {
            return new HomeFeedSectionDiagnosticDetails(0, null, null, null, null);
        }

        var itemsCount = itemsElement.GetArrayLength();
        if (itemsCount == 0)
        {
            return new HomeFeedSectionDiagnosticDetails(itemsCount, null, null, null, null);
        }

        var firstItem = itemsElement[0];
        var itemKeys = GetObjectKeys(firstItem);
        var contentKeys = TryGetProperty(firstItem, ContentKey, out var content) ? GetObjectKeys(content) : null;
        var contentDataKeys = TryGetProperty(content, DataKey, out var contentData) ? GetObjectKeys(contentData) : null;
        var contentDataInnerKeys = TryGetProperty(contentData, DataKey, out var inner) ? GetObjectKeys(inner) : null;
        return new HomeFeedSectionDiagnosticDetails(itemsCount, itemKeys, contentKeys, contentDataKeys, contentDataInnerKeys);
    }

    private async Task<object?> BuildHomeFeedAuthDiagnosticsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var isAuthenticated = HttpContext?.User?.Identity?.IsAuthenticated ?? false;
            var userId = _userContext.UserId;
            var userAuth = await ResolveHomeFeedUserAuthAsync(userId, cancellationToken);
            var platformAuth = await ResolveHomeFeedPlatformAuthAsync(cancellationToken);
            var resolvedAuth = ResolveHomeFeedBlobPathAsync(userAuth.BlobPath, platformAuth.BlobPath);

            SpotifyBlobService.SpotifyWebPlayerTokenInfo? tokenInfo = null;
            if (!string.IsNullOrWhiteSpace(resolvedAuth.BlobPath))
            {
                tokenInfo = await _blobService.GetWebPlayerTokenInfoAsync(resolvedAuth.BlobPath, cancellationToken);
                if (!isAuthenticated && tokenInfo is not null && tokenInfo.IsAnonymous == false)
                {
                    isAuthenticated = true;
                }
            }

            return new
            {
                isAuthenticated,
                userId,
                userActiveAccount = userAuth.ActiveAccount,
                platformActiveAccount = platformAuth.ActiveAccount,
                resolvedFrom = resolvedAuth.ResolvedFrom,
                resolvedBlobPath = resolvedAuth.BlobPath,
                tokenInfo = tokenInfo == null
                    ? null
                    : new
                    {
                        tokenInfo.IsAnonymous,
                        tokenInfo.Country,
                        tokenInfo.ClientId,
                        tokenInfo.Error
                    }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify home feed auth diagnostics failed.");
            return new { error = "auth_diagnostics_failed" };
        }
    }

    private sealed record HomeFeedResolvedAuth(string? BlobPath, string ResolvedFrom);

    private sealed record HomeFeedAccountAuthState(string? ActiveAccount, string? BlobPath);

    private async Task<HomeFeedAccountAuthState> ResolveHomeFeedUserAuthAsync(string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new HomeFeedAccountAuthState(null, null);
        }

        var userState = await _userAuthStore.LoadAsync(userId);
        var userBlob = SpotifyUserAuthStore.ResolveActiveWebPlayerBlobPath(userState);
        var validBlob = await ValidateHomeFeedBlobPathAsync(userBlob, cancellationToken);
        return new HomeFeedAccountAuthState(userState.ActiveAccount, validBlob);
    }

    private async Task<HomeFeedAccountAuthState> ResolveHomeFeedPlatformAuthAsync(CancellationToken cancellationToken)
    {
        var platformState = await _platformAuthService.LoadAsync();
        var activeAccount = platformState.Spotify?.ActiveAccount;
        var blobPath = platformState.Spotify?.Accounts
            .FirstOrDefault(a => a.Name.Equals(activeAccount ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            ?.WebPlayerBlobPath;
        var validBlob = await ValidateHomeFeedBlobPathAsync(blobPath, cancellationToken);
        return new HomeFeedAccountAuthState(activeAccount, validBlob);
    }

    private static HomeFeedResolvedAuth ResolveHomeFeedBlobPathAsync(
        string? userBlobPath,
        string? platformBlobPath)
    {
        if (!string.IsNullOrWhiteSpace(userBlobPath))
        {
            return new HomeFeedResolvedAuth(userBlobPath, "user");
        }

        if (!string.IsNullOrWhiteSpace(platformBlobPath))
        {
            return new HomeFeedResolvedAuth(platformBlobPath, "platform");
        }

        return new HomeFeedResolvedAuth(null, "none");
    }

    private async Task<string?> ValidateHomeFeedBlobPathAsync(string? blobPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(blobPath))
        {
            return null;
        }

        return await _blobService.IsWebPlayerBlobAsync(blobPath, cancellationToken)
            ? blobPath
            : null;
    }

    private static string GetObjectKeys(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        return string.Join(",", element.EnumerateObject().Select(p => p.Name));
    }

    private static bool TryResolveBrowseSections(JsonElement browseData, out JsonElement itemsElement)
    {
        itemsElement = default;
        if (browseData.TryGetProperty(SectionsKey, out var sectionsElement))
        {
            if (sectionsElement.ValueKind == JsonValueKind.Object &&
                sectionsElement.TryGetProperty(ItemsKey, out itemsElement) &&
                itemsElement.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            if (sectionsElement.ValueKind == JsonValueKind.Array)
            {
                itemsElement = sectionsElement;
                return true;
            }
        }

        if (browseData.TryGetProperty(SectionContainerKey, out var container) &&
            container.ValueKind == JsonValueKind.Object &&
            container.TryGetProperty(SectionsKey, out var containerSections) &&
            containerSections.ValueKind == JsonValueKind.Object &&
            containerSections.TryGetProperty(ItemsKey, out itemsElement) &&
            itemsElement.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        return false;
    }

    private static bool TryResolveBrowseData(JsonElement dataElement, out JsonElement browseData)
    {
        browseData = default;
        var resolvedBrowseData = BrowseRootKeys
            .Select(key => TryResolveNamedBrowseData(dataElement, key, out var resolved) ? resolved : (JsonElement?)null)
            .FirstOrDefault(static resolved => resolved.HasValue);
        if (resolvedBrowseData.HasValue)
        {
            browseData = resolvedBrowseData.Value;
            return true;
        }

        return TryResolveFallbackBrowseData(dataElement, out browseData);
    }

    private static bool TryResolveNamedBrowseData(JsonElement dataElement, string propertyName, out JsonElement browseData)
    {
        browseData = default;
        if (!dataElement.TryGetProperty(propertyName, out var candidate) || candidate.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (candidate.TryGetProperty(DataKey, out browseData) && browseData.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        browseData = candidate;
        return true;
    }

    private static bool TryResolveFallbackBrowseData(JsonElement dataElement, out JsonElement browseData)
    {
        browseData = default;
        foreach (var property in dataElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object ||
                !property.Name.Contains("browse", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.TryGetProperty(DataKey, out browseData) && browseData.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            browseData = property.Value;
            return true;
        }

        return false;
    }

    private static string? BuildBrowsePageUri(string? categoryId, string? uri)
    {
        if (!string.IsNullOrWhiteSpace(uri))
        {
            return uri;
        }

        if (string.IsNullOrWhiteSpace(categoryId))
        {
            return null;
        }

        return $"spotify:page:{categoryId.Trim()}";
    }

    private static string? FindFirstUriByPrefix(JsonElement element, string prefix)
    {
        foreach (var nested in EnumerateChildElements(element))
        {
            var directMatch = TryReadUriWithPrefix(nested, prefix);
            if (!string.IsNullOrWhiteSpace(directMatch))
            {
                return directMatch;
            }

            var descendantMatch = FindFirstUriByPrefix(nested, prefix);
            if (!string.IsNullOrWhiteSpace(descendantMatch))
            {
                return descendantMatch;
            }
        }

        return null;
    }

    private static List<string> FindUrisByPrefix(JsonElement element, string prefix)
    {
        var results = new List<string>();
        foreach (var nested in EnumerateChildElements(element))
        {
            var directMatch = TryReadUriWithPrefix(nested, prefix);
            if (!string.IsNullOrWhiteSpace(directMatch))
            {
                results.Add(directMatch);
            }

            results.AddRange(FindUrisByPrefix(nested, prefix));
        }

        return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<(JsonDocument? Document, bool ContainsFullList)> FetchFirstPlaylistSectionAsync(
        JsonDocument pageDoc,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        var directItems = ParseBrowsePlaylistItems(pageDoc);
        if (directItems.Count > 0)
        {
            return (pageDoc, true);
        }

        var sectionUris = FindUrisByPrefix(pageDoc.RootElement, "spotify:section:");
        foreach (var sectionUri in sectionUris)
        {
            var sectionDoc = await _pathfinderClient.FetchBrowseSectionWithBlobAsync(sectionUri, offset, limit, cancellationToken);
            if (sectionDoc is null)
            {
                continue;
            }

            var items = ParseBrowsePlaylistItems(sectionDoc);
            if (items.Count > 0)
            {
                return (sectionDoc, false);
            }
        }

        return (null, false);
    }

    private static List<object> DeduplicateBrowseItems(List<object> items)
    {
        var deduplicated = new List<object>(items.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            var uri = TryGetAnonymousString(item, UriKey);
            var key = !string.IsNullOrWhiteSpace(uri)
                ? uri
                : $"{TryGetAnonymousString(item, TypeKey)}:{TryGetAnonymousString(item, IdKey)}:{TryGetAnonymousString(item, NameKey)}";
            if (!seen.Add(key))
            {
                continue;
            }

            deduplicated.Add(item);
        }

        return deduplicated;
    }

    private async Task<object?> TryFetchTrendingSongsSectionAsync(CancellationToken cancellationToken)
    {
        if (!SpotifyBrowseEnabled)
        {
            return null;
        }

        var trendingFromUri = await TryFetchTrendingSongsSectionByUriAsync(cancellationToken);
        if (trendingFromUri != null)
        {
            return trendingFromUri;
        }

        var browseDoc = await _pathfinderClient.FetchBrowseAllAnonymousAsync(cancellationToken);
        if (browseDoc is null)
        {
            return null;
        }

        var categories = ParseBrowseCategories(browseDoc);
        if (categories.Count == 0)
        {
            return null;
        }

        return await FindTrendingSectionFromBrowseCategoriesAsync(categories, cancellationToken);
    }

    private async Task<object?> TryFetchTrendingSongsSectionByUriAsync(CancellationToken cancellationToken)
    {
        var tracks = await _pathfinderClient.FetchBrowseSectionTrackSummariesAnonymousAsync(
            TrendingSongsSectionUri,
            0,
            20,
            cancellationToken);
        if (tracks.Count == 0)
        {
            return null;
        }

        return new
        {
            uri = TrendingSongsSectionUri,
            title = TrendingSongsTitle,
            items = tracks.Select(MapSpotifyTrackSummaryToHomeTrendingItem).ToList()
        };
    }

    private static object MapSpotifyTrackSummaryToHomeTrendingItem(SpotifyTrackSummary track)
    {
        var uri = string.IsNullOrWhiteSpace(track.Id)
            ? track.SourceUrl
            : $"spotify:track:{track.Id}";

        return new
        {
            id = track.Id,
            uri,
            sourceUrl = track.SourceUrl,
            source = SpotifySource,
            type = TrackType,
            name = track.Name,
            artists = track.Artists ?? string.Empty,
            description = default(string?),
            coverUrl = track.ImageUrl,
            albumId = track.AlbumId,
            albumName = track.Album,
            durationMs = track.DurationMs,
            isrc = track.Isrc,
            previewUrl = track.PreviewUrl
        };
    }

    private static bool ContainsSectionTitle(IEnumerable<object> sections, string title)
    {
        return sections.Any(section =>
        {
            var current = TryGetAnonymousTitle(section);
            return !string.IsNullOrWhiteSpace(current) &&
                   current.Equals(title, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string? ReadAnonymousString(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name);
        return prop?.GetValue(obj) as string;
    }

    private static int? TryGetBrowseTotal(JsonElement root)
    {
        var dataElement = root.ValueKind == JsonValueKind.Object && root.TryGetProperty(DataKey, out var data)
            ? data
            : root;

        var total = TryGetIntAt(dataElement, "browseSection", SectionItemsKey, "pagingInfo", TotalKey);
        if (total.HasValue)
        {
            return total;
        }

        total = TryGetIntAt(dataElement, "browseSection", SectionItemsKey, "paging", TotalKey);
        if (total.HasValue)
        {
            return total;
        }

        return null;
    }

    private static List<TrendingBrowseCandidate> BuildTrendingBrowseCandidates(IEnumerable<object> categories)
    {
        return categories
            .Select(category => new TrendingBrowseCandidate(
                ReadAnonymousString(category, "id"),
                ReadAnonymousString(category, "uri"),
                ReadAnonymousString(category, "name") ?? string.Empty))
            .Where(static candidate => IsTrendingBrowseCandidate(candidate))
            .OrderByDescending(static candidate => candidate.Name.Contains("Charts", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static candidate => candidate.Name.Contains("Trending", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static candidate => candidate.Name.Contains("Top", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static bool IsTrendingBrowseCandidate(TrendingBrowseCandidate candidate)
    {
        return string.Equals(candidate.Id, "charts", StringComparison.OrdinalIgnoreCase)
               || string.Equals(candidate.Id, "toplists", StringComparison.OrdinalIgnoreCase)
               || candidate.Name.Contains("Charts", StringComparison.OrdinalIgnoreCase)
               || candidate.Name.Contains("Top", StringComparison.OrdinalIgnoreCase)
               || candidate.Name.Contains("Trending", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<object?> FindTrendingSectionFromBrowseCategoriesAsync(
        IEnumerable<object> categories,
        CancellationToken cancellationToken)
    {
        foreach (var candidate in BuildTrendingBrowseCandidates(categories))
        {
            var section = await TryFetchTrendingSectionFromCategoryAsync(candidate, cancellationToken);
            if (section != null)
            {
                return section;
            }
        }

        return null;
    }

    private async Task<object?> TryFetchTrendingSectionFromCategoryAsync(
        TrendingBrowseCandidate candidate,
        CancellationToken cancellationToken)
    {
        var pageUri = BuildBrowsePageUri(candidate.Id, candidate.Uri);
        if (string.IsNullOrWhiteSpace(pageUri))
        {
            return null;
        }

        var pageDoc = await _pathfinderClient.FetchBrowsePageAnonymousAsync(pageUri, 0, 20, 0, 20, cancellationToken);
        if (pageDoc is null)
        {
            return null;
        }

        return FindTrendingSection(ParseBrowsePageSections(pageDoc));
    }

    private static object? FindTrendingSection(IEnumerable<object> sections)
    {
        return sections.FirstOrDefault(section => TitleMatches(section, TrendingSongsTitle))
               ?? sections.FirstOrDefault(section => TitleContains(section, "Trending"));
    }

    private static bool TitleMatches(object section, string expectedTitle)
    {
        var title = TryGetAnonymousTitle(section) ?? string.Empty;
        return title.Equals(expectedTitle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TitleContains(object section, string expectedToken)
    {
        var title = TryGetAnonymousTitle(section) ?? string.Empty;
        return title.Contains(expectedToken, StringComparison.OrdinalIgnoreCase);
    }

    private static List<object> ParseBrowsePlaylistItems(JsonDocument doc)
    {
        if (!doc.RootElement.TryGetProperty(DataKey, out var dataElement))
        {
            return new List<object>();
        }

        var items = new List<object>();

        foreach (var sectionItems in EnumerateSectionItems(dataElement))
        {
            foreach (var item in sectionItems.EnumerateArray())
            {
                if (!TryGetContentData(item, out var contentData))
                {
                    continue;
                }

                var candidates = ExpandContentCandidates(contentData);
                var playlistItem = TryBuildBrowsePlaylistItem(item, contentData, candidates);
                if (playlistItem is null)
                {
                    continue;
                }
                items.Add(playlistItem);
            }
        }

        return items;
    }

    private static IEnumerable<JsonElement> EnumerateSectionItems(JsonElement element)
    {
        if (TryGetSectionItemsArray(element, out var items))
        {
            yield return items;
        }

        foreach (var nested in EnumerateChildElements(element))
        {
            foreach (var childItems in EnumerateSectionItems(nested))
            {
                yield return childItems;
            }
        }
    }

    private static object? TryBuildBrowsePlaylistItem(
        JsonElement item,
        JsonElement contentData,
        IEnumerable<JsonElement> candidates)
    {
        var uri = TryGetStringFromCandidates(candidates, UriKey)
                  ?? TryGetString(item, UriKey)
                  ?? string.Empty;
        var (itemType, _) = TryParseSpotifyUri(uri);
        if (string.IsNullOrWhiteSpace(uri) ||
            !uri.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(itemType ?? PlaylistType, PlaylistType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = TryGetStringAtFromCandidates(candidates, CardRepresentationKey, TitleKey, TransformedLabelKey)
                   ?? TryGetStringAtFromCandidates(candidates, CardRepresentationKey, TitleKey, TextKey)
                   ?? TryGetStringFromCandidates(candidates, NameKey)
                   ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new
        {
            name,
            description = TryGetStringAtFromCandidates(candidates, CardRepresentationKey, SubtitleKey, TransformedLabelKey)
                ?? TryGetStringAtFromCandidates(candidates, CardRepresentationKey, SubtitleKey, TextKey)
                ?? TryGetStringAtFromCandidates(candidates, SubtitleKey, TransformedLabelKey)
                ?? TryGetStringAtFromCandidates(candidates, SubtitleKey, TextKey)
                ?? TryGetStringFromCandidates(candidates, DescriptionKey)
                ?? string.Empty,
            imageUrl = TryGetStringAtFromCandidates(candidates, CardRepresentationKey, "artwork", SourcesKey, 0, UrlKey)
                ?? TryGetStringAtFromCandidates(candidates, "artwork", SourcesKey, 0, UrlKey)
                ?? TryGetStringAtFromCandidates(candidates, ImageKey, SourcesKey, 0, UrlKey)
                ?? TryGetStringAtFromCandidates(candidates, ImagesKey, ItemsKey, 0, SourcesKey, 0, UrlKey)
                ?? TryGetStringAtFromCandidates(candidates, CoverArtKey, SourcesKey, 0, UrlKey)
                ?? TryGetStringAtFromCandidates(candidates, VisualsKey, AvatarImageKey, SourcesKey, 0, UrlKey)
                ?? FindFirstImageUrl(contentData),
            type = PlaylistType,
            uri
        };
    }

    private static string BuildBrowseShapeSummary(JsonDocument doc)
    {
        try
        {
            var root = doc.RootElement;
            var hasData = root.TryGetProperty(DataKey, out var dataElement);
            JsonElement browseV2 = default;
            var hasBrowseV2 = hasData && dataElement.TryGetProperty("browseV2", out browseV2) && browseV2.ValueKind == JsonValueKind.Object;
            JsonElement browseData = default;
            var hasBrowseData = hasBrowseV2 && browseV2.TryGetProperty(DataKey, out browseData) && browseData.ValueKind == JsonValueKind.Object;
            JsonElement sections = default;
            var hasSections = hasBrowseData && browseData.TryGetProperty(SectionsKey, out sections) && sections.ValueKind == JsonValueKind.Object;
            JsonElement items = default;
            var hasItems = hasSections && sections.TryGetProperty(ItemsKey, out items) && items.ValueKind == JsonValueKind.Array;
            var itemCount = hasItems ? items.GetArrayLength() : 0;
            var dataKeys = hasData && dataElement.ValueKind == JsonValueKind.Object
                ? string.Join(",", dataElement.EnumerateObject().Select(p => p.Name).Take(8))
                : "none";
            var hasErrors = root.TryGetProperty("errors", out var errorsElement) && errorsElement.ValueKind == JsonValueKind.Array;
            var browseStartKeys = dataElement.TryGetProperty("browseStart", out var browseStart) && browseStart.ValueKind == JsonValueKind.Object
                ? string.Join(",", browseStart.EnumerateObject().Select(p => p.Name).Take(8))
                : "none";
            var browseStartHasSections = browseStart.ValueKind == JsonValueKind.Object &&
                (browseStart.TryGetProperty(SectionsKey, out _) || browseStart.TryGetProperty(SectionContainerKey, out _));
            return $"shape=data:{hasData} browseV2:{hasBrowseV2} dataNode:{hasBrowseData} sections:{hasSections} items:{hasItems} itemCount:{itemCount} dataKeys:{dataKeys} browseStartKeys:{browseStartKeys} browseStartHasSections:{browseStartHasSections} errors:{hasErrors}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "shape=unknown";
        }
    }

    private static string BuildBrowseDiagnostics(JsonDocument doc)
    {
        try
        {
            if (!doc.RootElement.TryGetProperty(DataKey, out var dataElement) || dataElement.ValueKind != JsonValueKind.Object)
            {
                return "diag=nodata";
            }

            if (!TryResolveBrowseData(dataElement, out var browseData))
            {
                var dataKeys = string.Join(",", dataElement.EnumerateObject().Select(p => p.Name).Take(12));
                return $"diag=browseData:missing dataKeys:{dataKeys}";
            }

            var browseKeys = browseData.ValueKind == JsonValueKind.Object
                ? string.Join(",", browseData.EnumerateObject().Select(p => p.Name).Take(12))
                : browseData.ValueKind.ToString();

            if (!TryResolveBrowseSections(browseData, out var itemsElement))
            {
                return $"diag=sections:missing browseKeys:{browseKeys}";
            }

            var sectionCount = itemsElement.ValueKind == JsonValueKind.Array ? itemsElement.GetArrayLength() : 0;
            if (sectionCount == 0)
            {
                return $"diag=sections:empty browseKeys:{browseKeys}";
            }

            var firstSection = itemsElement[0];
            var firstKeys = GetLimitedObjectKeys(firstSection);
            var sectionDataKeys = firstSection.ValueKind == JsonValueKind.Object &&
                                  firstSection.TryGetProperty(DataKey, out var sectionData) &&
                                  sectionData.ValueKind == JsonValueKind.Object
                ? GetLimitedObjectKeys(sectionData)
                : string.Empty;
            var sectionDetails = DescribeBrowseSectionItems(firstSection);
            var firstItemDetails = DescribeBrowseFirstItem(firstSection);

            return $"diag=browseKeys:{browseKeys} sectionCount:{sectionCount} firstKeys:{firstKeys} sectionDataKeys:{sectionDataKeys} sectionItemsKeys:{sectionDetails.SectionItemsKeys} sectionItemsCount:{sectionDetails.SectionItemsCount} itemKeys:{firstItemDetails.ItemKeys} contentDataKeys:{firstItemDetails.ContentDataKeys} contentDataInnerKeys:{firstItemDetails.ContentDataInnerKeys} cardRepKeys:{firstItemDetails.CardRepKeys} cardRepTitleKeys:{firstItemDetails.CardRepTitleKeys} contentDataInnerDataKeys:{firstItemDetails.ContentDataInnerDataKeys}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "diag=error";
        }
    }

    private sealed record BrowseSectionDetails(string SectionItemsKeys, string SectionItemsCount);

    private sealed record BrowseFirstItemDetails(
        string ItemKeys,
        string ContentDataKeys,
        string ContentDataInnerKeys,
        string ContentDataInnerDataKeys,
        string CardRepKeys,
        string CardRepTitleKeys);

    private static string GetLimitedObjectKeys(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.Object
            ? string.Join(",", element.EnumerateObject().Select(p => p.Name).Take(12))
            : element.ValueKind.ToString();
    }

    private static BrowseSectionDetails DescribeBrowseSectionItems(JsonElement firstSection)
    {
        if (firstSection.ValueKind == JsonValueKind.Object &&
            firstSection.TryGetProperty(SectionItemsKey, out var sectionItems) &&
            sectionItems.ValueKind == JsonValueKind.Object)
        {
            var count = sectionItems.TryGetProperty(ItemsKey, out var sectionItemList) && sectionItemList.ValueKind == JsonValueKind.Array
                ? sectionItemList.GetArrayLength().ToString()
                : string.Empty;
            return new BrowseSectionDetails(GetLimitedObjectKeys(sectionItems), count);
        }

        if (firstSection.ValueKind == JsonValueKind.Object &&
            firstSection.TryGetProperty(ItemsKey, out var items) &&
            items.ValueKind == JsonValueKind.Array)
        {
            return new BrowseSectionDetails(string.Empty, $"{items.GetArrayLength()}(items)");
        }

        return new BrowseSectionDetails(string.Empty, string.Empty);
    }

    private static BrowseFirstItemDetails DescribeBrowseFirstItem(JsonElement firstSection)
    {
        if (!TryResolveFirstBrowseItem(firstSection, out var firstItem))
        {
            return new BrowseFirstItemDetails(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var itemKeys = GetLimitedObjectKeys(firstItem);
        if (!firstItem.TryGetProperty(ContentKey, out var content) ||
            content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty(DataKey, out var contentData) ||
            contentData.ValueKind != JsonValueKind.Object)
        {
            return new BrowseFirstItemDetails(itemKeys, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var contentDataKeys = GetLimitedObjectKeys(contentData);
        if (!contentData.TryGetProperty(DataKey, out var inner) || inner.ValueKind != JsonValueKind.Object)
        {
            return new BrowseFirstItemDetails(itemKeys, contentDataKeys, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var contentDataInnerKeys = GetLimitedObjectKeys(inner);
        var cardRepKeys = inner.TryGetProperty("cardRepresentation", out var cardRep) && cardRep.ValueKind == JsonValueKind.Object
            ? GetLimitedObjectKeys(cardRep)
            : string.Empty;
        var cardRepTitleKeys = cardRepKeys.Length > 0 &&
                               cardRep.TryGetProperty("title", out var cardRepTitle) &&
                               cardRepTitle.ValueKind == JsonValueKind.Object
            ? GetLimitedObjectKeys(cardRepTitle)
            : string.Empty;
        var contentDataInnerDataKeys = inner.TryGetProperty(DataKey, out var innerData) && innerData.ValueKind == JsonValueKind.Object
            ? GetLimitedObjectKeys(innerData)
            : string.Empty;

        return new BrowseFirstItemDetails(itemKeys, contentDataKeys, contentDataInnerKeys, contentDataInnerDataKeys, cardRepKeys, cardRepTitleKeys);
    }

    private static bool TryResolveFirstBrowseItem(JsonElement firstSection, out JsonElement firstItem)
    {
        firstItem = default;
        if (firstSection.ValueKind == JsonValueKind.Object &&
            firstSection.TryGetProperty(SectionItemsKey, out var sectionItemsForItem) &&
            sectionItemsForItem.ValueKind == JsonValueKind.Object &&
            sectionItemsForItem.TryGetProperty(ItemsKey, out var sectionItemsList) &&
            sectionItemsList.ValueKind == JsonValueKind.Array &&
            sectionItemsList.GetArrayLength() > 0)
        {
            firstItem = sectionItemsList[0];
            return true;
        }

        if (firstSection.ValueKind == JsonValueKind.Object &&
            firstSection.TryGetProperty(ItemsKey, out var itemsAlt) &&
            itemsAlt.ValueKind == JsonValueKind.Array &&
            itemsAlt.GetArrayLength() > 0)
        {
            firstItem = itemsAlt[0];
            return true;
        }

        return false;
    }

    private static List<object> MapHomeSections(IEnumerable<object> sections)
    {
        var result = new List<object>();
        foreach (var section in sections)
        {
            if (!TryMapHomeSection(section, out var mappedSection))
            {
                continue;
            }

            result.Add(mappedSection);
        }

        return result;
    }

    private static object? TryBuildPopularRadioSectionFromFanSections(IReadOnlyList<object> sections)
    {
        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            var title = TryGetAnonymousTitle(section);
            if (string.IsNullOrWhiteSpace(title) || !title.StartsWith("For fans of", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var item in TryGetAnonymousItems(section) ?? new List<object>())
            {
                var type = TryGetAnonymousString(item, TypeKey) ?? string.Empty;
                var uri = TryGetAnonymousString(item, UriKey) ?? string.Empty;
                var name = TryGetAnonymousString(item, NameKey) ?? TryGetAnonymousString(item, TitleKey) ?? string.Empty;
                if ((type.Equals(PlaylistType, StringComparison.OrdinalIgnoreCase) || type.Equals(StationType, StringComparison.OrdinalIgnoreCase)) &&
                    (name.Contains("radio", StringComparison.OrdinalIgnoreCase) || uri.StartsWith("spotify:station:", StringComparison.OrdinalIgnoreCase)) &&
                    seen.Add(string.IsNullOrWhiteSpace(uri) ? $"{type}:{TryGetAnonymousString(item, IdKey)}" : uri))
                {
                    items.Add(item);
                }
            }
        }
        return items.Count < 4 ? null : new { uri = "spotify:section:popular-radio-synth", title = PopularRadioTitle, items = items.Take(20).ToList() };
    }

    private static bool TryMapHomeSection(object section, out object mappedSection)
    {
        mappedSection = null!;
        var title = TryGetAnonymousTitle(section);
        if (string.IsNullOrWhiteSpace(title) || ContainsAnyToken(title, PersonalSectionKeywords))
        {
            return false;
        }

        var items = TryGetAnonymousItems(section);
        if (items == null || items.Count == 0)
        {
            return false;
        }

        var mappedItems = items
            .Select(item => MapHomeSectionItem(title, item))
            .Where(item => item is not null)
            .Cast<object>()
            .ToList();
        if (mappedItems.Count == 0)
        {
            return false;
        }

        var preserveAllItems = TryGetAnonymousBool(section, "__preserveAllItems") == true
                               || TryGetAnonymousBool(section, "preserveAllItems") == true;
        var pagePath = TryGetAnonymousString(section, "pagePath") ?? string.Empty;
        var hasMore = TryGetAnonymousBool(section, "hasMore") ?? false;
        mappedSection = new
        {
            source = SpotifySource,
            title,
            layout = "row",
            pagePath,
            hasMore,
            __preserveAllItems = preserveAllItems,
            preserveAllItems,
            items = mappedItems
        };
        return true;
    }

    private static object? MapHomeSectionItem(string sectionTitle, object? item)
    {
        if (item == null)
        {
            return null;
        }

        var itemType = TryGetAnonymousString(item, "type") ?? PlaylistType;
        var itemId = TryGetAnonymousString(item, "id") ?? string.Empty;
        var itemUri = ResolveMappedItemUri(item, itemType, itemId);
        var name = TryGetAnonymousString(item, "name") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (!string.Equals(itemType, ArtistType, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(itemId)
            && string.IsNullOrWhiteSpace(itemUri))
        {
            return null;
        }

        var artists = TryGetAnonymousString(item, ArtistsKey);
        var description = TryGetAnonymousString(item, DescriptionKey);
        if (IsPersonalSpotifyHomeItem(sectionTitle, itemType, name, artists, description, itemUri))
        {
            return null;
        }
        var coverUrl = TryGetAnonymousString(item, "coverUrl");
        var albumName = TryGetAnonymousString(item, "albumName") ?? TryGetAnonymousString(item, AlbumKey);
        var durationMs = TryGetAnonymousInt(item, "durationMs");
        var sourceUrl = TryGetAnonymousString(item, "sourceUrl");
        var isrc = TryGetAnonymousString(item, "isrc");
        var deezerId = TryGetAnonymousString(item, "deezerId");
        var trackCount = TryGetAnonymousInt(item, TrackCountKey)
                         ?? TryGetAnonymousInt(item, "nb_tracks")
                         ?? TryGetAnonymousInt(item, "track_count");
        var followers = TryGetAnonymousInt(item, FollowersKey) ?? TryGetAnonymousInt(item, "fans");
        var isPublic = TryGetAnonymousBool(item, PublicKey) ?? TryGetAnonymousBool(item, "isPublic");
        var collaborative = TryGetAnonymousBool(item, CollaborativeKey) ?? TryGetAnonymousBool(item, "isCollaborative");
        var normalizedArtists = NormalizeMappedArtists(itemType, artists);
        var normalizedDescription = NormalizeMappedDescription(description);
        var subtitle = BuildMappedSubtitle(itemType, normalizedArtists, normalizedDescription, trackCount, followers);

        return new
        {
            source = SpotifySource,
            id = itemId,
            uri = itemUri,
            type = itemType,
            name,
            title = name,
            artists = normalizedArtists,
            subtitle,
            description = normalizedDescription,
            coverUrl,
            albumName,
            durationMs,
            sourceUrl,
            isrc,
            deezerId,
            trackCount,
            nb_tracks = trackCount,
            followers,
            fans = followers,
            @public = isPublic,
            collaborative,
            image = coverUrl
        };
    }

    private static string ResolveMappedItemUri(object item, string itemType, string itemId)
    {
        var itemUri = TryGetAnonymousString(item, "uri") ?? string.Empty;
        return string.IsNullOrWhiteSpace(itemUri) && !string.IsNullOrWhiteSpace(itemType) && !string.IsNullOrWhiteSpace(itemId)
            ? $"spotify:{itemType}:{itemId}"
            : itemUri;
    }

    private static Task<List<object>> MapHomeSectionsAsync(
        IEnumerable<object> sections,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(MapHomeSections(sections));
    }

    private static string BuildMappedSubtitle(
        string itemType,
        string? artists,
        string? description,
        int? trackCount,
        int? followers)
    {
        if (string.Equals(itemType, PlaylistType, StringComparison.OrdinalIgnoreCase))
        {
            var parts = new List<string>(2);
            if (trackCount is > 0)
            {
                parts.Add($"{trackCount.Value} tracks");
            }

            if (followers is > 0)
            {
                parts.Add($"{followers.Value} followers");
            }

            if (parts.Count > 0)
            {
                return string.Join(" - ", parts);
            }
        }
        else if (string.Equals(itemType, ArtistType, StringComparison.OrdinalIgnoreCase) &&
                 followers is > 0)
        {
            return $"{followers.Value} followers";
        }

        if (!string.IsNullOrWhiteSpace(artists))
        {
            return artists.Trim();
        }

        return description ?? string.Empty;
    }

    private static string? NormalizeMappedArtists(string? itemType, string? artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
        {
            return null;
        }

        var value = artists.Trim();
        if (string.Equals(itemType, PlaylistType, StringComparison.OrdinalIgnoreCase) &&
            value.Equals(SpotifySource, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value;
    }

    private static string? NormalizeMappedDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var decoded = System.Net.WebUtility.HtmlDecode(description);
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return null;
        }

        var withoutTags = ReplaceWithTimeout(decoded, "<[^>]+>", " ");
        var compact = ReplaceWithTimeout(withoutTags, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(compact) ? null : compact;
    }

    private static List<string> ExtractSectionTitles(IEnumerable<object> sections)
    {
        return sections
            .Select(TryGetAnonymousTitle)
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Select(title => title!)
            .ToList();
    }

    private static List<string> FindDuplicateTitles(IEnumerable<object> sections)
    {
        return sections
            .Select(TryGetAnonymousTitle)
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .GroupBy(title => title!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
    }

    private static List<object> SummarizeSections(IEnumerable<object> sections, string source)
    {
        var summaries = new List<object>();
        foreach (var section in sections)
        {
            var title = TryGetAnonymousTitle(section);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var items = TryGetAnonymousItems(section);
            summaries.Add(new
            {
                source,
                title,
                uri = TryGetAnonymousUri(section),
                itemCount = items?.Count ?? 0
            });
        }

        return summaries;
    }

    private static string? TryGetAnonymousUri(object section)
    {
        try
        {
            var type = section.GetType();
            return type.GetProperty("uri")?.GetValue(section)?.ToString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private Task<string> ResolveHomeFeedCacheKeyAsync()
        => SpotifyHomeFeedCacheKey.ResolveAsync(
            DefaultCacheKey,
            _userContext,
            _userAuthStore,
            _platformAuthService);

    private static string ResolveHomeFeedCacheRoot()
    {
        return AppDataPathResolver.ResolveDataRootOrDefault(AppDataPathResolver.GetDefaultWorkersDataDir());
    }

    private static void TryDeleteHomeFeedCache()
    {
        try
        {
            var configDir = ResolveHomeFeedCacheRoot();
            var spotifyDir = Path.Join(configDir, SpotifySource);
            if (!Directory.Exists(spotifyDir))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(spotifyDir, "home-feed-cache*.json")
                         .Concat(Directory.EnumerateFiles(spotifyDir, PersistedHomeFeedFilePrefix + "*.json")))
            {
                try
                {
                    System.IO.File.Delete(file);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Best-effort delete only.
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort delete only.
        }
    }

    private static void TryDeleteBrowseCategoriesCache()
    {
        try
        {
            var path = Path.Join(ResolveHomeFeedCacheRoot(), "spotify/browse-categories-cache.json");
            if (!System.IO.File.Exists(path))
            {
                return;
            }

            System.IO.File.Delete(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort delete only.
        }
    }

    private static bool IsPersonalSpotifyHomeItem(string sectionTitle, string itemType, string name, string? artists, string? description, string uri)
    {
        if (ContainsAnyToken(sectionTitle, PersonalSectionKeywords)) return true;
        return !itemType.Equals(ArtistType, StringComparison.OrdinalIgnoreCase) &&
               (ContainsAnyToken(name, PersonalItemKeywords) || ContainsAnyToken(artists, PersonalItemKeywords) ||
                ContainsAnyToken(description, PersonalItemKeywords) || ContainsAnyToken(uri, PersonalItemKeywords));
    }

    private static bool ContainsAnyToken(string? value, string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return tokens.Any(token => value.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static List<object>? TryGetAnonymousItems(object section)
    {
        var prop = section.GetType().GetProperty(ItemsKey);
        if (prop?.GetValue(section) is IEnumerable<object> items)
        {
            return items.ToList();
        }
        return null;
    }

    private static string? TryGetAnonymousString(object target, string name)
    {
        var prop = target.GetType().GetProperty(name);
        if (prop?.GetValue(target) is string value)
        {
            return value;
        }
        return null;
    }

    private static int? TryGetAnonymousInt(object target, string name)
    {
        var prop = target.GetType().GetProperty(name);
        var propValue = prop?.GetValue(target);
        if (propValue is int value)
        {
            return value;
        }

        if (propValue is long longValue && longValue <= int.MaxValue && longValue >= int.MinValue)
        {
            return (int)longValue;
        }

        if (propValue is string text &&
            int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool? TryGetAnonymousBool(object target, string name)
    {
        var prop = target.GetType().GetProperty(name);
        var propValue = prop?.GetValue(target);
        if (propValue is bool value)
        {
            return value;
        }

        if (propValue is string text && bool.TryParse(text, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? TryGetAnonymousTitle(object section)
    {
        if (section is null)
        {
            return null;
        }
        var prop = section.GetType().GetProperty("title");
        if (prop?.GetValue(section) is string titleValue)
        {
            return titleValue.Trim();
        }
        return null;
    }

    private static string? FindFirstImageUrl(JsonElement element)
    {
        foreach (var nested in EnumerateChildElements(element))
        {
            var directImageUrl = TryReadImageUrl(nested);
            if (!string.IsNullOrWhiteSpace(directImageUrl))
            {
                return directImageUrl;
            }

            var descendantImageUrl = FindFirstImageUrl(nested);
            if (!string.IsNullOrWhiteSpace(descendantImageUrl))
            {
                return descendantImageUrl;
            }
        }

        return null;
    }

    private static string? TryGetString(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
            {
                return null;
            }
            current = next;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static bool TryNavigate(JsonElement element, object[] path, out JsonElement current)
    {
        current = element;
        if (path.Length == 0)
        {
            return false;
        }

        foreach (var segment in path)
        {
            if (segment is string name && TryGetProperty(current, name, out current))
            {
                continue;
            }

            if (segment is int index && TryGetArrayElement(current, index, out current))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement property)
    {
        property = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out property);
    }

    private static bool TryGetArrayElement(JsonElement element, int index, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var length = element.GetArrayLength();
        if (index < 0 || index >= length)
        {
            return false;
        }

        value = element[index];
        return true;
    }

    private static bool TryGetSectionItemsArray(JsonElement element, out JsonElement items)
    {
        items = default;
        return TryGetProperty(element, SectionItemsKey, out var sectionItems)
            && TryGetProperty(sectionItems, ItemsKey, out items)
            && items.ValueKind == JsonValueKind.Array;
    }

    private static IEnumerable<JsonElement> EnumerateChildElements(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                yield return property.Value;
            }

            yield break;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var item in element.EnumerateArray())
        {
            yield return item;
        }
    }

    private static string? TryReadUriWithPrefix(JsonElement element, string prefix)
    {
        if (!TryGetProperty(element, "uri", out var uriElement) || uriElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = uriElement.GetString();
        return !string.IsNullOrWhiteSpace(value) && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value
            : null;
    }

    private static string? TryReadImageUrl(JsonElement element)
    {
        if (!TryGetProperty(element, UrlKey, out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = urlElement.GetString();
        return IsSpotifyImageHost(value) ? value : null;
    }

    private static bool IsSpotifyImageHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("i.scdn.co", StringComparison.OrdinalIgnoreCase)
            || value.Contains("spotifycdn.com", StringComparison.OrdinalIgnoreCase)
            || value.Contains("scdn.co", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetStringAt(JsonElement element, params object[] path)
    {
        if (!TryNavigate(element, path, out var current))
        {
            return null;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static int? TryGetIntAt(JsonElement element, params object[] path)
    {
        if (!TryNavigate(element, path, out var current))
        {
            return null;
        }

        if (current.ValueKind == JsonValueKind.Number && current.TryGetInt32(out var number))
        {
            return number;
        }

        if (current.ValueKind == JsonValueKind.Number &&
            current.TryGetInt64(out var longNumber) &&
            longNumber <= int.MaxValue &&
            longNumber >= int.MinValue)
        {
            return (int)longNumber;
        }

        if (current.ValueKind == JsonValueKind.String &&
            int.TryParse(current.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool? TryGetBoolAt(JsonElement element, params object[] path)
    {
        if (!TryNavigate(element, path, out var current))
        {
            return null;
        }

        if (current.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (current.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (current.ValueKind == JsonValueKind.String &&
            bool.TryParse(current.GetString(), out var parsed))
        {
            return parsed;
        }

        if (current.ValueKind == JsonValueKind.Number && current.TryGetInt32(out var numericBool))
        {
            return numericBool != 0;
        }

        return null;
    }

    private static string? ExtractArtistsFromItems(JsonElement element, string containerName, string itemsName)
    {
        if (!element.TryGetProperty(containerName, out var container) ||
            container.ValueKind != JsonValueKind.Object ||
            !container.TryGetProperty(itemsName, out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var artist in items.EnumerateArray())
        {
            var name = TryGetString(artist, ProfileKey, "name") ?? TryGetString(artist, "name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return names.Count > 0 ? string.Join(", ", names) : null;
    }
}
