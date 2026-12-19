using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.YouTube;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace DeezSpoTag.Web.Services.DiscoverySpotlight;

/// <summary>
/// Builds and caches Discovery Spotlight candidates from existing
/// DeezSpoTag services. Generators are independent: one failing generator
/// never blocks the others or the homepage. Candidates are served
/// cache-first with stale-while-revalidate; soundtrack candidates are
/// re-filtered against the currently enabled soundtrack libraries on every
/// serve, so disabling a library removes its discoveries immediately.
/// </summary>
public sealed class DiscoverySpotlightService
{
    // One uniform cache period for the whole hero: every candidate (server
    // and client-feed alike) refreshes on this cadence so no section lags
    // behind the others. The client polls more often (5 min) and simply
    // re-serves this cache until it expires. Between midnight and 06:00
    // local time the hero does not update at all: the last cached generation
    // keeps being served and no rebuild is scheduled.
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromHours(8);
    internal static readonly TimeOnly QuietHoursStart = new(0, 0);
    internal static readonly TimeOnly QuietHoursEnd = new(6, 0);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromSeconds(30);
    // The last good generation is also persisted (through the existing
    // metadata cache) so a homepage request right after an app restart can
    // render the hero immediately instead of waiting for a background
    // rebuild. Restoration is local-cache only: no provider calls are ever
    // made on the request path.
    private const string PersistedGenerationType = "discovery-spotlight-generation";
    private static readonly JsonSerializerOptions PersistedGenerationJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Held generations are scoped per user/market (see BuildScopeKey); the
    // dictionary is only touched while Gate is held.
    private static readonly Dictionary<string, DiscoverySpotlightResponse> HeldGenerations = new(StringComparer.Ordinal);
    private static int RebuildRunning;
    private static readonly SemaphoreSlim YouTubeTrendingGate = new(1, 1);
    // Local-library identity index, cached against the library watermark so
    // serve-time filtering stays current as downloads land without
    // re-reading the whole library per request.
    private static readonly SemaphoreSlim LocalIndexGate = new(1, 1);
    private static string? LocalIndexWatermark;
    private static HashSet<string>? LocalContentKeysCache;
    // Seeded per process (not zero) so an app restart does not replay the
    // identical first artist/rediscovery sample every time.
    private static int ArtistCursor = Random.Shared.Next();
    private static int RediscoveryCursor = Random.Shared.Next();
    private static HashSet<string>? EligibleSoundtrackKeys;
    private static DateTimeOffset EligibleSoundtrackKeysAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan EligibleKeysTtl = TimeSpan.FromSeconds(60);

    private readonly ISettingsService _settings;
    private readonly LibraryRepository _library;
    private readonly DeezerClient _deezer;
    private readonly SpotifyArtistService _spotifyArtists;
    private readonly MediaServerSoundtrackStore _soundtrackStore;
    private readonly MediaServerSoundtrackCacheRepository _soundtrackCache;
    private readonly SpotifyMetadataCacheRepository _generationCache;
    private readonly DiscoverySpotlightHistoryRepository _history;
    private readonly ISpotifyUserContextAccessor _userContext;
    private readonly AppleMusicCatalogService _appleCatalog;
    private readonly YouTubeMusicSearchClient _youTubeClient;
    private readonly IMemoryCache _memoryCache;
    private readonly DeezerGatewayService _deezerGateway;
    private readonly AudiomackApiClient _audiomackClient;
    private readonly PlatformAuthService _platformAuth;
    private readonly PersonalGenreStore _genreStore;
    private readonly SpotifyHomeFeedRuntimeService _homeFeedRuntime;
    private readonly LibraryRecommendationService _recommendations;
    private readonly MixService _mixes;
    private readonly MelodayService _meloday;
    private readonly MelodayCoverComposer _melodayCovers;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DiscoverySpotlightService> _logger;

    public DiscoverySpotlightService(
        ISettingsService settings,
        LibraryRepository library,
        DeezerClient deezer,
        SpotifyArtistService spotifyArtists,
        MediaServerSoundtrackStore soundtrackStore,
        MediaServerSoundtrackCacheRepository soundtrackCache,
        SpotifyMetadataCacheRepository generationCache,
        DiscoverySpotlightHistoryRepository history,
        ISpotifyUserContextAccessor userContext,
        AppleMusicCatalogService appleCatalog,
        YouTubeMusicSearchClient youTubeClient,
        IMemoryCache memoryCache,
        DeezerGatewayService deezerGateway,
        AudiomackApiClient audiomackClient,
        PlatformAuthService platformAuth,
        PersonalGenreStore genreStore,
        SpotifyHomeFeedRuntimeService homeFeedRuntime,
        LibraryRecommendationService recommendations,
        MixService mixes,
        MelodayService meloday,
        MelodayCoverComposer melodayCovers,
        IServiceScopeFactory scopeFactory,
        ILogger<DiscoverySpotlightService> logger)
    {
        _settings = settings;
        _library = library;
        _deezer = deezer;
        _spotifyArtists = spotifyArtists;
        _soundtrackStore = soundtrackStore;
        _soundtrackCache = soundtrackCache;
        _generationCache = generationCache;
        _history = history;
        _userContext = userContext;
        _appleCatalog = appleCatalog;
        _youTubeClient = youTubeClient;
        _memoryCache = memoryCache;
        _deezerGateway = deezerGateway;
        _audiomackClient = audiomackClient;
        _platformAuth = platformAuth;
        _genreStore = genreStore;
        _homeFeedRuntime = homeFeedRuntime;
        _recommendations = recommendations;
        _mixes = mixes;
        _meloday = meloday;
        _melodayCovers = melodayCovers;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<DiscoverySpotlightResponse> GetAsync(bool refresh, CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        if (!settings.DiscoverySpotlightEnabled)
        {
            return new DiscoverySpotlightResponse { Enabled = false, GeneratedAtUtc = DateTimeOffset.UtcNow };
        }

        var categories = NormalizeCategories(settings.DiscoverySpotlightCategories);
        var scopeKey = BuildScopeKey(settings, _userContext?.UserId);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var held = await EnsureHeldGenerationAsync(scopeKey, cancellationToken);

            var fresh = held is not null
                && !refresh
                && !IsExpired(held, DateTimeOffset.UtcNow);
            if (fresh)
            {
                return await ServeAsync(held!, stale: false, categories, scopeKey, cancellationToken);
            }

            if (held is not null)
            {
                // Overnight quiet hours (00:00-06:00 local): serve the last
                // held generation as-is and do not update, even past its
                // expiry. Updates resume after 06:00 (NextCheckAtUtc points
                // there so clients wake exactly when refresh resumes).
                if (!IsQuietHours(DateTime.Now))
                {
                    ScheduleRebuild(scopeKey, bootstrap: false);
                }

                return await ServeAsync(held, stale: true, categories, scopeKey, cancellationToken);
            }

            // Cold cache: never build provider-backed candidates on the
            // request path. Return empty immediately (the hero polls) while
            // the background rebuild fills the cache. A cold cache may be
            // populated once even in quiet hours; it then stays frozen
            // until 06:00 like any other generation.
            ScheduleRebuild(scopeKey, bootstrap: true);
            return new DiscoverySpotlightResponse
            {
                Enabled = true,
                Stale = true,
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                Candidates = new List<DiscoveryCandidate>()
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    private void ScheduleRebuild(string scopeKey, bool bootstrap)
    {
        if (Interlocked.CompareExchange(ref RebuildRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<DiscoverySpotlightService>();
                await service.BuildAndPublishAsync(scopeKey, bootstrap, CancellationToken.None);
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogWarning(ex, "Discovery Spotlight background rebuild failed; serving held generation.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Discovery Spotlight background rebuild failed; serving held generation.");
            }
            finally
            {
                Interlocked.Exchange(ref RebuildRunning, 0);
            }
        });
    }

    /// <summary>
    /// Builds a complete replacement generation and publishes it atomically
    /// (memory + durable cache). Empty builds never replace a held set, and
    /// a non-bootstrap build that finishes during quiet hours is discarded
    /// so the frozen generation cannot change overnight. Returns whether a
    /// generation was published. Caller must not hold Gate.
    /// </summary>
    internal async Task<bool> BuildAndPublishAsync(string scopeKey, bool bootstrap, CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        if (!settings.DiscoverySpotlightEnabled)
        {
            return false;
        }

        var categories = NormalizeCategories(settings.DiscoverySpotlightCategories);
        var built = await BuildAsync(categories, cancellationToken);
        if (!built.Enabled || built.Candidates.Count == 0)
        {
            return false;
        }

        EnsureGenerationIdentity(built);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!bootstrap && IsQuietHours(DateTime.Now))
            {
                return false;
            }

            HeldGenerations[scopeKey] = built;
        }
        finally
        {
            Gate.Release();
        }

        await PersistGenerationAsync(built, scopeKey, cancellationToken);
        return true;
    }

    /// <summary>
    /// Proactive refresh used by the hosted scheduler: publishes when the
    /// held generation is due (respecting quiet hours) and returns how long
    /// the scheduler should sleep before re-checking.
    /// </summary>
    public async Task<TimeSpan> RefreshIfDueAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        if (!settings.DiscoverySpotlightEnabled)
        {
            return TimeSpan.FromHours(1);
        }

        var scopeKey = BuildScopeKey(settings, _userContext?.UserId);
        DiscoverySpotlightResponse? held;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            held = await EnsureHeldGenerationAsync(scopeKey, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }

        var nowLocal = DateTime.Now;
        if (IsQuietHours(nowLocal) && held is not null)
        {
            return QuietEndDelay(nowLocal);
        }

        if (held is not null && !IsExpired(held, DateTimeOffset.UtcNow))
        {
            var untilExpiry = held.ExpiresAtUtc!.Value - DateTimeOffset.UtcNow;
            return untilExpiry > TimeSpan.Zero ? untilExpiry : TimeSpan.FromSeconds(30);
        }

        if (Interlocked.CompareExchange(ref RebuildRunning, 1, 0) != 0)
        {
            return TimeSpan.FromSeconds(30);
        }

        try
        {
            var published = await BuildAndPublishAsync(scopeKey, bootstrap: held is null, cancellationToken);
            if (!published)
            {
                // Bounded retry: keep serving the held generation.
                return TimeSpan.FromMinutes(2);
            }

            await Gate.WaitAsync(cancellationToken);
            try
            {
                held = await EnsureHeldGenerationAsync(scopeKey, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }

            var expiry = held?.ExpiresAtUtc ?? DateTimeOffset.UtcNow.Add(CacheTtl);
            var delay = expiry - DateTimeOffset.UtcNow;
            return delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(30);
        }
        finally
        {
            Interlocked.Exchange(ref RebuildRunning, 0);
        }
    }

    /// <summary>
    /// Records that the given candidate of the currently held generation was
    /// shown to this user. Idempotent; rejects keys outside the generation.
    /// </summary>
    public async Task<bool> RecordImpressionAsync(string? generationId, string? canonicalKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(generationId) || string.IsNullOrWhiteSpace(canonicalKey))
        {
            return false;
        }

        var settings = _settings.LoadSettings();
        if (!settings.DiscoverySpotlightEnabled)
        {
            return false;
        }

        var scopeKey = BuildScopeKey(settings, _userContext?.UserId);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var held = await EnsureHeldGenerationAsync(scopeKey, cancellationToken);
            if (held is null || !GenerationMatches(held, generationId))
            {
                return false;
            }

            var key = canonicalKey.Trim();
            if (!held.Candidates.Any(candidate =>
                    string.Equals(candidate.CanonicalKey, key, StringComparison.Ordinal)))
            {
                return false;
            }

            return await _history.RecordAsync(scopeKey, held.GenerationId, key, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// One-time migration of device-local watch history into server history,
    /// restricted to keys that belong to the currently held generation.
    /// </summary>
    public async Task<int> ImportLegacyHistoryAsync(string? generationId, IReadOnlyList<string>? canonicalKeys, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(generationId) || canonicalKeys is null || canonicalKeys.Count == 0)
        {
            return 0;
        }

        var settings = _settings.LoadSettings();
        if (!settings.DiscoverySpotlightEnabled)
        {
            return 0;
        }

        var scopeKey = BuildScopeKey(settings, _userContext?.UserId);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var held = await EnsureHeldGenerationAsync(scopeKey, cancellationToken);
            if (held is null || !GenerationMatches(held, generationId))
            {
                return 0;
            }

            var memberKeys = held.Candidates
                .Select(candidate => candidate.CanonicalKey)
                .ToHashSet(StringComparer.Ordinal);
            var valid = canonicalKeys
                .Where(key => key is not null && memberKeys.Contains(key.Trim()))
                .Select(key => key!.Trim())
                .ToList();
            return await _history.ImportAsync(scopeKey, held.GenerationId, valid, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<DiscoverySpotlightResponse?> EnsureHeldGenerationAsync(string scopeKey, CancellationToken cancellationToken)
    {
        // Caller holds Gate.
        if (HeldGenerations.TryGetValue(scopeKey, out var held))
        {
            return held;
        }

        var restored = await TryRestorePersistedGenerationAsync(scopeKey, cancellationToken);
        if (restored is not null)
        {
            HeldGenerations[scopeKey] = restored;
        }

        return restored;
    }

    private async Task<DiscoverySpotlightResponse?> TryRestorePersistedGenerationAsync(string scopeKey, CancellationToken cancellationToken)
    {
        try
        {
            var entry = await _generationCache.TryGetAsync(PersistedGenerationType, scopeKey, cancellationToken);
            if (entry is null
                || !TryDeserializePersistedGeneration(entry.PayloadJson, out var restored)
                || restored is null)
            {
                return null;
            }

            EnsureGenerationIdentity(restored);
            return restored;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight persisted generation could not be restored; serving without it.");
            return null;
        }
    }

    private async Task PersistGenerationAsync(DiscoverySpotlightResponse built, string scopeKey, CancellationToken cancellationToken)
    {
        if (!built.Enabled || built.Candidates.Count == 0)
        {
            return;
        }

        try
        {
            EnsureGenerationIdentity(built);
            await _generationCache.UpsertAsync(
                PersistedGenerationType,
                scopeKey,
                SerializePersistedGeneration(built),
                built.GeneratedAtUtc,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight generation could not be persisted.");
        }
    }

    internal static string BuildScopeKey(DeezSpoTagSettings settings, string? userId)
    {
        var user = string.IsNullOrWhiteSpace(userId) ? "default" : userId.Trim();
        var country = (settings.DeezerCountry ?? string.Empty).Trim().ToUpperInvariant();
        var language = (settings.DeezerLanguage ?? string.Empty).Trim();
        var youtubeCountry = (settings.YouTubeMusicCountry ?? string.Empty).Trim().ToUpperInvariant();
        return $"{user}|{country}|{language}|{youtubeCountry}";
    }

    internal static void EnsureGenerationIdentity(DiscoverySpotlightResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.GenerationId))
        {
            response.GenerationId = $"gen-{response.GeneratedAtUtc.UtcTicks:x}";
        }

        response.ExpiresAtUtc ??= response.GeneratedAtUtc.Add(CacheTtl);
    }

    internal static bool IsExpired(DiscoverySpotlightResponse response, DateTimeOffset utcNow)
    {
        EnsureGenerationIdentity(response);
        return utcNow >= response.ExpiresAtUtc!.Value;
    }

    internal static bool GenerationMatches(DiscoverySpotlightResponse response, string? generationId)
    {
        EnsureGenerationIdentity(response);
        return !string.IsNullOrWhiteSpace(generationId)
            && string.Equals(response.GenerationId, generationId.Trim(), StringComparison.Ordinal);
    }

    /// <summary>Delay from a quiet-hours local time until the next 06:00 local.</summary>
    internal static TimeSpan QuietEndDelay(DateTime localNow)
    {
        var end = DateTime.SpecifyKind(localNow.Date.AddHours(QuietHoursEnd.Hour), localNow.Kind);
        if (end <= localNow)
        {
            end = end.AddDays(1);
        }

        var delay = end - localNow;
        return delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// History-aware ordering: unseen candidates first (stable within each
    /// group), then already-seen ones. Used for both the server-rendered
    /// first slide and the API queue so they always agree.
    /// </summary>
    internal static List<DiscoveryCandidate> OrderByUnseen(
        IReadOnlyList<DiscoveryCandidate> candidates,
        IReadOnlySet<string>? seenKeys)
    {
        if (seenKeys is null || seenKeys.Count == 0)
        {
            return candidates.ToList();
        }

        return candidates
            .OrderBy(candidate => seenKeys.Contains(candidate.CanonicalKey) ? 1 : 0)
            .ToList();
    }

    internal static string LocalContentKey(string? title, string? artist)
        => NormalizeKey(title) + "|" + NormalizeKey(artist);

    /// <summary>
    /// Whether a candidate is content the user already owns locally.
    /// Library-provider candidates (rediscovery and genre/style/mood slides
    /// built from the collection) always count; external candidates count
    /// when their normalized title+artist matches a locally owned track or
    /// album. Artist/playlist slides do not match by artist alone.
    /// </summary>
    internal static bool IsInLocalLibrary(DiscoveryCandidate candidate, IReadOnlySet<string>? localKeys)
    {
        if (string.Equals(candidate.Provider, "library", StringComparison.OrdinalIgnoreCase)
            || (candidate.CanonicalKey ?? string.Empty).StartsWith("library:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (localKeys is null || localKeys.Count == 0 || string.IsNullOrWhiteSpace(candidate.Title))
        {
            return false;
        }

        foreach (var segment in ArtistSegments(candidate.Subtitle))
        {
            if (localKeys.Contains(LocalContentKey(candidate.Title, segment)))
            {
                return true;
            }
        }

        return false;
    }

    internal static List<DiscoveryCandidate> FilterOutLocalLibraryContent(
        IReadOnlyList<DiscoveryCandidate> candidates,
        IReadOnlySet<string>? localKeys)
        => candidates.Where(candidate => !IsInLocalLibrary(candidate, localKeys)).ToList();

    private static IEnumerable<string> ArtistSegments(string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(subtitle))
        {
            yield break;
        }

        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            subtitle, @"\sfeat\.?\s", ",", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var part in cleaned.Split(new[] { ',', '&', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return part;
        }
    }

    private async Task<HashSet<string>> LoadLocalContentKeysAsync(CancellationToken cancellationToken)
    {
        var empty = new HashSet<string>(StringComparer.Ordinal);
        if (!_library.IsConfigured)
        {
            return empty;
        }

        string watermark;
        try
        {
            watermark = await _library.GetLibraryIdentityWatermarkAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight local-library watermark lookup failed; using cached index.");
            return LocalContentKeysCache ?? empty;
        }

        if (LocalContentKeysCache is not null
            && string.Equals(LocalIndexWatermark, watermark, StringComparison.Ordinal))
        {
            return LocalContentKeysCache;
        }

        await LocalIndexGate.WaitAsync(cancellationToken);
        try
        {
            if (LocalContentKeysCache is not null
                && string.Equals(LocalIndexWatermark, watermark, StringComparison.Ordinal))
            {
                return LocalContentKeysCache;
            }

            var rows = await _library.GetLocalContentIndexAsync(cancellationToken);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                keys.Add(LocalContentKey(row.Title, row.Artist));
                keys.Add(LocalContentKey(row.AlbumTitle, row.Artist));
            }

            LocalContentKeysCache = keys;
            LocalIndexWatermark = watermark;
            return keys;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Discovery Spotlight local-library index load failed; using cached index.");
            return LocalContentKeysCache ?? empty;
        }
        finally
        {
            LocalIndexGate.Release();
        }
    }

    internal static string SerializePersistedGeneration(DiscoverySpotlightResponse response)
        => JsonSerializer.Serialize(response);

    internal static bool TryDeserializePersistedGeneration(string? json, out DiscoverySpotlightResponse? response)
    {
        response = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            response = JsonSerializer.Deserialize<DiscoverySpotlightResponse>(json, PersistedGenerationJsonOptions);
        }
        catch (JsonException)
        {
            response = null;
            return false;
        }

        if (response is null
            || !response.Enabled
            || response.Candidates is null
            || response.Candidates.Count == 0)
        {
            response = null;
            return false;
        }

        foreach (var candidate in response.Candidates)
        {
            candidate.CollageUrls ??= new List<string>();
            candidate.Actions ??= new List<DiscoveryAction>();
        }

        return true;
    }

    private async Task<DiscoverySpotlightResponse> ServeAsync(
        DiscoverySpotlightResponse cached,
        bool stale,
        HashSet<string> categories,
        string scopeKey,
        CancellationToken cancellationToken)
    {
        var candidates = cached.Candidates
            .Where(candidate => categories.Contains(candidate.Category))
            .ToList();

        if (candidates.Any(candidate => string.Equals(candidate.Category, DiscoverySpotlightCategories.Soundtrack, StringComparison.OrdinalIgnoreCase)))
        {
            var eligibleKeys = await GetEligibleSoundtrackKeysAsync(cancellationToken);
            candidates = candidates
                .Where(candidate => !string.Equals(candidate.Category, DiscoverySpotlightCategories.Soundtrack, StringComparison.OrdinalIgnoreCase)
                    || (candidate.LibraryKey is not null && eligibleKeys.Contains(candidate.LibraryKey)))
                .ToList();
        }

        // Never surface content already in the user's library, even if it
        // was downloaded after this generation was built.
        candidates = FilterOutLocalLibraryContent(
            candidates, await LoadLocalContentKeysAsync(cancellationToken));

        EnsureGenerationIdentity(cached);
        var seenKeys = await _history.GetSeenKeysAsync(scopeKey, cached.GenerationId, cancellationToken);
        candidates = OrderByUnseen(candidates, seenKeys);

        var nowLocal = DateTime.Now;
        var quietDeferred = stale && IsQuietHours(nowLocal);
        return new DiscoverySpotlightResponse
        {
            Enabled = true,
            Stale = stale,
            GeneratedAtUtc = cached.GeneratedAtUtc,
            GenerationId = cached.GenerationId,
            ExpiresAtUtc = cached.ExpiresAtUtc,
            NextCheckAtUtc = quietDeferred
                ? DateTime.SpecifyKind(nowLocal, DateTimeKind.Local).Add(QuietEndDelay(nowLocal)).ToUniversalTime()
                : cached.ExpiresAtUtc,
            Candidates = candidates
        };
    }

    internal async Task<DiscoverySpotlightResponse> BuildAsync(HashSet<string> categories, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BuildTimeout);
        var ct = timeout.Token;

        var generators = new List<(string Name, Func<CancellationToken, Task<List<DiscoveryCandidate>>> Build)>();
        if (categories.Contains(DiscoverySpotlightCategories.Soundtrack))
        {
            generators.Add(("soundtrack", token => BuildSoundtrackCandidatesAsync(token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Release)
            || categories.Contains(DiscoverySpotlightCategories.Watchlist)
            || categories.Contains(DiscoverySpotlightCategories.Catalogue))
        {
            generators.Add(("spotify-artists", token => BuildSpotifyArtistCandidatesAsync(categories, token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Rediscovery))
        {
            generators.Add(("rediscovery", token => BuildRediscoveryCandidatesAsync(token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Genre)
            || categories.Contains(DiscoverySpotlightCategories.Style)
            || categories.Contains(DiscoverySpotlightCategories.Mood))
        {
            generators.Add(("genre-mood", token => BuildGenreMoodCandidatesAsync(categories, token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Trending)
            || categories.Contains(DiscoverySpotlightCategories.Personalized))
        {
            generators.Add(("spotify-home", token => BuildSpotifyHomeCandidatesAsync(categories, token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Recommendation))
        {
            generators.Add(("recommendations", token => BuildRecommendationCandidatesAsync(token)));
        }
        // Supplemental feeds formerly assembled in the browser are built
        // here so the whole held set is server-owned and identical for the
        // homepage HTML and the API.
        if (categories.Contains(DiscoverySpotlightCategories.Trending))
        {
            generators.Add(("apple-browse", token => BuildAppleCandidatesAsync(token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Regional))
        {
            generators.Add(("youtube-trending", token => BuildYouTubeTrendingCandidatesAsync(token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Trending))
        {
            generators.Add(("audiomack", token => BuildAudiomackCandidatesAsync(token)));
        }
        if (categories.Contains(DiscoverySpotlightCategories.Recommendation))
        {
            generators.Add(("deezer-discover", token => BuildDeezerDiscoverCandidatesAsync(token)));
        }

        var results = new List<DiscoveryCandidate>();
        foreach (var (name, build) in generators)
        {
            try
            {
                using var generatorTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                generatorTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                results.AddRange(await build(generatorTimeout.Token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Discovery Spotlight generator {Generator} failed.", name);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Discovery Spotlight generator {Generator} timed out.", name);
            }
        }

        results = FilterOutLocalLibraryContent(results, await LoadLocalContentKeysAsync(ct));

        var deduped = SelectCandidates(results, rotationSeed: unchecked((int)DateTimeOffset.UtcNow.Ticks));

        var response = new DiscoverySpotlightResponse
        {
            Enabled = true,
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Candidates = deduped
        };
        EnsureGenerationIdentity(response);
        return response;
    }

    internal static HashSet<string> NormalizeCategories(List<string>? configured)
    {
        if (configured is null || configured.Count == 0)
        {
            return new HashSet<string>(DiscoverySpotlightCategories.PhaseOne, StringComparer.OrdinalIgnoreCase);
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in configured)
        {
            var match = DiscoverySpotlightCategories.PhaseOne
                .FirstOrDefault(item => string.Equals(item, category?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                result.Add(match);
            }
        }

        // Migration: saved lists written before the recommendation category
        // existed hold the previous untouched default set (they contain the
        // core defaults but not "recommendation"). Gain the new category;
        // customized lists missing core defaults are left untouched.
        if (!result.Contains(DiscoverySpotlightCategories.Recommendation)
            && result.Contains(DiscoverySpotlightCategories.Soundtrack)
            && result.Contains(DiscoverySpotlightCategories.Trending)
            && result.Contains(DiscoverySpotlightCategories.Regional))
        {
            result.Add(DiscoverySpotlightCategories.Recommendation);
        }

        return result.Count == 0
            ? new HashSet<string>(DiscoverySpotlightCategories.PhaseOne, StringComparer.OrdinalIgnoreCase)
            : result;
    }

    /// <summary>
    /// Final candidate selection: dedupe by canonical key, keep at most
    /// <paramref name="perSectionCap"/> candidates per source section, cap
    /// each category, then round-robin across categories so no category
    /// (or section) crowds out the rest.
    /// </summary>
    internal static List<DiscoveryCandidate> SelectCandidates(IReadOnlyList<DiscoveryCandidate> results, int perCategoryCap = 6, int totalCap = 40, int rotationSeed = 0, int perSectionCap = 2)
    {
        var sectionKey = (DiscoveryCandidate candidate) => string.IsNullOrWhiteSpace(candidate.SourceSection)
            ? $"{candidate.Provider}:{candidate.Category}"
            : candidate.SourceSection;

        var perCategory = results
            .GroupBy(candidate => candidate.CanonicalKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(candidate => candidate.Score).First())
            .GroupBy(sectionKey, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                // Rotate each section's ranked picks by the per-generation
                // seed before taking, so a rebuilt cache surfaces different
                // items from the same section instead of replaying that
                // section's identical top-scored picks every generation.
                var ordered = group.OrderByDescending(candidate => candidate.Score).ToList();
                if (rotationSeed != 0 && ordered.Count > 1)
                {
                    var offset = ((rotationSeed % ordered.Count) + ordered.Count) % ordered.Count;
                    if (offset > 0)
                    {
                        ordered = ordered.Skip(offset).Concat(ordered.Take(offset)).ToList();
                    }
                }

                return ordered.Take(perSectionCap);
            })
            .GroupBy(candidate => candidate.Category, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                // Rotate BEFORE applying the category cap. Taking the top
                // scores first (the previous behavior) systematically
                // dropped rotated picks from lower-scored providers —
                // e.g. Apple's chart items — so the same first chart items
                // survived every generation. Rotating first lets the cap
                // keep a different window of the category each generation.
                var ordered = group.OrderByDescending(candidate => candidate.Score).ToList();
                if (rotationSeed != 0 && ordered.Count > 1)
                {
                    var offset = ((rotationSeed % ordered.Count) + ordered.Count) % ordered.Count;
                    if (offset > 0)
                    {
                        ordered = ordered.Skip(offset).Concat(ordered.Take(offset)).ToList();
                    }
                }

                return ordered.Take(perCategoryCap).ToList();
            })
            .ToList();

        var selected = new List<DiscoveryCandidate>();
        var categoryOrder = perCategory
            .OrderByDescending(group => group.Max(candidate => candidate.Score))
            .Select(group => group.First().Category)
            .ToList();
        var taken = perCategory.ToDictionary(group => group.First().Category, _ => 0, StringComparer.OrdinalIgnoreCase);
        while (selected.Count < totalCap)
        {
            var progressed = false;
            foreach (var category in categoryOrder)
            {
                var group = perCategory.First(item => string.Equals(item.First().Category, category, StringComparison.OrdinalIgnoreCase));
                var takeIndex = taken[category];
                if (takeIndex < group.Count && selected.Count < totalCap)
                {
                    selected.Add(group[takeIndex]);
                    taken[category]++;
                    progressed = true;
                }
            }

            if (!progressed)
            {
                break;
            }
        }

        return selected;
    }

    // ------------------------------------------------------------------
    // Soundtracks (enabled libraries only, re-checked on every build)
    // ------------------------------------------------------------------

    internal sealed record EligibleSoundtrackLibrary(string ServerType, string LibraryId, string LibraryName, string Category);

    internal static List<EligibleSoundtrackLibrary> ResolveEligibleSoundtrackLibraries(
        MediaServerSoundtrackSettings settings,
        PlatformAuthState auth)
    {
        // Mirrors MediaServerSoundtrackService.ResolveTargetLibraries: the
        // server must be connected, the library enabled and not ignored,
        // and it must have been seen by soundtrack discovery at least once.
        // Spotlight deliberately uses the same persisted rows as the
        // Soundtracks tab, so it adds no separate freshness window of its own.
        var result = new List<EligibleSoundtrackLibrary>();
        if (settings?.Servers is null)
        {
            return result;
        }

        foreach (var (storedServerType, server) in settings.Servers)
        {
            var serverType = NormalizeSoundtrackServerType(storedServerType);
            if (string.IsNullOrWhiteSpace(serverType) || server?.Libraries is null
                || !IsSoundtrackServerConnected(serverType, auth))
            {
                continue;
            }

            foreach (var (storedLibraryId, library) in server.Libraries)
            {
                if (library is null || !library.Enabled || library.Ignored || library.LastSeenUtc is null)
                {
                    continue;
                }

                var libraryId = NormalizeSoundtrackText(storedLibraryId);
                if (string.IsNullOrWhiteSpace(libraryId))
                {
                    libraryId = NormalizeSoundtrackText(library.LibraryId);
                }

                if (string.IsNullOrWhiteSpace(libraryId))
                {
                    continue;
                }

                var libraryName = NormalizeSoundtrackText(library.Name);
                if (string.IsNullOrWhiteSpace(libraryName))
                {
                    libraryName = libraryId;
                }

                result.Add(new EligibleSoundtrackLibrary(
                    serverType,
                    libraryId,
                    libraryName,
                    NormalizeSoundtrackLibraryCategory(library.Category)));
            }
        }

        return result
            .OrderBy(library => library.ServerType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(library => library.LibraryId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(library => library.Category, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeSoundtrackServerType(string? value)
    {
        var normalized = NormalizeSoundtrackText(value).ToLowerInvariant();
        return normalized is MediaServerSoundtrackConstants.PlexServer or MediaServerSoundtrackConstants.JellyfinServer
            ? normalized
            : string.Empty;
    }

    private static string NormalizeSoundtrackLibraryCategory(string? value)
        => NormalizeSoundtrackText(value).ToLowerInvariant() switch
        {
            "tvshow" or "tv_show" or "show" or "series" => MediaServerSoundtrackConstants.TvShowCategory,
            _ => MediaServerSoundtrackConstants.MovieCategory
        };

    private static string NormalizeSoundtrackText(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static bool IsSoundtrackServerConnected(string serverType, PlatformAuthState? auth)
    {
        if (auth is null)
        {
            return false;
        }

        var normalized = NormalizeSoundtrackServerType(serverType);
        if (string.Equals(normalized, MediaServerSoundtrackConstants.PlexServer, StringComparison.Ordinal))
        {
            return !string.IsNullOrWhiteSpace(auth.Plex?.Url) && !string.IsNullOrWhiteSpace(auth.Plex?.Token);
        }

        if (string.Equals(normalized, MediaServerSoundtrackConstants.JellyfinServer, StringComparison.Ordinal))
        {
            return !string.IsNullOrWhiteSpace(auth.Jellyfin?.Url)
                && !string.IsNullOrWhiteSpace(auth.Jellyfin?.ApiKey);
        }

        return false;
    }

    private async Task<HashSet<string>> GetEligibleSoundtrackKeysAsync(CancellationToken cancellationToken)
    {
        if (EligibleSoundtrackKeys is not null && DateTimeOffset.UtcNow - EligibleSoundtrackKeysAtUtc < EligibleKeysTtl)
        {
            return EligibleSoundtrackKeys;
        }

        var settings = await _soundtrackStore.LoadAsync(cancellationToken);
        var auth = await _platformAuth.LoadAsync();
        EligibleSoundtrackKeys = ResolveEligibleSoundtrackLibraries(settings, auth)
            .Select(library => $"{library.ServerType.ToLowerInvariant()}:{library.LibraryId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        EligibleSoundtrackKeysAtUtc = DateTimeOffset.UtcNow;
        return EligibleSoundtrackKeys;
    }

    internal static string? BuildSoundtrackImageProxyUrl(string? serverType, string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            return null;
        }

        var text = sourceUrl.Trim();
        if (text.StartsWith("/api/media-server/soundtracks/image", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var absolute))
        {
            text = absolute.PathAndQuery;
        }

        var queryIndex = text.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            var path = text[..queryIndex];
            var kept = text[(queryIndex + 1)..]
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => !part.StartsWith("X-Plex-Token=", StringComparison.OrdinalIgnoreCase)
                    && !part.StartsWith("api_key=", StringComparison.OrdinalIgnoreCase));
            var query = string.Join("&", kept);
            text = query.Length == 0 ? path : $"{path}?{query}";
        }

        if (!text.StartsWith('/'))
        {
            text = "/" + text;
        }

        return $"/api/media-server/soundtracks/image?serverType={Uri.EscapeDataString(serverType ?? string.Empty)}&path={Uri.EscapeDataString(text)}";
    }

    private async Task<List<DiscoveryCandidate>> BuildSoundtrackCandidatesAsync(CancellationToken cancellationToken)
    {
        var settings = await _soundtrackStore.LoadAsync(cancellationToken);
        var auth = await _platformAuth.LoadAsync();
        var eligible = ResolveEligibleSoundtrackLibraries(settings, auth);
        if (eligible.Count == 0)
        {
            return new List<DiscoveryCandidate>();
        }

        // Spotlight is a consumer of the Soundtracks tab, not another
        // soundtrack resolver. The repository returns only rows that the
        // tab's sync/matching pipeline has already persisted, and it
        // rotates within each eligible library so every generation can
        // reach beyond the first alphabetical page.
        var libraryKeys = eligible
            .Select(library => new MediaServerSoundtrackLibraryKey(library.ServerType, library.LibraryId, library.Category))
            .ToList();
        var rows = await _soundtrackCache.GetResolvedSoundtrackItemsAsync(
            libraryKeys,
            perLibraryLimit: 3,
            rotationSeed: unchecked((int)DateTimeOffset.UtcNow.Ticks),
            cancellationToken);
        var eligibleKeys = libraryKeys
            .Select(library => $"{library.ServerType.ToLowerInvariant()}:{library.LibraryId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return BuildSoundtrackCandidates(rows, eligibleKeys);
    }

    internal static List<DiscoveryCandidate> BuildSoundtrackCandidates(
        IReadOnlyList<MediaServerSoundtrackItemDto> rows,
        IReadOnlyCollection<string>? eligibleLibraryKeys)
    {
        if (rows is null || rows.Count == 0)
        {
            return new List<DiscoveryCandidate>();
        }

        var eligible = eligibleLibraryKeys is null
            ? null
            : eligibleLibraryKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<DiscoveryCandidate>();
        foreach (var row in rows)
        {
            if (row is null || !HasResolvedSoundtrack(row))
            {
                continue;
            }

            var serverType = NormalizeSoundtrackText(row.ServerType);
            var libraryId = NormalizeSoundtrackText(row.LibraryId);
            var libraryKey = $"{serverType.ToLowerInvariant()}:{libraryId}";
            if (string.IsNullOrWhiteSpace(serverType) || string.IsNullOrWhiteSpace(libraryId)
                || (eligible is not null && !eligible.Contains(libraryKey)))
            {
                continue;
            }

            var poster = BuildSoundtrackImageProxyUrl(serverType, row.ImageUrl);
            if (string.IsNullOrWhiteSpace(poster))
            {
                continue;
            }

            var match = row.Soundtrack!;
            var isTv = string.Equals(row.Category, MediaServerSoundtrackConstants.TvShowCategory, StringComparison.OrdinalIgnoreCase);
            var libraryName = NormalizeSoundtrackText(row.LibraryName);
            if (string.IsNullOrWhiteSpace(libraryName))
            {
                libraryName = "media";
            }

            var provider = ResolveSoundtrackProvider(row, match);
            results.Add(new DiscoveryCandidate
            {
                Id = $"soundtrack:{serverType}:{libraryId}:{row.ItemId}",
                CanonicalKey = $"soundtrack:{serverType.ToLowerInvariant()}:{libraryId}:{row.ItemId}",
                Category = DiscoverySpotlightCategories.Soundtrack,
                Layout = "cinema",
                Eyebrow = isTv ? "From your TV library" : "From your movie library",
                Title = row.Year is { } year ? $"{row.Title} ({year})" : row.Title,
                Subtitle = string.IsNullOrWhiteSpace(match.Subtitle) ? match.Title : $"{match.Title} · {match.Subtitle}",
                Description = $"Music matched to “{row.Title}” in your {libraryName} library via {DescribeProvider(provider)}.",
                ArtworkUrl = poster,
                BackdropUrl = poster,
                CollageUrls = new List<string>(),
                SourceLabel = $"{libraryName} · {ServerDisplayName(serverType)}",
                Provider = provider,
                SourceSection = $"soundtrack:{serverType}:{libraryId}",
                LibraryKey = libraryKey,
                Score = Math.Clamp(50 + (match.Score / 2), 50, 100),
                RecencyUtc = match.ResolvedAtUtc ?? row.LastSeenUtc ?? row.FirstSeenUtc,
                Actions = BuildSoundtrackActions(row, match)
            });
        }

        return results;
    }

    internal static bool HasResolvedSoundtrack(MediaServerSoundtrackItemDto? row)
    {
        if (row is null || !row.IsActive
            || string.IsNullOrWhiteSpace(row.Title)
            || string.IsNullOrWhiteSpace(row.ImageUrl)
            || row.Soundtrack is null
            || string.IsNullOrWhiteSpace(row.Soundtrack.Title))
        {
            return false;
        }

        var normalizedCategory = NormalizeSoundtrackText(row.Category).ToLowerInvariant();
        if (!string.Equals(normalizedCategory, MediaServerSoundtrackConstants.MovieCategory, StringComparison.Ordinal)
            && !string.Equals(normalizedCategory, MediaServerSoundtrackConstants.TvShowCategory, StringComparison.Ordinal))
        {
            return false;
        }

        var match = row.Soundtrack;
        var kind = NormalizeSoundtrackText(match.Kind).ToLowerInvariant();
        if (string.Equals(normalizedCategory, MediaServerSoundtrackConstants.MovieCategory, StringComparison.Ordinal)
            && kind is "track" or "spotify_track")
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(match.DeezerId)
            && !string.Equals(kind, "search", StringComparison.Ordinal))
        {
            return true;
        }

        return kind.StartsWith("spotify_", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(match.Url);
    }

    private static string ResolveSoundtrackProvider(MediaServerSoundtrackItemDto row, MediaServerSoundtrackMatchDto match)
    {
        var provider = NormalizeSoundtrackText(match.Provider).ToLowerInvariant();
        if (provider is "deezer" or "spotify" or "musicbrainz")
        {
            return provider;
        }

        var kind = NormalizeSoundtrackText(match.Kind).ToLowerInvariant();
        if (kind.StartsWith("spotify_", StringComparison.Ordinal))
        {
            return "spotify";
        }

        if (!string.IsNullOrWhiteSpace(match.DeezerId))
        {
            return "deezer";
        }

        var url = NormalizeSoundtrackText(match.Url).ToLowerInvariant();
        if (url.Contains("spotify.com", StringComparison.Ordinal) || url.Contains("spotify:", StringComparison.Ordinal))
        {
            return "spotify";
        }

        if (url.Contains("deezer.com", StringComparison.Ordinal))
        {
            return "deezer";
        }

        return NormalizeSoundtrackText(row.ServerType).ToLowerInvariant();
    }

    private static string DescribeProvider(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        "deezer" => "Deezer",
        "spotify" => "Spotify",
        "musicbrainz" => "MusicBrainz",
        _ => "your configured providers"
    };

    private static string ServerDisplayName(string? serverType)
    {
        var normalized = NormalizeSoundtrackText(serverType).ToLowerInvariant();
        return normalized switch
        {
            MediaServerSoundtrackConstants.PlexServer => "Plex",
            MediaServerSoundtrackConstants.JellyfinServer => "Jellyfin",
            _ => NormalizeSoundtrackText(serverType)
        };
    }

    internal static List<DiscoveryAction> BuildSoundtrackActions(MediaServerSoundtrackItemDto row, MediaServerSoundtrackMatchDto match)
    {
        var actions = new List<DiscoveryAction>();
        var exploreHref = BuildSoundtrackExploreHref(match);
        if (!string.IsNullOrWhiteSpace(exploreHref))
        {
            actions.Add(new DiscoveryAction { Label = "Explore soundtrack", Href = exploreHref });
        }

        actions.Add(new DiscoveryAction
        {
            Label = "View in Soundtracks",
            Href = "/MediaManagement?tab=soundtracks-content"
        });
        return actions;
    }

    internal static string? BuildSoundtrackExploreHref(MediaServerSoundtrackMatchDto? match)
    {
        if (match is null)
        {
            return null;
        }

        var kind = NormalizeSoundtrackText(match.Kind).ToLowerInvariant();
        var deezerId = NormalizeSoundtrackText(match.DeezerId);
        if (!string.IsNullOrWhiteSpace(deezerId) && kind is "album" or "playlist" or "track")
        {
            return $"/Tracklist?id={Uri.EscapeDataString(deezerId)}&type={kind}&source=deezer";
        }

        var spotifyTarget = ExtractSpotifyTarget(match.Url);
        if (spotifyTarget is not null)
        {
            return $"/Tracklist?id={Uri.EscapeDataString(spotifyTarget.Value.Id)}&type={spotifyTarget.Value.Type}&source=spotify";
        }

        return null;
    }

    private static (string Type, string Id)? ExtractSpotifyTarget(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var webMatch = System.Text.RegularExpressions.Regex.Match(
            url,
            @"/(album|playlist|track)/([A-Za-z0-9]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (webMatch.Success)
        {
            return (webMatch.Groups[1].Value.ToLowerInvariant(), webMatch.Groups[2].Value);
        }

        var uriMatch = System.Text.RegularExpressions.Regex.Match(
            url,
            @"^spotify:(album|playlist|track):([A-Za-z0-9]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return uriMatch.Success
            ? (uriMatch.Groups[1].Value.ToLowerInvariant(), uriMatch.Groups[2].Value)
            : null;
    }

    private static string? ExtractSpotifyId(string? url)
    {
        var target = ExtractSpotifyTarget(url);
        return target?.Id;
    }

    // ------------------------------------------------------------------
    // Library artists (monitored + unmonitored), watchlist, missing
    // ------------------------------------------------------------------

    internal static List<ArtistDto> SampleArtists(IReadOnlyList<ArtistDto> artists, int cursor, int count)
    {
        if (artists.Count == 0)
        {
            return new List<ArtistDto>();
        }

        var start = ((cursor % artists.Count) + artists.Count) % artists.Count;
        var result = new List<ArtistDto>(Math.Min(count, artists.Count));
        for (var i = 0; i < Math.Min(count, artists.Count); i++)
        {
            result.Add(artists[(start + i) % artists.Count]);
        }

        return result;
    }

    private async Task<List<DiscoveryCandidate>> BuildSpotifyArtistCandidatesAsync(HashSet<string> categories, CancellationToken cancellationToken)
    {
        if (!_library.IsConfigured)
        {
            return new List<DiscoveryCandidate>();
        }

        var artists = await _library.GetArtistsAsync(null, cancellationToken);
        if (artists.Count == 0)
        {
            return new List<DiscoveryCandidate>();
        }

        var watchedIds = new HashSet<long>();
        try
        {
            foreach (var watched in await _library.GetWatchlistAsync(cancellationToken))
            {
                watchedIds.Add(watched.ArtistId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Discovery Spotlight could not load the artist watchlist; treating all artists as unmonitored.");
        }

        var sample = SampleArtists(artists, ArtistCursor, 12);
        ArtistCursor += sample.Count;

        // Watched artists are always considered (bounded), so the watchlist
        // category does not depend on the rotating sample containing one.
        var watchedSample = artists.Where(artist => watchedIds.Contains(artist.Id)).Take(8).ToList();
        if (watchedSample.Count > 0)
        {
            sample = sample
                .Concat(watchedSample)
                .GroupBy(artist => artist.Id)
                .Select(group => group.First())
                .ToList();
        }

        var results = new List<DiscoveryCandidate>();
        var gate = new SemaphoreSlim(3, 3);
        var tasks = sample.Select(async artist =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                // Per-artist timeout: one slow discography fetch must not
                // discard candidates already collected from other artists.
                using var artistTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                artistTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                return await BuildArtistCandidatesAsync(artist, watchedIds.Contains(artist.Id), categories, artistTimeout.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Discovery Spotlight artist fetch timed out for {Artist}.", artist.Name);
                return new List<DiscoveryCandidate>();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Discovery Spotlight artist generator failed for {Artist}.", artist.Name);
                return new List<DiscoveryCandidate>();
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        foreach (var task in tasks)
        {
            results.AddRange(await task);
        }

        return results;
    }

    private async Task<List<DiscoveryCandidate>> BuildArtistCandidatesAsync(
        ArtistDto artist,
        bool isWatched,
        HashSet<string> categories,
        CancellationToken cancellationToken)
    {
        var results = new List<DiscoveryCandidate>();
        var releases = new List<ArtistRelease>();

        // Deezer first: one gateway call per artist and this library is
        // mostly Deezer-sourced. Spotify Pathfinder discography is the
        // fallback when no Deezer id/session is available.
        var deezerIds = await _library.GetArtistSourceIdsAsync(artist.Id, "deezer", cancellationToken);
        var deezerId = deezerIds.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        if (!string.IsNullOrWhiteSpace(deezerId) && _deezer.LoggedIn)
        {
            var response = await _deezer.GetArtistDiscographyAsync(deezerId, 0, 15);
            foreach (var release in response.Data.Where(item =>
                item.ArtId.ToString() == deezerId
                && item.ArtistsAlbumsIsOfficial
                && !string.IsNullOrWhiteSpace(item.AlbTitle)))
            {
                releases.Add(new ArtistRelease(
                    "deezer",
                    release.AlbId,
                    release.AlbTitle!,
                    FirstNonEmpty(release.PhysicalReleaseDate, release.DigitalReleaseDate, release.OriginalReleaseDate),
                    DeezerRecordType(release.Type),
                    BuildDeezerCoverUrl(release.AlbPicture),
                    deezerId));
            }
        }

        if (releases.Count == 0)
        {
            var spotifyIds = await _library.GetArtistSourceIdsAsync(artist.Id, "spotify", cancellationToken);
            var spotifyId = spotifyIds.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            if (string.IsNullOrWhiteSpace(spotifyId))
            {
                return results;
            }

            var page = await _spotifyArtists.FetchArtistAlbumsPageAsync(
                spotifyId, new[] { "album", "single", "ep" }, 0, 10, cancellationToken);
            if (page is null || page.Albums.Count == 0)
            {
                return results;
            }

            foreach (var album in page.Albums)
            {
                var artwork = album.Images
                    .Where(image => !string.IsNullOrWhiteSpace(image.Url))
                    .OrderByDescending(image => image.Width ?? 0)
                    .Select(image => image.Url)
                    .FirstOrDefault();
                releases.Add(new ArtistRelease("spotify", album.Id, album.Name, album.ReleaseDate, album.AlbumGroup, artwork, spotifyId));
            }
        }

        var localTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in await _library.GetArtistAlbumsAsync(artist.Id, cancellationToken))
        {
            localTitles.Add(NormalizeKey(local.Title));
        }

        var now = DateTimeOffset.UtcNow;
        var missingTaken = 0;
        foreach (var album in releases)
        {
            if (localTitles.Contains(NormalizeKey(album.Title)))
            {
                continue;
            }

            var release = ParseReleaseDate(album.ReleaseDate);
            var daysAgo = release is { } date ? Math.Max(0, (now - date).Days) : int.MaxValue;
            var artwork = album.ArtworkUrl;
            var isRecent = daysAgo <= 120;

            if (isRecent)
            {
                var category = isWatched && categories.Contains(DiscoverySpotlightCategories.Watchlist)
                    ? DiscoverySpotlightCategories.Watchlist
                    : DiscoverySpotlightCategories.Release;
                if (!categories.Contains(category))
                {
                    continue;
                }

                results.Add(new DiscoveryCandidate
                {
                    Id = $"{category}:{album.Provider}:{album.Id}",
                    CanonicalKey = $"{album.Provider}:album:{album.Id}",
                    Category = category,
                    Layout = "standard",
                    Eyebrow = isWatched ? "New from a watched artist" : "New release from your library",
                    Title = album.Title,
                    Subtitle = artist.Name,
                    Description = $"New {(album.Group ?? "release").Trim()} from {artist.Name}.",
                    ArtworkUrl = artwork,
                    BackdropUrl = artwork,
                    SourceLabel = $"{ProviderDisplayName(album.Provider)} · Your music library",
                    Provider = album.Provider,
                    SourceSection = $"artist:{artist.Id}",
                    Score = Math.Clamp(95 - daysAgo / 4, 60, 95),
                    RecencyUtc = release,
                    Actions = BuildReleaseActions(album)
                });
            }
            else if (categories.Contains(DiscoverySpotlightCategories.Catalogue)
                && string.Equals(album.Group, "album", StringComparison.OrdinalIgnoreCase)
                && missingTaken < 2)
            {
                missingTaken++;
                results.Add(new DiscoveryCandidate
                {
                    Id = $"catalogue:{album.Provider}:{album.Id}",
                    CanonicalKey = $"{album.Provider}:album:{album.Id}",
                    Category = DiscoverySpotlightCategories.Catalogue,
                    Layout = "standard",
                    Eyebrow = "Missing from your library",
                    Title = album.Title,
                    Subtitle = artist.Name,
                    Description = $"{album.Title} by {artist.Name} is not in your library yet.",
                    ArtworkUrl = artwork,
                    BackdropUrl = artwork,
                    SourceLabel = $"{ProviderDisplayName(album.Provider)} · Your music library",
                    Provider = album.Provider,
                    SourceSection = $"artist:{artist.Id}",
                    Score = 55,
                    RecencyUtc = release,
                    Actions = BuildReleaseActions(album)
                });
            }
        }

        return results;
    }

    private sealed record ArtistRelease(
        string Provider,
        string Id,
        string Title,
        string? ReleaseDate,
        string? Group,
        string? ArtworkUrl,
        string ArtistProviderId);

    private static string DeezerRecordType(int type) => type switch
    {
        0 => "single",
        1 => "album",
        2 => "compile",
        3 => "ep",
        4 => "bundle",
        _ => "release"
    };

    internal static string? BuildDeezerCoverUrl(string? picture)
    {
        if (string.IsNullOrWhiteSpace(picture))
        {
            return null;
        }

        var trimmed = picture.Trim();
        return trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"https://cdns-images.dzcdn.net/images/cover/{trimmed}/1000x1000-000000-80-0-0.jpg";
    }

    private static string ProviderDisplayName(string provider) => provider switch
    {
        "deezer" => "Deezer",
        "spotify" => "Spotify",
        _ => provider
    };

    private static List<DiscoveryAction> BuildReleaseActions(ArtistRelease album) => new()
    {
        new DiscoveryAction { Label = "Explore release", Href = $"/Tracklist?id={Uri.EscapeDataString(album.Id)}&type=album&source={Uri.EscapeDataString(album.Provider)}" },
        new DiscoveryAction { Label = "View artist", Href = $"/Artist?id={Uri.EscapeDataString(album.ArtistProviderId)}&source={Uri.EscapeDataString(album.Provider)}" }
    };

    internal static DateTimeOffset? ParseReleaseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, TimeSpan.Zero);
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        return int.TryParse(value.Trim(), out var year)
            ? new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero)
            : null;
    }

    internal static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    // ------------------------------------------------------------------
    // Rediscovery (local albums)
    // ------------------------------------------------------------------

    private async Task<List<DiscoveryCandidate>> BuildRediscoveryCandidatesAsync(CancellationToken cancellationToken)
    {
        if (!_library.IsConfigured)
        {
            return new List<DiscoveryCandidate>();
        }

        var artists = await _library.GetArtistsAsync(null, cancellationToken);
        var sample = SampleArtists(artists, RediscoveryCursor + 7, 24);
        RediscoveryCursor += sample.Count;

        var results = new List<DiscoveryCandidate>();
        var daySeed = DateTimeOffset.UtcNow.DayOfYear;
        foreach (var artist in sample)
        {
            var albums = await _library.GetArtistAlbumsAsync(artist.Id, cancellationToken);
            var withCover = albums.Where(album => !string.IsNullOrWhiteSpace(album.PreferredCoverPath)).ToList();
            if (withCover.Count == 0)
            {
                continue;
            }

            var album = withCover[(int)((artist.Id + daySeed) % withCover.Count)];
            results.Add(new DiscoveryCandidate
            {
                Id = $"rediscovery:album:{album.Id}",
                CanonicalKey = $"library:album:{album.Id}",
                Category = DiscoverySpotlightCategories.Rediscovery,
                Layout = "standard",
                    Eyebrow = "From your collection",
                Title = album.Title,
                Subtitle = artist.Name,
                Description = $"Rediscover {album.Title} by {artist.Name} from your music library.",
                ArtworkUrl = $"/api/library/image?path={Uri.EscapeDataString(album.PreferredCoverPath!)}&size=512",
                BackdropUrl = $"/api/library/image?path={Uri.EscapeDataString(album.PreferredCoverPath!)}&size=512",
                SourceLabel = "Your music library",
                Provider = "library",
                SourceSection = $"artist:{artist.Id}",
                Score = 52 + (int)(artist.Id % 20),
                Actions = new List<DiscoveryAction>
                {
                    new() { Label = "Open in library", Href = $"/Library/Album/{album.Id}" },
                    new() { Label = "View artist", Href = $"/Library/Artist/{artist.Id}" }
                }
            });

            if (results.Count >= 6)
            {
                break;
            }
        }

        return results;
    }

    // ------------------------------------------------------------------
    // Genre / style / mood spotlights
    // ------------------------------------------------------------------

    private async Task<List<DiscoveryCandidate>> BuildGenreMoodCandidatesAsync(HashSet<string> categories, CancellationToken cancellationToken)
    {
        var counts = await _genreStore.GetTaxonCountsAsync(3, cancellationToken);
        var results = new List<DiscoveryCandidate>();
        foreach (var group in counts.GroupBy(item => item.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var kind = group.Key;
            if (!categories.Contains(kind))
            {
                continue;
            }

            foreach (var taxon in group.Where(item => !string.IsNullOrWhiteSpace(item.CoverPath)).Take(2))
            {
                var eyebrow = kind switch
                {
                    DiscoverySpotlightCategories.Style => "Style spotlight",
                    DiscoverySpotlightCategories.Mood => "Mood discovery",
                    _ => "Genre spotlight"
                };
                results.Add(new DiscoveryCandidate
                {
                    Id = $"{kind}:{NormalizeKey(taxon.Name)}",
                    CanonicalKey = $"{kind}:{NormalizeKey(taxon.Name)}",
                    Category = kind,
                    Layout = "standard",
                    Eyebrow = eyebrow,
                    Title = taxon.Name,
                    Subtitle = string.Join(" · ", new[] { taxon.ArtistName, taxon.AlbumTitle }.Where(text => !string.IsNullOrWhiteSpace(text))),
                    Description = $"{taxon.TrackCount} tracks in your library carry this {kind}.",
                    ArtworkUrl = $"/api/library/image?path={Uri.EscapeDataString(taxon.CoverPath!)}&size=512",
                    BackdropUrl = $"/api/library/image?path={Uri.EscapeDataString(taxon.CoverPath!)}&size=512",
                    SourceLabel = "Your music library",
                    Provider = "library",
                    SourceSection = $"taxon:{kind}:{NormalizeKey(taxon.Name)}",
                    Score = 60 + Math.Min(30, taxon.TrackCount / 10),
                    Actions = new List<DiscoveryAction>
                    {
                        new() { Label = "Explore music", Href = $"/Search?term={Uri.EscapeDataString(taxon.Name)}" },
                        new() { Label = "View artist", Href = $"/Library/Artist/{taxon.ArtistId}" }
                    }
                });
            }
        }

        return results;
    }

    // ------------------------------------------------------------------
    // Trending + Made for you (existing Spotify home-feed cache)
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // Recommendations: library stations + Meloday mixes (not Spotify-only)
    // ------------------------------------------------------------------

    /// <summary>
    /// The daily recommendation is the entire playlist for the day: pick the
    /// single largest ready daily station dated today (its tracklist opens
    /// the complete day), never a per-station fragment.
    /// </summary>
    internal static RecommendationStationDto? SelectDailyPlaylistStation(
        IEnumerable<RecommendationStationDto> stations, DateOnly todayLocal)
    {
        return stations
            .Where(station => IsReadyStation(station)
                && station.TrackCount > 0
                && !string.Equals(station.Cadence, "weekly", StringComparison.OrdinalIgnoreCase)
                && IsStationDatedToday(station, todayLocal))
            .OrderByDescending(station => station.TrackCount)
            .ThenByDescending(station => station.GeneratedAtUtc ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
    }

    internal static RecommendationStationDto? SelectWeeklyStation(IEnumerable<RecommendationStationDto> stations)
    {
        return stations
            .Where(station => IsReadyStation(station)
                && station.TrackCount > 0
                && string.Equals(station.Cadence, "weekly", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(station => station.GeneratedAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(station => station.TrackCount)
            .FirstOrDefault();
    }

    private static bool IsReadyStation(RecommendationStationDto station)
        => string.IsNullOrWhiteSpace(station.Status)
            || string.Equals(station.Status, "ready", StringComparison.OrdinalIgnoreCase);

    private static bool IsStationDatedToday(RecommendationStationDto station, DateOnly todayLocal)
    {
        if (station.DailyDateLocal is { } dailyDate)
        {
            return dailyDate == todayLocal;
        }

        return station.GeneratedAtUtc is { } generated
            && DateOnly.FromDateTime(generated.ToLocalTime().DateTime) == todayLocal;
    }

    private static DiscoveryCandidate BuildStationCandidate(
        RecommendationStationDto station, long libraryId, string? libraryName, bool isDaily)
    {
        var parameters = new List<string>
        {
            $"id={Uri.EscapeDataString(station.Id)}",
            "type=recommendation",
            "source=recommendations"
        };
        if (!string.IsNullOrWhiteSpace(station.Value))
        {
            parameters.Add($"recommendationValue={Uri.EscapeDataString(station.Value)}");
        }

        if (!string.IsNullOrWhiteSpace(station.Type))
        {
            parameters.Add($"recommendationType={Uri.EscapeDataString(station.Type)}");
        }

        parameters.Add($"libraryId={libraryId}");
        var title = System.Text.RegularExpressions.Regex.Replace(
                station.Name ?? string.Empty, "^recommendations\\s*-\\s*", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Recommendation";
        }

        var folderName = string.IsNullOrWhiteSpace(station.Value) ? title : station.Value.Trim();
        return new DiscoveryCandidate
        {
            Id = $"recommendation:{station.Id}",
            CanonicalKey = $"recommendations:{station.Id}",
            Category = DiscoverySpotlightCategories.Recommendation,
            Layout = "standard",
            Eyebrow = isDaily ? "Daily recommendations · Today's playlist" : "Weekly recommendations",
            Title = title,
            Subtitle = isDaily
                ? $"{station.TrackCount} tracks · today's complete playlist"
                : $"{station.TrackCount} tracks · this week's complete playlist",
            Description = isDaily
                ? $"Your complete daily playlist for today — {station.TrackCount} tracks prepared for {folderName}."
                : string.IsNullOrWhiteSpace(station.Description)
                    ? $"This week's complete playlist — {station.TrackCount} tracks prepared for {folderName}."
                    : station.Description,
            ArtworkUrl = station.ImageUrl,
            BackdropUrl = station.ImageUrl,
            CollageUrls = station.ImageUrl is null ? new List<string>() : new List<string> { station.ImageUrl },
            SourceLabel = $"Library recommendations · {libraryName}",
            Provider = "library-recommendations",
            SourceSection = $"recommendations:{station.Id}",
            Score = isDaily ? 88 : 80,
            RecencyUtc = station.GeneratedAtUtc,
            Actions = new List<DiscoveryAction>
            {
                new() { Label = isDaily ? "Open today's playlist" : "Open playlist", Href = $"/Tracklist?{string.Join("&", parameters)}" },
                new() { Label = "Manage playlists", Href = "/MediaManagement?tab=watchlist-content" }
            }
        };
    }

    private async Task<List<DiscoveryCandidate>> BuildRecommendationCandidatesAsync(CancellationToken cancellationToken)
    {
        var results = new List<DiscoveryCandidate>();
        if (_library.IsConfigured)
        {
            try
            {
                var libraries = await _library.GetLibrariesAsync(cancellationToken);
                var collectedStations = new List<(RecommendationStationDto Station, long LibraryId, string? LibraryName)>();
                foreach (var library in libraries.Take(2))
                {
                    var stations = await _recommendations.GetStationsAsync(library.Id, null, cancellationToken);
                    foreach (var station in stations)
                    {
                        collectedStations.Add((station, station.LibraryId ?? library.Id, station.LibraryName ?? library.Name));
                    }
                }

                // Daily recommendations are one complete playlist for the day,
                // not a fragment per station/folder: surface exactly one daily
                // candidate (the largest ready playlist dated today, whose
                // tracklist link opens the full day) plus at most one weekly.
                var todayLocal = DateOnly.FromDateTime(DateTimeOffset.Now.DateTime);
                var dailyStation = SelectDailyPlaylistStation(collectedStations.Select(item => item.Station), todayLocal);
                if (dailyStation is not null)
                {
                    var owner = collectedStations.First(item => ReferenceEquals(item.Station, dailyStation));
                    results.Add(BuildStationCandidate(dailyStation, owner.LibraryId, owner.LibraryName, isDaily: true));
                }

                var weeklyStation = SelectWeeklyStation(collectedStations.Select(item => item.Station));
                if (weeklyStation is not null && !ReferenceEquals(weeklyStation, dailyStation))
                {
                    var owner = collectedStations.First(item => ReferenceEquals(item.Station, weeklyStation));
                    results.Add(BuildStationCandidate(weeklyStation, owner.LibraryId, owner.LibraryName, isDaily: false));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Discovery Spotlight library recommendation stations unavailable.");
            }

            try
            {
                var melodayStatus = await _meloday.GetStatusAsync();
                if (melodayStatus.Enabled)
                {
                    var melodayUserId = await _library.EnsurePlexUserAsync("Meloday", "deezspotag:meloday", "deezspotag", "meloday", cancellationToken);
                    var mixes = await _mixes.GetMixesAsync(melodayUserId, cancellationToken);
                    foreach (var mix in mixes
                        .Where(item => item.Id.StartsWith("meloday-", StringComparison.OrdinalIgnoreCase)
                            && IsMixGeneratedToday(item.GeneratedAtUtc))
                        .OrderByDescending(item => item.GeneratedAtUtc)
                        .Take(6))
                    {
                        var cover = mix.CoverUrls.FirstOrDefault()
                            ?? _melodayCovers.TryResolveExistingCoverWebPath(mix.Id);
                        var daysAgo = Math.Max(0, (DateTimeOffset.UtcNow - mix.GeneratedAtUtc).Days);
                        results.Add(new DiscoveryCandidate
                        {
                            Id = $"meloday:{mix.Id}:{mix.LibraryId}",
                            CanonicalKey = $"meloday:{mix.Id}:{mix.LibraryId}",
                            Category = DiscoverySpotlightCategories.Recommendation,
                            Layout = mix.CoverUrls.Count >= 4 ? "collage" : "standard",
                            Eyebrow = "Meloday · From your listening history",
                            Title = mix.Name,
                            Subtitle = $"{mix.TrackCount} tracks",
                            Description = mix.Description,
                            ArtworkUrl = cover,
                            BackdropUrl = cover,
                            CollageUrls = mix.CoverUrls.Take(4).ToList(),
                            SourceLabel = "Meloday · Auto playlists",
                            Provider = "meloday",
                            SourceSection = $"meloday:{mix.LibraryId}",
                            Score = Math.Clamp(86 - daysAgo, 58, 86),
                            RecencyUtc = mix.GeneratedAtUtc,
                            Actions = new List<DiscoveryAction>
                            {
                                new() { Label = "Open playlist", Href = $"/Tracklist?id={Uri.EscapeDataString(mix.Id)}&type=mix&source=mix&libraryId={mix.LibraryId}" },
                                new() { Label = "Manage playlists", Href = "/MediaManagement" }
                            }
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Discovery Spotlight Meloday mixes unavailable.");
            }
        }

        return results;
    }

    /// <summary>
    /// Overnight quiet hours (00:00-06:00 local): the hero does not update
    /// in this window, regardless of cache age.
    /// </summary>
    internal static bool IsQuietHours(DateTime localNow)
    {
        var time = TimeOnly.FromDateTime(localNow);
        return time >= QuietHoursStart && time < QuietHoursEnd;
    }

    /// <summary>
    /// Meloday mixes are daypart schedules: only mixes generated today
    /// (local date) may surface as recommendations. Older generated
    /// playlists remain available in Auto Playlists, not in the hero.
    /// </summary>
    internal static bool IsMixGeneratedToday(DateTimeOffset generatedAtUtc, DateTimeOffset? nowUtc = null)
    {
        var nowLocal = (nowUtc ?? DateTimeOffset.Now).ToLocalTime();
        return generatedAtUtc.ToLocalTime().Date == nowLocal.Date;
    }

    private async Task<List<DiscoveryCandidate>> BuildSpotifyHomeCandidatesAsync(HashSet<string> categories, CancellationToken cancellationToken)
    {
        var results = new List<DiscoveryCandidate>();
        var sections = await _homeFeedRuntime.GetMappedSectionsAsync(null, refresh: false, cancellationToken);
        foreach (var sectionObject in sections)
        {
            var section = JsonSerializer.SerializeToNode(sectionObject) as JsonObject;
            var title = ReadString(section, "title");
            var isTrending = title.Contains("trending songs", StringComparison.OrdinalIgnoreCase);
            var isMadeForYou = title.Contains("made for you", StringComparison.OrdinalIgnoreCase);
            if (!isTrending && !isMadeForYou)
            {
                continue;
            }

            var category = isTrending ? DiscoverySpotlightCategories.Trending : DiscoverySpotlightCategories.Personalized;
            if (!categories.Contains(category))
            {
                continue;
            }

            if (section?["items"] is not JsonArray items)
            {
                continue;
            }

            var rank = 0;
            foreach (var itemNode in items)
            {
                if (rank >= 8)
                {
                    break;
                }

                var item = itemNode as JsonObject;
                var name = ReadString(item, "name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = ReadString(item, "title");
                }

                var uri = ReadString(item, "uri");
                var type = ReadString(item, "type");
                var spotifyId = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(spotifyId))
                {
                    spotifyId = ExtractSpotifyId(uri);
                }

                var artwork = FirstNonEmpty(ReadString(item, "coverUrl"), ReadString(item, "image"));
                var subtitle = FirstNonEmpty(ReadString(item, "subtitle"), ReadString(item, "artists"));
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(spotifyId))
                {
                    continue;
                }

                var actions = new List<DiscoveryAction>();
                if (isTrending)
                {
                    actions.Add(new DiscoveryAction
                    {
                        Label = string.Equals(type, "track", StringComparison.OrdinalIgnoreCase) ? "Explore track" : "Explore",
                        Href = $"/Tracklist?id={Uri.EscapeDataString(spotifyId)}&type={Uri.EscapeDataString(string.IsNullOrWhiteSpace(type) ? "track" : type)}&source=spotify"
                    });
                    if (!string.IsNullOrWhiteSpace(subtitle))
                    {
                        actions.Add(new DiscoveryAction { Label = "View artist", Href = $"/Search?term={Uri.EscapeDataString(subtitle)}" });
                    }
                }
                else
                {
                    actions.Add(new DiscoveryAction
                    {
                        Label = "Open playlist",
                        Href = $"/Tracklist?id={Uri.EscapeDataString(spotifyId)}&type=playlist&source=spotify"
                    });
                }

                results.Add(new DiscoveryCandidate
                {
                    Id = $"{category}:{uri}",
                    CanonicalKey = string.IsNullOrWhiteSpace(uri) ? $"spotify:{type}:{spotifyId}" : $"spotify:{uri}",
                    Category = category,
                    Layout = "standard",
                    Eyebrow = isTrending ? "Trending now" : "Made for you",
                    Title = name,
                    Subtitle = subtitle,
                    Description = ReadString(item, "description"),
                    ArtworkUrl = artwork,
                    BackdropUrl = artwork,
                    SourceLabel = isTrending ? "Spotify · Trending" : "Spotify · Made for you",
                    Provider = "spotify",
                    SourceSection = isTrending ? "spotify:trending-songs" : "spotify:made-for-you",
                    Score = isTrending ? 88 - rank * 2 : 78 - rank * 2,
                    Actions = actions
                });
                rank++;
            }
        }

        return results;
    }

    // ------------------------------------------------------------------
    // Supplemental feeds (formerly client-assembled; now server-owned)
    // ------------------------------------------------------------------

    private async Task<List<DiscoveryCandidate>> BuildAppleCandidatesAsync(CancellationToken cancellationToken)
    {
        if (AppleCatalogJsonHelper.IsAppleDisabledByEnvironment())
        {
            return new List<DiscoveryCandidate>();
        }

        var settings = _settings.LoadSettings();
        var storefront = await _appleCatalog.ResolveBrowseStorefrontAsync(
            settings.AppleMusic?.Storefront,
            settings.DeezerCountry,
            settings.AppleMusic?.MediaUserToken,
            cancellationToken,
            TimeSpan.FromSeconds(3));
        using var document = await _appleCatalog.GetBrowsePageAsync("new", storefront, "en-US", cancellationToken, refresh: false);
        var sections = AppleCatalogJsonHelper.MapBrowseSections(document.RootElement, categoriesOnly: false);
        return BuildAppleCandidates(sections);
    }

    internal static List<DiscoveryCandidate> BuildAppleCandidates(JsonArray? sections)
    {
        var results = new List<DiscoveryCandidate>();
        if (sections is null)
        {
            return results;
        }

        foreach (var sectionNode in sections)
        {
            var section = sectionNode as JsonObject;
            var role = ReadString(section, "role");
            var title = ReadString(section, "title");
            var isTrending = string.Equals(role, "trending", StringComparison.OrdinalIgnoreCase)
                || title.Contains("trending", StringComparison.OrdinalIgnoreCase);
            var isVideos = string.Equals(role, "videos", StringComparison.OrdinalIgnoreCase);
            if (!isTrending && !isVideos)
            {
                continue;
            }

            if (section?["items"] is not JsonArray items)
            {
                continue;
            }

            var rank = 0;
            foreach (var itemNode in items)
            {
                if (rank >= (isVideos ? 8 : 12))
                {
                    break;
                }

                var item = itemNode as JsonObject;
                var name = FirstNonEmpty(ReadString(item, "title"), ReadString(item, "name"));
                var id = FirstNonEmpty(ReadString(item, "id"), ReadString(item, "appleId"));
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var type = ReadString(item, "type");
                var artwork = FirstNonEmpty(ReadString(item, "coverUrl"), ReadString(item, "image"));
                var target = FirstNonEmpty(ReadString(item, "appleUrl"), ReadString(item, "target"));
                var subtitle = FirstNonEmpty(ReadString(item, "subtitle"), ReadString(item, "artist"));
                results.Add(new DiscoveryCandidate
                {
                    Id = isVideos ? $"videos:apple:{id}" : $"trending:apple:{id}",
                    CanonicalKey = isVideos ? $"apple:video:{id}" : $"apple:{(string.IsNullOrWhiteSpace(type) ? "track" : type)}:{id}",
                    Category = DiscoverySpotlightCategories.Trending,
                    Layout = isVideos ? "cinema" : "standard",
                    Eyebrow = isVideos ? "Music videos" : "Trending now",
                    Title = name,
                    Subtitle = subtitle,
                    Description = string.Empty,
                    ArtworkUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                    BackdropUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                    SourceLabel = isVideos ? "Apple Music · Videos" : "Apple Music · Trending",
                    Provider = "apple",
                    SourceSection = isVideos ? "apple:videos" : "apple:trending",
                    Score = (isVideos ? 80 : 84) - rank * 2,
                    Actions = new List<DiscoveryAction>
                    {
                        new()
                        {
                            Label = isVideos ? "Watch video" : "Explore",
                            Href = $"/Tracklist?id={Uri.EscapeDataString(id)}&type={Uri.EscapeDataString(isVideos ? "video" : (string.IsNullOrWhiteSpace(type) ? "track" : type))}&source=apple&appleUrl={Uri.EscapeDataString(target)}"
                        }
                    }
                });
                rank++;
            }
        }

        return results;
    }

    private async Task<List<DiscoveryCandidate>> BuildYouTubeTrendingCandidatesAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        var country = (string.IsNullOrWhiteSpace(settings.YouTubeMusicCountry) ? settings.DeezerCountry : settings.YouTubeMusicCountry).Trim().ToUpperInvariant();
        var language = settings.DeezerLanguage.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(country, "^[A-Z]{2}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))
            || !System.Text.RegularExpressions.Regex.IsMatch(language, "^[a-zA-Z]{2,3}(?:-[a-zA-Z]{2,4})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
        {
            return new List<DiscoveryCandidate>();
        }

        var key = $"youtube:browse:market-v5:{country}:{language}:trending:";
        if (_memoryCache.TryGetValue(key, out JsonObject? observed) && observed is not null)
        {
            return BuildYouTubeTrendingCandidates(observed, country);
        }

        await YouTubeTrendingGate.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(key, out JsonObject? current) && current is not null)
            {
                return BuildYouTubeTrendingCandidates(current, country);
            }

            using var charts = await _youTubeClient.BrowseAsync("FEmusic_charts", country, language, null, cancellationToken);
            var chartSections = YouTubeMusicSearchClient.MapBrowseSections(charts.RootElement);
            var trending = chartSections.SelectMany(s => (s?["items"] as JsonArray)?.OfType<JsonObject>() ?? [])
                .FirstOrDefault(i => i["title"]?.GetValue<string>().StartsWith("Trending 20", StringComparison.OrdinalIgnoreCase) == true);
            var trendingSections = new JsonArray();
            if (trending?["browseId"]?.GetValue<string>() is { } browseId)
            {
                using var playlist = await _youTubeClient.BrowseAsync(browseId, country, language, null, cancellationToken);
                var mapped = YouTubeMusicSearchClient.MapBrowseSections(playlist.RootElement);
                var tracks = new JsonArray();
                foreach (var item in mapped.SelectMany(s => (s?["items"] as JsonArray) ?? []))
                {
                    tracks.Add(item!.DeepClone());
                }

                if (tracks.Count > 0)
                {
                    trendingSections.Add(new JsonObject { ["title"] = trending["title"]!.DeepClone(), ["role"] = "trending", ["items"] = tracks });
                }
            }

            var payload = new JsonObject { ["success"] = true, ["country"] = country, ["language"] = language, ["sections"] = trendingSections };
            _memoryCache.Set(key, payload.DeepClone(), TimeSpan.FromHours(4));
            return BuildYouTubeTrendingCandidates(payload, country);
        }
        finally
        {
            YouTubeTrendingGate.Release();
        }
    }

    internal static List<DiscoveryCandidate> BuildYouTubeTrendingCandidates(JsonObject? payload, string? country)
    {
        var results = new List<DiscoveryCandidate>();
        if (payload?["sections"] is not JsonArray sections)
        {
            return results;
        }

        var market = string.IsNullOrWhiteSpace(country) ? ReadString(payload, "country") : country;
        var rank = 0;
        foreach (var sectionNode in sections)
        {
            var section = sectionNode as JsonObject;
            if (section?["items"] is not JsonArray items)
            {
                continue;
            }

            foreach (var itemNode in items)
            {
                if (rank >= 6)
                {
                    break;
                }

                var item = itemNode as JsonObject;
                var id = ReadString(item, "id");
                var title = ReadString(item, "title");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var type = ReadString(item, "type");
                var browseId = FirstNonEmpty(ReadString(item, "browseId"), id);
                var subtitle = FirstNonEmpty(ReadString(item, "artist"), ReadString(item, "subtitle"));
                var artwork = ReadString(item, "coverUrl");
                var isPlaylistLike = string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "album", StringComparison.OrdinalIgnoreCase);
                var action = new DiscoveryAction();
                if (isPlaylistLike)
                {
                    action.Label = "Explore";
                    action.Href = $"/Tracklist?id={Uri.EscapeDataString(browseId)}&type={Uri.EscapeDataString(type)}&source=ytmusic";
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$"))
                {
                    action.Label = "Play";
                    action.Href = $"/Tracklist?id={Uri.EscapeDataString(browseId)}&type=track&source=ytmusic";
                    action.YoutubeId = id;
                    action.TrackTitle = title;
                    action.TrackArtist = subtitle;
                    action.CoverUrl = artwork;
                }
                else
                {
                    continue;
                }

                results.Add(new DiscoveryCandidate
                {
                    Id = $"regional:ytmusic:{id}",
                    CanonicalKey = $"ytmusic:{(string.IsNullOrWhiteSpace(type) ? "track" : type)}:{id}",
                    Category = DiscoverySpotlightCategories.Regional,
                    Layout = "standard",
                    Eyebrow = string.IsNullOrWhiteSpace(market) ? "Trending near you" : $"Trending in {market}",
                    Title = title,
                    Subtitle = subtitle,
                    Description = string.Empty,
                    ArtworkUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                    BackdropUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                    SourceLabel = "YouTube Music · Regional trending",
                    Provider = "ytmusic",
                    SourceSection = "ytmusic:trending",
                    Score = 82 - rank * 2,
                    Actions = new List<DiscoveryAction> { action }
                });
                rank++;
            }
        }

        return results;
    }

    private async Task<List<DiscoveryCandidate>> BuildDeezerDiscoverCandidatesAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        var language = string.IsNullOrWhiteSpace(settings.DeezerLanguage) ? "en" : settings.DeezerLanguage.Trim();
        var page = await _deezerGateway.GetHomePageAsync(language);
        return BuildDeezerDiscoverCandidates(page);
    }

    internal static List<DiscoveryCandidate> BuildDeezerDiscoverCandidates(JObject? page)
    {
        var results = new List<DiscoveryCandidate>();
        var source = page?["results"] as JObject ?? page;
        var sections = source?["sections"] as JArray;
        if (sections is null)
        {
            return results;
        }

        JObject? discover = null;
        foreach (var token in sections)
        {
            if (token is not JObject section)
            {
                continue;
            }

            var title = section.Value<string>("title") ?? string.Empty;
            if (title.Contains("discover", StringComparison.OrdinalIgnoreCase))
            {
                discover = section;
                break;
            }

            discover ??= (section["items"] as JArray)?.Count >= 4 ? section : null;
            if (discover is not null && title.Contains("discover", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        var items = discover?["items"] as JArray;
        if (items is null)
        {
            return results;
        }

        var rank = 0;
        foreach (var token in items)
        {
            if (rank >= 4 || token is not JObject item)
            {
                break;
            }

            var title = FirstNonEmpty(item.Value<string>("title"), item.Value<string>("name"));
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var id = FirstNonEmpty(
                item.Value<string>("id"),
                item.Value<long?>("id")?.ToString(),
                title);
            var type = FirstNonEmpty(
                item.Value<string>("type"),
                item.Value<string>("__TYPE__"),
                item.Value<string>("object_type"),
                "album");
            var artwork = ResolveDeezerArtwork(item, type);
            if (string.IsNullOrWhiteSpace(artwork))
            {
                // Never publish a Deezer-discover slide with no artwork; it
                // renders as a blank hero. Other sources fill the slot.
                continue;
            }

            var subtitle = FirstNonEmpty(
                item.Value<string>("subtitle"),
                item.Value<string>("artistName"),
                item["artist"]?.Value<string>("name"));
            var rawTarget = item.Value<string>("target");
            var href = rawTarget is not null
                && (rawTarget.StartsWith("/Tracklist", StringComparison.Ordinal)
                    || rawTarget.StartsWith("/Artist?", StringComparison.Ordinal))
                ? rawTarget
                : string.Equals(type, "artist", StringComparison.OrdinalIgnoreCase)
                    ? $"/Artist?id={Uri.EscapeDataString(id)}&source=deezer"
                    : $"/Tracklist?id={Uri.EscapeDataString(id)}&type={Uri.EscapeDataString(type)}&source=deezer";
            results.Add(new DiscoveryCandidate
            {
                Id = $"deezer-discover:{id}",
                CanonicalKey = $"deezer:{type}:{id}",
                Category = DiscoverySpotlightCategories.Recommendation,
                Layout = "standard",
                Eyebrow = "Deezer discover",
                Title = title,
                Subtitle = subtitle,
                Description = item.Value<string>("description") ?? string.Empty,
                ArtworkUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                BackdropUrl = string.IsNullOrWhiteSpace(artwork) ? null : artwork,
                SourceLabel = "Deezer · Discover",
                Provider = "deezer",
                SourceSection = "deezer:home-discover",
                Score = 80 - rank * 2,
                Actions = new List<DiscoveryAction> { new() { Label = "Explore", Href = href } }
            });
            rank++;
        }

        return results;
    }

    /// <summary>
    /// Resolves Deezer artwork from a raw gateway home item. Raw items carry
    /// no image URL, only picture md5s (`pictures:[{md5,type}]`, `data.*_PICTURE`,
    /// `md5_image`); the CDN URL pattern matches ApiController's home mapping.
    /// </summary>
    internal static string ResolveDeezerArtwork(JObject item, string? type)
    {
        var direct = FirstNonEmpty(
            item.Value<string>("image"),
            item.Value<string>("coverUrl"),
            item.Value<string>("picture_xl"),
            item.Value<string>("picture_big"),
            item.Value<string>("picture_medium"),
            item.Value<string>("picture"));
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (item["pictures"] is JArray pictures)
        {
            foreach (var token in pictures)
            {
                var md5 = token?.Value<string>("md5");
                if (!string.IsNullOrWhiteSpace(md5))
                {
                    return BuildDeezerImageUrl(token?.Value<string>("type") ?? type, md5);
                }
            }
        }

        var dataMd5 = FirstNonEmpty(
            item.Value<string>("md5_image"),
            item["data"]?.Value<string>("ART_PICTURE"),
            item["data"]?.Value<string>("ALB_PICTURE"),
            item["data"]?.Value<string>("PICTURE"));
        return string.IsNullOrWhiteSpace(dataMd5) ? string.Empty : BuildDeezerImageUrl(type, dataMd5);
    }

    internal static string BuildDeezerImageUrl(string? type, string? md5)
    {
        if (string.IsNullOrWhiteSpace(md5))
        {
            return string.Empty;
        }

        var imageType = (type ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "track" => "cover",
            "artist" => "artist",
            "playlist" => "playlist",
            "album" => "album",
            "cover" => "cover",
            _ => "album"
        };
        return $"https://e-cdns-images.dzcdn.net/images/{imageType}/{md5.Trim()}/1000x1000-000000-80-0-0.jpg";
    }

    private async Task<List<DiscoveryCandidate>> BuildAudiomackCandidatesAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.LoadSettings();
        var market = AudiomackMarketResolver.Resolve(null, settings.DeezerCountry);
        var songs = await _audiomackClient.GetChartSongsAsync(null, market.CountryCode, 12, cancellationToken);
        var playlists = await _audiomackClient.GetChartPlaylistsAsync(null, market.CountryCode, 8, cancellationToken);
        return BuildAudiomackCandidates(songs, playlists, market.CountryCode);
    }

    internal static List<DiscoveryCandidate> BuildAudiomackCandidates(
        IReadOnlyList<AudiomackSongCandidate>? songs,
        IReadOnlyList<AudiomackPlaylistCandidate>? playlists,
        string? country)
    {
        var results = new List<DiscoveryCandidate>();
        var market = string.IsNullOrWhiteSpace(country) ? "" : country.Trim().ToUpperInvariant();

        var songRank = 0;
        foreach (var song in songs ?? Array.Empty<AudiomackSongCandidate>())
        {
            if (songRank >= 6)
            {
                break;
            }

            var title = song.Title?.Trim() ?? string.Empty;
            var artwork = song.ArtworkUrl?.Trim() ?? string.Empty;
            var canonicalUrl = AudiomackApiClient.BuildCanonicalSongUrl(song) ?? string.Empty;
            var id = song.Id?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artwork)
                || (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(canonicalUrl)))
            {
                continue;
            }

            var artist = FirstNonEmpty(song.Artist, song.UploaderName);
            results.Add(new DiscoveryCandidate
            {
                Id = $"audiomack-trending:{(string.IsNullOrWhiteSpace(id) ? canonicalUrl : id)}",
                CanonicalKey = $"audiomack:track:{(string.IsNullOrWhiteSpace(id) ? canonicalUrl : id)}",
                Category = DiscoverySpotlightCategories.Trending,
                Layout = "standard",
                Eyebrow = string.IsNullOrWhiteSpace(market) ? "Trending now" : $"Trending in {market}",
                Title = title,
                Subtitle = artist,
                Description = string.Empty,
                ArtworkUrl = artwork,
                BackdropUrl = artwork,
                SourceLabel = "Audiomack · Trending",
                Provider = "audiomack",
                SourceSection = "audiomack:trending-songs",
                Score = 85 - songRank * 2,
                Actions = new List<DiscoveryAction>
                {
                    new()
                    {
                        Label = "Explore",
                        Href = $"/Tracklist?id={Uri.EscapeDataString(id)}&type=track&source=audiomack&externalUrl={Uri.EscapeDataString(canonicalUrl)}"
                    }
                }
            });
            songRank++;
        }

        var playlistRank = 0;
        foreach (var playlist in playlists ?? Array.Empty<AudiomackPlaylistCandidate>())
        {
            if (playlistRank >= 4)
            {
                break;
            }

            var title = playlist.Title?.Trim() ?? string.Empty;
            var artwork = playlist.Image?.Trim() ?? string.Empty;
            var canonicalUrl = playlist.CanonicalUrl ?? string.Empty;
            var id = playlist.Id?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artwork)
                || (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(canonicalUrl)))
            {
                continue;
            }

            results.Add(new DiscoveryCandidate
            {
                Id = $"audiomack-playlist:{(string.IsNullOrWhiteSpace(id) ? canonicalUrl : id)}",
                CanonicalKey = $"audiomack:playlist:{(string.IsNullOrWhiteSpace(id) ? canonicalUrl : id)}",
                Category = DiscoverySpotlightCategories.Trending,
                Layout = "standard",
                Eyebrow = "Top playlists",
                Title = title,
                Subtitle = playlist.ArtistName?.Trim() ?? string.Empty,
                Description = playlist.TrackCount is > 0 ? $"{playlist.TrackCount} tracks" : (playlist.Genre?.Trim() ?? string.Empty),
                ArtworkUrl = artwork,
                BackdropUrl = artwork,
                SourceLabel = "Audiomack · Top playlists",
                Provider = "audiomack",
                SourceSection = "audiomack:top-playlists",
                Score = 78 - playlistRank * 2,
                Actions = new List<DiscoveryAction>
                {
                    new()
                    {
                        Label = "Open playlist",
                        Href = $"/Tracklist?id={Uri.EscapeDataString(id)}&type=playlist&source=audiomack&externalUrl={Uri.EscapeDataString(canonicalUrl)}"
                    }
                }
            });
            playlistRank++;
        }

        return results;
    }

    private static string ReadString(JsonObject? node, string property)
    {
        if (node?[property] is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text?.Trim() ?? string.Empty;
        }

        if (node?[property] is JsonArray array)
        {
            var parts = new List<string>();
            foreach (var element in array)
            {
                if (element is JsonValue elementValue && elementValue.TryGetValue<string>(out var part) && !string.IsNullOrWhiteSpace(part))
                {
                    parts.Add(part.Trim());
                }
                else if (element is JsonObject elementObject)
                {
                    var nested = ReadString(elementObject, "name");
                    if (!string.IsNullOrWhiteSpace(nested))
                    {
                        parts.Add(nested);
                    }
                }
            }

            return string.Join(", ", parts);
        }

        return string.Empty;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}
