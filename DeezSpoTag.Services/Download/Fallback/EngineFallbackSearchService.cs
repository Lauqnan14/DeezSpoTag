using System.Text.Json;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Fallback;

public sealed record EngineFallbackSearchRequest(
    string Engine,
    string SourceUrl,
    string SpotifyId,
    string AppleId,
    string QobuzId,
    string TidalId,
    string AmazonId,
    string? Isrc,
    string Title,
    string Artist,
    string Album,
    int? DurationMs,
    string DeezerId,
    string Quality,
    string ContentType,
    string Storefront,
    string Language,
    string? MediaUserToken,
    string UserCountry,
    bool FallbackSearchEnabled,
    /// <summary>
    ///     The SoundCloud permalink, when the item already carries one.
    /// </summary>
    /// <remarks>
    ///     Optional and trailing so every existing caller keeps compiling. A step that arrives with an exact
    ///     SoundCloud URL reuses it rather than searching for a different track.
    /// </remarks>
    string? SoundCloudUrl = null,
    /// <summary>
    ///     Quality facts saved with the matrix Tidal identity, when established. A stereo
    ///     Tidal step whose requested quality these facts cannot satisfy is answered
    ///     quality-unavailable without dispatching or searching again.
    /// </summary>
    string? TidalAudioQuality = null,
    IReadOnlyList<string>? TidalMediaTags = null,
    IReadOnlyList<string>? TidalAudioModes = null,
    /// <summary>
    /// Fallback Search rescue only: the caller has already established that the
    /// requested edition is unavailable, so a metadata candidate from a different
    /// edition (album vs single, either direction) may be accepted. Defaults off;
    /// the ordinary walk and identity resolution keep the strict album check.
    /// </summary>
    bool AllowAlbumMismatch = false,
    /// <summary>
    /// Fallback Search rescue only: IDs the rescue must not select — the saved matrix
    /// identity for this engine (the requested edition) plus alternate editions already
    /// tried. The ordinary walk and strict identity resolution never set this.
    /// </summary>
    IReadOnlyList<string>? ExcludeIds = null);

/// <summary>
/// Shared exclusion rule for the Fallback Search rescue: the requested edition's saved
/// matrix ID and every alternate edition already tried may not be selected again.
/// </summary>
public static class FallbackSearchRescueExclusion
{
    public static IReadOnlyList<string> Build(IReadOnlyList<string?> identityIds, IReadOnlyList<string> triedIds)
    {
        var excluded = new List<string>();
        foreach (var id in identityIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                excluded.Add(id.Trim());
            }
        }

        foreach (var id in triedIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && !excluded.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                excluded.Add(id.Trim());
            }
        }

        return excluded;
    }

    public static bool Contains(IReadOnlyList<string>? excludeIds, string? candidateId)
        => !string.IsNullOrWhiteSpace(candidateId)
           && excludeIds is { Count: > 0 }
           && excludeIds.Contains(candidateId.Trim(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// One verified alternate-edition catalog entry accepted as a Fallback Search seed.
/// The seed is metadata for the existing identity matrix; it is not a download choice.
/// </summary>
public sealed record FallbackSeed(
    string Catalog,
    string Id,
    string Url,
    string? Title,
    string? Artist,
    string? Album,
    string? Isrc,
    int? DurationMs);

/// <summary>The requested-edition evidence a seed search must match, plus per-catalog exclusions.</summary>
public sealed record FallbackSeedSearchRequest(
    string Title,
    string Artist,
    string? Album,
    string? Isrc,
    int? DurationMs,
    string? DeezerId = null,
    string? AppleId = null,
    string? SpotifyId = null,
    string? Storefront = null,
    string? Language = null,
    string? MediaUserToken = null,
    IReadOnlyList<string>? ExcludedDeezerIds = null,
    IReadOnlyList<string>? ExcludedAppleIds = null,
    IReadOnlyList<string>? ExcludedSpotifyIds = null);

/// <summary>
/// Spotify's catalog surface for Fallback Search seed discovery. Implemented by the Web
/// host over its existing Pathfinder metadata client; the Services layer never depends
/// on Web types. Implementations return raw candidates; seed validation happens centrally.
/// </summary>
public interface IFallbackSpotifySeedResolver
{
    Task<IReadOnlyList<FallbackSeed>> SearchTracksAsync(
        string title,
        string artist,
        string? album,
        string? isrc,
        int? durationMs,
        CancellationToken cancellationToken);
}

/// <summary>
/// What a fallback-step lookup actually established. A resolved URL is an identity that
/// still requires the engine's own validation and acquisition guards - never proof of a
/// successful download. A completed empty lookup is a conclusive scoped answer for its
/// saved step, not for the item. A failed lookup is an unanswered route and must never
/// be read as absence.
/// </summary>
public enum EngineLookupStatus
{
    /// <summary>An identity/URL was resolved; acquisition and delivered-quality checks still apply.</summary>
    Resolved,

    /// <summary>The step's enabled lookup finished and found nothing acceptable for this recording.</summary>
    CompletedEmpty,

    /// <summary>
    /// The lookup completed and positively established the recording exists without the
    /// requested quality variant: a quality-specific conclusive answer for its saved
    /// step, recorded with the quality-below classifier class rather than absence.
    /// </summary>
    CompletedQualityUnavailable,

    /// <summary>The lookup could not finish reliably; the route stays unanswered, never absent.</summary>
    Failed
}

public sealed record EngineFallbackSearchResult(
    string? ResolvedUrl,
    string ResolutionSource)
{
    public EngineLookupStatus Status { get; init; } = EngineLookupStatus.Resolved;

    /// <summary>Classifier error class of a failed lookup, when the provider/transport cause is known.</summary>
    public string? FailureClass { get; init; }

    /// <summary>Human-readable cause of a failed lookup, sanitized by the caller that observed it.</summary>
    public string? FailureDetail { get; init; }

    /// <summary>Per-route completion evidence shared with the identity matrix, when available.</summary>
    public IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? LookupEvidence { get; init; }

    public static EngineFallbackSearchResult ResolvedIdentity(string resolvedUrl, string resolutionSource)
        => new(resolvedUrl, resolutionSource);

    public static EngineFallbackSearchResult CompletedLookupWithoutMatch(string resolutionSource)
        => new(null, resolutionSource) { Status = EngineLookupStatus.CompletedEmpty };

    public static EngineFallbackSearchResult CompletedLookupWithoutRequestedQuality(string resolutionSource, string detail)
        => new(null, resolutionSource)
        {
            Status = EngineLookupStatus.CompletedQualityUnavailable,
            FailureDetail = detail
        };

    public static EngineFallbackSearchResult FailedLookup(
        string resolutionSource,
        string failureClass,
        string failureDetail)
        => new(null, resolutionSource)
        {
            Status = EngineLookupStatus.Failed,
            FailureClass = failureClass,
            FailureDetail = failureDetail
        };
}

public sealed record AmazonFallbackTrackResolution(
    string Id,
    string Url);

public interface IAmazonFallbackTrackResolver
{
    // Direct catalog lookup only: callers use this after a terminal stale-ID 404,
    // never as permission to search for another recording or downgrade quality.
    Task<AmazonFallbackTrackResolution?> ResolveAmazonCanonicalTrackAsync(
        string amazonId, string title, string artist, string? album, int? durationMs,
        string? isrc, CancellationToken cancellationToken)
        => Task.FromResult<AmazonFallbackTrackResolution?>(null);

    Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        CancellationToken cancellationToken);

    Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        string? amazonId,
        CancellationToken cancellationToken);
}

public interface IAppleAtmosCapabilityResolver
{
    /// <summary>
    /// The Atmos capability answer for one Apple identity. True: the probe positively
    /// established the Atmos variant exists. False: a completed probe positively
    /// established it does not. Null: the probe could not establish either answer
    /// (unknown, timed out, or a missing dependency) - never proof of absence.
    /// </summary>
    Task<bool?> IsAtmosAvailableAsync(string appleUrl, CancellationToken cancellationToken);
}

/// <summary>
/// Deezer's native catalogue search for a fallback step without a saved Deezer ID: one
/// metadata lookup that returns the track it found, or null when the completed search
/// found nothing. Operational failures throw; they never read as a clean no-match.
/// </summary>
public interface IDeezerFallbackTrackResolver
{
    Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken);

    /// <summary>
    /// Every distinct catalogue candidate for this recording, ordered best-first, so the
    /// Fallback Search rescue can skip excluded identities (the requested edition and
    /// alternate editions already tried) and validate the remaining candidates in order.
    /// </summary>
    Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken);
}

/// <summary>The production adapter over Deezer's existing native metadata search.</summary>
public sealed class DeezerFallbackTrackResolver(DeezSpoTag.Integrations.Deezer.DeezerApiService deezerApi)
    : IDeezerFallbackTrackResolver
{
    public async Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken)
    {
        var trackId = await deezerApi.GetTrackIdFromMetadataAsync(
            artist.Trim(),
            title.Trim(),
            album?.Trim() ?? string.Empty,
            durationMs,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(trackId) || trackId == "0")
        {
            return null;
        }

        var track = await deezerApi.GetTrackAsync(trackId, cancellationToken);
        return track is not null && !string.IsNullOrWhiteSpace(track.Id) && track.Id != "0"
            ? track
            : null;
    }

    public async Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken)
    {
        _ = durationMs;
        // The same query family the native metadata search uses, over the public
        // track-search surface, widening progressively like the native search does until a
        // query yields candidates for the rescue to validate.
        var queries = BuildRescueQueries(artist, title, album);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<DeezSpoTag.Core.Models.Deezer.ApiTrack>();
        foreach (var query in queries)
        {
            var result = await deezerApi.SearchTrackAsync(query, new DeezSpoTag.Core.Models.Deezer.ApiOptions { Limit = 25 })
                .WaitAsync(cancellationToken);
            foreach (var track in ConvertSearchResultTracks(result.Data))
            {
                if (string.IsNullOrWhiteSpace(track.Id) || track.Id == "0" || !seen.Add(track.Id))
                {
                    continue;
                }

                candidates.Add(track);
            }

            // Every query runs: a page whose rows all turn out to be the requested
            // edition, an excluded alternate, or a different version must never end the
            // search before the broader queries have been considered.
        }

        return candidates;
    }

    /// <summary>
    /// Same conversion the native metadata search uses: each raw search row is
    /// round-tripped through the shared <c>ApiTrack</c> model, dropping unusable rows.
    /// </summary>
    private static List<DeezSpoTag.Core.Models.Deezer.ApiTrack> ConvertSearchResultTracks(object[]? data)
    {
        var candidates = new List<DeezSpoTag.Core.Models.Deezer.ApiTrack>();
        if (data is not { Length: > 0 })
        {
            return candidates;
        }

        foreach (var item in data)
        {
            DeezSpoTag.Core.Models.Deezer.ApiTrack? track;
            try
            {
                track = Newtonsoft.Json.JsonConvert.DeserializeObject<DeezSpoTag.Core.Models.Deezer.ApiTrack>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(item));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }

            if (track is null || string.IsNullOrWhiteSpace(track.Id) || track.Id == "0")
            {
                continue;
            }

            candidates.Add(track);
        }

        return candidates;
    }

    private static IEnumerable<string> BuildRescueQueries(string artist, string title, string? album)
    {
        var artistToken = artist.Trim();
        var titleToken = title.Trim();
        if (!string.IsNullOrWhiteSpace(album))
        {
            yield return $"artist:\"{artistToken}\" track:\"{titleToken}\" album:\"{album.Trim()}\"";
        }

        if (!string.IsNullOrWhiteSpace(artistToken) && !string.IsNullOrWhiteSpace(titleToken))
        {
            yield return $"artist:\"{artistToken}\" track:\"{titleToken}\"";
            yield return $"{artistToken} {titleToken}";
        }

        if (!string.IsNullOrWhiteSpace(titleToken))
        {
            yield return titleToken;
        }
    }
}

public sealed class EngineFallbackSearchService
{
    private const string DeezerEngine = "deezer";
    private const string QobuzEngine = "qobuz";
    private const string AppleEngine = "apple";
    private const string TidalEngine = "tidal";
    private const string AmazonEngine = "amazon";
    private const string SoulseekEngine = "soulseek";
    private const string SoundCloudEngine = "soundcloud";
    private const string AppleCatalogResolution = "apple-catalog";
    private const string DeezerMetadataSearchResolution = "deezer-metadata-search";
    private const string SoundCloudMetadataSearchResolution = "soundcloud-metadata-search";

    /// <summary>
    ///     Sentinel returned for a Soulseek fallback step.
    /// </summary>
    /// <remarks>
    ///     Soulseek has no catalogue id and no per-track URL to resolve: a Soulseek "resolution" is a live
    ///     peer search performed by the engine when it runs. The fallback machinery still needs a
    ///     non-empty result so the step is not discarded as unresolved, and the engine ignores
    ///     <c>ResolvedSourceUrl</c> for Soulseek. The value is deliberately an obviously-fake scheme so it
    ///     can never be mistaken for, or parsed as, a real store URL.
    /// </remarks>
    private const string SoulseekResolutionSentinel = SoulseekQueueItem.PeerSearchResolutionSentinel;
    private const string DefaultAppleStorefront = "us";
    private const string DefaultLanguage = "en-US";
    private static readonly string[] AppleFallbackStorefronts = ["us", "gb", "ca", "au"];

    private readonly AppleMusicCatalogService _appleCatalogService;
    private readonly QobuzTrackResolver? _qobuzTrackResolver;
    private readonly TidalDownloadService? _tidalDownloadService;
    private readonly IAmazonFallbackTrackResolver? _amazonFallbackTrackResolver;
    private readonly IAppleAtmosCapabilityResolver? _appleAtmosCapabilityResolver;
    private readonly SoundCloudDownloadService? _soundCloudDownloadService;
    private readonly IDeezerFallbackTrackResolver? _deezerFallbackTrackResolver;
    private readonly IFallbackSpotifySeedResolver? _spotifySeedResolver;
    private readonly ILogger<EngineFallbackSearchService> _logger;

    public EngineFallbackSearchService(
        AppleMusicCatalogService appleCatalogService,
        ILogger<EngineFallbackSearchService> logger,
        QobuzTrackResolver? qobuzTrackResolver = null,
        TidalDownloadService? tidalDownloadService = null,
        IAmazonFallbackTrackResolver? amazonFallbackTrackResolver = null,
        IAppleAtmosCapabilityResolver? appleAtmosCapabilityResolver = null,
        SoundCloudDownloadService? soundCloudDownloadService = null,
        IDeezerFallbackTrackResolver? deezerFallbackTrackResolver = null,
        IFallbackSpotifySeedResolver? spotifySeedResolver = null)
    {
        _appleCatalogService = appleCatalogService;
        _logger = logger;
        _qobuzTrackResolver = qobuzTrackResolver;
        _tidalDownloadService = tidalDownloadService;
        _amazonFallbackTrackResolver = amazonFallbackTrackResolver;
        _appleAtmosCapabilityResolver = appleAtmosCapabilityResolver;
        _soundCloudDownloadService = soundCloudDownloadService;
        _deezerFallbackTrackResolver = deezerFallbackTrackResolver;
        _spotifySeedResolver = spotifySeedResolver;
    }

    public async Task<EngineFallbackSearchResult> ResolveAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken,
        QobuzDiscoveryContext? sharedDiscovery = null)
    {
        if (!IsAtmosRequest(request)
            && !string.IsNullOrWhiteSpace(request.SourceUrl)
            && IsServiceUrlMatch(request.SourceUrl, request.Engine)
            && !HasSavedIdentity(request))
        {
            // Tidal still quality-checks and, if this ID is Atmos-only, looks up the
            // stereo counterpart when the Tidal engine actually downloads. Fallback
            // must not drop a known Tidal URL as "unresolved" during the 8s resolve window.
            // A saved matrix identity for this engine outranks the source URL: when one
            // is present the walk falls through to the engine step below, which builds
            // its URL from the saved ID.
            return new EngineFallbackSearchResult(request.SourceUrl, "same-engine-url");
        }

        var deezerResolution = await ResolveDeezerStepAsync(request, cancellationToken);
        if (deezerResolution is not null)
        {
            return deezerResolution;
        }

        var qobuzResolution = ResolveQobuzId(request);
        if (qobuzResolution is not null)
        {
            return qobuzResolution;
        }

        var amazonResolution = await ResolveAmazonStepAsync(request, cancellationToken);
        if (amazonResolution is not null)
        {
            return amazonResolution;
        }

        if (string.Equals(request.Engine, SoulseekEngine, StringComparison.OrdinalIgnoreCase))
        {
            return new EngineFallbackSearchResult(SoulseekResolutionSentinel, "soulseek-peer-search");
        }

        var soundCloudResolution = await ResolveSoundCloudStepAsync(request, cancellationToken);
        if (soundCloudResolution is not null)
        {
            return soundCloudResolution;
        }

        var appleStepResolution = await ResolveAppleStepAsync(request, cancellationToken);
        if (appleStepResolution is not null)
        {
            return appleStepResolution;
        }

        var qobuzSearchResolution = await ResolveQobuzStepAsync(request, cancellationToken, sharedDiscovery);
        if (qobuzSearchResolution is not null)
        {
            return qobuzSearchResolution;
        }

        var tidalResolution = await ResolveTidalStepAsync(request, cancellationToken);
        return tidalResolution ?? new EngineFallbackSearchResult(null, "unresolved");
    }

    /// <summary>
    /// Fallback Search seed discovery: search Deezer, then Apple Music, then Spotify for
    /// the same recording on a different release. The first verified seed wins and the
    /// search stops; nothing here chooses a download engine. A catalog that fails or
    /// yields no verified seed falls through to the next catalog. Returns null when no
    /// catalog produced a verified alternate edition.
    /// </summary>
    public async Task<FallbackSeed?> FindAlternateEditionSeedAsync(
        FallbackSeedSearchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = new TrackMatchSource(
            request.Isrc,
            request.Title,
            request.Artist,
            request.Album,
            request.DurationMs);

        // Deezer first.
        try
        {
            var deezerSeed = await FindDeezerSeedAsync(request, source, cancellationToken);
            if (deezerSeed is not null)
            {
                return deezerSeed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Fallback seed Deezer search failed; continuing to Apple Music.");
        }

        // Apple Music second.
        try
        {
            var appleSeed = await FindAppleSeedAsync(request, source, cancellationToken);
            if (appleSeed is not null)
            {
                return appleSeed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Fallback seed Apple Music search failed; continuing to Spotify.");
        }

        // Spotify third.
        try
        {
            return await FindSpotifySeedAsync(request, source, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Fallback seed Spotify search failed.");
            return null;
        }
    }

    private async Task<FallbackSeed?> FindDeezerSeedAsync(
        FallbackSeedSearchRequest request,
        TrackMatchSource source,
        CancellationToken cancellationToken)
    {
        if (_deezerFallbackTrackResolver is null
            || string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var excluded = BuildExcludedIds(request.DeezerId, request.ExcludedDeezerIds);
        var candidates = await _deezerFallbackTrackResolver.ResolveTrackCandidatesByMetadataAsync(
            request.Title.Trim(),
            request.Artist.Trim(),
            request.Album,
            request.DurationMs,
            cancellationToken);
        foreach (var track in candidates)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Id) || track.Id == "0")
            {
                continue;
            }

            var seed = ValidateSeedCandidate(
                new FallbackSeed(
                    "deezer",
                    track.Id.Trim(),
                    $"https://www.deezer.com/track/{track.Id.Trim()}",
                    track.Title,
                    track.Artist?.Name,
                    track.Album?.Title,
                    string.IsNullOrWhiteSpace(track.Isrc) ? null : track.Isrc,
                    track.Duration > 0 ? track.Duration * 1000 : null),
                source,
                excluded);
            if (seed is not null)
            {
                return seed;
            }
        }

        return null;
    }

    private async Task<FallbackSeed?> FindSpotifySeedAsync(
        FallbackSeedSearchRequest request,
        TrackMatchSource source,
        CancellationToken cancellationToken)
    {
        if (_spotifySeedResolver is null
            || string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var excluded = BuildExcludedIds(request.SpotifyId, request.ExcludedSpotifyIds);
        var candidates = await _spotifySeedResolver.SearchTracksAsync(
            request.Title.Trim(),
            request.Artist.Trim(),
            request.Album,
            request.Isrc,
            request.DurationMs,
            cancellationToken);
        foreach (var candidate in candidates)
        {
            var seed = ValidateSeedCandidate(candidate, source, excluded, "spotify");
            if (seed is not null)
            {
                return seed;
            }
        }

        return null;
    }

    private async Task<FallbackSeed?> FindAppleSeedAsync(
        FallbackSeedSearchRequest request,
        TrackMatchSource source,
        CancellationToken cancellationToken)
    {
        if (_appleCatalogService is null
            || string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var excluded = BuildExcludedIds(request.AppleId, request.ExcludedAppleIds);
        var storefront = await ResolveStorefrontOrDefaultAsync(
            request.Storefront,
            request.MediaUserToken,
            cancellationToken);
        var language = string.IsNullOrWhiteSpace(request.Language) ? DefaultLanguage : request.Language.Trim();
        var scoreRequest = new EngineFallbackSearchRequest(
            Engine: AppleEngine,
            SourceUrl: string.Empty,
            SpotifyId: string.Empty,
            AppleId: string.Empty,
            QobuzId: string.Empty,
            TidalId: string.Empty,
            AmazonId: string.Empty,
            Isrc: request.Isrc,
            Title: request.Title,
            Artist: request.Artist,
            Album: request.Album,
            DurationMs: request.DurationMs,
            DeezerId: string.Empty,
            Quality: "stereo",
            ContentType: "stereo",
            Storefront: storefront,
            Language: language,
            MediaUserToken: request.MediaUserToken,
            UserCountry: string.Empty,
            FallbackSearchEnabled: true,
            AllowAlbumMismatch: true,
            ExcludeIds: excluded);

        FallbackSeed? best = null;
        var bestScore = int.MinValue;
        void Consider(JsonElement item, string itemStorefront)
        {
            if (TryCreateAppleSeed(item, itemStorefront, scoreRequest, source, excluded, out var seed, out var score)
                && score > bestScore)
            {
                best = seed;
                bestScore = score;
            }
        }

        // Exact-ISRC catalog entries first: same recording identity, still subject to the
        // different-release and version checks in TryCreateAppleSeed.
        if (!string.IsNullOrWhiteSpace(request.Isrc))
        {
            foreach (var storefrontCandidate in BuildStorefrontCandidates(storefront))
            {
                foreach (var languageCandidate in BuildLanguageCandidates(language))
                {
                    try
                    {
                        using var doc = await _appleCatalogService.GetSongByIsrcAsync(
                            request.Isrc,
                            storefrontCandidate,
                            languageCandidate,
                            cancellationToken,
                            request.MediaUserToken);
                        foreach (var item in EnumerateAppleSongItems(doc.RootElement))
                        {
                            Consider(item, storefrontCandidate);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                    {
                        _logger.LogDebug(ex, "Fallback seed Apple ISRC lookup failed ({Storefront}/{Language}).", storefrontCandidate, languageCandidate);
                    }
                }
            }
        }

        foreach (var term in BuildAppleSearchTerms(request.Title, request.Artist, request.Album))
        {
            try
            {
                using var doc = await _appleCatalogService.SearchAsync(
                    term,
                    limit: 25,
                    storefront: storefront,
                    language: language,
                    cancellationToken,
                    new AppleMusicCatalogService.AppleSearchOptions(
                        TypesOverride: "songs",
                        IncludeRelationshipsTracks: false));
                foreach (var item in EnumerateAppleSongItems(doc.RootElement))
                {
                    Consider(item, storefront);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                _logger.LogDebug(ex, "Fallback seed Apple search failed for {Term}.", term);
            }
        }

        return bestScore >= 65 ? best : null;
    }

    private static IEnumerable<JsonElement> EnumerateAppleSongItems(JsonElement root)
    {
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (root.TryGetProperty("results", out var results)
            && results.ValueKind == JsonValueKind.Object
            && results.TryGetProperty("songs", out var songs)
            && songs.ValueKind == JsonValueKind.Object
            && songs.TryGetProperty("data", out var songData)
            && songData.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in songData.EnumerateArray())
            {
                yield return item;
            }
        }
    }

    private static bool TryCreateAppleSeed(
        JsonElement item,
        string storefront,
        EngineFallbackSearchRequest scoreRequest,
        TrackMatchSource source,
        IReadOnlyList<string> excluded,
        out FallbackSeed? seed,
        out int score)
    {
        seed = null;
        score = 0;
        var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)
            || FallbackSearchRescueExclusion.Contains(excluded, id)
            || !item.TryGetProperty("attributes", out var attrs)
            || attrs.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        score = ScoreAppleCandidate(id, item, scoreRequest);
        if (score < 65)
        {
            return false;
        }

        var candidateAlbum = TryReadString(attrs, "albumName");
        if (!IsDifferentRelease(source.Album, candidateAlbum))
        {
            return false;
        }

        var duration = attrs.TryGetProperty("durationInMillis", out var durationProp)
            && durationProp.TryGetInt32(out var parsedDuration) && parsedDuration > 0
                ? parsedDuration
                : (int?)null;
        seed = new FallbackSeed(
            "apple",
            id.Trim(),
            BuildAppleMediaUrl(id.Trim(), storefront),
            TryReadString(attrs, "name"),
            TryReadString(attrs, "artistName"),
            candidateAlbum,
            TryReadString(attrs, "isrc"),
            duration);
        return true;
    }

    private static FallbackSeed? ValidateSeedCandidate(
        FallbackSeed candidate,
        TrackMatchSource source,
        IReadOnlyList<string> excluded,
        string? catalogOverride = null)
    {
        if (candidate is null || string.IsNullOrWhiteSpace(candidate.Id))
        {
            return null;
        }

        var id = candidate.Id.Trim();
        if (FallbackSearchRescueExclusion.Contains(excluded, id))
        {
            return null;
        }

        // The validator keeps every version-drift rejection (remix, instrumental, live,
        // edits and adjusted versions); only the release/album check is relaxed here.
        var validation = TrackCandidateValidator.Validate(
            source,
            new TrackMatchCandidate(
                id,
                candidate.Isrc,
                candidate.Title,
                candidate.Artist,
                candidate.Album,
                candidate.DurationMs),
            new TrackCandidateValidationOptions(AllowAlbumMismatch: true));
        if (!validation.Accepted || !IsDifferentRelease(source.Album, candidate.Album))
        {
            return null;
        }

        var catalog = (catalogOverride ?? candidate.Catalog ?? string.Empty).Trim().ToLowerInvariant();
        var url = string.IsNullOrWhiteSpace(candidate.Url)
            ? catalog switch
            {
                "deezer" => $"https://www.deezer.com/track/{id}",
                "apple" => $"https://music.apple.com/us/song/{id}?i={id}",
                "spotify" => $"https://open.spotify.com/track/{id}",
                _ => string.Empty
            }
            : candidate.Url.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        return candidate with
        {
            Catalog = catalog,
            Id = id,
            Url = url,
            Title = string.IsNullOrWhiteSpace(candidate.Title) ? source.Title : candidate.Title,
            Artist = string.IsNullOrWhiteSpace(candidate.Artist) ? source.Artist : candidate.Artist,
            Isrc = string.IsNullOrWhiteSpace(candidate.Isrc) ? source.Isrc : candidate.Isrc,
            DurationMs = candidate.DurationMs ?? source.DurationMs
        };
    }

    private static bool IsDifferentRelease(string? requestedAlbum, string? candidateAlbum)
    {
        // A verified different edition must name a different release when both editions
        // are known. Unknown release names cannot prove sameness either.
        if (string.IsNullOrWhiteSpace(requestedAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
        {
            return true;
        }

        return !TrackTitleMatcher.TitlesMatch(requestedAlbum, candidateAlbum);
    }

    private static IReadOnlyList<string> BuildExcludedIds(string? originalId, IReadOnlyList<string>? excluded)
        => FallbackSearchRescueExclusion.Build(
            string.IsNullOrWhiteSpace(originalId) ? [] : [originalId],
            excluded ?? []);

    /// <summary>
    /// Whether this request already carries a saved (matrix) identity for its engine.
    /// Such an identity is authoritative for audio dispatch: the same-engine source URL
    /// shortcut in <see cref="ResolveAsync"/> and every catalog-search branch must yield
    /// to the engine step that builds its URL from the saved ID.
    /// </summary>
    internal static bool HasSavedIdentity(EngineFallbackSearchRequest request)
    {
        if (string.Equals(request.Engine, DeezerEngine, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(NormalizeDeezerTrackId(request.DeezerId));
        }

        if (string.Equals(request.Engine, QobuzEngine, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(request.QobuzId));
        }

        if (string.Equals(request.Engine, AmazonEngine, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeAmazonTrackId(request.AmazonId));
        }

        if (string.Equals(request.Engine, TidalEngine, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeNumericTrackId(request.TidalId));
        }

        if (string.Equals(request.Engine, AppleEngine, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(request.AppleId);
        }

        if (string.Equals(request.Engine, SoundCloudEngine, StringComparison.OrdinalIgnoreCase))
        {
            return SoundCloudHydrationParser.IsSoundCloudTrackUrl(request.SoundCloudUrl);
        }

        return false;
    }

    private async Task<EngineFallbackSearchResult?> ResolveDeezerStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Engine, DeezerEngine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalizedDeezerId = NormalizeDeezerTrackId(request.DeezerId);
        if (!string.IsNullOrWhiteSpace(normalizedDeezerId))
        {
            return new EngineFallbackSearchResult($"https://www.deezer.com/track/{normalizedDeezerId}", "deezer-id");
        }

        // A Deezer step without a saved ID searches Deezer's own catalogue through the
        // existing native metadata search, with the shared candidate validator deciding
        // whether the mapping is really this recording. No other engine depends on it.
        return request.FallbackSearchEnabled
            ? await ResolveDeezerUrlAsync(request, cancellationToken)
            : null;
    }

    private static EngineFallbackSearchResult? ResolveQobuzId(EngineFallbackSearchRequest request)
    {
        if (!string.Equals(request.Engine, QobuzEngine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var qobuzId = EngineLinkParser.NormalizeNumericTrackId(request.QobuzId);
        return string.IsNullOrWhiteSpace(qobuzId)
            ? null
            : new EngineFallbackSearchResult($"https://play.qobuz.com/track/{qobuzId}", "qobuz-id");
    }

    private async Task<EngineFallbackSearchResult?> ResolveAmazonStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Engine, AmazonEngine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var amazonId = EngineLinkParser.NormalizeAmazonTrackId(request.AmazonId);
        if (!IsAtmosRequest(request) && !string.IsNullOrWhiteSpace(amazonId))
        {
            return new EngineFallbackSearchResult($"https://music.amazon.com/tracks/{amazonId}", "amazon-id");
        }

        return request.FallbackSearchEnabled
            ? await ResolveAmazonUrlAsync(request, cancellationToken)
            : null;
    }

    private async Task<EngineFallbackSearchResult?> ResolveSoundCloudStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
        => string.Equals(request.Engine, SoundCloudEngine, StringComparison.OrdinalIgnoreCase)
            ? await ResolveSoundCloudUrlAsync(request, cancellationToken)
            : null;

    private async Task<EngineFallbackSearchResult?> ResolveAppleStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        var appleResolution = await TryBuildAppleFallbackUrlAsync(request, cancellationToken);
        var appleUrl = appleResolution.Url;
        if (IsAtmosRequest(request) && !string.IsNullOrWhiteSpace(appleUrl))
        {
            return await ResolveAppleAtmosStepAsync(appleUrl, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(appleUrl))
        {
            return EngineFallbackSearchResult.ResolvedIdentity(appleUrl, AppleCatalogResolution);
        }

        if (appleResolution.Failure is not null)
        {
            // The Apple lookup could not finish; the saved route stays unanswered with its
            // real cause instead of collapsing into a clean unresolved identity.
            return EngineFallbackSearchResult.FailedLookup(
                AppleCatalogResolution,
                FallbackFailureClassifier.Classify(appleResolution.Failure),
                appleResolution.Failure.Message);
        }

        if (appleResolution.SearchCompleted)
        {
            // The enabled ISRC and metadata lookups both completed without a match: a
            // conclusive scoped answer for this saved Apple step, never for the item.
            return EngineFallbackSearchResult.CompletedLookupWithoutMatch(AppleCatalogResolution);
        }

        return null;
    }

    private async Task<EngineFallbackSearchResult> ResolveAppleAtmosStepAsync(
        string appleUrl,
        CancellationToken cancellationToken)
    {
        // Only a completed probe that positively established the Atmos variant is
        // absent may answer quality-unavailable. A missing resolver, an unknown or
        // timed-out probe, or a probe failure is an unanswered capability check -
        // never proof the quality does not exist.
        if (_appleAtmosCapabilityResolver == null)
        {
            return EngineFallbackSearchResult.FailedLookup(
                AppleCatalogResolution,
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The Apple Atmos capability check is not available for this step.");
        }

        try
        {
            var atmosAvailable = await _appleAtmosCapabilityResolver.IsAtmosAvailableAsync(
                appleUrl, cancellationToken);
            if (atmosAvailable == true)
            {
                return EngineFallbackSearchResult.ResolvedIdentity(appleUrl, AppleCatalogResolution);
            }

            if (atmosAvailable == false)
            {
                // The identity resolved but a completed probe established no Atmos
                // variant: a quality-specific conclusive answer for this saved step.
                return EngineFallbackSearchResult.CompletedLookupWithoutRequestedQuality(
                    AppleCatalogResolution,
                    "A completed Apple capability probe established no Atmos variant for this recording.");
            }

            return EngineFallbackSearchResult.FailedLookup(
                AppleCatalogResolution,
                FallbackFailureClassifier.ProviderQualityUnknown,
                "The Apple Atmos capability probe could not establish whether the variant exists.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return EngineFallbackSearchResult.FailedLookup(
                AppleCatalogResolution,
                FallbackFailureClassifier.Classify(ex),
                ex.Message);
        }
    }

    private async Task<EngineFallbackSearchResult?> ResolveQobuzStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken,
        QobuzDiscoveryContext? sharedDiscovery)
        => string.Equals(request.Engine, QobuzEngine, StringComparison.OrdinalIgnoreCase)
           && request.FallbackSearchEnabled
            ? await ResolveQobuzUrlAsync(request, cancellationToken, sharedDiscovery)
            : null;

    private async Task<EngineFallbackSearchResult?> ResolveTidalStepAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Engine, TidalEngine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var savedId = EngineLinkParser.NormalizeNumericTrackId(request.TidalId);
        // Matrix-captured quality facts answer an impossible stereo quality request
        // for the saved identity immediately: no dispatch, no catalog search, and no
        // other track is substituted. Atmos steps keep their variant resolution.
        if (!IsAtmosRequest(request) && long.TryParse(savedId, out var savedTrackId) && savedTrackId > 0)
        {
            var facts = new TidalTrackQualityFacts(
                request.TidalAudioQuality ?? string.Empty,
                request.TidalMediaTags ?? [],
                request.TidalAudioModes ?? []);
            if (TidalDownloadService.HasKnownQualityFacts(facts)
                && !TidalDownloadService.QualityFactsCanSatisfy(facts, request.Quality))
            {
                return EngineFallbackSearchResult.CompletedLookupWithoutRequestedQuality(
                    "tidal-id",
                    "The saved Tidal identity's established quality cannot satisfy the requested quality.");
            }

            return EngineFallbackSearchResult.ResolvedIdentity(
                TidalDownloadService.BuildTidalTrackListenUrl(savedTrackId), "tidal-id");
        }

        return !string.IsNullOrWhiteSpace(request.TidalId) || request.FallbackSearchEnabled
            ? await ResolveTidalUrlAsync(request, cancellationToken)
            : null;
    }

    /// <summary>
    ///     Resolves a SoundCloud fallback step to a permalink.
    /// </summary>
    /// <remarks>
    ///     An exact permalink already on the request wins without a search, so a step that carries one is not
    ///     re-resolved to a different track. Otherwise the download service runs the search and applies the
    ///     shared candidate validator, which is the same authority every other engine's fallback search uses.
    ///     A step with nothing acceptable resolves to null and is recorded as unresolved, so the coordinator
    ///     moves on rather than requeueing a track that will fail again.
    /// </remarks>
    /// <summary>
    ///     Resolves a Deezer fallback step from its own catalogue when no saved Deezer ID
    ///     exists, reusing the native metadata search and the shared candidate validator.
    /// </summary>
    /// <remarks>
    ///     A clean completed search that found nothing acceptable is a conclusive scoped
    ///     answer for this saved step; operational failures propagate to the coordinator's
    ///     shared resolution failure channel, which records the classified cause and
    ///     continues the saved walk.
    /// </remarks>
    private async Task<EngineFallbackSearchResult?> ResolveDeezerUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (_deezerFallbackTrackResolver == null)
        {
            // No Deezer engine is available at all: an unanswered route, never a match
            // verdict a search never ran to produce.
            return EngineFallbackSearchResult.FailedLookup(
                DeezerMetadataSearchResolution,
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The Deezer catalogue engine is not available for this step.");
        }

        if (string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(
            Isrc: request.Isrc,
            Title: request.Title,
            Artist: request.Artist,
            Album: request.Album,
            DurationMs: request.DurationMs);
        static DeezSpoTag.Services.Matching.TrackMatchCandidate CandidateOf(DeezSpoTag.Core.Models.Deezer.ApiTrack track) => new(
            ProviderId: track.Id,
            Isrc: track.Isrc,
            Title: track.Title,
            Artist: track.Artist?.Name,
            Album: track.Album?.Title,
            DurationMs: track.Duration > 0 ? track.Duration * 1000 : null);

        // Fallback Search rescue: with the rescue's album tolerance on, the tolerant
        // search considers every catalogue candidate in order, skipping excluded
        // identities (the requested edition's identity and alternate editions already
        // tried), and accepts the first candidate that validates as this recording. The
        // ordinary strict path keeps its single best-match search.
        if (request.AllowAlbumMismatch)
        {
            var candidates = await _deezerFallbackTrackResolver.ResolveTrackCandidatesByMetadataAsync(
                request.Title.Trim(),
                request.Artist.Trim(),
                request.Album,
                request.DurationMs,
                cancellationToken);
            foreach (var candidateTrack in candidates)
            {
                if (candidateTrack is null
                    || string.IsNullOrWhiteSpace(candidateTrack.Id)
                    || candidateTrack.Id == "0"
                    || FallbackSearchRescueExclusion.Contains(request.ExcludeIds, candidateTrack.Id))
                {
                    continue;
                }

                var rescueValidation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(
                    source,
                    CandidateOf(candidateTrack),
                    new TrackCandidateValidationOptions(AllowAlbumMismatch: request.AllowAlbumMismatch));
                if (rescueValidation.Accepted)
                {
                    return EngineFallbackSearchResult.ResolvedIdentity(
                        $"https://www.deezer.com/track/{candidateTrack.Id}", DeezerMetadataSearchResolution);
                }
            }

            return EngineFallbackSearchResult.CompletedLookupWithoutMatch(DeezerMetadataSearchResolution);
        }

        var track = await _deezerFallbackTrackResolver.ResolveTrackByMetadataAsync(
            request.Title.Trim(),
            request.Artist.Trim(),
            request.Album,
            request.DurationMs,
            cancellationToken);
        if (track is null || string.IsNullOrWhiteSpace(track.Id) || track.Id == "0")
        {
            return EngineFallbackSearchResult.CompletedLookupWithoutMatch(DeezerMetadataSearchResolution);
        }

        // The search may only accept the recording it was asked for: the shared candidate
        // validator decides from identity, duration and album evidence, never a near miss.
        var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(
            source,
            CandidateOf(track),
            new TrackCandidateValidationOptions(AllowAlbumMismatch: request.AllowAlbumMismatch));

        return validation.Accepted
            ? EngineFallbackSearchResult.ResolvedIdentity($"https://www.deezer.com/track/{track.Id}", DeezerMetadataSearchResolution)
            : EngineFallbackSearchResult.CompletedLookupWithoutMatch(DeezerMetadataSearchResolution);
    }

    private async Task<EngineFallbackSearchResult?> ResolveSoundCloudUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        // A direct saved permalink is an identity: it is reused directly, before any
        // dependency on the metadata-search service is even considered.
        if (!string.IsNullOrWhiteSpace(request.SoundCloudUrl)
            && SoundCloudHydrationParser.IsSoundCloudTrackUrl(request.SoundCloudUrl))
        {
            return EngineFallbackSearchResult.ResolvedIdentity(request.SoundCloudUrl.Trim(), "soundcloud-direct-url");
        }

        if (_soundCloudDownloadService == null)
        {
            // The SoundCloud search engine is not wired for this host: a failed, unanswered
            // route - never a generic unresolved identity and never absence.
            return EngineFallbackSearchResult.FailedLookup(
                SoundCloudMetadataSearchResolution,
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The SoundCloud metadata search service is not available for this step.");
        }

        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        if (!request.FallbackSearchEnabled)
        {
            // The saved selection disabled search for this item: the step keeps its direct
            // permalink identity above and reports no search rather than searching anyway.
            return null;
        }

        var durationSeconds = request.DurationMs.HasValue && request.DurationMs.Value > 0
            ? (int)Math.Round(request.DurationMs.Value / 1000d)
            : 0;

        SoundCloudTrack? track;
        try
        {
            track = await _soundCloudDownloadService.ResolveTrackAsync(
                request.Title,
                request.Artist,
                request.Album,
                request.Isrc ?? string.Empty,
                durationSeconds,
                cancellationToken).ConfigureAwait(false);
        }
        catch (SoundCloudNoCandidateException)
        {
            // The search ran to completion and the shared validator accepted no candidate:
            // a conclusive scoped answer for this saved step, never for the whole item.
            return EngineFallbackSearchResult.CompletedLookupWithoutMatch(SoundCloudMetadataSearchResolution);
        }
        catch (SoundCloudException ex)
        {
            // Client, authentication, hydration and parser failures are unanswered lookups
            // with their real cause; the saved walk continues to the remaining steps.
            return EngineFallbackSearchResult.FailedLookup(
                SoundCloudMetadataSearchResolution,
                ClassifySoundCloudFailure(ex),
                ex.Message);
        }

        if (track is null || !SoundCloudHydrationParser.IsSoundCloudTrackUrl(track.PermalinkUrl))
        {
            return null;
        }

        return EngineFallbackSearchResult.ResolvedIdentity(track.PermalinkUrl, SoundCloudMetadataSearchResolution);
    }

    /// <summary>
    /// Maps SoundCloud's typed failures onto the shared classifier classes: client and
    /// authentication problems are operational provider failures, never absence.
    /// </summary>
    private static string ClassifySoundCloudFailure(SoundCloudException failure)
        => failure switch
        {
            SoundCloudUnavailableException => FallbackFailureClassifier.Unavailable,
            SoundCloudAuthenticationException => FallbackFailureClassifier.ProviderVerificationRequired,
            SoundCloudClientIdException => FallbackFailureClassifier.ProviderManifestUnavailable,
            SoundCloudHydrationException => FallbackFailureClassifier.InternalParserFailure,
            _ => FallbackFailureClassifier.ProviderTransient
        };

    private async Task<EngineFallbackSearchResult?> ResolveAmazonUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (_amazonFallbackTrackResolver == null)
        {
            return EngineFallbackSearchResult.FailedLookup(
                "amazon-metadata-search",
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The Amazon catalogue resolver is not available for this step.");
        }

        if (string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var resolution = IsAtmosRequest(request)
            ? await _amazonFallbackTrackResolver.ResolveAmazonAtmosFallbackTrackAsync(
                request.Title,
                request.Artist,
                request.Album,
                request.DurationMs,
                request.Isrc,
                request.AmazonId,
                cancellationToken)
            : await _amazonFallbackTrackResolver.ResolveAmazonFallbackTrackAsync(
                request.Title,
                request.Artist,
                request.Album,
                request.DurationMs,
                request.Isrc,
                cancellationToken);
        // The resolver throws its operational failures; a clean null is a completed search
        // that found no acceptable recording - a conclusive answer for this saved step.
        return string.IsNullOrWhiteSpace(resolution?.Id)
            ? EngineFallbackSearchResult.CompletedLookupWithoutMatch("amazon-metadata-search")
            : EngineFallbackSearchResult.ResolvedIdentity($"https://music.amazon.com/tracks/{resolution.Id}", "amazon-metadata-search");
    }

    private async Task<EngineFallbackSearchResult?> ResolveQobuzUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken,
        QobuzDiscoveryContext? sharedDiscovery = null)
    {
        if (_qobuzTrackResolver == null)
        {
            return EngineFallbackSearchResult.FailedLookup(
                "qobuz-metadata-search",
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The Qobuz catalogue resolver is not available for this step.");
        }

        if (string.IsNullOrWhiteSpace(request.Isrc)
            && (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Artist)))
        {
            return null;
        }

        var evidence = new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
        var resolution = await _qobuzTrackResolver.ResolveTrackAsync(
            request.Isrc,
            request.Title,
            request.Artist,
            request.Album,
            request.DurationMs,
            cancellationToken,
            evidence: evidence,
            sharedDiscovery: sharedDiscovery,
            fallbackSearchEnabled: request.FallbackSearchEnabled);
        // The resolver throws its operational failures (including partial concurrent-source
        // failures); a clean null is a completed search with no acceptable recording. The
        // complete route evidence travels with the answer so later quality steps and the
        // history projection judge the same completed set of required routes.
        return resolution?.Track.Id > 0
            ? new EngineFallbackSearchResult(
                $"https://play.qobuz.com/track/{resolution.Track.Id}", "qobuz-metadata-search")
            { LookupEvidence = evidence }
            : new EngineFallbackSearchResult(null, "qobuz-metadata-search")
            {
                Status = EngineLookupStatus.CompletedEmpty,
                LookupEvidence = evidence
            };
    }

    private async Task<EngineFallbackSearchResult?> ResolveTidalUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (_tidalDownloadService == null)
        {
            // Native identity and quality resolution cannot run without the Tidal engine:
            // a failed, unanswered route, never a generic unresolved identity.
            return EngineFallbackSearchResult.FailedLookup(
                "tidal-metadata-search",
                FallbackFailureClassifier.ProviderManifestUnavailable,
                "The Tidal resolution service is not available for this step.");
        }

        if (string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Artist))
        {
            return null;
        }

        var durationSeconds = request.DurationMs.HasValue && request.DurationMs.Value > 0
            ? (int)Math.Round(request.DurationMs.Value / 1000d)
            : 0;
        if (IsAtmosRequest(request))
        {
            var atmosTrack = await _tidalDownloadService.ResolveAtmosTrackAsync(
                request.Title,
                request.Artist,
                request.Album,
                request.TidalId,
                request.Isrc ?? string.Empty,
                durationSeconds,
                cancellationToken);
            var atmosUrl = atmosTrack?.Url;
            return string.IsNullOrWhiteSpace(atmosUrl)
                ? null
                : EngineFallbackSearchResult.ResolvedIdentity(atmosUrl, "tidal-metadata-search");
        }

        var resolvedUrl = await _tidalDownloadService.ResolveTrackUrlForQualityAsync(
            new TidalTrackUrlResolutionRequest(
                !string.IsNullOrWhiteSpace(request.TidalId) ? request.TidalId : request.SourceUrl,
                request.Title,
                request.Artist,
                request.Album,
                request.Isrc ?? string.Empty,
                durationSeconds,
                request.Quality),
            cancellationToken);
        return string.IsNullOrWhiteSpace(resolvedUrl)
            ? null
            : EngineFallbackSearchResult.ResolvedIdentity(resolvedUrl, "tidal-metadata-search");
    }

    private static bool IsAtmosRequest(EngineFallbackSearchRequest request)
        => string.Equals(request.ContentType?.Trim(), "atmos", StringComparison.OrdinalIgnoreCase)
           || string.Equals(request.Quality?.Trim(), "ATMOS", StringComparison.OrdinalIgnoreCase)
           || string.Equals(request.Quality?.Trim(), "DOLBY_ATMOS", StringComparison.OrdinalIgnoreCase);

    private async Task<AppleFallbackResolution> TryBuildAppleFallbackUrlAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Engine, AppleEngine, StringComparison.OrdinalIgnoreCase))
        {
            return AppleFallbackResolution.NotAttempted;
        }

        var appleId = ResolveSeedAppleId(request);
        var storefront = await ResolveStorefrontOrDefaultAsync(
            request.Storefront,
            request.MediaUserToken,
            cancellationToken);
        Exception? lookupFailure = null;

        if (string.IsNullOrWhiteSpace(appleId))
        {
            // Matrix-only identity lookup: with the switch off, an Apple step without a saved
            // Apple ID stays unanswered without touching Apple's catalog — the same contract
            // the Qobuz/Deezer/Amazon/Tidal steps already honor for their catalog searches.
            // A saved Apple ID above is a zero-lookup identity reuse and stays available.
            if (!request.FallbackSearchEnabled)
            {
                return AppleFallbackResolution.NotAttempted;
            }

            var isrcOutcome = await ResolveAppleIdAcrossCandidatesAsync(
                storefront,
                request.Language,
                (_, candidateStorefront, candidateLanguage, token) => TryResolveAppleIdByIsrcAsync(
                    request.Isrc,
                    candidateStorefront,
                    candidateLanguage,
                    request.MediaUserToken,
                    token),
                request,
                cancellationToken);
            appleId = isrcOutcome.AppleId;
            storefront = isrcOutcome.Storefront;
            lookupFailure = isrcOutcome.Failure;
            // Rescue: an ISRC-matched identity that was already tried (or that is the
            // requested edition) does not end the lookup — the metadata search below may
            // still find another edition of the same recording.
            if (FallbackSearchRescueExclusion.Contains(request.ExcludeIds, appleId))
            {
                appleId = null;
            }
        }

        if (string.IsNullOrWhiteSpace(appleId) && request.FallbackSearchEnabled)
        {
            var searchOutcome = await ResolveAppleIdAcrossCandidatesAsync(
                storefront,
                request.Language,
                (sourceRequest, candidateStorefront, candidateLanguage, token) => TryResolveAppleIdBySearchAsync(
                    sourceRequest with
                    {
                        Storefront = candidateStorefront,
                        Language = candidateLanguage
                    },
                    token),
                request,
                cancellationToken);
            appleId = searchOutcome.AppleId;
            storefront = searchOutcome.Storefront;
            // The search is the broader attempt: its failure, when observed, is the cause
            // that best describes why the lookup could not answer.
            lookupFailure = searchOutcome.Failure ?? lookupFailure;
        }

        return new AppleFallbackResolution(
            BuildAppleMediaUrl(appleId, storefront),
            lookupFailure,
            // Only a run-both-lookups completion may answer no-match; with the saved
            // search preference off the metadata search never ran and absence cannot
            // be concluded from the ISRC identity lookup alone.
            SearchCompleted: request.FallbackSearchEnabled);
    }

    /// <summary>
    /// The Apple fallback URL with the operational failure that prevented its lookup, when
    /// one occurred. A null URL with no failure is a genuine empty lookup; a null URL with a
    /// failure is an unanswered route and must never be recorded as a clean no-match.
    /// </summary>
    /// <summary>
    /// The Apple fallback outcome. Url resolves an identity; Failure describes why the
    /// lookup could not answer; SearchCompleted marks that the enabled ISRC and metadata
    /// lookups both ran to completion and simply found nothing - a conclusive scoped
    /// answer for the step, distinct from a lookup that never ran (search disabled).
    /// </summary>
    private sealed record AppleFallbackResolution(string? Url, Exception? Failure, bool SearchCompleted)
    {
        public static readonly AppleFallbackResolution NotAttempted = new(null, null, SearchCompleted: false);
    }

    private async Task<string> ResolveStorefrontOrDefaultAsync(
        string storefront,
        string? mediaUserToken,
        CancellationToken cancellationToken)
    {
        var resolvedStorefront = await _appleCatalogService.ResolveStorefrontAsync(
            storefront,
            mediaUserToken,
            cancellationToken);
        return string.IsNullOrWhiteSpace(resolvedStorefront)
            ? DefaultAppleStorefront
            : resolvedStorefront;
    }

    private static async Task<AppleLookupOutcome> ResolveAppleIdAcrossCandidatesAsync(
        string primaryStorefront,
        string language,
        Func<EngineFallbackSearchRequest, string, string, CancellationToken, Task<AppleLookupOutcome>> resolver,
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        foreach (var storefrontCandidate in BuildStorefrontCandidates(primaryStorefront))
        {
            foreach (var languageCandidate in BuildLanguageCandidates(language))
            {
                var outcome = await resolver(request, storefrontCandidate, languageCandidate, cancellationToken);
                if (!string.IsNullOrWhiteSpace(outcome.AppleId))
                {
                    return new AppleLookupOutcome(outcome.AppleId, storefrontCandidate, null);
                }

                lastFailure = outcome.Failure ?? lastFailure;
            }
        }

        return new AppleLookupOutcome(null, primaryStorefront, lastFailure);
    }

    /// <summary>An Apple id resolution step: what it found, or the failure that stopped it.</summary>
    private sealed record AppleLookupOutcome(string? AppleId, string Storefront, Exception? Failure)
    {
        public static AppleLookupOutcome Empty(string storefront) => new(null, storefront, null);
    }

    private async Task<AppleLookupOutcome> TryResolveAppleIdByIsrcAsync(
        string? isrc,
        string storefront,
        string language,
        string? mediaUserToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return AppleLookupOutcome.Empty(storefront);
        }

        try
        {
            using var doc = await _appleCatalogService.GetSongByIsrcAsync(
                isrc,
                storefront,
                language,
                cancellationToken,
                mediaUserToken);
            return new AppleLookupOutcome(TryExtractAppleIdFromCatalog(doc.RootElement), storefront, null);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // The lookup could not answer; that is a failed route, never a clean no-match.
            return new AppleLookupOutcome(null, storefront, ex);
        }
    }

    private async Task<AppleLookupOutcome> TryResolveAppleIdBySearchAsync(
        EngineFallbackSearchRequest request,
        CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        foreach (var term in BuildAppleSearchTerms(request.Title, request.Artist, request.Album))
        {
            try
            {
                using var doc = await _appleCatalogService.SearchAsync(
                    term,
                    limit: 10,
                    storefront: request.Storefront,
                    language: request.Language,
                    cancellationToken,
                    new AppleMusicCatalogService.AppleSearchOptions(
                        TypesOverride: "songs",
                        IncludeRelationshipsTracks: false));
                var id = TryExtractAppleSongIdFromSearch(doc.RootElement, request);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return new AppleLookupOutcome(id, request.Storefront, null);
                }
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Apple fallback search failed for {Term}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(term));
                }

                // Every search term answered with an operational failure: the lookup did
                // not complete, so the empty result must not read as a clean no-match.
                lastFailure = ex;
            }
        }

        return new AppleLookupOutcome(null, request.Storefront, lastFailure);
    }

    private static string? TryExtractAppleSongIdFromSearch(JsonElement root, EngineFallbackSearchRequest request)
    {
        if (!root.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Object
            || !results.TryGetProperty("songs", out var songs)
            || songs.ValueKind != JsonValueKind.Object
            || !songs.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var bestScore = int.MinValue;
        string? bestId = null;
        foreach (var item in data.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)
                || FallbackSearchRescueExclusion.Contains(request.ExcludeIds, id))
            {
                continue;
            }

            var score = ScoreAppleCandidate(id, item, request);
            if (score > bestScore)
            {
                bestScore = score;
                bestId = id;
            }
        }

        return bestScore >= 65 ? bestId : null;
    }

    private static int ScoreAppleCandidate(string id, JsonElement item, EngineFallbackSearchRequest request)
    {
        if (!item.TryGetProperty("attributes", out var attrs)
            || attrs.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var title = TryReadString(attrs, "name");
        var artist = TryReadString(attrs, "artistName");
        var album = TryReadString(attrs, "albumName");
        var isrc = TryReadString(attrs, "isrc");
        var durationInMillis = attrs.TryGetProperty("durationInMillis", out var durationProp)
            && durationProp.TryGetInt32(out var parsedDuration)
            ? parsedDuration
            : 0;

        var validation = TrackCandidateValidator.Validate(
            new TrackMatchSource(
                request.Isrc,
                request.Title,
                request.Artist,
                request.Album,
                request.DurationMs),
            new TrackMatchCandidate(
                id,
                isrc,
                title,
                artist,
                album,
                durationInMillis > 0 ? durationInMillis : null),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: true,
                AllowMissingCandidateArtist: false,
                RequireCandidateDurationWhenSourceHasDuration: true,
                MaxIsrcDurationDifferenceMs: 20_000,
                MaxMetadataDurationDifferenceMs: 8_000,
                AllowAlbumMismatch: request.AllowAlbumMismatch));
        if (!validation.Accepted)
        {
            return 0;
        }

        return (int)Math.Round(validation.Score * 100d);
    }

    private static string? ResolveSeedAppleId(EngineFallbackSearchRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.AppleId))
        {
            return request.AppleId;
        }

        return IsServiceUrlMatch(request.SourceUrl, AppleEngine)
            ? AppleIdParser.TryExtractFromUrl(request.SourceUrl)
            : null;
    }

    private static string? BuildAppleMediaUrl(string? appleId, string storefront)
    {
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        return appleId.StartsWith("ra.", StringComparison.OrdinalIgnoreCase)
            ? $"https://music.apple.com/{storefront}/station/{appleId}"
            : $"https://music.apple.com/{storefront}/song/{appleId}?i={appleId}";
    }

    private static string? TryExtractAppleIdFromCatalog(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            return null;
        }

        var first = data[0];
        return first.TryGetProperty("id", out var id) ? id.GetString() : null;
    }

    private static List<string> BuildAppleSearchTerms(string? title, string? artist, string? album)
    {
        var terms = new List<string>();
        var normalizedTitle = title?.Trim();
        var normalizedArtist = artist?.Trim();
        var normalizedAlbum = album?.Trim();
        var cleanedTitle = NormalizeForCompare(normalizedTitle ?? string.Empty);
        var cleanedArtist = NormalizeForCompare(normalizedArtist ?? string.Empty);
        var cleanedAlbum = NormalizeForCompare(normalizedAlbum ?? string.Empty);

        if (!string.IsNullOrWhiteSpace(normalizedTitle) && !string.IsNullOrWhiteSpace(normalizedArtist))
        {
            terms.Add($"{normalizedTitle} {normalizedArtist}");
        }

        if (!string.IsNullOrWhiteSpace(normalizedTitle))
        {
            terms.Add(normalizedTitle);
        }

        if (!string.IsNullOrWhiteSpace(normalizedTitle) && !string.IsNullOrWhiteSpace(normalizedAlbum))
        {
            terms.Add($"{normalizedTitle} {normalizedAlbum}");
        }

        if (!string.IsNullOrWhiteSpace(cleanedTitle) && !string.IsNullOrWhiteSpace(cleanedArtist))
        {
            terms.Add($"{cleanedTitle} {cleanedArtist}");
        }

        if (!string.IsNullOrWhiteSpace(cleanedTitle))
        {
            terms.Add(cleanedTitle);
        }

        if (!string.IsNullOrWhiteSpace(cleanedTitle) && !string.IsNullOrWhiteSpace(cleanedAlbum))
        {
            terms.Add($"{cleanedTitle} {cleanedAlbum}");
        }

        return terms
            .Select(term => term.Trim())
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> BuildStorefrontCandidates(string primary)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(primary))
        {
            candidates.Add(primary.Trim());
        }

        candidates.AddRange(AppleFallbackStorefronts);
        return candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> BuildLanguageCandidates(string? language)
    {
        var baseLanguage = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim();
        var values = new List<string> { baseLanguage };
        var dashIndex = baseLanguage.IndexOf('-');
        if (dashIndex > 0)
        {
            values.Add(baseLanguage[..dashIndex]);
        }

        if (!baseLanguage.Equals(DefaultLanguage, StringComparison.OrdinalIgnoreCase))
        {
            values.Add(DefaultLanguage);
        }

        return values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeForCompare(string value)
    {
        return new string(value
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch) ? ch : ' ')
            .ToArray())
            .Trim();
    }

    private static string? TryReadString(JsonElement node, string propertyName)
    {
        return node.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? NormalizeDeezerTrackId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value, out _) ? value : null;
    }

    private static bool IsServiceUrlMatch(string url, string engine)
    {
        return engine switch
        {
            DeezerEngine => url.Contains("deezer.com", StringComparison.OrdinalIgnoreCase),
            AppleEngine => url.Contains("music.apple.com", StringComparison.OrdinalIgnoreCase),
            TidalEngine => url.Contains("tidal.com", StringComparison.OrdinalIgnoreCase),
            "amazon" => url.Contains("amazon.", StringComparison.OrdinalIgnoreCase)
                        || url.Contains("music.amazon", StringComparison.OrdinalIgnoreCase),
            QobuzEngine => url.Contains("qobuz.com", StringComparison.OrdinalIgnoreCase),
            SoundCloudEngine => url.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }
}
