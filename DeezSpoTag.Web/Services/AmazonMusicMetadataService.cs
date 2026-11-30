using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Matching;

namespace DeezSpoTag.Web.Services;

public sealed class AmazonMusicMetadataService : IAmazonFallbackTrackResolver
{
    private const string DefaultHost = "music.amazon.com";
    private const string DefaultLocale = "en_US";
    private const string DeviceFamily = "WebPlayer";
    private const string DeviceModel = "WEBPLAYER";
    private const string SearchTracksPath = "/searchCatalogTracks";
    private const string SearchAlbumsPath = "/searchCatalogAlbums";
    private const string SearchArtistsPath = "/searchCatalogArtists";
    private const string SearchPlaylistsPath = "/searchCatalogPlaylists";
    private const string SearchCommunityPlaylistsPath = "/searchCommunityPlaylists";
    private const string TrackInfoPath = "/cosmicTrack/displayCatalogTrack";
    private const string AlbumInfoPath = "/showCatalogAlbum";
    private const string PlaylistInfoPath = "/showCatalogPlaylist";
    private const string CommunityPlaylistInfoPath = "/showLibraryPlaylist";
    private const string ArtistInfoPath = "/explore/v1/showCatalogArtist";
    private const string ArtistTopTracksPath = "/showCatalogTracks";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    /// <summary>Bounded number of candidates whose truncated credits are re-read per lookup.</summary>
    private const int MaximumCreditEnrichmentCandidates = 5;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly AmazonRegionConfig DefaultRegionConfig = new(
        DefaultHost,
        "https://na.web.skill.music.a2z.com/api",
        "https://na.mesk.skill.music.a2z.com/api",
        DefaultLocale,
        "USD",
        "hd-supported,uhd-supported");

    private static readonly IReadOnlyDictionary<string, AmazonRegionConfig> RegionConfigs =
        new Dictionary<string, AmazonRegionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["music.amazon.com"] = DefaultRegionConfig,
            ["music.amazon.com.mx"] = new("music.amazon.com.mx", "https://na.web.skill.music.a2z.com/api", "https://na.mesk.skill.music.a2z.com/api", "es_MX", "MXN", string.Empty),
            ["music.amazon.com.br"] = new("music.amazon.com.br", "https://na.web.skill.music.a2z.com/api", "https://na.mesk.skill.music.a2z.com/api", "pt_BR", "BRL", string.Empty),
            ["music.amazon.ca"] = new("music.amazon.ca", "https://na.web.skill.music.a2z.com/api", "https://na.mesk.skill.music.a2z.com/api", "en_CA", "CAD", string.Empty),
            ["music.amazon.co.uk"] = new("music.amazon.co.uk", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "en_GB", "GBP", "hd-supported,uhd-supported"),
            ["music.amazon.de"] = new("music.amazon.de", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "de_DE", "EUR", "hd-supported,uhd-supported"),
            ["music.amazon.fr"] = new("music.amazon.fr", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "fr_FR", "EUR", "hd-supported,uhd-supported"),
            ["music.amazon.it"] = new("music.amazon.it", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "it_IT", "EUR", "hd-supported,uhd-supported"),
            ["music.amazon.es"] = new("music.amazon.es", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "es_ES", "EUR", "hd-supported,uhd-supported"),
            ["music.amazon.in"] = new("music.amazon.in", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "en_IN", "INR", "hd-supported,uhd-supported"),
            ["music.amazon.sa"] = new("music.amazon.sa", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "ar_SA", "SAR", string.Empty),
            ["music.amazon.ae"] = new("music.amazon.ae", "https://eu.web.skill.music.a2z.com/api", "https://eu.mesk.skill.music.a2z.com/api", "ar_AE", "AED", string.Empty),
            ["music.amazon.co.jp"] = new("music.amazon.co.jp", "https://fe.web.skill.music.a2z.com/api", "https://fe.mesk.skill.music.a2z.com/api", "ja_JP", "JPY", "hd-supported,uhd-supported"),
            ["music.amazon.com.au"] = new("music.amazon.com.au", "https://fe.web.skill.music.a2z.com/api", "https://fe.mesk.skill.music.a2z.com/api", "en_AU", "AUD", "hd-supported,uhd-supported")
        };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PlatformAuthService _platformAuthService;
    private readonly ILogger<AmazonMusicMetadataService> _logger;

    public AmazonMusicMetadataService(
        IHttpClientFactory httpClientFactory,
        PlatformAuthService platformAuthService,
        ILogger<AmazonMusicMetadataService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _platformAuthService = platformAuthService;
        _logger = logger;
    }

    public async Task<AmazonSearchPayload> SearchAsync(
        string query,
        string type,
        int limit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return AmazonSearchPayload.Empty;
        }

        var session = await CreateSessionAsync(cancellationToken);
        return await SearchAsync(session, query, type, limit, cancellationToken);
    }

    private async Task<AmazonSearchPayload> SearchAsync(
        AmazonSession session,
        string query,
        string type,
        int limit,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        var keyword = query.Trim();
        var normalizedType = NormalizeType(type);
        if (normalizedType != "all")
        {
            var typedItems = await TrySearchTypedAsync(session, keyword, normalizedType, limit, cancellationToken, candidateEvidence);
            return new AmazonSearchPayload(
                FilterByType(typedItems, "track", type, keyword, limit).ToArray(),
                FilterByType(typedItems, "album", type, keyword, limit).ToArray(),
                FilterByType(typedItems, "artist", type, keyword, limit).ToArray(),
                FilterByType(typedItems, "playlist", type, keyword, limit).ToArray());
        }

        var trackTask = TrySearchTypedAsync(session, keyword, "track", limit, cancellationToken, candidateEvidence);
        var albumTask = TrySearchTypedAsync(session, keyword, "album", limit, cancellationToken);
        var artistTask = TrySearchTypedAsync(session, keyword, "artist", limit, cancellationToken);
        var playlistTask = TrySearchTypedAsync(session, keyword, "playlist", limit, cancellationToken);
        await Task.WhenAll(trackTask, albumTask, artistTask, playlistTask);
        return new AmazonSearchPayload(
            (await trackTask).ToArray(),
            (await albumTask).ToArray(),
            (await artistTask).ToArray(),
            (await playlistTask).ToArray());
    }

    public async Task<AmazonTracklistPayload?> GetTracklistAsync(
        string id,
        string type,
        string? url,
        CancellationToken cancellationToken)
    {
        var normalizedType = NormalizeType(type);
        var targetUrl = NormalizeAmazonUrl(url) ?? BuildCatalogUrl(id, normalizedType);
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            return null;
        }

        var session = await CreateSessionAsync(cancellationToken);
        return await GetTracklistAsync(session, id, type, targetUrl, cancellationToken);
    }

    private async Task<AmazonTracklistPayload?> GetTracklistAsync(
        AmazonSession session,
        string id,
        string type,
        string targetUrl,
        CancellationToken cancellationToken)
    {
        var normalizedType = NormalizeType(type);
        using var document = await FetchCatalogDocumentAsync(session, ExtractAsin(id) ?? ExtractAsin(targetUrl) ?? id, normalizedType, targetUrl, cancellationToken);
        return BuildTracklistPayload(document.RootElement, id, normalizedType, targetUrl);
    }

    private static AmazonTracklistPayload BuildTracklistPayload(JsonElement root, string id, string normalizedType, string targetUrl)
    {
        var collectionItems = ExtractCatalogItems(root).ToArray();
        IReadOnlyList<AmazonCatalogItem> trackItems = ExtractTracklistTrackItems(root).ToArray();
        var structuredAlbum = ReadStructuredAlbum(root, ExtractAsin(id) ?? id);
        if (trackItems.Count == 0)
        {
            trackItems = collectionItems
                .Where(static item => item.Type == "track")
                .ToArray();
        }

        var collection = ReadCollectionProfile(root, id, normalizedType, targetUrl)
            ?? ResolveCollection(collectionItems, id, normalizedType, targetUrl);
        if (normalizedType == "community_playlist")
        {
            collection = collection with { Type = "playlist" };
        }

        if (structuredAlbum is not null)
        {
            collection = MergeStructuredAlbumCollection(collection, structuredAlbum);
        }

        if (structuredAlbum is not null)
        {
            trackItems = MergeStructuredAlbumTracks(trackItems, structuredAlbum);
        }

        trackItems = MergeCollectionIntoTracks(trackItems, collection);
        var tracks = trackItems
            .Where(static item => item.Type == "track" && !string.IsNullOrWhiteSpace(item.Id))
            .Select((item, index) => item.ToTrack(index + 1))
            .ToArray();
        if (normalizedType == "track")
        {
            tracks = tracks
                .Where(track => string.Equals(track.AmazonId, ExtractAsin(id), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(track.AmazonId, ExtractAsin(targetUrl), StringComparison.OrdinalIgnoreCase))
                .DefaultIfEmpty(tracks.FirstOrDefault())
                .Where(static track => track is not null)
                .Cast<AmazonTrack>()
                .Take(1)
                .ToArray();
        }

        return new AmazonTracklistPayload(collection, tracks);
    }

    public async Task<AmazonArtistPagePayload?> GetArtistPageAsync(string id, CancellationToken cancellationToken)
    {
        var targetUrl = BuildCatalogUrl(id, "artist");
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            return null;
        }

        var session = await CreateSessionAsync(cancellationToken);
        var artistId = ExtractAsin(id) ?? id;
        using var document = await FetchArtistDocumentAsync(session, artistId, targetUrl, cancellationToken);
        var sectionItems = ExtractArtistSectionItems(document.RootElement).ToArray();
        var items = sectionItems.Select(static item => item.Item).ToArray();
        var artist = items.FirstOrDefault(item => item.Type == "artist" && string.Equals(item.Id, artistId, StringComparison.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(item => item.Type == "artist")
            ?? ReadArtistProfile(document.RootElement, artistId, targetUrl);
        if (artist is null)
        {
            return null;
        }

        var releases = sectionItems
            .Where(static item => item.Section is "releases" or "top_albums" && item.Item.Type == "album")
            .Select(static item => item.Item)
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
        var topTracks = sectionItems
            .Where(static item => item.Section == "top_songs" && item.Item.Type != "artist")
            .Select(static item => NormalizeAmazonTopSongItem(item.Item))
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
        if (topTracks.Length == 0)
        {
            topTracks = await FetchArtistTopTracksAsync(session, artistId, cancellationToken);
        }
        var related = sectionItems
            .Where(item => item.Section == "similar_artists"
                && item.Item.Type == "artist"
                && !string.Equals(item.Item.Id, artist.Id, StringComparison.OrdinalIgnoreCase))
            .Select(static item => item.Item)
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();

        var appearsOn = sectionItems
            .Where(static item => item.Section == "appears_on" && item.Item.Type == "album")
            .Select(static item => item.Item)
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();

        return new AmazonArtistPagePayload(artist, releases, topTracks, related, appearsOn);
    }

    /// <summary>
    /// Typed lookup used by the matrix. The existing search and validator remain authoritative;
    /// the catalogue search routes now carry their real completion so a completed, unanswered
    /// search can be distinguished from an operational failure.
    /// </summary>
    public async Task<DeezSpoTag.Services.Download.Identity.CatalogLookupResult<AmazonCatalogItem>> ResolveTrackLookupAsync(
        string title, string artist, string? album, int? durationMs, string? isrc, CancellationToken cancellationToken)
    {
        var evidence = new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
        DeezSpoTag.Services.Download.Identity.CatalogLookupResult<AmazonCatalogItem> Failed(Exception ex)
            => new(null,
                [.. evidence, new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                    "amazon:catalog-search", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(ex),
                    FindHttpStatus(ex), DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message))],
                ex);
        try
        {
            var item = await ResolveTrackFromCatalogAsync(
                title, artist, album, durationMs, isrc, requireAtmos: false, cancellationToken, evidence);
            return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<AmazonCatalogItem>(item, evidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(ex);
        }
    }

    private static int? FindHttpStatus(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Http.HttpRequestException { StatusCode: { } status })
            {
                return (int)status;
            }
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                var status = FindHttpStatus(inner);
                if (status.HasValue)
                {
                    return status;
                }
            }
        }

        return null;
    }

    public async Task<AmazonCatalogItem?> ResolveTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        CancellationToken cancellationToken)
        => await ResolveTrackFromCatalogAsync(title, artist, album, durationMs, isrc, requireAtmos: false, cancellationToken);

    public async Task<AmazonCatalogItem?> ResolveAtmosTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        string? amazonId,
        CancellationToken cancellationToken)
    {
        var normalizedAmazonId = ExtractAsin(amazonId) ?? amazonId;
        if (!string.IsNullOrWhiteSpace(normalizedAmazonId))
        {
            var direct = await GetTracklistAsync(normalizedAmazonId, "track", BuildCatalogUrl(normalizedAmazonId, "track"), cancellationToken);
            var directTrack = direct?.Tracks.FirstOrDefault();
            if (directTrack != null)
            {
                var candidate = new AmazonCatalogItem(
                    directTrack.AmazonId,
                    "track",
                    directTrack.Title,
                    directTrack.Artist,
                    directTrack.Album,
                    directTrack.SourceUrl,
                    directTrack.Cover,
                    directTrack.DurationMs > 0 ? directTrack.DurationMs : null,
                    directTrack.Isrc,
                    directTrack.HasAtmos,
                    directTrack.TrackNumber,
                    directTrack.DiscNumber);
                if (candidate.HasAtmos && IsAcceptedResolvedTrack(candidate, title, artist, album, durationMs, isrc))
                {
                    return candidate;
                }
            }
        }

        return await ResolveTrackFromCatalogAsync(title, artist, album, durationMs, isrc, requireAtmos: true, cancellationToken);
    }

    public async Task<AmazonFallbackTrackResolution?> ResolveAmazonCanonicalTrackAsync(
        string amazonId, string title, string artist, string? album, int? durationMs,
        string? isrc, CancellationToken cancellationToken)
    {
        var id = ExtractAsin(amazonId);
        if (id is null || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)
            || durationMs is not > 0) return null;
        var session = await CreateSessionAsync(cancellationToken);
        using var document = await FetchCatalogDocumentAsync(session, id, "track", BuildCatalogUrl(id, "track")!, cancellationToken);
        // Sanitized catalog shape: public ASIN-like tokens and trackAsin URL count only.
        var catalogTexts = WalkCatalogStrings(document.RootElement).Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
        var asinTokens = catalogTexts
            .SelectMany(t => System.Text.RegularExpressions.Regex.Matches(t, @"B0[A-Z0-9]{9}", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Select(m => m.Value.ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        var trackAsinUrls = catalogTexts.Count(t => t.Contains("trackAsin", StringComparison.OrdinalIgnoreCase));
        _logger.LogDebug(
            "Amazon catalog shape for {RequestedAsin}: strings={Strings} asins={Asins} trackAsinUrls={Urls}",
            id, catalogTexts.Length, string.Join(",", asinTokens), trackAsinUrls);
        // Upstream also recovers the canonical ASIN from a catalog URL that resolves the same
        // recording (e.g. a regional/redirected trackAsin). The tracklist alone can miss it.
        var resolved = FindResolvedTrackAsinFromCatalog(document.RootElement, id);
        if (resolved is not null && !string.Equals(resolved, id, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                "Amazon canonical ASIN recovered from catalog URL for {RequestedAsin}: {ResolvedAsin}",
                id, resolved);
            return new AmazonFallbackTrackResolution(resolved, BuildCatalogUrl(resolved, "track")!);
        }

        var matches = ExtractTracklistTrackItems(document.RootElement)
            .Where(candidate => candidate.Type == "track" && ExtractAsin(candidate.Id) == candidate.Id
                && !string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(candidate.Artist) && candidate.DurationMs is > 0
                && Math.Abs((long)candidate.DurationMs.Value - durationMs.Value) <= 2000
                && DeezSpoTag.Core.Utils.TrackTitleMatcher.RecordingTitlesMatch(title, candidate.Title)
                && DeezSpoTag.Core.Utils.TrackTitleMatcher.StrictArtistsMatch(artist, candidate.Artist)
                && TrackCandidateValidator.Validate(
                    new TrackMatchSource(isrc, title, artist, album, durationMs),
                    new TrackMatchCandidate(candidate.Id, candidate.Isrc, candidate.Title, candidate.Artist, candidate.Album, candidate.DurationMs),
                    new TrackCandidateValidationOptions(RequireCandidateDurationWhenSourceHasDuration: true,
                        MaxIsrcDurationDifferenceMs: 2000, MaxMetadataDurationDifferenceMs: 2000)).Accepted)
            .DistinctBy(candidate => candidate.Id, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        // Multiple valid IDs are ambiguous; do not guess which recording to download.
        return matches.Length == 1 ? new AmazonFallbackTrackResolution(matches[0].Id,
            BuildCatalogUrl(matches[0].Id, "track")!) : null;
    }

    public async Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveTrackAsync(title, artist, album, durationMs, isrc, cancellationToken);
        return resolved is null || string.IsNullOrWhiteSpace(resolved.Id)
            ? null
            : new AmazonFallbackTrackResolution(resolved.Id, resolved.Url);
    }

    public async Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        string? amazonId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveAtmosTrackAsync(
            title,
            artist,
            album,
            durationMs,
            isrc,
            amazonId,
            cancellationToken);
        return resolved is null || !resolved.HasAtmos || string.IsNullOrWhiteSpace(resolved.Id)
            ? null
            : new AmazonFallbackTrackResolution(resolved.Id, resolved.Url);
    }

    private static string BuildTrackSearchQuery(string title, string artist)
        => string.Join(' ', new[] { title, artist }.Where(static value => !string.IsNullOrWhiteSpace(value)));

    private static bool IsDownloadableMusicTrackResult(AmazonCatalogItem item)
        => item.Type == "track"
           && !string.IsNullOrWhiteSpace(item.Id)
           && !string.IsNullOrWhiteSpace(item.Title)
           && !string.IsNullOrWhiteSpace(item.Artist);

    private static bool IsAcceptedResolvedTrack(
        AmazonCatalogItem candidate,
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc)
        => ValidateResolvedTrackCandidate(candidate, title, artist, album, durationMs, isrc).Accepted;

    private static TrackCandidateValidationResult ValidateResolvedTrackCandidate(
        AmazonCatalogItem candidate,
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc)
    {
        var validation = TrackCandidateValidator.Validate(
            new TrackMatchSource(
                Isrc: isrc,
                Title: title,
                Artist: artist,
                Album: album,
                DurationMs: durationMs),
            new TrackMatchCandidate(
                ProviderId: candidate.Id,
                Isrc: candidate.Isrc,
                Title: candidate.Title,
                Artist: candidate.Artist,
                Album: candidate.Album,
                DurationMs: candidate.DurationMs),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: false,
                AllowMissingCandidateArtist: false,
                RequireCandidateDurationWhenSourceHasDuration: false,
                MaxIsrcDurationDifferenceMs: 20_000,
                MaxMetadataDurationDifferenceMs: 8_000));
        return validation.Accepted && !TrackTitleMatcher.RecordingTitlesMatch(title, candidate.Title)
            ? new TrackCandidateValidationResult(false, "title_mismatch", 0)
            : validation;
    }

    private async Task<AmazonCatalogItem?> ResolveTrackFromCatalogAsync(
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        bool requireAtmos,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        var query = BuildTrackSearchQuery(title, artist);
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var session = await CreateSessionAsync(cancellationToken);
        var eligible = await EligibleCatalogCandidatesAsync(session, query, requireAtmos, cancellationToken, evidence);
        if (eligible.Length == 0)
        {
            // A decorated release title can bury the catalogue row entirely - the full string
            // matches nothing. One bounded retry with the plain title widens the pool only
            // when the primary query found nothing; every version/credit safeguard still
            // applies to what comes back.
            var plainTitle = NormalizeSearchText(title);
            if (!string.IsNullOrWhiteSpace(plainTitle)
                && !string.Equals(NormalizeSearchText(query), plainTitle, StringComparison.Ordinal))
            {
                eligible = await EligibleCatalogCandidatesAsync(session, plainTitle, requireAtmos, cancellationToken, evidence);
            }
        }

        var verdicts = new List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>();
        try
        {
            return await ResolveTrackFromCatalogQueryAsync(
                session, eligible, title, artist, album, durationMs, isrc, cancellationToken, verdicts);
        }
        finally
        {
            var routeIndex = evidence?.FindLastIndex(item => item.RouteKey == "amazon:catalog-search") ?? -1;
            if (evidence is not null && routeIndex >= 0 && verdicts.Count > 0)
            {
                evidence[routeIndex] = evidence[routeIndex] with
                {
                    Candidates = [.. evidence[routeIndex].Candidates ?? [], .. verdicts]
                };
            }
        }
    }

    private async Task<AmazonCatalogItem[]> EligibleCatalogCandidatesAsync(
        AmazonSession session,
        string query,
        bool requireAtmos,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        var candidates = await ResolveTrackCatalogCandidatesAsync(session, query, cancellationToken, evidence);
        return candidates
            .Where(IsDownloadableMusicTrackResult)
            .Where(candidate => !requireAtmos || candidate.HasAtmos)
            .ToArray();
    }

    private async Task<AmazonCatalogItem?> ResolveTrackFromCatalogQueryAsync(
        AmazonSession session,
        AmazonCatalogItem[] eligible,
        string title,
        string artist,
        string? album,
        int? durationMs,
        string? isrc,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        foreach (var candidate in eligible)
        {
            var validation = ValidateResolvedTrackCandidate(candidate, title, artist, album, durationMs, isrc);
            candidateEvidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                "amazon:catalog-search",
                candidate.Id,
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ClassifyCandidateRejection(
                    new TrackMatchSource(isrc, title, artist, album, durationMs),
                    new TrackMatchCandidate(candidate.Id, candidate.Isrc, candidate.Title, candidate.Artist, candidate.Album, candidate.DurationMs),
                    validation,
                    !string.IsNullOrWhiteSpace(candidate.Id)
                        && !string.IsNullOrWhiteSpace(candidate.Title)
                        && !string.IsNullOrWhiteSpace(candidate.Artist)
                        && candidate.DurationMs is > 0
                        && (string.IsNullOrWhiteSpace(isrc) || !string.IsNullOrWhiteSpace(candidate.Isrc))),
                validation.Reason));
            if (validation.Accepted)
            {
                return candidate;
            }
        }

        var enrichmentFailures = new List<Exception>();
        foreach (var candidate in eligible.Take(MaximumCreditEnrichmentCandidates))
        {
            // Search cards show Amazon's truncated display credits ("A, B, C &more") or a bare
            // "VARIOUS ARTISTS"; the full performer list lives on the track's own page. An exact
            // recording-title match must not be reported as "not present" before those full
            // credits are read and re-validated.
            if (TrackTitleMatcher.ArtistsMatch(artist, candidate.Artist)
                || !TrackTitleMatcher.RecordingTitlesMatch(title, candidate.Title))
            {
                continue;
            }

            try
            {
                using var document = await FetchCatalogDocumentAsync(
                    session, ExtractAsin(candidate.Id) ?? ExtractAsin(candidate.Url) ?? candidate.Id, "track", candidate.Url, cancellationToken);
                var tracklist = BuildTracklistPayload(document.RootElement, candidate.Id, "track", candidate.Url);
                // Credits are bound to the requested track's own card. Collecting across the
                // whole page would let recommendation carousels and unrelated artist sections
                // masquerade as the recording's performer roster.
                var pageArtists = CollectTrackCardArtistNames(document.RootElement, candidate.Id);
                foreach (var details in tracklist?.Tracks ?? [])
                {
                    if (!string.Equals(details.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(details.AmazonId, candidate.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var hydrated = candidate with
                    {
                        Title = string.IsNullOrWhiteSpace(details.Title) ? candidate.Title : details.Title,
                        Artist = string.IsNullOrWhiteSpace(details.Artist) ? candidate.Artist : details.Artist,
                        Album = string.IsNullOrWhiteSpace(details.Album) ? candidate.Album : details.Album,
                        DurationMs = details.DurationMs > 0 ? details.DurationMs : candidate.DurationMs,
                        Isrc = string.IsNullOrWhiteSpace(details.Isrc) ? candidate.Isrc : details.Isrc
                    };
                    if (IsAcceptedResolvedTrack(hydrated, title, artist, album, durationMs, isrc))
                    {
                        return hydrated;
                    }

                    // A continuous mix or compilation is credited through the track's own
                    // performer roster even when the track row itself carries a truncated or
                    // various-artists line. The roster is artist evidence only: it completes a
                    // truncated credit, and the shared validator still decides - an artist
                    // link never overrides contradictory ISRC, album or duration evidence.
                    var rosterName = pageArtists.FirstOrDefault(name =>
                        TrackTitleMatcher.StrictArtistsMatch(artist, name));
                    if (rosterName is not null)
                    {
                        var rosterHydrated = hydrated with { Artist = rosterName };
                        if (IsAcceptedResolvedTrack(rosterHydrated, title, artist, album, durationMs, isrc))
                        {
                            return rosterHydrated;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                // The fetch failed before this recording's evidence could be read. Keep the
                // failure distinct from a genuine empty result: if nothing else resolves, the
                // lookup must surface as a failed catalog lookup, not as absence.
                _logger.LogWarning(ex, "Amazon credit enrichment failed for track {TrackId}.", candidate.Id);
                enrichmentFailures.Add(ex);
            }
        }

        foreach (var candidate in eligible)
        {
            if (!CanCheckSingleAlbumCandidate(candidate, title, artist, album, durationMs, isrc))
                continue;

            // Search cards can omit duration/ISRC. Fetch the same identity's
            // details before considering the approved single-to-album exception.
            var tracklist = await GetTracklistAsync(session, candidate.Id, "track", candidate.Url, cancellationToken);
            foreach (var details in tracklist?.Tracks ?? [])
            {
                var matched = MatchSingleAlbumCandidate(candidate, details, title, artist, album, durationMs, isrc);
                if (matched != null) return matched;
            }
        }

        if (enrichmentFailures.Count > 0)
        {
            // At least one title-matching candidate could not be read because the provider
            // failed. That is an unanswered lookup, not proof the recording is absent; the
            // fallback walk classifies it as a retryable catalog lookup failure.
            throw new AggregateException(
                "Amazon catalog lookup failed during credit enrichment.", enrichmentFailures);
        }

        return null;
    }

    private static bool CanCheckSingleAlbumCandidate(AmazonCatalogItem candidate, string title, string artist,
        string? album, int? durationMs, string? isrc)
    {
        if (durationMs is not > 0 || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)
            || string.IsNullOrWhiteSpace(candidate.Artist) || string.IsNullOrWhiteSpace(album)) return false;

        var singleAlbumTitle = Regex.Replace(album.Trim(), @"\s*(?:[-–—]\s*|\(\s*)?\bSingle\)?\s*$",
            string.Empty, RegexOptions.IgnoreCase, RegexTimeout).Trim();
        if (NormalizeSearchText(album) != NormalizeSearchText(title)
            && NormalizeSearchText(singleAlbumTitle) != NormalizeSearchText(title)) return false;

        // Unlike ordinary title matching, this narrow exception cannot erase
        // radio/dirty/clean/version labels or accept a spelling correction.
        return NormalizeSearchText(candidate.Title) == NormalizeSearchText(title)
            && TrackTitleMatcher.StrictArtistsMatch(artist, candidate.Artist)
            && IsAcceptedResolvedTrack(candidate, title, artist, album: null, durationMs: null, isrc);
    }

    private static AmazonCatalogItem? MatchSingleAlbumCandidate(AmazonCatalogItem candidate, AmazonTrack details,
        string title, string artist, string? album, int? durationMs, string? isrc)
    {
        if (!CanCheckSingleAlbumCandidate(candidate, title, artist, album, durationMs, isrc)
            || !string.Equals(details.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(details.AmazonId, candidate.Id, StringComparison.OrdinalIgnoreCase)
            || details.DurationMs <= 0 || Math.Abs((long)details.DurationMs - durationMs!.Value) > 2000
            || NormalizeSearchText(details.Title) != NormalizeSearchText(title)) return null;

        var knownIsrcs = new[] { isrc, candidate.Isrc, details.Isrc }
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Replace("-", string.Empty).Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if (knownIsrcs.Skip(1).Any()) return null;

        var hydrated = candidate with
        {
            Title = details.Title,
            Artist = string.IsNullOrWhiteSpace(details.Artist) ? candidate.Artist : details.Artist,
            Album = string.IsNullOrWhiteSpace(details.Album) ? candidate.Album : details.Album,
            DurationMs = details.DurationMs,
            Isrc = string.IsNullOrWhiteSpace(details.Isrc) ? candidate.Isrc : details.Isrc,
            HasAtmos = candidate.HasAtmos || details.HasAtmos
        };
        return TrackTitleMatcher.StrictArtistsMatch(artist, hydrated.Artist)
            && IsAcceptedResolvedTrack(hydrated, title, artist, album: null, durationMs, isrc)
                ? hydrated : null;
    }

    private async Task<IReadOnlyList<AmazonCatalogItem>> ResolveTrackCatalogCandidatesAsync(
        AmazonSession session,
        string trackQuery,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        const int candidateLimit = 25;
        var verdicts = new List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>();
        var trackSearch = await SearchAsync(session, trackQuery, "track", candidateLimit, cancellationToken, verdicts);
        if (trackSearch.Tracks is null)
        {
            throw new InvalidOperationException("amazon:catalog-search: response had no usable tracks list.");
        }
        // A returned catalogue page answers this query. A full candidate window may hide more
        // rows, so it is completed but not exhausted and cannot support an absence verdict.
        evidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
            "amazon:catalog-search", true, true, trackSearch.Tracks.Count < candidateLimit,
            Candidates: verdicts));
        return trackSearch.Tracks
            .Where(IsDownloadableMusicTrackResult)
            .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
    }

    private async Task<IReadOnlyList<AmazonCatalogItem>> TrySearchTypedAsync(
        AmazonSession session,
        string keyword,
        string normalizedType,
        int limit,
        CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        var searchPath = normalizedType switch
        {
            "track" => SearchTracksPath,
            "album" => SearchAlbumsPath,
            "artist" => SearchArtistsPath,
            "playlist" => SearchPlaylistsPath,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(searchPath))
        {
            return [];
        }

        var pageSuffix = normalizedType switch
        {
            "track" => "songs",
            "album" => "albums",
            "artist" => "artists",
            "playlist" => "playlists",
            _ => normalizedType
        };
        var pageUrl = $"https://{session.Host}/search/{Uri.EscapeDataString(keyword)}/{pageSuffix}";
        var body = new Dictionary<string, string>
        {
            ["keyword"] = keyword,
            ["userHash"] = JsonSerializer.Serialize(new { level = "LIBRARY_MEMBER" }, JsonOptions),
            ["headers"] = BuildAmazonSkillHeaders(session, pageUrl)
        };

        try
        {
            using var document = await PostSkillJsonAsync(session, searchPath, pageUrl, body, cancellationToken);
            if (normalizedType == "track")
            {
                RecordMalformedTrackCards(document.RootElement, candidateEvidence);
            }
            var extractedItems = normalizedType == "track"
                ? ExtractTypedTrackSearchItems(document.RootElement)
                : ExtractSearchCatalogItems(document.RootElement, normalizedType);
            var items = extractedItems
                .Where(item => item.Type == normalizedType)
                .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .Take(Math.Clamp(limit, 1, 50))
                .ToArray();
            if (normalizedType == "playlist" && items.Length < limit)
            {
                var community = await TrySearchCommunityPlaylistsAsync(session, keyword, limit - items.Length, cancellationToken);
                items = items
                    .Concat(community)
                    .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(static group => group.First())
                    .Take(Math.Clamp(limit, 1, 50))
                    .ToArray();
            }

            return items;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Amazon Music typed {Type} search failed for {Keyword}.", LogSanitizer.OneLine(normalizedType), LogSanitizer.OneLine(keyword));
            // Do not turn failed access into a successful empty catalog search.
            throw;
        }
    }

    private async Task<IReadOnlyList<AmazonCatalogItem>> TrySearchCommunityPlaylistsAsync(
        AmazonSession session,
        string keyword,
        int limit,
        CancellationToken cancellationToken)
    {
        if (limit <= 0)
        {
            return [];
        }

        var pageUrl = $"https://{session.Host}/search/{Uri.EscapeDataString(keyword)}/communityPlaylists";
        var body = new Dictionary<string, string>
        {
            ["keyword"] = keyword,
            ["userHash"] = JsonSerializer.Serialize(new { level = "LIBRARY_MEMBER" }, JsonOptions),
            ["headers"] = BuildAmazonSkillHeaders(session, pageUrl)
        };

        try
        {
            using var document = await PostSkillJsonAsync(session, SearchCommunityPlaylistsPath, pageUrl, body, cancellationToken);
            return ExtractCommunityPlaylistSearchItems(document.RootElement, session.Host)
                .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .Take(Math.Clamp(limit, 1, 50))
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Amazon Music community playlist search failed for {Keyword}.", LogSanitizer.OneLine(keyword));
            return [];
        }
    }

    private async Task<AmazonSession> CreateSessionAsync(CancellationToken cancellationToken, AmazonSession? previous = null)
    {
        var auth = (await _platformAuthService.LoadAsync()).AmazonMusic;
        var host = previous?.Host ?? NormalizeHost(auth?.Host);
        var region = ResolveRegionConfig(host);
        var locale = previous?.Locale ?? (string.IsNullOrWhiteSpace(auth?.Locale) ? region.Language : auth.Locale.Trim());
        var cookie = previous is null ? auth?.Cookie : previous.Cookie;
        var client = _httpClientFactory.CreateClient(nameof(AmazonMusicMetadataService));
        client.Timeout = TimeSpan.FromSeconds(30);

        // The Skyfire POST issues guest CSRF credentials; GET returns configuration without
        // a usable token. This bootstrap also works without an Amazon account cookie.
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://{host}/config.json?skipToken=false&clientApplication=skyfire");
        AddAmazonHeaders(request, host, cookie);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var sessionId = ReadString(document.RootElement, "sessionId");
        var deviceId = ReadString(document.RootElement, "deviceId");
        var csrf = ResolveAmazonCsrf(document.RootElement);
        var csrfTimestamp = ReadNestedString(document.RootElement, "csrf", "ts");
        var csrfNonce = ReadNestedString(document.RootElement, "csrf", "rnd");
        var version = ReadString(document.RootElement, "version");
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(csrf))
        {
            var missingFields = new List<string>();
            if (string.IsNullOrWhiteSpace(sessionId)) missingFields.Add("sessionId");
            if (string.IsNullOrWhiteSpace(deviceId)) missingFields.Add("deviceId");
            if (string.IsNullOrWhiteSpace(csrf)) missingFields.Add("csrf");
            throw new InvalidOperationException("Amazon Music metadata session could not be initialized: missing "
                + string.Join(", ", missingFields) + ".");
        }

        return new AmazonSession(
            client,
            host,
            locale,
            region.Currency,
            region.FeatureFlags,
            new[] { region.MeskSkillApiBaseUrl, region.WebSkillApiBaseUrl }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            sessionId,
            deviceId,
            csrf,
            csrfTimestamp,
            csrfNonce,
            version,
            cookie);
    }

    private async Task<JsonDocument> FetchCatalogDocumentAsync(
        AmazonSession session,
        string id,
        string normalizedType,
        string url,
        CancellationToken cancellationToken)
    {
        var isCommunityPlaylist = normalizedType == "community_playlist" || IsCommunityPlaylistUrl(url);
        var catalogId = ResolveCatalogId(id, url, allowRawId: isCommunityPlaylist);
        if (string.IsNullOrWhiteSpace(catalogId))
        {
            throw new InvalidOperationException("Amazon catalog id is missing.");
        }

        var (path, pathSegment) = normalizedType switch
        {
            "album" => (AlbumInfoPath, "albums"),
            "playlist" when isCommunityPlaylist => (CommunityPlaylistInfoPath, "user-playlists"),
            "community_playlist" => (CommunityPlaylistInfoPath, "user-playlists"),
            "playlist" => (PlaylistInfoPath, "playlists"),
            "track" => (TrackInfoPath, "tracks"),
            _ => throw new InvalidOperationException($"Amazon catalog type {normalizedType} is not supported.")
        };
        var pageUrl = $"https://{session.Host}/{pathSegment}/{Uri.EscapeDataString(catalogId)}";
        var payload = new Dictionary<string, string>
        {
            ["id"] = catalogId,
            ["userHash"] = JsonSerializer.Serialize(new { level = "LIBRARY_MEMBER" }, JsonOptions),
            ["headers"] = BuildAmazonSkillHeaders(session, pageUrl)
        };

        return await PostSkillJsonAsync(session, path, pageUrl, payload, cancellationToken);
    }

    private async Task<JsonDocument> FetchArtistDocumentAsync(
        AmazonSession session,
        string id,
        string url,
        CancellationToken cancellationToken)
    {
        var asin = ExtractAsin(id) ?? ExtractAsin(url);
        if (string.IsNullOrWhiteSpace(asin))
        {
            throw new InvalidOperationException("Amazon artist id is missing.");
        }

        var pageUrl = $"https://{session.Host}/artists/{asin}";
        var payload = new Dictionary<string, string>
        {
            ["id"] = asin,
            ["userHash"] = JsonSerializer.Serialize(new { level = "LIBRARY_MEMBER" }, JsonOptions),
            ["headers"] = BuildAmazonSkillHeaders(session, pageUrl)
        };
        return await PostSkillJsonAsync(session, ArtistInfoPath, pageUrl, payload, cancellationToken);
    }

    private async Task<AmazonCatalogItem[]> FetchArtistTopTracksAsync(
        AmazonSession session,
        string artistId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artistId))
        {
            return [];
        }

        var pageUrl = $"https://{session.Host}/artists/{Uri.EscapeDataString(artistId)}";
        var payload = new Dictionary<string, string>
        {
            ["id"] = artistId,
            ["userHash"] = JsonSerializer.Serialize(new { level = "LIBRARY_MEMBER" }, JsonOptions),
            ["headers"] = BuildAmazonSkillHeaders(session, pageUrl)
        };

        try
        {
            using var document = await PostSkillJsonAsync(session, ArtistTopTracksPath, pageUrl, payload, cancellationToken);
            return ExtractTracklistTrackItems(document.RootElement)
                .Select(static item => NormalizeAmazonTopSongItem(item))
                .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Amazon Music artist top tracks endpoint failed for {ArtistId}.", LogSanitizer.OneLine(artistId));
            return [];
        }
    }

    private async Task<JsonDocument> PostSkillJsonAsync(
        AmazonSession session,
        string path,
        string pageUrl,
        Dictionary<string, string> payload,
        CancellationToken cancellationToken,
        bool sessionRefreshed = false)
    {
        Exception? lastException = null;
        var replayStarted = false;
        foreach (var baseUrl in session.SkillApiBaseUrls)
        {
            var url = $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                AddAmazonHeaders(request, session.Host, session.Cookie);
                request.Headers.Referrer = new Uri(pageUrl);
                request.Headers.TryAddWithoutValidation("Origin", $"https://{session.Host}");
                request.Headers.TryAddWithoutValidation("authority", new Uri(baseUrl).Host);
                request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "text/plain");
                using var response = await session.Client.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    if (!sessionRefreshed && response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    {
                        // Rebuild the issued guest credentials, including the headers embedded
                        // inside the JSON body. Replaying the old body repeats the rejection.
                        replayStarted = true;
                        response.Dispose();
                        var fresh = await CreateSessionAsync(cancellationToken, session);
                        var renewedPayload = new Dictionary<string, string>(payload)
                        {
                            ["headers"] = BuildAmazonSkillHeaders(fresh, pageUrl)
                        };
                        return await PostSkillJsonAsync(fresh, path, pageUrl, renewedPayload, cancellationToken, sessionRefreshed: true);
                    }
                    _logger.LogDebug("Amazon Music metadata call {Url} failed with HTTP {Status}: {Body}", url, (int)response.StatusCode, TruncateForLog(body));
                    response.EnsureSuccessStatusCode();
                }

                return JsonDocument.Parse(body);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !replayStarted
                && ex is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden })
            {
                lastException = ex;
                _logger.LogDebug(ex, "Amazon Music metadata endpoint {Url} failed.", url);
            }
        }

        throw new HttpRequestException($"Amazon Music catalog lookup failed for {path}.", lastException,
            (lastException as HttpRequestException)?.StatusCode);
    }

    private static string BuildAmazonSkillHeaders(AmazonSession session, string pageUrl)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var csrf = new Dictionary<string, string>
        {
            ["interface"] = "CSRFInterface.v1_0.CSRFHeaderElement",
            ["token"] = session.Csrf,
            ["timestamp"] = string.IsNullOrWhiteSpace(session.CsrfTimestamp) ? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString() : session.CsrfTimestamp,
            ["rndNonce"] = string.IsNullOrWhiteSpace(session.CsrfNonce) ? Random.Shared.Next(1_000_000, int.MaxValue).ToString() : session.CsrfNonce
        };
        var auth = new Dictionary<string, string>
        {
            ["interface"] = "ClientAuthenticationInterface.v1_0.ClientTokenElement",
            ["accessToken"] = string.Empty
        };
        var headers = new Dictionary<string, string>
        {
            ["x-amzn-authentication"] = JsonSerializer.Serialize(auth, JsonOptions),
            ["x-amzn-device-model"] = DeviceModel,
            ["x-amzn-device-width"] = "1920",
            ["x-amzn-device-family"] = DeviceFamily,
            ["x-amzn-device-id"] = session.DeviceId,
            ["x-amzn-user-agent"] = UserAgent,
            ["x-amzn-session-id"] = session.SessionId,
            ["x-amzn-device-height"] = "1080",
            ["x-amzn-request-id"] = $"{Guid.NewGuid():N}-{now}",
            ["x-amzn-device-language"] = session.Locale,
            ["x-amzn-currency-of-preference"] = session.Currency,
            ["x-amzn-os-version"] = "1.0",
            ["x-amzn-application-version"] = session.Version ?? string.Empty,
            ["x-amzn-device-time-zone"] = TimeZoneInfo.Local.Id,
            ["x-amzn-timestamp"] = now,
            ["x-amzn-csrf"] = JsonSerializer.Serialize(csrf, JsonOptions),
            ["x-amzn-music-domain"] = session.Host,
            ["x-amzn-referer"] = session.Host,
            ["x-amzn-affiliate-tags"] = string.Empty,
            ["x-amzn-ref-marker"] = string.Empty,
            ["x-amzn-page-url"] = pageUrl,
            ["x-amzn-weblab-id-overrides"] = string.Empty,
            ["x-amzn-video-player-token"] = string.Empty,
            ["x-amzn-feature-flags"] = session.FeatureFlags,
            ["x-amzn-has-profile-id"] = string.Empty,
            ["x-amzn-age-band"] = string.Empty
        };
        return JsonSerializer.Serialize(headers, JsonOptions);
    }

    private static void AddAmazonHeaders(HttpRequestMessage request, string host, string? cookie)
    {
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Referrer = new Uri($"https://{host}/");
        request.Headers.TryAddWithoutValidation("Origin", $"https://{host}");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie.Trim());
        }
    }

    private static IEnumerable<AmazonCatalogItem> ExtractCatalogItems(JsonElement root)
    {
        foreach (var item in WalkObjects(root)
            .Select(ReadCatalogItem)
            .OfType<AmazonCatalogItem>())
        {
            yield return item;
        }
    }

    private static IEnumerable<AmazonCatalogItem> ExtractSearchCatalogItems(JsonElement root, string requestedType)
    {
        var normalizedRequest = NormalizeType(requestedType);
        var requestedSection = normalizedRequest == "all" ? null : normalizedRequest;
        foreach (var item in WalkSearchCatalogItems(root, currentSection: requestedSection))
        {
            if (normalizedRequest != "all" && item.Type != normalizedRequest)
            {
                continue;
            }

            yield return item;
        }
    }

    private static void RecordMalformedTrackCards(
        JsonElement root,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence)
    {
        if (candidateEvidence is null)
        {
            return;
        }

        foreach (var node in WalkObjects(root))
        {
            if (!node.TryGetProperty("primaryText", out var primaryText)
                || primaryText.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(CleanAmazonDisplayText(FirstText(primaryText, "title", "name")))
                || TryReadTypedTrackStorageKey(node, out _, out _))
            {
                continue;
            }

            candidateEvidence.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                "amazon:catalog-search", null,
                DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved,
                "missing_candidate_id"));
        }
    }

    private static IEnumerable<AmazonCatalogItem> ExtractTypedTrackSearchItems(JsonElement root)
    {
        foreach (var node in WalkObjects(root))
        {
            if (!TryReadTypedTrackStorageKey(node, out var albumId, out var trackId))
            {
                continue;
            }

            var title = CleanAmazonDisplayText(FirstText(node, "primaryText", "title", "name"));
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            yield return new AmazonCatalogItem(
                Id: trackId,
                Type: "track",
                Title: title,
                Artist: CleanAmazonDisplayText(FirstText(node, "secondaryText", "secondaryText1", "artistName", "artist")),
                Album: CleanAmazonDisplayText(ReadAlbumTitleFromContextMenu(node)),
                Url: BuildCatalogUrl(trackId, "track") ?? string.Empty,
                CoverUrl: NormalizeAmazonImageUrl(FirstImage(node)),
                DurationMs: ParseClockDurationMs(FirstText(node, "secondaryText3", "tertiaryText")),
                Isrc: FirstText(node, "isrc", "ISRC"),
                HasAtmos: JsonElementContainsAtmos(node),
                TrackNumber: ReadInt(node, "trackNumber") ?? 0,
                DiscNumber: ReadInt(node, "discNumber") ?? 0);
        }
    }

    private static bool TryReadTypedTrackStorageKey(JsonElement node, out string albumId, out string trackId)
    {
        albumId = string.Empty;
        trackId = string.Empty;
        if (!node.TryGetProperty("iconButton", out var iconButton)
            || iconButton.ValueKind != JsonValueKind.Object
            || !iconButton.TryGetProperty("observer", out var observer)
            || observer.ValueKind != JsonValueKind.Object
            || !observer.TryGetProperty("storageKey", out var storageKeyElement)
            || storageKeyElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var parts = (storageKeyElement.GetString() ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        albumId = ExtractAsin(parts[0]) ?? string.Empty;
        trackId = ExtractAsin(parts[1]) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(albumId) && !string.IsNullOrWhiteSpace(trackId);
    }

    private static IEnumerable<AmazonCatalogItem> ExtractTracklistTrackItems(JsonElement root)
    {
        foreach (var item in WalkSearchCatalogItems(root, currentSection: "track")
            .Where(item => item.Type == "track"))
        {
            yield return item;
        }
    }

    private static IEnumerable<AmazonCatalogItem> ExtractCommunityPlaylistSearchItems(JsonElement root, string host)
    {
        foreach (var node in WalkObjects(root))
        {
            var id = ReadNestedObserverValue(node, "primaryText", "storageKey");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var title = CleanAmazonDisplayText(ReadNestedObserverValue(node, "primaryText", "text"));
            if (string.IsNullOrWhiteSpace(title))
            {
                title = CleanAmazonDisplayText(FirstText(node, "primaryText", "title", "name"));
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            yield return new AmazonCatalogItem(
                Id: id,
                Type: "playlist",
                Title: title,
                Artist: CleanAmazonDisplayText(FirstText(node, "secondaryText", "secondaryText1")),
                Album: string.Empty,
                Url: $"https://{host}/user-playlists/{Uri.EscapeDataString(id)}",
                CoverUrl: NormalizeAmazonImageUrl(FirstImage(node)),
                DurationMs: null,
                Isrc: string.Empty,
                HasAtmos: JsonElementContainsAtmos(node));
        }
    }

    private static IEnumerable<AmazonSectionCatalogItem> ExtractArtistSectionItems(JsonElement root)
    {
        foreach (var item in WalkArtistSectionItems(root, currentSection: null))
        {
            yield return item;
        }
    }

    private static IEnumerable<AmazonSectionCatalogItem> WalkArtistSectionItems(JsonElement element, string? currentSection)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var nextSection = ResolveArtistSection(element) ?? currentSection;
            var item = ReadCatalogItem(element);
            if (item is not null && !string.IsNullOrWhiteSpace(nextSection) && IsSearchResultCard(element))
            {
                yield return new AmazonSectionCatalogItem(nextSection, item);
            }

            foreach (var property in element.EnumerateObject())
            {
                var propertySection = InferArtistSectionFromPropertyName(property.Name) ?? nextSection;
                foreach (var child in WalkArtistSectionItems(property.Value, propertySection))
                {
                    yield return child;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var child in WalkArtistSectionItems(item, currentSection))
                {
                    yield return child;
                }
            }
        }
    }

    private static string? ResolveArtistSection(JsonElement node)
    {
        if (!HasArrayChild(node))
        {
            return null;
        }

        foreach (var property in node.EnumerateObject())
        {
            var propertySection = InferArtistSectionFromPropertyName(property.Name);
            if (!string.IsNullOrWhiteSpace(propertySection))
            {
                return propertySection;
            }

            if (!LooksLikeSectionLabelProperty(property.Name))
            {
                continue;
            }

            var label = ReadText(property.Value);
            var labelSection = InferArtistSectionFromLabel(label);
            if (!string.IsNullOrWhiteSpace(labelSection))
            {
                return labelSection;
            }
        }

        return null;
    }

    private static IEnumerable<AmazonCatalogItem> WalkSearchCatalogItems(JsonElement element, string? currentSection)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var nextSection = ResolveSearchSectionType(element) ?? currentSection;
            var item = ReadCatalogItem(element);
            if (item is not null
                && string.Equals(nextSection, item.Type, StringComparison.OrdinalIgnoreCase)
                && IsSearchResultCardForType(element, item.Type))
            {
                yield return item;
            }

            foreach (var property in element.EnumerateObject())
            {
                var propertySection = InferSectionFromPropertyName(property.Name) ?? nextSection;
                foreach (var child in WalkSearchCatalogItems(property.Value, propertySection))
                {
                    yield return child;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var child in WalkSearchCatalogItems(item, currentSection))
                {
                    yield return child;
                }
            }
        }
    }

    private static string? ResolveSearchSectionType(JsonElement node)
    {
        if (!HasArrayChild(node))
        {
            return null;
        }

        foreach (var property in node.EnumerateObject())
        {
            var propertySection = InferSectionFromPropertyName(property.Name);
            if (!string.IsNullOrWhiteSpace(propertySection))
            {
                return propertySection;
            }

            if (!LooksLikeSectionLabelProperty(property.Name))
            {
                continue;
            }

            var label = ReadText(property.Value);
            var labelSection = InferSectionFromLabel(label);
            if (!string.IsNullOrWhiteSpace(labelSection))
            {
                return labelSection;
            }
        }

        return null;
    }

    private static bool IsSearchResultCard(JsonElement node)
    {
        if (node.TryGetProperty("primaryText", out _)
            || node.TryGetProperty("primaryTextLink", out _)
            || node.TryGetProperty("primaryLink", out _)
            || node.TryGetProperty("secondaryText1", out _)
            || node.TryGetProperty("secondaryText", out _))
        {
            return true;
        }

        return false;
    }

    private static bool IsSearchResultCardForType(JsonElement node, string type)
    {
        if (!IsSearchResultCard(node))
        {
            return false;
        }

        var nodeInterface = FirstText(node, "interface");
        if (string.IsNullOrWhiteSpace(nodeInterface))
        {
            return type == "track" && ParseCatalogDeeplink(ReadDeepLink(node)).Type == "track";
        }

        return type switch
        {
            "track" => nodeInterface.Contains("DescriptiveRowItemElement", StringComparison.Ordinal)
                       || nodeInterface.Contains("SquareHorizontalItemElement", StringComparison.Ordinal),
            "album" => nodeInterface.Contains("SquareVerticalItemElement", StringComparison.Ordinal)
                       || nodeInterface.Contains("SquareHorizontalItemElement", StringComparison.Ordinal),
            "artist" => nodeInterface.Contains("CircleVerticalItemElement", StringComparison.Ordinal)
                        || nodeInterface.Contains("SquareVerticalItemElement", StringComparison.Ordinal),
            "playlist" => nodeInterface.Contains("SquareVerticalItemElement", StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool HasArrayChild(JsonElement node)
    {
        return node.EnumerateObject().Any(property => property.Value.ValueKind == JsonValueKind.Array);
    }

    private static bool LooksLikeSectionLabelProperty(string propertyName)
    {
        return propertyName.Contains("header", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("heading", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("section", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("primaryText", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("secondaryText", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("secondaryText1", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("title", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("text", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("label", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("name", StringComparison.OrdinalIgnoreCase);
    }

    private static string? InferSectionFromPropertyName(string propertyName)
    {
        var normalized = propertyName.ToLowerInvariant();
        if (normalized.Contains("tracklist", StringComparison.Ordinal)
            || normalized.Contains("songlist", StringComparison.Ordinal)
            || normalized is "tracks" or "songs")
        {
            return "track";
        }

        if (normalized.Contains("albumlist", StringComparison.Ordinal)
            || normalized is "albums")
        {
            return "album";
        }

        if (normalized.Contains("artistlist", StringComparison.Ordinal)
            || normalized is "artists")
        {
            return "artist";
        }

        if (normalized.Contains("playlistlist", StringComparison.Ordinal)
            || normalized is "playlists")
        {
            return "playlist";
        }

        return null;
    }

    private static string? InferSectionFromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var normalized = Regex.Replace(label.ToLowerInvariant(), "[^a-z0-9]+", " ", RegexOptions.None, RegexTimeout).Trim();
        return normalized switch
        {
            "tracks" or "track" or "songs" or "song" => "track",
            "albums" or "album" => "album",
            "artists" or "artist" => "artist",
            "playlists" or "playlist" => "playlist",
            _ => null
        };
    }

    private static string? InferArtistSectionFromPropertyName(string propertyName)
    {
        var normalized = propertyName.ToLowerInvariant();
        if (normalized.Contains("highlight", StringComparison.Ordinal))
        {
            return "highlights";
        }

        if (normalized.Contains("topsong", StringComparison.Ordinal)
            || normalized.Contains("toptrack", StringComparison.Ordinal))
        {
            return "top_songs";
        }

        if (normalized.Contains("topalbum", StringComparison.Ordinal))
        {
            return "top_albums";
        }

        if (normalized.Contains("appears", StringComparison.Ordinal))
        {
            return "appears_on";
        }

        if (normalized.Contains("similar", StringComparison.Ordinal)
            || normalized.Contains("related", StringComparison.Ordinal))
        {
            return "similar_artists";
        }

        if (normalized.Contains("release", StringComparison.Ordinal)
            || normalized.Contains("albumlist", StringComparison.Ordinal))
        {
            return "releases";
        }

        return null;
    }

    private static string? InferArtistSectionFromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var normalized = Regex.Replace(label.ToLowerInvariant(), "[^a-z0-9]+", " ", RegexOptions.None, RegexTimeout).Trim();
        return normalized switch
        {
            "highlights" or "highlight" => "highlights",
            "top songs" or "top song" or "top tracks" or "top track" => "top_songs",
            "top albums" or "top album" => "top_albums",
            "appears on" or "featured on" => "appears_on",
            "similar artists" or "related artists" => "similar_artists",
            "releases" or "release" or "discography" => "releases",
            _ => null
        };
    }

    /// <summary>
    /// The performer roster of the requested track's own catalogue card. Amazon credits
    /// continuous mixes and compilations through per-artist deeplinks even when the track row
    /// shows a truncated list or "VARIOUS ARTISTS"; reading the track's own card is what lets a
    /// credited performer be verified without borrowing artists from unrelated page sections.
    /// </summary>
    private static IReadOnlyList<string> CollectTrackCardArtistNames(JsonElement root, string candidateId)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var identifiers = new[] { candidateId, ExtractAsin(candidateId) ?? string.Empty }
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CollectTrackCardArtistDeeplinks(root, identifiers, names);
        return names.ToList();
    }

    private static void CollectTrackCardArtistDeeplinks(JsonElement node, string[] identifiers, ISet<string> names)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var item = ReadCatalogItem(node);
            if (item is not null
                && string.Equals(item.Type, "track", StringComparison.OrdinalIgnoreCase)
                && identifiers.Any(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase)))
            {
                CollectArtistDeeplinks(node, names);
            }

            foreach (var property in node.EnumerateObject())
            {
                CollectTrackCardArtistDeeplinks(property.Value, identifiers, names);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
            {
                CollectTrackCardArtistDeeplinks(child, identifiers, names);
            }
        }
    }

    private static void CollectArtistDeeplinks(JsonElement node, ISet<string> names)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if ((property.Name is "deeplink" or "href")
                        && property.Value.ValueKind == JsonValueKind.String)
                    {
                        var url = property.Value.GetString() ?? string.Empty;
                        var marker = url.IndexOf("/artists/", StringComparison.Ordinal);
                        if (marker >= 0 && url.Length > marker + "/artists/".Length)
                        {
                            var slug = url[(marker + "/artists/".Length)..];
                            var separator = slug.IndexOf('/', StringComparison.Ordinal);
                            if (separator > 0 && slug.Length > separator + 1)
                            {
                                // "/artists/B000QJP8KM/don-campbell" -> the artist id is the
                                // first segment; the readable name is the second.
                                names.Add(slug[(separator + 1)..].Replace('-', ' '));
                            }
                        }
                    }
                    else
                    {
                        CollectArtistDeeplinks(property.Value, names);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in node.EnumerateArray())
                {
                    CollectArtistDeeplinks(child, names);
                }
                break;
        }
    }

    private static AmazonCatalogItem? ReadCatalogItem(JsonElement node)
    {
        var deeplink = ReadDeepLink(node);
        var (type, id) = ParseCatalogDeeplink(deeplink);
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var title = CleanAmazonDisplayText(FirstText(node, "primaryText", "title", "name"));
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var artist = type == "track"
            ? CleanAmazonDisplayText(FirstText(node, "secondaryText2", "artistName", "artist", "secondaryText1", "secondaryText"))
            : CleanAmazonDisplayText(FirstText(node, "secondaryText1", "secondaryText", "artistName", "artist"));
        var album = type == "track"
            ? CleanAmazonDisplayText(ReadAlbumTitleFromContextMenu(node))
            : CleanAmazonDisplayText(FirstText(node, "secondaryText2", "tertiaryText", "albumTitle", "album"));
        var durationMs = ReadInt(node, "duration")
            ?? ReadInt(node, "durationMs")
            ?? ParseClockDurationMs(FirstText(node, "secondaryText3", "tertiaryText"));

        return new AmazonCatalogItem(
            Id: id,
            Type: type,
            Title: title,
            Artist: artist,
            Album: album,
            Url: BuildCatalogUrl(id, type) ?? deeplink ?? string.Empty,
            CoverUrl: NormalizeAmazonImageUrl(FirstImage(node)),
            DurationMs: durationMs,
            Isrc: FirstText(node, "isrc", "ISRC"),
            HasAtmos: JsonElementContainsAtmos(node),
            TrackNumber: ReadInt(node, "trackNumber") ?? 0,
            DiscNumber: ReadInt(node, "discNumber") ?? 0);
    }

    private static AmazonCatalogItem? ReadArtistProfile(JsonElement root, string id, string url)
    {
        foreach (var node in WalkObjects(root))
        {
            var title = CleanAmazonDisplayText(FirstText(node, "artistName", "name", "title", "primaryText"));
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var explicitId = FirstText(node, "asin", "id", "artistAsin", "catalogId");
            if (!string.IsNullOrWhiteSpace(explicitId))
            {
                var normalizedId = ExtractAsin(explicitId);
                if (!string.IsNullOrWhiteSpace(normalizedId)
                    && !string.Equals(normalizedId, id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            return new AmazonCatalogItem(
                Id: id,
                Type: "artist",
                Title: title,
                Artist: string.Empty,
                Album: string.Empty,
                Url: url,
                CoverUrl: NormalizeAmazonImageUrl(FirstImage(node)),
                DurationMs: null,
                Isrc: string.Empty,
                HasAtmos: JsonElementContainsAtmos(node));
        }

        return null;
    }

    private static AmazonCollection? ReadCollectionProfile(JsonElement root, string id, string type, string url)
    {
        var targetId = ExtractAsin(id) ?? id;
        foreach (var node in WalkObjects(root))
        {
            var rawTitle = FirstText(node, "headline", "header", "title", "name", "primaryText");
            var title = CleanAmazonCollectionTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var explicitId = ExtractAsin(FirstText(node, "asin", "id", "albumAsin", "playlistAsin", "artistAsin", "catalogId"));
            var parsed = ParseCatalogDeeplink(ReadDeepLink(node));
            var exactMatch = string.Equals(explicitId, targetId, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(parsed.Id, targetId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(parsed.Type, type, StringComparison.OrdinalIgnoreCase));
            var headerMatch = rawTitle.TrimStart().StartsWith("Play ", StringComparison.OrdinalIgnoreCase)
                && type is "album" or "playlist";
            if (!exactMatch && !headerMatch)
            {
                continue;
            }

            return new AmazonCollection(
                Id: targetId,
                Type: type,
                Title: title,
                Artist: CleanAmazonDisplayText(FirstText(node, "secondaryText1", "secondaryText", "artistName", "artist")),
                Url: url,
                CoverUrl: NormalizeAmazonImageUrl(FirstImage(node)));
        }

        return null;
    }

    private static AmazonStructuredAlbum? ReadStructuredAlbum(JsonElement root, string albumId)
    {
        AmazonStructuredAlbum? bestMatch = null;
        foreach (var script in ReadJsonLdObjects(root))
        {
            if (!script.TryGetProperty("@type", out var typeElement)
                || !string.Equals(ReadText(typeElement), "MusicAlbum", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = ExtractAsin(FirstText(script, "@id", "url")) ?? albumId;
            if (!string.IsNullOrWhiteSpace(albumId)
                && !string.Equals(id, albumId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = CleanAmazonDisplayText(FirstText(script, "name"));
            var artist = ReadStructuredArtistName(script);
            var cover = NormalizeAmazonImageUrl(FirstImage(script));
            if (string.IsNullOrWhiteSpace(cover))
            {
                cover = ReadHeaderImage(root, id);
            }
            var tracks = new List<AmazonStructuredTrack>();
            if (script.TryGetProperty("track", out var trackElement) && trackElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in trackElement.EnumerateArray())
                {
                    var trackId = ExtractAsin(FirstText(item, "@id", "url"));
                    var trackTitle = CleanAmazonDisplayText(FirstText(item, "name"));
                    if (string.IsNullOrWhiteSpace(trackId) || string.IsNullOrWhiteSpace(trackTitle))
                    {
                        continue;
                    }

                    tracks.Add(new AmazonStructuredTrack(
                        Id: trackId,
                        Title: trackTitle,
                        Position: ReadInt(item, "position") ?? tracks.Count + 1,
                        DurationMs: ParseIsoDurationMs(FirstText(item, "duration"))));
                }
            }

            var candidate = new AmazonStructuredAlbum(
                Id: id,
                Title: title,
                Artist: artist,
                CoverUrl: cover,
                Tracks: tracks);
            if (bestMatch is null
                || candidate.Tracks.Count > bestMatch.Tracks.Count
                || (candidate.Tracks.Count == bestMatch.Tracks.Count
                    && string.IsNullOrWhiteSpace(bestMatch.CoverUrl)
                    && !string.IsNullOrWhiteSpace(candidate.CoverUrl)))
            {
                bestMatch = candidate;
            }
        }

        return bestMatch;
    }

    private static IReadOnlyList<AmazonCatalogItem> MergeStructuredAlbumTracks(
        IReadOnlyList<AmazonCatalogItem> tracks,
        AmazonStructuredAlbum album)
    {
        if (album.Tracks.Count == 0)
        {
            return tracks;
        }

        var byId = album.Tracks.ToDictionary(static track => track.Id, StringComparer.OrdinalIgnoreCase);
        return tracks
            .Select(track =>
            {
                if (!byId.TryGetValue(track.Id, out var structured))
                {
                    return track;
                }

                return track with
                {
                    Title = string.IsNullOrWhiteSpace(track.Title) ? structured.Title : track.Title,
                    Artist = string.IsNullOrWhiteSpace(track.Artist) ? album.Artist : track.Artist,
                    Album = string.IsNullOrWhiteSpace(track.Album) || string.Equals(track.Album, track.Title, StringComparison.OrdinalIgnoreCase)
                        ? album.Title
                        : track.Album,
                    CoverUrl = string.IsNullOrWhiteSpace(track.CoverUrl) ? album.CoverUrl : track.CoverUrl,
                    DurationMs = track.DurationMs is > 0 ? track.DurationMs : structured.DurationMs
                };
            })
            .OrderBy(track => byId.TryGetValue(track.Id, out var structured) ? structured.Position : int.MaxValue)
            .ToArray();
    }

    private static AmazonCollection MergeStructuredAlbumCollection(AmazonCollection collection, AmazonStructuredAlbum album)
        => collection with
        {
            Title = string.IsNullOrWhiteSpace(collection.Title) || collection.Title == "Amazon Music" ? album.Title : collection.Title,
            Artist = string.IsNullOrWhiteSpace(collection.Artist) || collection.Artist == "Amazon Music" ? album.Artist : collection.Artist,
            CoverUrl = string.IsNullOrWhiteSpace(collection.CoverUrl) ? album.CoverUrl : collection.CoverUrl
        };

    private static IReadOnlyList<AmazonCatalogItem> MergeCollectionIntoTracks(
        IReadOnlyList<AmazonCatalogItem> tracks,
        AmazonCollection collection)
    {
        if (tracks.Count == 0)
        {
            return tracks;
        }

        return tracks
            .Select(track => track.Type != "track"
                ? track
                : track with
                {
                    Artist = string.IsNullOrWhiteSpace(track.Artist) ? collection.Artist : track.Artist,
                    Album = string.IsNullOrWhiteSpace(track.Album) || string.Equals(track.Album, track.Artist, StringComparison.OrdinalIgnoreCase)
                        ? collection.Title
                        : track.Album,
                    CoverUrl = string.IsNullOrWhiteSpace(track.CoverUrl) ? collection.CoverUrl : track.CoverUrl
                })
            .ToArray();
    }

    private static bool JsonElementContainsAtmos(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => ContainsAtmosMarker(element.GetString()),
            JsonValueKind.Array => element.EnumerateArray().Any(JsonElementContainsAtmos),
            JsonValueKind.Object => element.EnumerateObject().Any(prop => JsonElementContainsAtmos(prop.Value)),
            _ => false
        };
    }

    private static bool ContainsAtmosMarker(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("DOLBY_ATMOS", StringComparison.OrdinalIgnoreCase)
               || value.Contains("DOLBY ATMOS", StringComparison.OrdinalIgnoreCase)
               || value.Contains("SPATIAL_AUDIO", StringComparison.OrdinalIgnoreCase)
               || value.Contains("ATMOS", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadAlbumTitleFromContextMenu(JsonElement node)
    {
        if (!node.TryGetProperty("contextMenu", out var contextMenu)
            || !contextMenu.TryGetProperty("options", out var options)
            || options.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (var option in options.EnumerateArray())
        {
            var text = FirstText(option, "text");
            if (!text.Contains("album", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = FirstText(option, "headerText", "primaryText", "title", "name");
            if (!string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            foreach (var child in WalkObjects(option))
            {
                title = FirstText(child, "headerText", "primaryText", "title", "name");
                if (!string.IsNullOrWhiteSpace(title))
                {
                    return title;
                }
            }
        }

        return string.Empty;
    }

    private static string ReadHeaderImage(JsonElement root, string targetId)
    {
        var firstHeaderImage = string.Empty;
        var matchingPlaceholder = string.Empty;
        foreach (var node in WalkObjects(root))
        {
            var headerImage = NormalizeAmazonImageUrl(FirstText(node, "headerImage", "backgroundImage"));
            if (string.IsNullOrWhiteSpace(headerImage))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(firstHeaderImage))
            {
                firstHeaderImage = headerImage;
            }

            var explicitId = ExtractAsin(FirstText(node, "asin", "id", "albumAsin", "playlistAsin", "catalogId"));
            var parsed = ParseCatalogDeeplink(ReadDeepLink(node));
            if (string.Equals(explicitId, targetId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Id, targetId, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAmazonPlaceholderImage(headerImage))
                {
                    return headerImage;
                }

                matchingPlaceholder = headerImage;
            }
        }

        return !string.IsNullOrWhiteSpace(matchingPlaceholder)
            ? matchingPlaceholder
            : firstHeaderImage;
    }

    private static bool IsAmazonPlaceholderImage(string value)
        => value.Contains("placeholder_", StringComparison.OrdinalIgnoreCase)
           || value.Contains("placeholder.", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<JsonElement> WalkObjects(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            yield return element;
            foreach (var property in element.EnumerateObject())
            {
                foreach (var child in WalkObjects(property.Value))
                {
                    yield return child;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var child in WalkObjects(item))
                {
                    yield return child;
                }
            }
        }
    }

    private static IEnumerable<JsonElement> ReadJsonLdObjects(JsonElement root)
    {
        foreach (var node in WalkObjects(root))
        {
            if (!string.Equals(FirstText(node, "interface"), "Web.PageInterface.v1_0.SEOHeadLDJSONScriptElement", StringComparison.Ordinal)
                || !node.TryGetProperty("innerHTML", out var inner)
                || inner.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var json = inner.GetString();
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            using var document = JsonDocument.Parse(json);
            yield return document.RootElement.Clone();
        }
    }

    private static string ReadStructuredArtistName(JsonElement script)
    {
        if (!script.TryGetProperty("byArtist", out var artistElement))
        {
            return string.Empty;
        }

        if (artistElement.ValueKind == JsonValueKind.Array)
        {
            var names = artistElement.EnumerateArray()
                .Select(static item => CleanAmazonDisplayText(FirstText(item, "name")))
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return string.Join(", ", names);
        }

        return CleanAmazonDisplayText(FirstText(artistElement, "name"));
    }

    private static IEnumerable<AmazonCatalogItem> FilterByType(
        IEnumerable<AmazonCatalogItem> items,
        string itemType,
        string requestedType,
        string query,
        int limit)
    {
        var normalized = NormalizeType(requestedType);
        if (normalized != "all" && normalized != itemType)
        {
            return [];
        }

        return items
            .Where(item => item.Type == itemType)
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .OrderBy(item => IsExactSearchMatch(item, query) ? 0 : 1)
            .Take(Math.Clamp(limit, 1, 50));
    }

    private static bool IsExactSearchMatch(AmazonCatalogItem item, string query)
        => NormalizeSearchText(item.Title) == NormalizeSearchText(query);

    private static string NormalizeSearchText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", " ", RegexOptions.None, RegexTimeout).Trim();
    }

    private static AmazonCollection ResolveCollection(
        IReadOnlyList<AmazonCatalogItem> items,
        string id,
        string type,
        string url)
    {
        var collection = items.FirstOrDefault(item => item.Type == type)
            ?? items.FirstOrDefault(item => item.Type != "track")
            ?? items.FirstOrDefault();
        return new AmazonCollection(
            Id: id,
            Type: type,
            Title: collection?.Title ?? "Amazon Music",
            Artist: collection?.Artist ?? "Amazon Music",
            Url: url,
            CoverUrl: collection?.CoverUrl ?? string.Empty);
    }

    private static string NormalizeHost(string? value)
    {
        var host = (value ?? DefaultHost).Trim();
        host = host.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim('/');
        return string.IsNullOrWhiteSpace(host) ? DefaultHost : host;
    }

    private static AmazonRegionConfig ResolveRegionConfig(string host)
        => RegionConfigs.TryGetValue(host, out var config)
            ? config
            : DefaultRegionConfig;

    private static string NormalizeType(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "albums" => "album",
            "artists" => "artist",
            "playlists" => "playlist",
            "community-playlist" or "community-playlists" or "community_playlist" or "community_playlists" or "user-playlist" or "user-playlists" => "community_playlist",
            "tracks" or "song" or "songs" => "track",
            "" => "track",
            var other => other
        };

    private static string? NormalizeAmazonUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Host.Contains("amazon.", StringComparison.OrdinalIgnoreCase) ? uri.ToString() : null;
    }

    private static string? BuildCatalogUrl(string? id, string? type)
    {
        var normalizedType = NormalizeType(type);
        var catalogId = normalizedType == "community_playlist"
            ? id?.Trim()
            : ExtractAsin(id);
        if (string.IsNullOrWhiteSpace(catalogId))
        {
            return null;
        }

        return normalizedType switch
        {
            "album" => $"https://{DefaultHost}/albums/{catalogId}",
            "artist" => $"https://{DefaultHost}/artists/{catalogId}",
            "community_playlist" => $"https://{DefaultHost}/user-playlists/{Uri.EscapeDataString(catalogId)}",
            "playlist" => $"https://{DefaultHost}/playlists/{catalogId}",
            _ => $"https://{DefaultHost}/tracks/{catalogId}"
        };
    }

    private static string? ResolveCatalogId(string? id, string? url, bool allowRawId)
    {
        var asin = ExtractAsin(id) ?? ExtractAsin(url);
        if (!string.IsNullOrWhiteSpace(asin))
        {
            return asin;
        }

        return allowRawId ? ExtractLastPathSegment(id) ?? ExtractLastPathSegment(url) : null;
    }

    private static bool IsCommunityPlaylistUrl(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Contains("/user-playlists/", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractLastPathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            trimmed = uri.AbsolutePath;
        }

        var segment = trimmed
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        if (string.IsNullOrWhiteSpace(segment))
        {
            return null;
        }

        return Uri.UnescapeDataString(segment);
    }

    private static string? ExtractAsin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(value, "(B[0-9A-Z]{9})", RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static (string Type, string Id) ParseCatalogDeeplink(string? value)
    {
        var id = ExtractAsin(value);
        if (string.IsNullOrWhiteSpace(value))
        {
            return (string.Empty, string.Empty);
        }

        var lower = value.ToLowerInvariant();
        if (lower.Contains("/user-playlists/"))
        {
            var communityId = ExtractLastPathSegment(value);
            return string.IsNullOrWhiteSpace(communityId) ? (string.Empty, string.Empty) : ("community_playlist", communityId);
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            return (string.Empty, string.Empty);
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
        {
            var trackId = ExtractQueryAsin(absoluteUri.Query, "trackAsin")
                ?? ExtractQueryAsin(absoluteUri.Query, "trackasin");
            if (!string.IsNullOrWhiteSpace(trackId))
            {
                return ("track", trackId);
            }
        }
        else if (Uri.TryCreate($"https://{DefaultHost}{(value.StartsWith('/') ? value : "/" + value)}", UriKind.Absolute, out var relativeUri))
        {
            var trackId = ExtractQueryAsin(relativeUri.Query, "trackAsin")
                ?? ExtractQueryAsin(relativeUri.Query, "trackasin");
            if (!string.IsNullOrWhiteSpace(trackId))
            {
                return ("track", trackId);
            }
        }

        if (lower.Contains("/albums/")) return ("album", id);
        if (lower.Contains("/artists/")) return ("artist", id);
        if (lower.Contains("/playlists/")) return ("playlist", id);
        if (lower.Contains("/tracks/")) return ("track", id);
        return (string.Empty, string.Empty);
    }

    private static string? ExtractQueryAsin(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pieces in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(pieces => pieces.Length == 2 && string.Equals(pieces[0], key, StringComparison.OrdinalIgnoreCase)))
        {
            return ExtractAsin(Uri.UnescapeDataString(pieces[1]));
        }

        return null;
    }

    /// <summary>
    /// Finds a canonical/resolved Amazon track ASIN advertised by the native catalog response.
    /// Only URLs actually present in the response are considered; a single unambiguous different
    /// ASIN is returned. An absent, invalid or ambiguous URL is never a fabricated identity.
    /// </summary>
    private static string? FindResolvedTrackAsinFromCatalog(JsonElement root, string requestedAsin)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in WalkCatalogStrings(root))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var candidate = ExtractTrackAsinFromCatalogUrl(text);
            if (candidate is not null && !string.Equals(candidate, requestedAsin, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(candidate);
            }
        }
        return found.Count == 1 ? found.Single() : null;
    }

    private static IEnumerable<string> WalkCatalogStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                yield return element.GetString() ?? string.Empty;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var text in WalkCatalogStrings(item)) yield return text;
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    foreach (var text in WalkCatalogStrings(property.Value)) yield return text;
                }
                break;
        }
    }

    private static string? ExtractTrackAsinFromCatalogUrl(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            || !uri.Host.Contains("amazon.", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var asin = ExtractQueryAsin(uri.Query, "trackAsin")
            ?? ExtractQueryAsin(uri.Query, "trackasin");
        if (asin is not null) return asin;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length >= 2
            && segments[0] is "track" or "tracks"
            && ExtractAsin(segments[1]) == segments[1])
        {
            return segments[1];
        }
        return null;
    }

    private static string? ReadDeepLink(JsonElement node)
    {
        if (node.TryGetProperty("primaryTextLink", out var primaryTextLink))
        {
            var deeplink = FirstText(primaryTextLink, "deeplink", "url", "href");
            if (!string.IsNullOrWhiteSpace(deeplink))
            {
                return deeplink;
            }
        }

        if (node.TryGetProperty("primaryLink", out var primaryLink))
        {
            return FirstText(primaryLink, "deeplink", "url", "href");
        }

        return FirstText(node, "deeplink", "url", "href");
    }

    private static string FirstText(JsonElement node, params string[] names)
    {
        foreach (var name in names)
        {
            if (!node.TryGetProperty(name, out var value))
            {
                continue;
            }

            var text = ReadText(value);
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return string.Empty;
    }

    private static string ReadNestedObserverValue(JsonElement node, string propertyName, string observerValueName)
    {
        if (!node.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.Object
            || !property.TryGetProperty("observer", out var observer)
            || observer.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (observerValueName == "storageKey")
        {
            return FirstText(observer, "storageKey");
        }

        if (observer.TryGetProperty("defaultValue", out var defaultValue))
        {
            return FirstText(defaultValue, observerValueName);
        }

        return string.Empty;
    }

    private static string ReadText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var text in new[] { "text", "displayText", "title", "label", "value" }
                .Select(key => value.TryGetProperty(key, out var nested) ? ReadText(nested) : null)
                .Where(text => !string.IsNullOrWhiteSpace(text)))
            {
                return text!;
            }
        }

        return string.Empty;
    }

    private static string FirstImage(JsonElement node)
    {
        foreach (var property in node.EnumerateObject())
        {
            if (!IsImageProperty(property.Name))
            {
                continue;
            }

            var image = ReadImage(property.Value);
            if (!string.IsNullOrWhiteSpace(image))
            {
                return image;
            }
        }

        return string.Empty;
    }

    private static bool IsImageProperty(string name)
        => name.Contains("image", StringComparison.OrdinalIgnoreCase)
           || name.Equals("art", StringComparison.OrdinalIgnoreCase)
           || name.Equals("artwork", StringComparison.OrdinalIgnoreCase)
           || name.Equals("cover", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith("Art", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith("Artwork", StringComparison.OrdinalIgnoreCase);

    private static string ReadImage(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var text in new[] { "url", "image", "src" }
                .Select(key => value.TryGetProperty(key, out var nested) ? ReadText(nested) : null)
                .Where(text => !string.IsNullOrWhiteSpace(text)))
            {
                return text!;
            }
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var image in value.EnumerateArray()
                .Select(ReadImage)
                .Where(image => !string.IsNullOrWhiteSpace(image)))
            {
                return image;
            }
        }

        return string.Empty;
    }

    private static string CleanAmazonDisplayText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var cleaned = Regex.Replace(value.Trim(), "\\s+on\\s+Amazon\\s+Music(?:\\s+Unlimited)?\\s*$", string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
        cleaned = Regex.Replace(cleaned, "\\s+Music\\s+Unlimited\\s*$", string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
        return cleaned.Trim();
    }

    private static string CleanAmazonCollectionTitle(string? value)
    {
        var cleaned = CleanAmazonDisplayText(value);
        var playMatch = Regex.Match(cleaned, "^Play\\s+(.+?)\\s+by\\s+.+$", RegexOptions.IgnoreCase, RegexTimeout);
        return playMatch.Success ? playMatch.Groups[1].Value.Trim() : cleaned;
    }

    private static AmazonCatalogItem NormalizeAmazonTopSongItem(AmazonCatalogItem item)
    {
        var title = Regex.Replace(item.Title, "^\\s*\\d+\\.\\s+", string.Empty, RegexOptions.None, RegexTimeout).Trim();
        return string.Equals(title, item.Title, StringComparison.Ordinal) ? item : item with { Title = title };
    }

    private static string NormalizeAmazonImageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "data"))
        {
            return trimmed;
        }

        return string.Empty;
    }

    private static string? ReadString(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        if (value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("token", out var token)
            && token.ValueKind == JsonValueKind.String)
        {
            return token.GetString();
        }

        return null;
    }

    private static string? ResolveAmazonCsrf(JsonElement root)
    {
        var legacy = ReadString(root, "csrf");
        return string.IsNullOrWhiteSpace(legacy)
            ? ReadString(root, "montanaCsrf")
            : legacy;
    }

    private static string? ReadNestedString(JsonElement node, string propertyName, string nestedName)
    {
        if (!node.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty(nestedName, out var nested)
            || nested.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return nested.GetString();
    }

    private static string TruncateForLog(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value.Length <= 500 ? value : value[..500];
    }

    private static int? ReadInt(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number))
        {
            return number;
        }

        return null;
    }

    private static int? ParseIsoDurationMs(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(value.Trim(), "^PT(?:(\\d+)H)?(?:(\\d+)M)?(?:(\\d+)S)?$", RegexOptions.IgnoreCase, RegexTimeout);
        if (!match.Success)
        {
            return null;
        }

        var hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0;
        var minutes = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
        var seconds = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        return (int)TimeSpan.FromSeconds(hours * 3600 + minutes * 60 + seconds).TotalMilliseconds;
    }

    private static int? ParseClockDurationMs(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Trim().Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3 || parts.Any(part => !int.TryParse(part, out _)))
        {
            return null;
        }

        var numbers = parts.Select(int.Parse).ToArray();
        var seconds = numbers.Length == 3
            ? numbers[0] * 3600 + numbers[1] * 60 + numbers[2]
            : numbers[0] * 60 + numbers[1];
        return (int)TimeSpan.FromSeconds(seconds).TotalMilliseconds;
    }

    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    private sealed record AmazonSession(
        HttpClient Client,
        string Host,
        string Locale,
        string Currency,
        string FeatureFlags,
        IReadOnlyList<string> SkillApiBaseUrls,
        string SessionId,
        string DeviceId,
        string Csrf,
        string? CsrfTimestamp,
        string? CsrfNonce,
        string? Version,
        string? Cookie);

    private sealed record AmazonRegionConfig(
        string Host,
        string WebSkillApiBaseUrl,
        string MeskSkillApiBaseUrl,
        string Language,
        string Currency,
        string FeatureFlags);

    private sealed record AmazonStructuredAlbum(
        string Id,
        string Title,
        string Artist,
        string CoverUrl,
        IReadOnlyList<AmazonStructuredTrack> Tracks);

    private sealed record AmazonStructuredTrack(
        string Id,
        string Title,
        int Position,
        int? DurationMs);
}

public sealed record AmazonSearchPayload(
    IReadOnlyList<AmazonCatalogItem> Tracks,
    IReadOnlyList<AmazonCatalogItem> Albums,
    IReadOnlyList<AmazonCatalogItem> Artists,
    IReadOnlyList<AmazonCatalogItem> Playlists)
{
    public static AmazonSearchPayload Empty { get; } = new([], [], [], []);
}

public sealed record AmazonTracklistPayload(AmazonCollection Collection, IReadOnlyList<AmazonTrack> Tracks);

public sealed record AmazonArtistPagePayload(
    AmazonCatalogItem Artist,
    IReadOnlyList<AmazonCatalogItem> Releases,
    IReadOnlyList<AmazonCatalogItem> TopTracks,
    IReadOnlyList<AmazonCatalogItem> Related,
    IReadOnlyList<AmazonCatalogItem> AppearsOn);

public sealed record AmazonSectionCatalogItem(string Section, AmazonCatalogItem Item);

public sealed record AmazonCollection(string Id, string Type, string Title, string Artist, string Url, string CoverUrl);

public sealed record AmazonTrack(
    string Id,
    string Title,
    string Artist,
    string Album,
    string SourceUrl,
    string Cover,
    int DurationMs,
    int Position,
    string Isrc,
    string AmazonId,
    bool HasAtmos,
    int TrackNumber = 0,
    int DiscNumber = 0);

public sealed record AmazonCatalogItem(
    string Id,
    string Type,
    string Title,
    string Artist,
    string Album,
    string Url,
    string CoverUrl,
    int? DurationMs,
    string Isrc,
    bool HasAtmos,
    int TrackNumber = 0,
    int DiscNumber = 0)
{
    public AmazonTrack ToTrack(int position)
        => new(
            Id,
            Title,
            Artist,
            string.IsNullOrWhiteSpace(Album) ? Title : Album,
            Url,
            CoverUrl,
            DurationMs ?? 0,
            position,
            Isrc,
            Id,
            HasAtmos,
            TrackNumber,
            DiscNumber);
}
