using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Text.RegularExpressions;
using DeezSpoTag.Services.Download.Shared;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using IOFile = System.IO.File;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Core.Utils;
using TagLib;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Tidal;

public sealed class TidalDownloadService
{
    private const string AcquiredStagingMarker = ".tidal-acquired";
    private const string AudioKeyword = "audio";
    internal const string ManifestPrefix = "MANIFEST:";
    private const string TidalNativeApiHost = "api.tidal.com";
    private const string TidalPublicSearchHost = "tidal.com";
    private const string TidalPublicApiBasePath = "v1";
    private const string TidalListenHost = "listen.tidal.com";
    private const string TidalListenTrackPathPrefix = "track";
    // Sonar exception policy: this is the only allowed hardcoded token exception (public partner token).
    [SuppressMessage("Security", "S6418", Justification = "Only allowed exception: public Tidal partner token, not a private credential.")]
    private const string TidalPublicToken = "txNoH4kkV41MfH25";

    /// <summary>
    ///     Tidal's own source id, taken from the canonical definition rather than spelled out.
    /// </summary>
    /// <remarks>
    ///     Every call below hands this to the shared Zarz session coordinator, which keys its
    ///     session record and its verification grant by source id. A copy of this literal that
    ///     drifted would store the session under a key nothing reads back, and every request would
    ///     look like it had no session.
    /// </remarks>
    private const string TidalSource = DownloadTagSourceHelper.TidalSource;

    private const string TidalPublicCountryCode = "US";
    private const string TidalPublicLocale = "en_US";
    private const string TidalPublicDeviceType = "BROWSER";
    private const string TidalPublicUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    private const int MaxConcurrentProviderResolutions = 2;
    private const int MaxConcurrentSegmentDownloads = 4;
    private const int MaxProviderStageAttempts = 4;
    private const string ZarzSignedDownloadPath = "/dl/tid";
    private const string ZarzTicketsPath = "/tickets";
    private const string ZarzBootstrapPath = "/bootstrap";
    private const string ZarzChallengePath = "/challenge";
    private const string ZarzExchangePath = "/session/exchange";
    private const string ZarzAppVersion = "tidal-web@1.1.0";
    private const string ZarzPlatform = ZarzSignedSessionContract.Platform;
    private const string ZarzSchemeLabel = ZarzSignedSessionContract.SchemeLabel;
    private const string ZarzRefreshPath = ZarzSignedSessionContract.RefreshPath;
    private const int ZarzTimeWindowSeconds = ZarzSignedSessionContract.TimeWindowSeconds;
    private const string RetainedAudioSuffix = ".m4a.tmp";
    private const string RetainedIdentitySuffix = ".identity";
    private const string DolbyAtmosQuality = "DOLBY_ATMOS";
    private const string JsonContentType = "application/json";
    private static readonly Uri ZarzSignedBaseUri = new(new Uri(TidalPublicProviderDefaults.Endpoints[0]), "..");
    private static readonly string[] FallbackCatalogMarkets = ["ZA", "GB", "FR"];
    private static readonly string[] PlaylistLineSeparators = { "\r\n", "\n" };
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly SemaphoreSlim ProviderResolutionGate = new(MaxConcurrentProviderResolutions, MaxConcurrentProviderResolutions);
    private static readonly ConcurrentDictionary<(long TrackId, string CountryCode), CachedTidalTrack> TrackMetadataCache = new();
    private static readonly ConcurrentDictionary<string, CachedProviderManifest> ProviderManifestCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan UnknownManifestExpiryTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TrackMetadataCacheLifetime = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private static Match MatchWithTimeout(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Regex.Match(input, pattern, options, RegexTimeout);
    private static MatchCollection MatchesWithTimeout(string input, string pattern, RegexOptions options = RegexOptions.None)
        => Regex.Matches(input, pattern, options, RegexTimeout);

    private readonly ILogger<TidalDownloadService> _logger;
    private readonly HttpClient _client;
    private readonly TidalApiProviderSource _providerSource;
    private readonly ITidalAccessTokenProvider _accessTokenProvider;
    private readonly TidalPublicDownloadProviderAdapterRegistry _publicProviderAdapters;
    private readonly ZarzSignedSessionCoordinator _zarzSessions;
    private readonly DeezSpoTag.Integrations.Tidal.TidalCatalogClient? _catalogClient;

    public sealed record TidalResolvedTrack(
        string Url,
        long Id,
        string Title,
        string Artist,
        string Album,
        string Isrc,
        int DurationSeconds,
        string CoverUrl,
        string ReleaseDate = "",
        int TrackNumber = 0,
        int DiscNumber = 0);

    private readonly record struct TidalTrackLookupContext(
        string TrackTitle,
        string ArtistName,
        string AlbumName,
        string Isrc,
        int ExpectedDuration,
        string RequestedQuality);

    private readonly record struct TidalCandidateDownloadOptions(
        int ExpectedDurationSeconds,
        string RequestedQuality,
        bool PreserveManifestAudio,
        Func<double, double, Task>? ProgressCallback,
        CancellationToken CancellationToken,
        string? SourceIdentity);

    private sealed record TidalIdentityLookupContext(
        string TrackName,
        string ArtistName,
        string Isrc,
        int ExpectedDuration,
        bool CompleteSourceIdentity,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? Candidates);

    public TidalDownloadService(
        ILogger<TidalDownloadService> logger,
        TidalApiProviderSource providerSource,
        ITidalAccessTokenProvider accessTokenProvider,
        ZarzSignedSessionCoordinator zarzSessions,
        DeezSpoTag.Integrations.Tidal.TidalCatalogClient? catalogClient = null)
    {
        _logger = logger;
        _providerSource = providerSource;
        _accessTokenProvider = accessTokenProvider;
        _zarzSessions = zarzSessions;
        _catalogClient = catalogClient;
        _publicProviderAdapters = new TidalPublicDownloadProviderAdapterRegistry(
            [new ZarzTidalPublicDownloadProviderAdapter(
                (payload, trackId, token) => SendZarzDownloadJsonAsync(payload, trackId, token),
                FetchProviderTextWithRetryAsync,
                HasPublicDownloadSessionAsync)]);
        _client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<string> DownloadAsync(
        TidalDownloadRequest request,
        bool embedMaxQualityCover,
        DeezSpoTag.Core.Models.Settings.TagSettings? tagSettings,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (request.IsVideo)
        {
            return await DownloadVideoAsync(request, progressCallback, cancellationToken);
        }

        Directory.CreateDirectory(request.OutputDir);
        var downloadedPath = await DownloadFromTrackReferenceAsync(request, progressCallback, cancellationToken);
        return downloadedPath
            ?? throw new InvalidOperationException("Tidal download requires a valid Tidal ID or service URL.");
    }

    private async Task<string?> DownloadFromTrackReferenceAsync(
        TidalDownloadRequest request,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        string? tidalUrl = request.ServiceUrl;
        if (string.IsNullOrWhiteSpace(tidalUrl)
            && long.TryParse(request.TidalId, out var tidalTrackId)
            && tidalTrackId > 0)
        {
            tidalUrl = BuildTidalTrackListenUrl(tidalTrackId);
        }

        if (string.IsNullOrWhiteSpace(tidalUrl))
        {
            return null;
        }

        try
        {
            var retainedId = EngineLinkParser.NormalizeNumericTrackId(request.TidalId)
                ?? EngineLinkParser.TryExtractTidalTrackId(tidalUrl);
            if (long.TryParse(retainedId, out var retainedTrackId) && retainedTrackId > 0
                && await FindRetainedSourceAsync(request, retainedTrackId, cancellationToken) != null)
                return await DownloadByUrlAsync(request, BuildTidalTrackListenUrl(retainedTrackId), progressCallback, cancellationToken);

            if (!IsTidalAtmosRequest(request))
            {
                tidalUrl = await ResolveTrackUrlForQualityAsync(
                    new TidalTrackUrlResolutionRequest(
                        !string.IsNullOrWhiteSpace(request.TidalId) ? request.TidalId : tidalUrl,
                        request.TrackName,
                        request.ArtistName,
                        request.AlbumName,
                        request.Isrc,
                        request.DurationSeconds,
                        request.Quality),
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(tidalUrl))
                {
                    throw new InvalidOperationException(
                        $"Tidal identity_unresolved: no approved track for {TidalStereoQuality.FormatRequested(request.Quality)}.");
                }
            }

            request.TidalId = GetTrackIdFromUrl(tidalUrl).ToString(CultureInfo.InvariantCulture);

            return await DownloadByUrlAsync(
                request,
                tidalUrl,
                progressCallback,
                cancellationToken);
        }
        catch (DownloadFinalizationException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException || ex is InvalidOperationException)
        {
            _logger.LogWarning(ex, "Tidal URL download failed. Url={Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(tidalUrl));
            throw new InvalidOperationException($"Tidal URL download failed: {ex.Message}", ex);
        }
    }

    public Task<string> ResolveVideoStreamUrlAsync(long videoId, CancellationToken cancellationToken)
    {
        if (videoId <= 0)
        {
            throw new InvalidOperationException("Invalid Tidal video ID");
        }

        return GetVideoStreamUrlAsync(videoId, 1080, cancellationToken);
    }

    private async Task<string> DownloadVideoAsync(
        TidalDownloadRequest request,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        var tidalUrl = request.ServiceUrl;
        if (string.IsNullOrWhiteSpace(tidalUrl))
        {
            throw new InvalidOperationException("Tidal video download requires a valid video URL.");
        }

        var videoId = GetVideoIdFromUrl(tidalUrl);
        var outputRoot = !string.IsNullOrWhiteSpace(request.VideoOutputRoot)
            ? DownloadPathResolver.ResolveIoPath(request.VideoOutputRoot)
            : request.OutputDir;
        Directory.CreateDirectory(outputRoot);

        var outputPath = BuildTidalVideoOutputPath(outputRoot, request, videoId);
        await EnsureFinalDestinationAllowedAsync(request, outputPath, cancellationToken);

        var streamUrl = await GetVideoStreamUrlAsync(videoId, request.VideoMaxResolution, cancellationToken);
        await DownloadVideoStreamWithFfmpegAsync(streamUrl, outputPath, progressCallback, cancellationToken);
        return outputPath;
    }

    /// <summary>
    /// Typed identity lookup used by the matrix. The existing native search runs exactly once;
    /// its v2 routes now carry their own completion or failure, so a genuinely empty catalogue
    /// can be told apart from an unanswered lookup.
    /// </summary>
    public Task<DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>> ResolveTrackIdentityLookupAsync(
        string title, string artist, string isrc, int expectedDuration, CancellationToken cancellationToken)
        => ResolveTrackIdentityLookupCoreAsync(title, artist, isrc, expectedDuration, cancellationToken);

    private async Task<DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>> ResolveTrackIdentityLookupCoreAsync(
        string title, string artist, string isrc, int expectedDuration, CancellationToken cancellationToken)
    {
        var evidence = new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
        var candidates = new List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>();
        try
        {
            var trackInfo = await SearchTrackByMetadataWithIsrcAsync(
                title, artist, isrc, expectedDuration, cancellationToken, evidence, candidates);
            AttachCandidateEvidence(evidence, candidates);
            if (trackInfo is null || trackInfo.Id <= 0)
            {
                return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>(null, evidence);
            }

            return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>(
                BuildTidalTrackListenUrl(trackInfo.Id), evidence);
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains("No tracks found", StringComparison.Ordinal))
        {
            // The v2 routes above already recorded completed, exhausted answers with each
            // candidate's disposition. Only definitively different candidates may close a negative.
            AttachCandidateEvidence(evidence, candidates);
            return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>(null, evidence);
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains("No validated Tidal track match found", StringComparison.Ordinal))
        {
            // A catalogue rejection is NOT a download/acquisition failure. Preserve the individual
            // reasons: unresolved plausible candidates keep the lookup unanswered.
            AttachCandidateEvidence(evidence, candidates);
            var allDefinitivelyDifferent = candidates.Count > 0
                && candidates.All(candidate => candidate.Disposition
                    == DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent);
            if (!allDefinitivelyDifferent)
            {
                // Rows were returned but at least one plausible candidate remains under-specified:
                // the lookup is unanswered, never an acquisition failure and never an absence.
                evidence.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                    "tidal:v2-identity", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.IdentityUnresolved,
                    null, DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message),
                    Candidates: candidates.ToList()));
            }
            // A definitive all-different outcome is a completed negative, not an operational
            // failure: carrying ex would let IncludeFailure synthesize a required failure route.
            return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>(
                null, evidence, allDefinitivelyDifferent ? null : ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Every other failure keeps its classified cause and HTTP status. It is never
            // collapsed into a clean absence just because the legacy wrapper returned null.
            evidence.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                "tidal:v2-identity", true, false, false,
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(ex),
                ex is HttpRequestException { StatusCode: { } status } ? (int)status : null,
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message)));
            return new DeezSpoTag.Services.Download.Identity.CatalogLookupResult<string>(null, evidence, ex);
        }
    }

    private static void AttachCandidateEvidence(
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence> evidence,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence> candidates)
    {
        foreach (var group in candidates.GroupBy(item => item.RouteKey))
        {
            var route = evidence.LastOrDefault(item => item.RouteKey == group.Key);
            if (route is not null)
            {
                evidence[evidence.IndexOf(route)] = route with { Candidates = group.ToList() };
            }
        }
    }

    /// <summary>Legacy compatibility wrapper: preserves the historical swallow-and-null behavior.</summary>
    public async Task<string?> ResolveTrackUrlAsync(
        string trackTitle,
        string artistName,
        string isrc,
        int expectedDuration,
        CancellationToken cancellationToken)
    {
        var lookup = await ResolveTrackIdentityLookupCoreAsync(
            trackTitle, artistName, isrc, expectedDuration, cancellationToken);
        if (lookup.Value is not null || lookup.Failure is null)
        {
            return lookup.Value;
        }

        _logger.LogWarning(
            lookup.Failure,
            "Tidal metadata resolution failed for {Title} - {Artist}",
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackTitle),
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(artistName));
        return null;
    }

    public async Task<string?> ResolveTrackUrlForQualityAsync(
        TidalTrackUrlResolutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lookup = new TidalTrackLookupContext(
            request.TrackTitle,
            request.ArtistName,
            request.AlbumName,
            request.Isrc,
            request.ExpectedDuration,
            request.RequestedQuality);
        try
        {
            var normalizedId = EngineLinkParser.NormalizeNumericTrackId(request.TidalIdOrUrl)
                ?? EngineLinkParser.TryExtractTidalTrackId(request.TidalIdOrUrl);
            if (long.TryParse(normalizedId, out var persistedTrackId) && persistedTrackId > 0)
            {
                var persistedUrl = await ResolvePersistedTrackUrlAsync(persistedTrackId, lookup, cancellationToken);
                if (persistedUrl is not null)
                {
                    return persistedUrl;
                }
            }

            var trackInfo = await SearchTrackByMetadataWithIsrcForQualityAsync(
                lookup.TrackTitle,
                lookup.ArtistName,
                lookup.AlbumName,
                lookup.Isrc,
                lookup.ExpectedDuration,
                lookup.RequestedQuality,
                cancellationToken);
            return BuildTidalTrackListenUrl(trackInfo.Id);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                ex,
                "Tidal quality-aware metadata resolution failed for {Title} - {Artist}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(request.TrackTitle),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(request.ArtistName));
            throw new InvalidOperationException(
                $"Tidal quality-aware metadata resolution failed for {request.TrackTitle} - {request.ArtistName}: {ex.Message}",
                ex);
        }
    }

    private async Task<string?> ResolvePersistedTrackUrlAsync(
        long persistedTrackId,
        TidalTrackLookupContext lookup,
        CancellationToken cancellationToken)
    {
        var persistedTrack = await TryGetTrackInfoByIdViaPublicApiAsync(persistedTrackId, cancellationToken);
        if (persistedTrack == null)
        {
            return null;
        }

        var validation = ValidateResolvedTrack(
            persistedTrack,
            lookup.TrackTitle,
            lookup.ArtistName,
            NormalizeUsableAlbum(lookup.AlbumName) ?? string.Empty,
            lookup.Isrc,
            lookup.ExpectedDuration);
        if (validation.Accepted && TidalTrackCanSatisfyQuality(persistedTrack, lookup.RequestedQuality))
        {
            return BuildTidalTrackListenUrl(persistedTrack.Id);
        }

        _logger.LogWarning(
            "Persisted Tidal identity {TrackId} rejected for {Title} - {Artist}: validation={Reason}, requestedQuality={Quality}, trackQuality={TrackQuality}, tags={Tags}, audioModes={AudioModes}",
            persistedTrackId,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(lookup.TrackTitle),
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(lookup.ArtistName),
            validation.Accepted ? "quality_mismatch" : validation.Reason,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(lookup.RequestedQuality),
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(persistedTrack.AudioQuality),
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(string.Join(",", persistedTrack.MediaMetadata?.Tags ?? [])),
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(string.Join(",", persistedTrack.AudioModes ?? [])));

        if (!validation.Accepted)
        {
            return null;
        }

        var stereoCounterpart = await TryResolveStereoCounterpartAsync(
            persistedTrack,
            lookup,
            cancellationToken);
        return stereoCounterpart != null && stereoCounterpart.Id > 0
            ? BuildTidalTrackListenUrl(stereoCounterpart.Id)
            : null;
    }

    public async Task<bool> ValidateTrackUrlAsync(
        string tidalUrl,
        string trackTitle,
        string artistName,
        string albumName,
        string isrc,
        int expectedDuration,
        CancellationToken cancellationToken)
    {
        try
        {
            var trackId = GetTrackIdFromUrl(tidalUrl);
            var trackInfo = await GetTrackInfoByIdAsync(trackId, cancellationToken);
            return ValidateResolvedTrack(
                trackInfo,
                trackTitle,
                artistName,
                albumName,
                isrc,
                expectedDuration).Accepted;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                ex,
                "Tidal identity validation failed for {Title} - {Artist}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackTitle),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(artistName));
            return false;
        }
    }

    public async Task<TidalResolvedTrack?> ResolveTrackMetadataAsync(
        string? tidalIdOrUrl,
        CancellationToken cancellationToken)
    {
        var normalizedId = EngineLinkParser.NormalizeNumericTrackId(tidalIdOrUrl)
            ?? EngineLinkParser.TryExtractTidalTrackId(tidalIdOrUrl);
        if (!long.TryParse(normalizedId, out var trackId) || trackId <= 0)
        {
            return null;
        }

        try
        {
            var trackInfo = await GetTrackInfoByIdAsync(trackId, cancellationToken);
            return BuildResolvedTrack(trackInfo);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Tidal metadata lookup failed for track ID {TrackId}", trackId);
            return null;
        }
    }

    public async Task<string?> ResolveAtmosTrackUrlAsync(
        string trackTitle,
        string artistName,
        string isrc,
        int expectedDuration,
        CancellationToken cancellationToken)
        => (await ResolveAtmosTrackAsync(
            trackTitle,
            artistName,
            albumName: string.Empty,
            tidalId: string.Empty,
            isrc,
            expectedDuration,
            cancellationToken))?.Url;

    public async Task<TidalResolvedTrack?> ResolveAtmosTrackAsync(
        string trackTitle,
        string artistName,
        string albumName,
        string tidalId,
        string isrc,
        int expectedDuration,
        CancellationToken cancellationToken)
    {
        try
        {
            if (long.TryParse(EngineLinkParser.NormalizeNumericTrackId(tidalId), out var persistedTrackId))
            {
                var persistedTrack = await GetAtmosTrackInfoByIdAsync(persistedTrackId, cancellationToken);
                if (persistedTrack != null && HasTidalAtmosMode(persistedTrack))
                {
                    var validation = ValidateResolvedTrack(
                        persistedTrack,
                        trackTitle,
                        artistName,
                        NormalizeUsableAlbum(albumName) ?? string.Empty,
                        string.Empty,
                        expectedDuration);
                    if (validation.Accepted)
                    {
                        return BuildResolvedTrack(persistedTrack);
                    }

                    _logger.LogWarning(
                        "Persisted Tidal Atmos identity {TrackId} rejected for {Title} - {Artist}: {Reason}",
                        persistedTrackId,
                        DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackTitle),
                        DeezSpoTag.Core.Security.LogSanitizer.OneLine(artistName),
                        validation.Reason);
                }
            }

            var trackInfo = await SearchAtmosTrackByMetadataWithIsrcAsync(
                trackTitle,
                artistName,
                albumName,
                isrc,
                expectedDuration,
                cancellationToken);
            if (trackInfo == null || trackInfo.Id <= 0)
            {
                return null;
            }

            return BuildResolvedTrack(trackInfo);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                ex,
                "Tidal Atmos metadata resolution failed for {Title} - {Artist}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(trackTitle),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(artistName));
            return null;
        }
    }

    private static TidalResolvedTrack BuildResolvedTrack(TidalTrack track)
        => new(
            BuildTidalTrackListenUrl(track.Id),
            track.Id,
            track.Title,
            ResolveTidalArtistName(track),
            track.Album?.Title ?? string.Empty,
            track.Isrc,
            track.Duration,
            BuildTidalCoverUrl(track.Album?.Cover),
            track.ReleaseDate ?? track.Album?.ReleaseDate ?? string.Empty,
            track.TrackNumber,
            track.VolumeNumber);

    private static string BuildTidalCoverUrl(string? imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
        {
            return string.Empty;
        }

        var normalized = imageId.Replace("-", "/", StringComparison.Ordinal).Trim('/');
        return $"https://resources.tidal.com/images/{normalized}/1280x1280.jpg";
    }

    private static string BuildAudioOutputPath(TidalDownloadRequest request)
    {
        var outputPathContext = new AudioFilePathHelper.AudioPathContext
        {
            OutputDir = request.OutputDir,
            Title = request.TrackName,
            Artist = request.ArtistName,
            Album = TrackTitleMatcher.RemoveAtmosVersionMarker(request.AlbumName),
            AlbumArtist = request.AlbumArtist,
            ReleaseDate = request.ReleaseDate,
            TrackNumber = request.SpotifyTrackNumber,
            DiscNumber = request.SpotifyDiscNumber,
            FilenameFormat = request.FilenameFormat,
            IncludeTrackNumber = request.IncludeTrackNumber,
            Position = request.Position,
            UseAlbumTrackNumber = request.UseAlbumTrackNumber,
            Sanitize = value => DownloadFileUtilities.SanitizeFilename(value)
        };
        return AudioFilePathHelper.BuildOutputPath(outputPathContext, IsTidalAtmosRequest(request) ? ".m4a" : ".flac");
    }

    private static string BuildRetainedSourceIdentity(TidalDownloadRequest request, long trackId)
        => Sha256Hex(Encoding.UTF8.GetBytes(
            $"{trackId}|{request.Quality}|{request.Isrc}|{Math.Max(0, request.DurationSeconds)}|{IsTidalAtmosRequest(request)}|{request.TrackName}|{request.ArtistName}|{request.AlbumName}"));

    private static async Task<string?> FindRetainedSourceAsync(TidalDownloadRequest request, long trackId, CancellationToken cancellationToken)
    {
        if (IsTidalAtmosRequest(request)) return null;
        var acquired = BuildAcquiredStagingPath(BuildAudioOutputPath(request));
        var source = DownloadFileUtilities.BuildFormatPreservingStagingPath(acquired, "candidate-1.part") + RetainedAudioSuffix;
        return IOFile.Exists(source) && new FileInfo(source).Length > 0 && IOFile.Exists(source + RetainedIdentitySuffix)
            && await IOFile.ReadAllTextAsync(source + RetainedIdentitySuffix, cancellationToken) == BuildRetainedSourceIdentity(request, trackId)
                ? source : null;
    }

    private async Task<string> DownloadByUrlAsync(
        TidalDownloadRequest request,
        string tidalUrl,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        var trackId = GetTrackIdFromUrl(tidalUrl);

        var isAtmosRequest = IsTidalAtmosRequest(request);
        var outputPath = BuildAudioOutputPath(request);
        await EnsureFinalDestinationAllowedAsync(request, outputPath, cancellationToken);

        var acquiredStagingPath = BuildAcquiredStagingPath(outputPath);
        DownloadFileUtilities.TryDeleteFile(acquiredStagingPath);

        var expectedDurationSeconds = Math.Max(0, request.DurationSeconds);
        var sourceIdentity = BuildRetainedSourceIdentity(request, trackId);
        var retainedSource = await FindRetainedSourceAsync(request, trackId, cancellationToken);
        if (retainedSource != null)
        {
            var retainedCandidate = retainedSource[..^RetainedAudioSuffix.Length];
            await ConvertRetainedSourceAsync(retainedSource, retainedCandidate, cancellationToken);
            if (IsDownloadedCandidateAcceptable(retainedCandidate, expectedDurationSeconds, false, out _))
            {
                IOFile.Move(retainedCandidate, acquiredStagingPath, overwrite: false);
                DownloadFileUtilities.TryDeleteFile(retainedSource + RetainedIdentitySuffix);
                return acquiredStagingPath;
            }
            DeleteCandidateArtifacts(retainedCandidate);
            DownloadFileUtilities.TryDeleteFile(retainedSource + RetainedIdentitySuffix);
        }
        var candidateUrls = await GetDownloadUrlCandidatesAsync(trackId, request, cancellationToken);
        try
        {
            await DownloadValidatedFileAsync(candidateUrls, acquiredStagingPath,
                new TidalCandidateDownloadOptions(
                    expectedDurationSeconds,
                    request.Quality,
                    isAtmosRequest,
                    progressCallback,
                    cancellationToken,
                    sourceIdentity));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            foreach (var key in ProviderManifestCache.Keys.Where(key =>
                key.EndsWith($":{trackId}:{NormalizeTidalDownloadQuality(request.Quality)}", StringComparison.Ordinal)))
                ProviderManifestCache.TryRemove(key, out _);
            candidateUrls = await GetDownloadUrlCandidatesAsync(trackId, request, cancellationToken);
            await DownloadValidatedFileAsync(candidateUrls, acquiredStagingPath,
                new TidalCandidateDownloadOptions(
                    expectedDurationSeconds,
                    request.Quality,
                    isAtmosRequest,
                    progressCallback,
                    cancellationToken,
                    sourceIdentity));
        }
        return acquiredStagingPath;
    }

    public Task<string> PromoteAcceptedAudioAsync(
        TidalQueueItem payload,
        string acquiredPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAcquiredStagingPath(acquiredPath))
        {
            return Task.FromResult(acquiredPath);
        }

        var canonicalPath = ResolveCanonicalPath(acquiredPath);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Promoting accepted Tidal audio from {SourcePath} to {DestinationPath}.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(acquiredPath),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(canonicalPath));
        }
        if (IOFile.Exists(canonicalPath))
        {
            throw new TidalExistingFinalDestinationException(
                canonicalPath,
                $"Skipped before download: final destination already contains '{canonicalPath}' and the requested quality is not higher.");
        }

        IOFile.Move(acquiredPath, canonicalPath, overwrite: false);
        payload.FilePath = DownloadPathResolver.NormalizeDisplayPath(canonicalPath);
        return Task.FromResult(canonicalPath);
    }

    public void DeleteRejectedStagingAudio(TidalQueueItem payload, string rejectedPath)
    {
        if (!IsAcquiredStagingPath(rejectedPath))
        {
            return;
        }

        DownloadFileUtilities.TryDeleteFile(rejectedPath);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Deleted rejected Tidal staging audio {RejectedPath}.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(rejectedPath));
        }
        payload.TidalAcquisitionStage = "quality_rejected";
        DownloadLifecycleCheckpoint.ClearAcquisition(payload);
    }

    private static string BuildAcquiredStagingPath(string canonicalPath)
        => AcquiredStagingPaths.Build(canonicalPath, AcquiredStagingMarker);

    private static bool IsAcquiredStagingPath(string path)
        => AcquiredStagingPaths.IsStaging(path, AcquiredStagingMarker);

    private static string ResolveCanonicalPath(string stagingPath)
        => AcquiredStagingPaths.ResolveCanonical(stagingPath, AcquiredStagingMarker);

    private static TrackCandidateValidationResult ValidateResolvedTrack(
        TidalTrack track,
        string trackTitle,
        string artistName,
        string albumName,
        string isrc,
        int expectedDuration)
        => ValidateResolvedTrackCore(track, trackTitle, artistName, albumName, isrc, expectedDuration, allowMissingCandidateArtist: false);

    private static TrackCandidateValidationResult ValidateResolvedTrackCore(
        TidalTrack track, string trackTitle, string artistName, string albumName, string isrc,
        int expectedDuration, bool allowMissingCandidateArtist)
    {
        var candidateTitle = string.IsNullOrWhiteSpace(track.Version)
            ? track.Title
            : $"{track.Title} ({track.Version})";
        // Some Tidal remix entries omit the edition label altogether. Only repair
        // that missing label when the exact recording, duration and album agree.
        var unmarkedTitle = RemoveTrailingRemixLabel(trackTitle);
        if (!string.Equals(unmarkedTitle, trackTitle, StringComparison.Ordinal)
            && string.Equals(TrackCandidateValidator.NormalizeIsrc(isrc), track.Isrc, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(isrc)
            && expectedDuration > 0 && track.Duration > 0
            && Math.Abs(expectedDuration - track.Duration) <= 3
            && TrackTitleMatcher.TitlesMatch(unmarkedTitle, candidateTitle)
            && !string.IsNullOrWhiteSpace(albumName)
            && TrackTitleMatcher.TitlesMatch(RemoveTrailingRemixLabel(albumName), track.Album?.Title))
        {
            trackTitle = unmarkedTitle;
        }
        var validation = TrackCandidateValidator.Validate(
            new TrackMatchSource(
                isrc,
                trackTitle,
                artistName,
                albumName,
                expectedDuration > 0 ? expectedDuration * 1000 : null),
            new TrackMatchCandidate(
                track.Id.ToString(CultureInfo.InvariantCulture),
                track.Isrc,
                candidateTitle,
                ResolveTidalArtistName(track),
                track.Album?.Title,
                track.Duration > 0 ? track.Duration * 1000 : null),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: true,
                AllowMissingCandidateArtist: allowMissingCandidateArtist,
                RequireCandidateDurationWhenSourceHasDuration: true,
                MaxIsrcDurationDifferenceMs: 20_000,
                MaxMetadataDurationDifferenceMs: 3_000));
        // An exact-ISRC candidate whose title only differs by a neutral primary-edit label
        // ("(Main)", "Main Version", "(Original)") is the same recording: streaming catalogues
        // name the primary edit that way while the request carries its featured credit. The
        // strict matcher still rejects genuinely different versions (remix/live/cover/etc.).
        var recordingComparisonTitle = ExactIsrcMatches(track, isrc)
            ? StripNeutralPrimaryEditLabel(candidateTitle)
            : candidateTitle;
        return validation.Accepted && !TrackTitleMatcher.RecordingTitlesMatch(trackTitle, recordingComparisonTitle)
            ? new TrackCandidateValidationResult(false, "title_mismatch", 0) : validation;
    }

    private static bool ExactIsrcMatches(TidalTrack track, string? isrc)
        => !string.IsNullOrWhiteSpace(isrc)
           && string.Equals(TrackCandidateValidator.NormalizeIsrc(isrc), track.Isrc, StringComparison.OrdinalIgnoreCase);

    private static string StripNeutralPrimaryEditLabel(string title)
        => Regex.Replace(
            title,
            @"\s*[\(\[][^\)\]]*\b(?:main|original)\b[^\)\]]*[\)\]]\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250));

    private static string RemoveTrailingRemixLabel(string title)
        => Regex.Replace(title, @"\s*\(Remix\)\s*$", string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static long GetVideoIdFromUrl(string tidalUrl)
    {
        if (!Uri.TryCreate(tidalUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Invalid Tidal video URL");
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!segments[i].Equals("video", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (long.TryParse(segments[i + 1], out var id) && id > 0)
            {
                return id;
            }
        }

        throw new InvalidOperationException("Invalid Tidal video ID");
    }

    private static string BuildTidalVideoOutputPath(string outputRoot, TidalDownloadRequest request, long videoId)
    {
        var artist = DownloadFileUtilities.SanitizeFilename(
            string.IsNullOrWhiteSpace(request.ArtistName) ? "Unknown Artist" : request.ArtistName);
        var title = DownloadFileUtilities.SanitizeFilename(
            string.IsNullOrWhiteSpace(request.TrackName) ? $"Tidal Video {videoId}" : request.TrackName);
        return Path.Join(outputRoot, $"{artist} - {title}.mp4");
    }

    private async Task<TidalTrack> SearchTrackByMetadataWithIsrcAsync(
        string trackName, string artistName, string isrc, int expectedDuration, CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidates = null)
    {
        var lookup = new TidalIdentityLookupContext(
            trackName,
            artistName,
            isrc,
            expectedDuration,
            !string.IsNullOrWhiteSpace(isrc)
                && !string.IsNullOrWhiteSpace(trackName)
                && !string.IsNullOrWhiteSpace(artistName)
                && expectedDuration > 0,
            candidates);
        // Count native rows before validation. A catalogue that returned rows but none passed
        // identity validation is an unresolved rejection, NOT an empty catalogue.
        var nativeIsrcTracks = await SearchTracksByIsrcAsync(isrc, 25, cancellationToken, evidence);
        var isrcTracks = nativeIsrcTracks
            .Where(track => HasCompatibleIdentity(track, "tidal:v2-isrc", lookup))
            .ToList();
        var nativeRows = nativeIsrcTracks.Count;
        var exactIsrcMatch = FindIsrcMatch(isrcTracks, isrc);
        if (exactIsrcMatch != null)
        {
            return exactIsrcMatch;
        }

        var queries = BuildSearchQueries(trackName, artistName);
        var allTracks = new List<TidalTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            if (!seen.Add(query))
            {
                continue;
            }
            var nativeResult = await SearchTracksAsync(query, 100, cancellationToken, evidence);
            nativeRows += nativeResult.Count;
            var result = nativeResult
                .Where(track => HasCompatibleIdentity(track, "tidal:v2-search", lookup))
                .ToList();
            if (result.Count > 0)
            {
                allTracks.AddRange(result);
                var exact = FindIsrcMatch(result, isrc);
                if (exact != null) return exact;
            }
        }

        if (nativeRows == 0)
        {
            // Every native route actually answered with zero rows: a genuine empty catalogue.
            throw new InvalidOperationException("No tracks found");
        }

        if (allTracks.Count == 0)
        {
            // Rows were returned but none could be validated as this recording. Missing or
            // contradictory identity facts leave the lookup unanswered, never absent.
            throw new InvalidOperationException("No validated Tidal track match found");
        }

        var isrcMatch = FindIsrcMatch(allTracks, isrc);
        if (isrcMatch != null)
        {
            return isrcMatch;
        }

        var validatedMatch = FindValidatedMetadataMatch(allTracks, trackName, artistName, albumName: null, isrc, expectedDuration);
        if (validatedMatch != null)
        {
            return validatedMatch;
        }

        throw new InvalidOperationException("No validated Tidal track match found");
    }

    private static bool HasCompatibleIdentity(TidalTrack track, string routeKey, TidalIdentityLookupContext lookup)
    {
        var validation = ValidateResolvedTrack(
            track, lookup.TrackName, lookup.ArtistName, string.Empty, lookup.Isrc, lookup.ExpectedDuration);
        var nativeFactsComplete = lookup.CompleteSourceIdentity
            && track.Id > 0 && !string.IsNullOrWhiteSpace(track.Isrc)
            && !string.IsNullOrWhiteSpace(track.Title) && track.Duration > 0;
        var disposition = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ClassifyCandidateRejection(
            new DeezSpoTag.Services.Matching.TrackMatchSource(
                lookup.Isrc, lookup.TrackName, lookup.ArtistName, null,
                lookup.ExpectedDuration > 0 ? lookup.ExpectedDuration * 1000 : (int?)null),
            new DeezSpoTag.Services.Matching.TrackMatchCandidate(
                track.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                track.Isrc, track.Title, ResolveTidalArtistName(track), track.Album?.Title,
                track.Duration > 0 ? track.Duration * 1000 : (int?)null),
            validation, nativeFactsComplete);
        lookup.Candidates?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
            routeKey, track.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), disposition, validation.Reason));
        return validation.Accepted;
    }

    private async Task<TidalTrack> SearchTrackByMetadataWithIsrcForQualityAsync(
        string trackName,
        string artistName,
        string albumName,
        string isrc,
        int expectedDuration,
        string requestedQuality,
        CancellationToken cancellationToken)
    {
        var sourceAlbum = NormalizeUsableAlbum(albumName);
        var candidates = new List<TidalTrack>();
        var hydratedIds = new HashSet<long>();
        // What the catalogue returned, before any identity validation: a search that
        // returned results and had them all rejected is a non-answer about identity,
        // never a completed-empty search.
        var returnedByCatalogue = 0;
        async Task AddQualityCandidatesAsync(List<TidalTrack> found)
        {
            // Quality is download-selection work. Do not spend the identity budget
            // fetching native details for unrelated catalogue search results.
            returnedByCatalogue += found.Count;
            var matching = found.Where(track => ValidateResolvedTrack(track, trackName, artistName,
                    sourceAlbum ?? string.Empty, isrc, expectedDuration).Accepted)
                .Where(track => hydratedIds.Add(track.Id)).ToList();
            candidates.AddRange(await HydrateCatalogQualityAsync(matching, cancellationToken));
        }
        await AddQualityCandidatesAsync(await SearchTracksByIsrcAsync(isrc, 25, cancellationToken));
        var exactMatch = FindIsrcMatch(candidates.Where(track =>
            TidalTrackCanSatisfyQuality(track, requestedQuality)
            && ValidateResolvedTrack(track, trackName, artistName, sourceAlbum ?? string.Empty,
                isrc, expectedDuration).Accepted).ToList(), isrc, sourceAlbum);
        if (exactMatch is not null)
        {
            return exactMatch;
        }

        var queries = BuildSearchQueries(trackName, artistName);
        var seenQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries.Where(query => seenQueries.Add(query)))
        {
            await AddQualityCandidatesAsync(await SearchTracksAsync(query, 50, cancellationToken));
        }

        var matchingCandidates = candidates.Where(track => ValidateResolvedTrack(
            track, trackName, artistName, sourceAlbum ?? string.Empty, isrc, expectedDuration).Accepted).ToList();
        var hasMatchingIdentity = matchingCandidates.Count > 0;
        var qualityCandidates = candidates
            .Where(track => track.Id > 0)
            .GroupBy(static track => track.Id)
            .Select(static group => group.First())
            .Where(track => TidalTrackCanSatisfyQuality(track, requestedQuality))
            .Where(track => ValidateResolvedTrack(track, trackName, artistName, sourceAlbum ?? string.Empty,
                isrc, expectedDuration).Accepted)
            .ToList();
        if (qualityCandidates.Count == 0)
        {
            // An unreachable detail endpoint or missing tier is not evidence that this
            // recording is unavailable at the requested quality. Preserve the actual error.
            var unresolvedQuality = matchingCandidates.FirstOrDefault(track => string.IsNullOrWhiteSpace(track.AudioQuality));
            if (unresolvedQuality is not null)
            {
                throw unresolvedQuality.CatalogQualityFailure
                    ?? new InvalidOperationException("Tidal provider_quality_unknown: catalogue did not establish the recording's available quality.");
            }
            if (returnedByCatalogue == 0)
            {
                // Every enabled search completed and the catalogue carried nothing for this
                // recording: a conclusive scoped answer for this saved step, never a claim
                // about identity validation that never saw a candidate to reject.
                throw new InvalidOperationException("Tidal completed_empty_search: the catalogue search finished without this recording.");
            }
            throw new InvalidOperationException(hasMatchingIdentity
                ? "Tidal quality_below_requested: matching track cannot satisfy the requested quality."
                : "Tidal identity_unresolved: no validated matching track identity.");
        }

        var isrcMatch = FindIsrcMatch(qualityCandidates, isrc, sourceAlbum);
        if (isrcMatch != null)
        {
            return isrcMatch;
        }

        var validatedMatch = FindValidatedMetadataMatch(
            qualityCandidates,
            trackName,
            artistName,
            sourceAlbum,
            isrc,
            expectedDuration);
        if (validatedMatch != null)
        {
            return validatedMatch;
        }

        throw new InvalidOperationException(hasMatchingIdentity
            ? "Tidal quality_below_requested: matching track cannot satisfy the requested quality."
            : "Tidal identity_unresolved: no validated quality-compatible track match found.");
    }

    private async Task<TidalTrack> SearchAtmosTrackByMetadataWithIsrcAsync(
        string trackName,
        string artistName,
        string albumName,
        string isrc,
        int expectedDuration,
        CancellationToken cancellationToken)
    {
        var sourceAlbum = NormalizeUsableAlbum(albumName);
        var isrcCandidates = await SearchTracksByIsrcAsync(isrc, 25, cancellationToken);
        var isrcAtmosTracks = await HydrateTidalAtmosCandidatesAsync(
            RankAtmosCandidates(isrcCandidates, trackName, artistName, albumName, isrc, expectedDuration),
            cancellationToken);
        var exactIsrcMatch = FindIsrcMatch(isrcAtmosTracks, isrc, sourceAlbum);
        if (exactIsrcMatch != null)
        {
            return exactIsrcMatch;
        }

        var queries = BuildSearchQueries(trackName, artistName);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            if (!seen.Add(query))
            {
                continue;
            }

            var candidates = await SearchTracksAsync(query, 25, cancellationToken);
            var atmosTracks = await HydrateTidalAtmosCandidatesAsync(
                RankAtmosCandidates(candidates, trackName, artistName, albumName, isrc, expectedDuration),
                cancellationToken);
            var isrcMatch = FindIsrcMatch(atmosTracks, isrc, sourceAlbum);
            if (isrcMatch != null)
            {
                return isrcMatch;
            }

            // Atmos editions commonly use a different ISRC from the stereo master.
            // Exact ISRC resolution has already failed, so validate the edition by
            // title, artist, album, and duration instead of rejecting that variant.
            var validatedMatch = FindValidatedMetadataMatch(atmosTracks, trackName, artistName, sourceAlbum, string.Empty, expectedDuration);
            if (validatedMatch != null)
            {
                return validatedMatch;
            }
        }

        throw new InvalidOperationException("No validated Tidal Atmos track match found");
    }

    private async Task<TidalTrack?> TryResolveStereoCounterpartAsync(
        TidalTrack atmosTrack,
        TidalTrackLookupContext lookup,
        CancellationToken cancellationToken)
    {
        if (!IsTidalAtmosOnlyTrack(atmosTrack) || atmosTrack.Album is not { Id: > 0 })
        {
            return null;
        }

        var albumTracks = await GetAlbumTracksAsync(atmosTrack.Album.Id, cancellationToken);
        var sourceAlbum = NormalizeUsableAlbum(lookup.AlbumName) ?? atmosTrack.Album.Title;
        var qualityCandidates = albumTracks
            .Where(track => track.Id > 0 && track.Id != atmosTrack.Id)
            .Where(track => TidalTrackCanSatisfyQuality(track, lookup.RequestedQuality))
            .ToList();
        if (qualityCandidates.Count == 0)
        {
            return null;
        }

        return FindIsrcMatch(qualityCandidates, lookup.Isrc, sourceAlbum)
               ?? FindValidatedMetadataMatch(
                   qualityCandidates,
                   lookup.TrackTitle,
                   lookup.ArtistName,
                   sourceAlbum,
                   lookup.Isrc,
                   lookup.ExpectedDuration);
    }

    private async Task<List<TidalTrack>> GetAlbumTracksAsync(long albumId, CancellationToken cancellationToken)
    {
        var payload = await SendTidalPublicJsonOrDefaultAsync<TidalSearchResponse>(
            BuildTidalNativeApiUrl(
                $"albums/{albumId}/tracks",
                new Dictionary<string, string>
                {
                    ["limit"] = "50",
                    ["offset"] = "0"
                }),
            ex =>
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Tidal album track listing failed for album {AlbumId}.", albumId);
                }
            },
            cancellationToken);
        return payload?.Items ?? [];
    }

    private static bool HasTidalAtmosMode(TidalTrack track)
    {
        return track.AudioModes?.Any(static mode =>
            string.Equals(mode, DolbyAtmosQuality, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool HasTidalStereoMode(TidalTrack track)
    {
        return track.AudioModes == null
               || track.AudioModes.Count == 0
               || track.AudioModes.Any(static mode =>
                   string.Equals(mode, "STEREO", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTidalAtmosOnlyTrack(TidalTrack track)
        => HasTidalAtmosMode(track) && !HasTidalStereoMode(track);

    private static bool TidalTrackCanSatisfyQuality(TidalTrack track, string? requestedQuality)
    {
        var requested = TidalStereoQuality.Normalize(requestedQuality);
        if (requested == TidalStereoQualityTier.DolbyAtmos)
        {
            return HasTidalAtmosMode(track);
        }

        // Tidal represents an Atmos master as a distinct track ID from its stereo
        // counterpart, and tags it with the same quality-tier tags (e.g. HIRES_LOSSLESS)
        // as its underlying encode, alongside audioModes=["DOLBY_ATMOS"]. Without this
        // check, a track whose only playable mode is Atmos passes hasHiRes/hasLossless
        // below on tags alone and gets accepted for a stereo request it can't actually
        // satisfy -- the provider then returns Atmos content for a stereo/Hi-Res ask,
        // which only gets caught later, at download time, by
        // EnsureTidalManifestMatchesRequestedQuality.
        // Atmos-only IDs are rejected here; the stereo sibling on the same album is
        // resolved separately. Tidal does not ship Atmos without a stereo master.
        if (IsTidalAtmosOnlyTrack(track))
        {
            return false;
        }

        var tags = track.MediaMetadata?.Tags ?? [];
        var hasHiRes = tags.Any(IsTidalHiResTag);
        var hasLossless = hasHiRes || tags.Any(IsTidalLosslessTag)
            || string.Equals(track.AudioQuality, TidalStereoQuality.CdLossless, StringComparison.OrdinalIgnoreCase)
            || string.Equals(track.AudioQuality, TidalStereoQuality.HiRes, StringComparison.OrdinalIgnoreCase)
            || string.Equals(track.AudioQuality, TidalStereoQuality.MaxHiRes, StringComparison.OrdinalIgnoreCase);

        return requested switch
        {
            TidalStereoQualityTier.HiRes or TidalStereoQualityTier.MaxHiRes => hasHiRes,
            TidalStereoQualityTier.CdLossless => hasLossless,
            TidalStereoQualityTier.High => string.Equals(track.AudioQuality, TidalStereoQuality.High, StringComparison.OrdinalIgnoreCase)
                                           || hasLossless,
            TidalStereoQualityTier.Low => !string.IsNullOrWhiteSpace(track.AudioQuality),
            _ => true
        };
    }

    private static bool IsTidalHiResTag(string? tag)
        => string.Equals(tag, "HIRES_LOSSLESS", StringComparison.OrdinalIgnoreCase)
           || string.Equals(tag, "HI_RES_LOSSLESS", StringComparison.OrdinalIgnoreCase)
           || string.Equals(tag, "FLAC_HIRES", StringComparison.OrdinalIgnoreCase);

    private static bool IsTidalLosslessTag(string? tag)
        => string.Equals(tag, "LOSSLESS", StringComparison.OrdinalIgnoreCase)
           || string.Equals(tag, "HIGH_LOSSLESS", StringComparison.OrdinalIgnoreCase);

    private async Task<List<TidalTrack>> HydrateTidalAtmosCandidatesAsync(
        IEnumerable<TidalTrack> tracks,
        CancellationToken cancellationToken)
    {
        const int maximumHydratedCandidates = 8;
        var candidates = tracks
            .Where(static track => track.Id > 0)
            .GroupBy(static track => track.Id)
            .Select(static group => group.First())
            .Take(maximumHydratedCandidates)
            .ToList();
        var hydrationTasks = candidates.Select(async track =>
        {
            if (HasTidalAtmosMode(track))
            {
                return track;
            }

            var detailed = await GetAtmosTrackInfoByIdAsync(track.Id, cancellationToken);
            return detailed != null && HasTidalAtmosMode(detailed) ? detailed : null;
        });
        var hydrated = await Task.WhenAll(hydrationTasks);
        return hydrated.Where(static track => track != null).Cast<TidalTrack>().ToList();
    }

    private static IEnumerable<TidalTrack> RankAtmosCandidates(
        IEnumerable<TidalTrack> tracks,
        string trackName,
        string artistName,
        string albumName,
        string isrc,
        int expectedDuration)
    {
        var normalizedAlbum = NormalizeUsableAlbum(albumName) ?? string.Empty;
        return tracks
            .Where(track => ValidateResolvedTrack(
                track,
                trackName,
                artistName,
                normalizedAlbum,
                string.Empty,
                expectedDuration).Accepted)
            .OrderByDescending(track => !string.IsNullOrWhiteSpace(isrc)
                && string.Equals(track.Isrc, isrc, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(HasTidalAtmosMode);
    }

    private static List<string> BuildSearchQueries(string trackName, string artistName)
    {
        var queries = new List<string>();
        if (!string.IsNullOrWhiteSpace(artistName) && !string.IsNullOrWhiteSpace(trackName))
        {
            queries.Add($"{artistName} {trackName}");
        }

        if (!string.IsNullOrWhiteSpace(trackName))
        {
            queries.Add(trackName);
        }

        if (!string.IsNullOrWhiteSpace(artistName))
        {
            queries.Add(artistName);
        }

        return queries;
    }

    private TidalTrack? FindIsrcMatch(List<TidalTrack> allTracks, string isrc, string? albumName = null)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        var matches = allTracks
            .Where(track => string.Equals(track.Isrc, isrc, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var match = string.IsNullOrWhiteSpace(albumName)
            ? matches.FirstOrDefault()
            : matches.FirstOrDefault(track => AlbumsCompatible(albumName, track.Album?.Title));
        if (match == null && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("No ISRC match for {Isrc}, falling back to duration/title matching", DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
        }

        return match;
    }

    private TidalTrack? FindValidatedMetadataMatch(
        List<TidalTrack> allTracks,
        string trackName,
        string artistName,
        string? albumName,
        string isrc,
        int expectedDuration)
    {
        TidalTrack? bestTrack = null;
        var bestScore = double.MinValue;
        foreach (var track in allTracks.Where(static track => track.Id > 0))
        {
            var validation = ValidateResolvedTrackCore(track, trackName, artistName, albumName ?? string.Empty, isrc, expectedDuration, allowMissingCandidateArtist: true);
            if (!validation.Accepted)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Rejected Tidal candidate id={TrackId} reason={Reason}",
                        track.Id,
                        validation.Reason);
                }
                continue;
            }

            if (validation.Score > bestScore)
            {
                bestScore = validation.Score;
                bestTrack = track;
            }
        }

        return bestTrack;
    }

    private static string? NormalizeUsableAlbum(string? albumName)
    {
        if (string.IsNullOrWhiteSpace(albumName))
        {
            return null;
        }

        var normalized = albumName.Trim();
        return normalized.Equals("Unknown Album", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalized;
    }

    private static bool AlbumsCompatible(string? expectedAlbum, string? candidateAlbum)
    {
        var normalizedExpected = NormalizeUsableAlbum(expectedAlbum);
        if (string.IsNullOrWhiteSpace(normalizedExpected))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(candidateAlbum)
               && TrackTitleMatcher.TitlesMatch(normalizedExpected, candidateAlbum);
    }

    private static string ResolveTidalArtistName(TidalTrack track)
    {
        return string.Join(", ", (track.Artists ?? [])
            .Select(static artist => artist.Name)
            .Prepend(track.Artist?.Name ?? string.Empty)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static TidalTrack FromCatalogTrack(DeezSpoTag.Integrations.Tidal.TidalCatalogTrack track)
    {
        var artist = track.Artist ?? string.Empty;
        // The v2 catalogue attributes carry the quality tier and audio modes; without them the
        // quality gate reads an empty AudioQuality and rejects every tier, including the ones
        // the recording can actually satisfy. Tier tags are derived in the same vocabulary the
        // native metadata uses so the existing gate logic applies unchanged.
        var audioQuality = track.AudioQuality ?? string.Empty;
        var tierTags = audioQuality.ToUpperInvariant() switch
        {
            "HI_RES" or "HI_RES_LOSSLESS" => new List<string> { "HIRES_LOSSLESS" },
            "LOSSLESS" => new List<string> { "LOSSLESS" },
            _ => new List<string>()
        };
        return new TidalTrack
        {
            Id = long.TryParse(track.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0,
            Title = track.Title,
            Isrc = track.Isrc ?? string.Empty,
            Duration = (int)Math.Round((track.DurationMs ?? 0) / 1000d),
            AudioQuality = audioQuality,
            AudioModes = track.AudioModes?.ToList(),
            MediaMetadata = tierTags.Count > 0 ? new TidalMediaMetadata { Tags = tierTags } : null,
            Artist = new TidalArtist { Name = artist },
            Artists = string.IsNullOrWhiteSpace(artist) ? [] : [new TidalArtist { Name = artist }],
            Album = new TidalAlbum { Title = track.Album ?? string.Empty }
        };
    }

    private static void RecordTidalRouteEvidence(
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence,
        string routeKey,
        DeezSpoTag.Integrations.Tidal.TidalCatalogLookup lookup)
    {
        if (evidence is null)
        {
            return;
        }

        // Completion is provider-declared, never inferred from the number of rows returned.
        // An authoritative total closes the route only when the native continuation chain
        // actually ended. With no total, only a paging-aware response whose next link chain
        // ended counts as exhausted. A 200/empty page with no paging metadata stays unanswered.
        var exhausted = lookup.Total.HasValue
            ? lookup.ReachedPageEnd && lookup.Total.Value <= lookup.Tracks.Count
            : lookup.PagingDisclosed && lookup.ReachedPageEnd;
        evidence.Add(lookup.IsOperationalFailure
            ? new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                routeKey, true, false, false,
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(
                    new HttpRequestException(lookup.Error ?? "Tidal catalog lookup failed", null, lookup.StatusCode)),
                (int)lookup.StatusCode,
                lookup.Error)
            : new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(routeKey, true, true, exhausted));
    }

    private static void ThrowIfCatalogLookupFailed(DeezSpoTag.Integrations.Tidal.TidalCatalogLookup lookup)
    {
        if (lookup.IsOperationalFailure)
        {
            throw new HttpRequestException(
                $"Tidal catalog lookup failed: HTTP {(int)lookup.StatusCode}{(string.IsNullOrWhiteSpace(lookup.Error) ? string.Empty : ": " + lookup.Error)}",
                null, lookup.StatusCode);
        }
    }

    private static bool NativeDetailsConflictWithCandidate(TidalTrack native, IGrouping<long, TidalTrack> group)
    {
        var candidate = group.First();
        var nativeIsrc = (native.Isrc ?? string.Empty).Replace("-", string.Empty).Trim();
        var candidateIsrc = (candidate.Isrc ?? string.Empty).Replace("-", string.Empty).Trim();
        if (nativeIsrc.Length > 0
            && candidateIsrc.Length > 0
            && !string.Equals(nativeIsrc, candidateIsrc, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return native.Duration > 0
            && candidate.Duration > 0
            && Math.Abs((long)native.Duration - candidate.Duration) > 8;
    }

    /// <summary>
    /// The v2 catalogue attributes do not carry the quality tier or audio modes (verified
    /// against the live endpoint: audioQuality/audioModes are absent from searchResults and
    /// filter[isrc] responses). The quality gate therefore reads an empty tier and rejects
    /// every candidate - even ones Tidal genuinely streams in lossless. The native details
    /// endpoint still answers with the real quality, so bounded hydration through the existing
    /// cached native-lookup path restores the tier before selection. A dead catalogue ID (404)
    /// simply stays unhydrated and keeps its search-only metadata.
    /// </summary>
    private const int CatalogQualityHydrationBatchSize = 8;

    private async Task<List<TidalTrack>> HydrateCatalogQualityAsync(
        List<TidalTrack> tracks,
        CancellationToken cancellationToken)
    {
        var needsQuality = tracks
            .Where(track => track.Id > 0 && string.IsNullOrWhiteSpace(track.AudioQuality))
            .GroupBy(static track => track.Id)
            .ToList();
        // Eight is a batch/work bound, not a permanent exclusion of every later candidate:
        // successive batches are hydrated under the caller's established deadline, so a
        // candidate beyond the first batch still earns its native tier when the deadline
        // allows it. Candidates the deadline never reach keep their unknown tier, and the
        // aborted resolution stays Failed rather than claiming absence.
        for (var offset = 0; offset < needsQuality.Count; offset += CatalogQualityHydrationBatchSize)
        {
            var batch = needsQuality
                .Skip(offset)
                .Take(CatalogQualityHydrationBatchSize)
                .ToList();
            foreach (var group in batch)
            {
                await HydrateCatalogQualityGroupAsync(group, cancellationToken);
            }
        }

        return tracks;
    }

    private async Task HydrateCatalogQualityGroupAsync(
        IGrouping<long, TidalTrack> group,
        CancellationToken cancellationToken)
    {
        TidalTrack? native;
        try
        {
            native = await TryGetTrackInfoByIdViaPublicApiAsync(group.Key, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep independently successful candidates usable while retaining why this
            // one's quality could not be established for the final resolution decision.
            foreach (var track in group)
            {
                track.CatalogQualityFailure = ex;
            }
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Tidal native quality hydration failed for track {TrackId}.", group.Key);
            }
            return;
        }

        if (native is null)
        {
            return;
        }

        // The native details must describe the same recording before their quality can
        // speak for the search candidate: a contradictory ISRC or duration means the
        // native answer belongs to a different track, and the candidate keeps its
        // unknown tier instead of borrowing a quality it never earned.
        if (NativeDetailsConflictWithCandidate(native, group))
        {
            foreach (var track in group)
            {
                track.CatalogQualityFailure = new InvalidOperationException(
                    $"Tidal native details for track {group.Key} contradict the search candidate; its quality was not borrowed.");
            }
            return;
        }

        foreach (var track in group)
        {
            if (!string.IsNullOrWhiteSpace(native.AudioQuality))
            {
                track.AudioQuality = native.AudioQuality;
                track.MediaMetadata = native.MediaMetadata ?? track.MediaMetadata;
            }
            track.AudioModes = native.AudioModes ?? track.AudioModes;
        }
    }

    private async Task<List<TidalTrack>> SearchTracksAsync(
        string query, int limit, CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        if (_catalogClient is not null)
        {
            // Official v2 catalogue with the application OAuth token. A rejected request must
            // surface as a failure, never as an empty list that looks like "no such track".
            var lookup = await _catalogClient.SearchTracksLookupAsync(query, cancellationToken);
            RecordTidalRouteEvidence(evidence, "tidal:v2-search", lookup);
            ThrowIfCatalogLookupFailed(lookup);
            var candidates = lookup.Tracks.Take(Math.Clamp(limit, 1, 100)).Select(FromCatalogTrack).ToList();
            return candidates;
        }

        return await SearchTracksViaPublicApiAsync(query, limit, cancellationToken);
    }

    private async Task<List<TidalTrack>> SearchTracksByIsrcAsync(
        string isrc, int limit, CancellationToken cancellationToken,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return new List<TidalTrack>();
        }

        if (_catalogClient is not null)
        {
            var lookup = await _catalogClient.GetTracksByIsrcLookupAsync(isrc.Trim(), cancellationToken);
            RecordTidalRouteEvidence(evidence, "tidal:v2-isrc", lookup);
            ThrowIfCatalogLookupFailed(lookup);
            var candidates = lookup.Tracks.Take(Math.Clamp(limit, 1, 100)).Select(FromCatalogTrack).ToList();
            return candidates;
        }

        var url = BuildTidalNativeApiUrl(
            "tracks",
            new Dictionary<string, string>
            {
                ["isrc"] = isrc.Trim(),
                ["limit"] = Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture),
                ["offset"] = "0"
            });
        var countryCode = await ResolveCatalogCountryAsync(cancellationToken);
        foreach (var market in EnumerateCatalogMarkets(countryCode))
        {
            var payload = await SendTidalPublicJsonOrDefaultAsync<TidalSearchResponse>(
                url, _ => { }, cancellationToken, market);
            var tracks = payload?.Items ?? [];
            if (tracks.Count > 0)
            {
                return tracks;
            }
        }
        return [];
    }

    private static long GetTrackIdFromUrl(string tidalUrl)
    {
        var match = MatchWithTimeout(tidalUrl, @"\/track\/(?<id>\d+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            throw new InvalidOperationException("Invalid Tidal URL");
        }

        if (!long.TryParse(match.Groups["id"].Value, out var trackId))
        {
            throw new InvalidOperationException("Invalid Tidal track ID");
        }

        return trackId;
    }

    private async Task<TidalTrack> GetTrackInfoByIdAsync(long trackId, CancellationToken cancellationToken)
    {
        var publicTrack = await TryGetTrackInfoByIdViaPublicApiAsync(trackId, cancellationToken);
        if (publicTrack != null)
        {
            return publicTrack;
        }

        throw new InvalidOperationException($"Tidal track not found for track ID {trackId}.");
    }

    private async Task<TidalTrack?> GetAtmosTrackInfoByIdAsync(long trackId, CancellationToken cancellationToken)
    {
        var publicTrack = await TryGetTrackInfoByIdViaPublicApiAsync(trackId, cancellationToken);
        if (publicTrack != null && HasTidalAtmosMode(publicTrack))
        {
            return publicTrack;
        }

        return publicTrack;
    }

    private async Task<List<TidalTrack>> SearchTracksViaPublicApiAsync(string query, int limit, CancellationToken cancellationToken)
    {
        // This public endpoint rejects pages larger than 50. Preserve the requested search
        // coverage by paging, rather than losing the second half of a 100-result lookup.
        const int maximumPageSize = 50;
        var requestedCount = limit > 0 ? limit : 20;
        var tracks = new List<TidalTrack>();
        for (var offset = 0; offset < requestedCount;)
        {
            var pageSize = Math.Min(maximumPageSize, requestedCount - offset);
            var url = BuildTidalPublicApiUrl("search/tracks", new Dictionary<string, string>
            {
                ["query"] = query,
                ["limit"] = pageSize.ToString(CultureInfo.InvariantCulture),
                ["offset"] = offset.ToString(CultureInfo.InvariantCulture)
            });
            var payload = await SendTidalPublicJsonOrDefaultAsync<TidalSearchResponse>(url,
                ex =>
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(ex, "Tidal public API search failed for query {Query}.",
                            DeezSpoTag.Core.Security.LogSanitizer.OneLine(query));
                    }
                }, cancellationToken);
            var page = payload?.Items ?? new List<TidalTrack>();
            tracks.AddRange(page);
            if (page.Count < pageSize) break;
            offset += pageSize;
        }
        return tracks;
    }

    private async Task<TidalTrack?> TryGetTrackInfoByIdViaPublicApiAsync(long trackId, CancellationToken cancellationToken)
    {
        var countryCode = await ResolveCatalogCountryAsync(cancellationToken);
        foreach (var market in EnumerateCatalogMarkets(countryCode))
        {
            var cacheKey = (trackId, market);
            if (TrackMetadataCache.TryGetValue(cacheKey, out var cached)
                && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                return cached.Track;
            }

            try
            {
                var track = await SendTidalPublicJsonOrDefaultAsync<TidalTrack>(
                    BuildTidalNativeApiUrl($"tracks/{trackId}"),
                    ex =>
                    {
                        if (_logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug(ex, "Tidal public API track lookup failed for track ID {TrackId}.", trackId);
                        }
                    },
                    cancellationToken, market);
                if (track is not null && track.Id == trackId)
                {
                    TrackMetadataCache[cacheKey] = new CachedTidalTrack(
                        track, DateTimeOffset.UtcNow.Add(TrackMetadataCacheLifetime));
                    return track;
                }
                // A successful malformed identity must not be treated as a regional 404.
                throw new InvalidOperationException("Tidal catalog returned an unexpected track identity.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Retry this exact ID only; access errors must not trigger market recovery.
            }
        }
        return await ResolveTrackMetadataFromPublicProvidersAsync(trackId, cancellationToken);
    }

    private async Task<TidalTrack?> ResolveTrackMetadataFromPublicProvidersAsync(
        long trackId,
        CancellationToken cancellationToken)
    {
        var providers = await _providerSource.GetRotatedProviderRecordsAsync(cancellationToken);
        foreach (var provider in providers.Where(static candidate => candidate.Capabilities?.SupportsMetadata == true))
        {
            var adapter = _publicProviderAdapters.Resolve(provider);
            if (!await adapter.IsReadyAsync(provider, cancellationToken))
            {
                continue;
            }

            var metadata = await adapter.ResolveTrackMetadataAsync(provider, trackId, cancellationToken);
            if (metadata is null || metadata.TrackId <= 0)
            {
                continue;
            }

            return new TidalTrack
            {
                Id = metadata.TrackId,
                Title = metadata.Title,
                Isrc = metadata.Isrc,
                Duration = metadata.DurationSeconds,
                AudioQuality = metadata.AudioQuality,
                Artist = new TidalArtist { Name = metadata.Artist },
                Album = new TidalAlbum { Title = metadata.Album, Cover = metadata.CoverId },
                AudioModes = metadata.AudioModes.ToList(),
                MediaMetadata = new TidalMediaMetadata { Tags = metadata.MediaTags.ToList() }
            };
        }

        return null;
    }

    private static IEnumerable<string> EnumerateCatalogMarkets(string preferredCountry)
    {
        yield return preferredCountry;
        foreach (var market in FallbackCatalogMarkets.Where(market =>
            !string.Equals(market, preferredCountry, StringComparison.Ordinal)))
        {
            yield return market;
        }
    }

    private async Task<string> ResolveCatalogCountryAsync(CancellationToken cancellationToken)
    {
        var country = (await _accessTokenProvider.GetCountryCodeAsync(cancellationToken))?.Trim().ToUpperInvariant();
        return country is { Length: 2 } && country.All(static value => value is >= 'A' and <= 'Z')
            ? country : TidalPublicCountryCode;
    }

    private sealed record TidalPublicJsonAttempt<TPayload>(TPayload? Payload, TimeSpan? RetryDelay);

    private async Task<TPayload?> SendTidalPublicJsonOrDefaultAsync<TPayload>(
        string url,
        Action<Exception> logFailure,
        CancellationToken cancellationToken,
        string? countryCode = null)
    {
        var builder = new UriBuilder(url);
        var query = System.Web.HttpUtility.ParseQueryString(builder.Query);
        query["countryCode"] = countryCode ?? await ResolveCatalogCountryAsync(cancellationToken);
        builder.Query = query.ToString();
        url = builder.Uri.AbsoluteUri;
        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= MaxProviderStageAttempts; attempt++)
        {
            try
            {
                var result = await SendTidalPublicJsonAttemptAsync<TPayload>(url, attempt, cancellationToken);
                if (result.Payload is not null)
                {
                    return result.Payload;
                }

                await Task.Delay(result.RetryDelay ?? GetProviderRetryDelay(attempt), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
            {
                lastFailure = ex;
                if (!IsTransientProviderException(ex) || attempt == MaxProviderStageAttempts)
                {
                    logFailure(ex);
                    throw new HttpRequestException($"Tidal catalog lookup failed: {ex.Message}", ex,
                        (ex as HttpRequestException)?.StatusCode);
                }

                await Task.Delay(GetProviderRetryDelay(attempt), cancellationToken);
            }
        }

        if (lastFailure is not null)
        {
            logFailure(lastFailure);
        }
        throw new HttpRequestException("Tidal catalog lookup failed after bounded retries.", lastFailure);
    }

    private async Task<TidalPublicJsonAttempt<TPayload>> SendTidalPublicJsonAttemptAsync<TPayload>(
        string url,
        int attempt,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("x-tidal-token", TidalPublicToken);
        request.Headers.TryAddWithoutValidation("Accept", JsonContentType);
        request.Headers.TryAddWithoutValidation("User-Agent", TidalPublicUserAgent);

        using var response = await _client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (!IsTransientProviderStatus(response.StatusCode) || attempt == MaxProviderStageAttempts)
            {
                throw new HttpRequestException(
                    $"Tidal catalog lookup failed: HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            }

            return new TidalPublicJsonAttempt<TPayload>(default, ResolveProviderRetryDelay(response, attempt));
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            if (attempt == MaxProviderStageAttempts)
            {
                throw new HttpRequestException("Tidal catalog lookup failed: empty response.");
            }

            return new TidalPublicJsonAttempt<TPayload>(default, GetProviderRetryDelay(attempt));
        }

        var payload = JsonSerializer.Deserialize<TPayload>(body, SerializerOptions)
            ?? throw new HttpRequestException("Tidal catalog lookup failed: null JSON response.");
        return new TidalPublicJsonAttempt<TPayload>(payload, null);
    }

    private static string BuildTidalPublicApiUrl(string path, IDictionary<string, string>? query = null)
    {
        var builder = new UriBuilder(Uri.UriSchemeHttps, TidalPublicSearchHost)
        {
            Path = $"{TidalPublicApiBasePath}/{path.TrimStart('/')}"
        };
        var allQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["countryCode"] = TidalPublicCountryCode,
            ["locale"] = TidalPublicLocale,
            ["deviceType"] = TidalPublicDeviceType
        };

        if (query != null)
        {
            foreach (var pair in query)
            {
                allQuery[pair.Key] = pair.Value;
            }
        }

        builder.Query = string.Join(
            "&",
            allQuery
                .Where(static pair => !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));

        return builder.Uri.ToString();
    }

    private static string BuildTidalNativeApiUrl(string path, IDictionary<string, string>? query = null)
    {
        var builder = new UriBuilder(Uri.UriSchemeHttps, TidalNativeApiHost)
        {
            Path = $"{TidalPublicApiBasePath}/{path.TrimStart('/')}"
        };
        var allQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["countryCode"] = TidalPublicCountryCode
        };
        if (query != null)
        {
            foreach (var pair in query)
            {
                allQuery[pair.Key] = pair.Value;
            }
        }

        builder.Query = string.Join("&", allQuery.Select(pair =>
            $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
        return builder.Uri.ToString();
    }

    private static string BuildTidalTrackListenUrl(long trackId)
    {
        return new UriBuilder(Uri.UriSchemeHttps, TidalListenHost)
        {
            Path = $"{TidalListenTrackPathPrefix}/{trackId}"
        }.Uri.ToString();
    }

    private async Task<string?> FetchManifestFromProviderAsync(
        TidalPublicProvider provider,
        long trackId,
        string quality,
        CancellationToken cancellationToken)
    {
        await ProviderResolutionGate.WaitAsync(cancellationToken);
        try
        {
            var adapter = _publicProviderAdapters.Resolve(provider);
            return await adapter.AcquireManifestAsync(
                provider,
                new TidalPublicManifestRequest(
                    trackId,
                    quality,
                    string.Equals(NormalizeTidalDownloadQuality(quality), DolbyAtmosQuality, StringComparison.OrdinalIgnoreCase)),
                cancellationToken);
        }
        finally
        {
            ProviderResolutionGate.Release();
        }
    }

    private async Task<string> SendZarzDownloadJsonAsync<TPayload>(
        TPayload payload,
        long trackId,
        CancellationToken cancellationToken)
    {
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        using var response = await ZarzSignedSessionContract.SendTicketedDownloadAsync(
            token => RequestZarzTicketAsync(trackId, token),
            (ticket, token) => SendZarzSignedRequestAsync(
                HttpMethod.Post, ZarzSignedDownloadPath, bodyBytes,
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failure = new HttpRequestException(
                BuildZarzHttpFailureMessage("Tidal Zarz provider", response, body), null, response.StatusCode);
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
            throw failure;
        }
        if (string.IsNullOrWhiteSpace(body)) throw new InvalidDataException("Tidal Zarz provider returned an empty response.");
        return body;
    }

    private async Task<string> RequestZarzTicketAsync(long trackId, CancellationToken cancellationToken)
    {
        var resourceHash = Sha256Hex(Encoding.UTF8.GetBytes($"tid:track:{trackId.ToString(CultureInfo.InvariantCulture).ToLowerInvariant()}"));
        var payload = new
        {
            capability = "download_ticket",
            provider = "tid",
            resource_hash = resourceHash
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        var body = await ExecuteProviderJsonStageWithRetryAsync(
            "Tidal Zarz ticket provider",
            token => SendZarzSignedRequestAsync(
                HttpMethod.Post,
                ZarzTicketsPath,
                bodyBytes,
                null,
                token),
            cancellationToken);

        try
        {
            var ticket = JsonSerializer.Deserialize<ZarzTicketResponse>(body, SerializerOptions);
            var value = !string.IsNullOrWhiteSpace(ticket?.TicketId) ? ticket.TicketId : ticket?.Ticket;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Tidal Zarz ticket provider returned invalid JSON.", ex);
        }

        throw new InvalidOperationException("Tidal Zarz ticket provider did not return a ticket.");
    }

    private static async Task<string> ExecuteProviderJsonStageWithRetryAsync(
        string stage,
        Func<CancellationToken, Task<HttpResponseMessage>> requestFactory,
        CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= MaxProviderStageAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await requestFactory(cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body))
                {
                    return body;
                }

                Exception failure = response.IsSuccessStatusCode
                    ? new InvalidDataException($"{stage} returned an empty response.")
                    : new HttpRequestException(
                        BuildZarzHttpFailureMessage(stage, response, body),
                        null,
                        response.StatusCode);
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
                if ((!response.IsSuccessStatusCode && !IsTransientProviderStatus(response.StatusCode))
                    || attempt == MaxProviderStageAttempts)
                {
                    throw failure;
                }

                lastFailure = failure;
                await Task.Delay(ResolveProviderRetryDelay(response, attempt), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientProviderException(ex) && attempt < MaxProviderStageAttempts)
            {
                lastFailure = ex;
                await Task.Delay(GetProviderRetryDelay(attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"{stage} failed after {MaxProviderStageAttempts} attempts.",
            lastFailure);
    }

    private async Task<string> FetchProviderTextWithRetryAsync(
        string url,
        string stage,
        CancellationToken cancellationToken)
    {
        return await ExecuteProviderJsonStageWithRetryAsync(
            stage,
            token => _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token),
            cancellationToken);
    }

    private async Task<HttpResponseMessage> SendZarzSignedRequestAsync(
        HttpMethod method,
        string path,
        byte[]? bodyBytes,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken,
        bool allowSessionRetry = true,
        bool allowSessionRefresh = true)
    {
        var session = await _zarzSessions.EnsureSessionAsync(
            TidalSource,
            BootstrapZarzSignedSessionAsync,
            allowSessionRefresh ? RefreshZarzSignedSessionAsync : null,
            cancellationToken);
        var uri = BuildZarzSignedUri(path);
        var bytes = bodyBytes ?? Array.Empty<byte>();
        var timestamp = DateTimeOffset.UtcNow;
        var timestampValue = timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var nonce = RandomHex(12);
        var bodyHash = Sha256Hex(bytes);
        var window = timestamp.ToUnixTimeSeconds() / ZarzTimeWindowSeconds;
        var rollingInput = $"{window}:{session.SessionId}";
        var rollingKey = Base64UrlNoPadding(HmacSha256(Encoding.UTF8.GetBytes(session.SessionSecret), Encoding.UTF8.GetBytes(rollingInput)));
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var signingInput = string.Join(
            "\n",
            ZarzSchemeLabel,
            method.Method.ToUpperInvariant(),
            "/" + escapedPath.TrimStart('/'),
            string.Empty,
            bodyHash,
            timestampValue,
            nonce,
            session.SessionId,
            ZarzAppVersion,
            ZarzPlatform);
        var signature = Base64UrlNoPadding(HmacSha256(Encoding.UTF8.GetBytes(rollingKey), Encoding.UTF8.GetBytes(signingInput)));

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Accept", JsonContentType);
        request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{ZarzAppVersion}");
        request.Headers.TryAddWithoutValidation("X-Zarz-Session", session.SessionId);
        request.Headers.TryAddWithoutValidation("X-Zarz-Timestamp", timestampValue);
        request.Headers.TryAddWithoutValidation("X-Zarz-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-Zarz-Body-SHA256", bodyHash);
        request.Headers.TryAddWithoutValidation("X-Zarz-Signature", signature);
        request.Headers.TryAddWithoutValidation("X-Zarz-App-Version", ZarzAppVersion);
        request.Headers.TryAddWithoutValidation("X-Zarz-Platform", ZarzPlatform);
        if (extraHeaders != null)
        {
            foreach (var header in extraHeaders)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (bytes.Length > 0)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(JsonContentType);
        }

        var response = await _client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var disposition = await _zarzSessions.ProcessResponseAsync(
                TidalSource, session, response.StatusCode, responseBody, cancellationToken);
            if (allowSessionRetry && disposition is (ZarzResponseDisposition.SessionInvalid or ZarzResponseDisposition.RetryWithCurrentSession))
            {
                response.Dispose();
                return await SendZarzSignedRequestAsync(
                    method,
                    path,
                    bodyBytes,
                    extraHeaders,
                    cancellationToken,
                    allowSessionRetry: false,
                    allowSessionRefresh: allowSessionRefresh);
            }
            if (disposition == ZarzResponseDisposition.VerificationRequired)
            {
                response.Dispose();
                throw new InvalidOperationException("Tidal public download verification is required.");
            }
            if (disposition == ZarzResponseDisposition.SessionInvalid)
            {
                response.Dispose();
                throw new InvalidOperationException("Tidal public download session is invalid and must be renewed.");
            }
        }

        return response;
    }

    public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken)
        => _zarzSessions.HasUsableSessionAsync(TidalSource, cancellationToken);

    public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken)
        => _zarzSessions.PeekUsableSessionAsync(TidalSource, cancellationToken);

    public Task<string?> BeginPublicDownloadVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null)
        => _zarzSessions.BeginVerificationAsync(
            TidalSource,
            (current, token) => BootstrapZarzSignedSessionAsync(current, publicAppBaseUrl, token),
            cancellationToken);

    public async Task CompletePublicDownloadVerificationAsync(
        string grant,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(grant))
        {
            throw new InvalidOperationException("Tidal public download verification grant is missing.");
        }

        await _zarzSessions.CompleteVerificationAsync(
            TidalSource,
            grant.Trim(),
            async (record, verificationGrant, token) =>
            {
                if (string.IsNullOrWhiteSpace(record.InstallId))
                {
                    throw new InvalidOperationException("Tidal public download install identity is missing.");
                }

                var body = await ZarzSignedSessionContract.ExchangeGrantAsync(
                    _client,
                    BuildZarzSignedUri(ZarzExchangePath),
                    $"SpotiFLAC-Mobile/{ZarzAppVersion}",
                    verificationGrant,
                    record.InstallId,
                    ZarzAppVersion,
                    token);
                var exchanged = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
                return new ZarzSignedSession
                {
                    InstallId = record.InstallId,
                    SessionId = exchanged?.SessionId ?? string.Empty,
                    SessionSecret = exchanged?.SessionSecret ?? string.Empty,
                    ExpiresAt = exchanged?.ExpiresAt
                };
            },
            cancellationToken);
    }

    private Task<ZarzSessionBootstrapResult> BootstrapZarzSignedSessionAsync(
        ZarzSignedSession? current,
        CancellationToken cancellationToken)
        => BootstrapZarzSignedSessionAsync(current, publicAppBaseUrl: null, cancellationToken);

    private async Task<ZarzSessionBootstrapResult> BootstrapZarzSignedSessionAsync(
        ZarzSignedSession? current,
        string? publicAppBaseUrl,
        CancellationToken cancellationToken)
    {
        var installId = string.IsNullOrWhiteSpace(current?.InstallId)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
            : current.InstallId;
        var builder = new UriBuilder(BuildZarzSignedUri(ZarzBootstrapPath))
        {
            Query = ZarzSignedSessionContract.BuildBootstrapQuery(installId, ZarzAppVersion)
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        request.Headers.TryAddWithoutValidation("Accept", JsonContentType);
        request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{ZarzAppVersion}");
        using var response = await _client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var rateLimit = ZarzSessionRateLimitException.TryCreate(
                "Tidal Zarz bootstrap",
                response.StatusCode,
                body,
                response);
            if (rateLimit is not null)
            {
                throw rateLimit;
            }

            throw new InvalidOperationException(BuildZarzHttpFailureMessage("Tidal Zarz bootstrap", response, body));
        }

        var payload = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        var session = new ZarzSignedSession
        {
            InstallId = installId,
            SessionId = payload?.SessionId ?? string.Empty,
            SessionSecret = payload?.SessionSecret ?? string.Empty,
            ExpiresAt = payload?.ExpiresAt
        };
        var verificationUrl = ZarzSignedSessionContract.ResolveVerificationUrl(
            payload?.AuthUrl,
            payload?.ChallengeUrl,
            payload?.ChallengeId,
            ZarzSignedBaseUri.ToString(),
            ZarzChallengePath,
            installId,
            publicAppBaseUrl);

        if (!session.IsUsable && string.IsNullOrWhiteSpace(verificationUrl))
        {
            throw new InvalidOperationException("Tidal Zarz bootstrap did not return a verification challenge.");
        }
        return new(session, string.IsNullOrWhiteSpace(verificationUrl) ? null : verificationUrl);
    }

    private async Task<ZarzSignedSession> RefreshZarzSignedSessionAsync(
        ZarzSignedSession current,
        CancellationToken cancellationToken)
    {
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new { install_id = current.InstallId });
        using var response = await SendZarzSignedRequestAsync(
            HttpMethod.Post,
            ZarzRefreshPath,
            bodyBytes,
            null,
            cancellationToken,
            allowSessionRetry: false,
            allowSessionRefresh: false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildZarzHttpFailureMessage("Tidal Zarz session refresh", response, body));
        }

        var refreshed = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        return new ZarzSignedSession
        {
            InstallId = current.InstallId,
            SessionId = string.IsNullOrWhiteSpace(refreshed?.SessionId) ? current.SessionId : refreshed.SessionId,
            SessionSecret = string.IsNullOrWhiteSpace(refreshed?.SessionSecret) ? current.SessionSecret : refreshed.SessionSecret,
            ExpiresAt = refreshed?.ExpiresAt ?? current.ExpiresAt
        };
    }

    private static Uri BuildZarzSignedUri(string path)
        => new(ZarzSignedBaseUri, path.TrimStart('/'));

    private static string Sha256Hex(byte[] value)
    {
        var hash = SHA256.HashData(value);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static byte[] HmacSha256(byte[] key, byte[] value)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(value);
    }

    private static string Base64UrlNoPadding(byte[] value)
        => Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string RandomHex(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private async Task DownloadFileAsync(string url, string outputPath, Func<double, double, Task>? progressCallback, CancellationToken cancellationToken)
    {
        try { await DownloadStreamHelper.DownloadFileAsync(_client, url, outputPath, progressCallback, cancellationToken); }
        catch (InvalidDataException ex) when (ex.Message == "Audio server returned an empty file.")
        {
            throw new InvalidDataException("Tidal audio asset download produced a zero-byte file.", ex);
        }
    }

    private static async Task EnsureFinalDestinationAllowedAsync(
        TidalDownloadRequest request,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var decision = await DownloadDedupeService.CheckFinalDestinationAsync(
            DownloadDedupeService.FromEngineDownloadRequest(request, outputPath),
            cancellationToken);
        if (!decision.Allowed)
        {
            throw new TidalExistingFinalDestinationException(
                outputPath,
                decision.Message ?? "Tidal final destination rejected by dedupe.");
        }
    }

    private async Task DownloadValidatedFileAsync(
        IReadOnlyList<string> candidateUrls,
        string outputPath,
        TidalCandidateDownloadOptions options)
    {
        List<string>? mismatchSummaries = null;
        for (var index = 0; index < candidateUrls.Count; index++)
        {
            var candidateUrl = candidateUrls[index];
            var candidateOutputPath = DownloadFileUtilities.BuildFormatPreservingStagingPath(
                outputPath,
                $"candidate-{index + 1}.part");
            try
            {
                EnsureTidalManifestMatchesRequestedQuality(candidateUrl, options.RequestedQuality, options.PreserveManifestAudio);
                await DownloadManifestCandidateAsync(candidateUrl, candidateOutputPath, options.PreserveManifestAudio, options.ProgressCallback, options.CancellationToken, options.SourceIdentity);
                if (IsDownloadedCandidateAcceptable(candidateOutputPath, options.ExpectedDurationSeconds, options.PreserveManifestAudio, out var actualDurationSeconds))
                {
                    IOFile.Move(candidateOutputPath, outputPath, overwrite: false);
                    return;
                }

                mismatchSummaries ??= new List<string>();
                mismatchSummaries.Add($"{actualDurationSeconds:F1}s");
                _logger.LogWarning(
                    "Rejected Tidal download candidate for {Output}: expected about {ExpectedDuration}s, got {ActualDuration:F1}s.",
                    outputPath,
                    options.ExpectedDurationSeconds,
                    actualDurationSeconds);
                DeleteCandidateArtifacts(candidateOutputPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DeleteCandidateArtifacts(candidateOutputPath);
                throw;
            }
            finally
            {
                DeleteCandidateArtifacts(candidateOutputPath);
            }
        }

        if (mismatchSummaries?.Count > 0)
        {
            throw new InvalidOperationException(
                $"Tidal download candidates resolved to the wrong duration. Expected about {options.ExpectedDurationSeconds}s, got {string.Join(", ", mismatchSummaries)}.");
        }

        throw new InvalidOperationException("Tidal download failed before any audio candidate completed.");
    }

    private async Task DownloadManifestCandidateAsync(
        string candidateUrl,
        string candidateOutputPath,
        bool preserveManifestAudio,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken, string? sourceIdentity = null)
    {
        if (candidateUrl.StartsWith(ManifestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await DownloadFromManifestAsync(candidateUrl, candidateOutputPath, preserveManifestAudio, progressCallback, cancellationToken, sourceIdentity);
            return;
        }

        if (preserveManifestAudio)
        {
            throw new InvalidOperationException("Tidal Atmos download requires an Atmos manifest; direct stereo assets are not accepted.");
        }

        await DownloadFileAsync(candidateUrl, candidateOutputPath, progressCallback, cancellationToken);
    }

    private static void DeleteCandidateArtifacts(string candidateOutputPath)
    {
        DownloadFileUtilities.TryDeleteFile(candidateOutputPath);
        if (!IOFile.Exists(candidateOutputPath + RetainedAudioSuffix + RetainedIdentitySuffix))
            DownloadFileUtilities.TryDeleteFile(candidateOutputPath + RetainedAudioSuffix);

        var preservedSourcePath = Path.ChangeExtension(candidateOutputPath, ".m4a");
        if (!string.Equals(preservedSourcePath, candidateOutputPath, StringComparison.OrdinalIgnoreCase))
        {
            DownloadFileUtilities.TryDeleteFile(preservedSourcePath);
        }
    }

    private async Task DownloadFromManifestAsync(
        string manifestB64,
        string outputPath,
        bool preserveManifestAudio,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken, string? sourceIdentity = null)
    {
        var manifest = ParseManifest(manifestB64);
        if (preserveManifestAudio && !IsAtmosManifest(manifest))
        {
            throw new InvalidOperationException("Tidal Atmos manifest validation failed; provider returned a non-Atmos asset.");
        }

        var (directUrl, initUrl, mediaUrls, mimeType) = manifest;
        if (!string.IsNullOrWhiteSpace(directUrl))
        {
            if (preserveManifestAudio || IsLikelyFlacMimeType(mimeType) || string.IsNullOrWhiteSpace(mimeType))
            {
                await DownloadFileAsync(directUrl, outputPath, progressCallback, cancellationToken);
                return;
            }

            var directTempPath = outputPath + RetainedAudioSuffix;
            await DownloadFileAsync(directUrl, directTempPath, progressCallback, cancellationToken);
            if (sourceIdentity != null) await IOFile.WriteAllTextAsync(directTempPath + RetainedIdentitySuffix, sourceIdentity, cancellationToken);
            await ConvertRetainedSourceAsync(directTempPath, outputPath, cancellationToken);
            DownloadFileUtilities.TryDeleteFile(directTempPath + RetainedIdentitySuffix);
            return;
        }

        if (string.IsNullOrWhiteSpace(initUrl) || mediaUrls.Count == 0)
        {
            throw new InvalidOperationException("Invalid manifest");
        }

        var tempPath = preserveManifestAudio ? outputPath : outputPath + RetainedAudioSuffix;
        await DownloadSegmentsAsync(
            [initUrl, .. mediaUrls],
            tempPath,
            progressCallback,
            cancellationToken);
        if (preserveManifestAudio)
        {
            return;
        }

        if (sourceIdentity != null) await IOFile.WriteAllTextAsync(tempPath + RetainedIdentitySuffix, sourceIdentity, cancellationToken);
        await ConvertRetainedSourceAsync(tempPath, outputPath, cancellationToken);
        DownloadFileUtilities.TryDeleteFile(tempPath + RetainedIdentitySuffix);
    }

    private async Task DownloadSegmentsAsync(
        IReadOnlyList<string> segmentUrls,
        string combinedOutputPath,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (segmentUrls.Count == 0)
        {
            throw new InvalidOperationException("Tidal DASH manifest contains no segments.");
        }

        var segmentDirectory = combinedOutputPath + ".segments";
        var fingerprint = Sha256Hex(Encoding.UTF8.GetBytes(string.Join("\n", segmentUrls)));
        var checkpointPath = Path.Join(segmentDirectory, "manifest.sha256");
        if (Directory.Exists(segmentDirectory)
            && (!IOFile.Exists(checkpointPath)
                || await IOFile.ReadAllTextAsync(checkpointPath, cancellationToken) != fingerprint))
            Directory.Delete(segmentDirectory, recursive: true);
        Directory.CreateDirectory(segmentDirectory);
        await IOFile.WriteAllTextAsync(checkpointPath, fingerprint, cancellationToken);
        var segmentPaths = Enumerable.Range(0, segmentUrls.Count)
            .Select(index => Path.Join(segmentDirectory, $"{index:D8}.segment"))
            .ToArray();
        var completed = 0;
        var merged = false;
        using var progressGate = new SemaphoreSlim(1, 1);

        try
        {
            if (progressCallback != null)
            {
                await progressCallback(0, 0);
            }

            await Parallel.ForEachAsync(
                Enumerable.Range(0, segmentUrls.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxConcurrentSegmentDownloads,
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    if (!IOFile.Exists(segmentPaths[index]) || new FileInfo(segmentPaths[index]).Length == 0)
                        await DownloadSegmentToFileWithRetryAsync(
                            segmentUrls[index], segmentPaths[index], token);

                    var finished = Interlocked.Increment(ref completed);
                    if (progressCallback == null)
                    {
                        return;
                    }

                    await progressGate.WaitAsync(token);
                    try
                    {
                        await progressCallback(finished * 100d / segmentUrls.Count, 0);
                    }
                    finally
                    {
                        progressGate.Release();
                    }
                });

            await MergeSegmentsInOrderAsync(segmentPaths, combinedOutputPath, cancellationToken);
            merged = true;
        }
        finally
        {
            DownloadFileUtilities.TryDeleteFile(combinedOutputPath + ".partial");
            try
            {
                if (merged && Directory.Exists(segmentDirectory))
                {
                    Directory.Delete(segmentDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to clean Tidal segment directory {SegmentDirectory}.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(segmentDirectory));
            }
        }
    }

    private Task DownloadSegmentToFileWithRetryAsync(
        string url, string segmentPath, CancellationToken cancellationToken)
        => DownloadStreamHelper.DownloadFileAsync(_client, url, segmentPath, null, cancellationToken);

    private static Task MergeSegmentsInOrderAsync(
        IReadOnlyList<string> segmentPaths,
        string outputPath,
        CancellationToken cancellationToken)
        => SegmentFileAssembler.MergeSegmentsAsync(
            segmentPaths, outputPath, "A required Tidal DASH segment is missing or empty.",
            emptyOutputMessage: null, cancellationToken);

    private static bool IsTransientSegmentStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static bool IsTransientProviderStatus(HttpStatusCode statusCode)
        => IsTransientSegmentStatus(statusCode);

    private static bool IsTransientProviderException(Exception exception)
        => exception is HttpRequestException requestException
               && (!requestException.StatusCode.HasValue
                   || IsTransientProviderStatus(requestException.StatusCode.Value))
           || exception is IOException
           || exception is InvalidDataException
           || exception is TaskCanceledException;

    private static TimeSpan ResolveProviderRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
        return delay is { } requested && requested > TimeSpan.Zero
            ? requested
            : GetProviderRetryDelay(attempt);
    }

    private static TimeSpan GetProviderRetryDelay(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(4000, 250 * Math.Pow(2, Math.Max(0, attempt - 1))));

    private static TidalManifestInfo ParseManifest(string manifestPayload)
    {
        var manifestStr = TryDecodeManifest(manifestPayload);
        if (TryParseBtsManifest(manifestStr, out var btsManifest))
        {
            return btsManifest with { RawText = manifestStr };
        }

        if (TryParseDashTemplate(manifestStr, out var initUrl, out var mediaTemplate, out var startNumber, out var segmentCount, out var dashMimeType, out var dashCodecs))
        {
            return new TidalManifestInfo(
                string.Empty,
                initUrl,
                BuildDashMediaUrls(mediaTemplate, startNumber, segmentCount),
                dashMimeType,
                dashCodecs,
                manifestStr);
        }

        return ParseDashFallbackManifest(manifestStr);
    }

    private static bool TryParseBtsManifest(
        string manifestStr,
        out TidalManifestInfo manifest)
    {
        manifest = TidalManifestInfo.Empty;
        if (!manifestStr.StartsWith('{'))
        {
            return false;
        }

        var bts = JsonSerializer.Deserialize<TidalBtsManifest>(manifestStr, SerializerOptions);
        if (bts?.Urls == null || bts.Urls.Count == 0)
        {
            throw new InvalidOperationException("No URLs in manifest");
        }

        manifest = new TidalManifestInfo(
            bts.Urls[0],
            string.Empty,
            new List<string>(),
            bts.MimeType ?? string.Empty,
            bts.Codecs ?? string.Empty,
            manifestStr);
        return true;
    }

    private static List<string> BuildDashMediaUrls(string mediaTemplate, int startNumber, int segmentCount)
    {
        var mediaUrls = new List<string>(segmentCount);
        for (var i = 0; i < segmentCount; i++)
        {
            var segmentNumber = startNumber + i;
            mediaUrls.Add(ReplaceNumberPlaceholder(mediaTemplate, segmentNumber));
        }

        return mediaUrls;
    }

    private static TidalManifestInfo ParseDashFallbackManifest(string manifestStr)
    {
        var initRe = MatchWithTimeout(manifestStr, "initialization=\"([^\"]+)\"");
        var mediaRe = MatchWithTimeout(manifestStr, "media=\"([^\"]+)\"");
        var initFallback = initRe.Success ? DecodeXmlUrl(initRe.Groups[1].Value) : "";
        var mediaFallback = mediaRe.Success ? DecodeXmlUrl(mediaRe.Groups[1].Value) : "";
        if (string.IsNullOrWhiteSpace(initFallback) || string.IsNullOrWhiteSpace(mediaFallback))
        {
            throw new InvalidOperationException("Invalid DASH manifest");
        }

        var countFallback = CountFallbackSegments(manifestStr);
        var mediaUrlsFallback = new List<string>(countFallback);
        for (var i = 0; i < countFallback; i++)
        {
            mediaUrlsFallback.Add(ReplaceNumberPlaceholder(mediaFallback, i + 1));
        }

        return new TidalManifestInfo(
            string.Empty,
            initFallback,
            mediaUrlsFallback,
            ExtractDashMimeType(manifestStr),
            ExtractDashCodecs(manifestStr),
            manifestStr);
    }

    private static int CountFallbackSegments(string manifestStr)
    {
        var count = 0;
        var segmentTags = MatchesWithTimeout(manifestStr, "<S\\b[^>]*>", RegexOptions.IgnoreCase);
        foreach (Match tag in segmentTags)
        {
            if (!tag.Success)
            {
                continue;
            }

            var repeatMatch = MatchWithTimeout(tag.Value, "\\br=\"(-?\\d+)\"", RegexOptions.IgnoreCase);
            var repeat = repeatMatch.Success && int.TryParse(repeatMatch.Groups[1].Value, out var parsedRepeat)
                ? Math.Max(0, parsedRepeat)
                : 0;
            count += repeat + 1;
        }

        return count <= 0 ? 1 : count;
    }

    private static bool TryParseDashTemplate(
        string manifestXml,
        out string initUrl,
        out string mediaTemplate,
        out int startNumber,
        out int segmentCount,
        out string mimeType,
        out string codecs)
    {
        initUrl = string.Empty;
        mediaTemplate = string.Empty;
        startNumber = 1;
        segmentCount = 0;
        mimeType = string.Empty;
        codecs = string.Empty;

        try
        {
            var doc = new XmlDocument
            {
                XmlResolver = null
            };
            doc.LoadXml(manifestXml);

            var (selectedTemplate, selectedMime, selectedCodecs) = SelectBestAudioSegmentTemplate(doc);

            if (selectedTemplate == null)
            {
                selectedTemplate = doc.SelectSingleNode("//*[local-name()='SegmentTemplate']");
            }

            if (selectedTemplate == null)
            {
                return false;
            }

            (initUrl, mediaTemplate, startNumber, segmentCount, mimeType, codecs) = BuildDashTemplateMetadata(
                selectedTemplate,
                selectedMime,
                selectedCodecs,
                manifestXml);
            return !string.IsNullOrWhiteSpace(initUrl) && !string.IsNullOrWhiteSpace(mediaTemplate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static (XmlNode? Template, string? MimeType, string? Codecs) SelectBestAudioSegmentTemplate(XmlDocument doc)
    {
        var selection = new DashTemplateSelection(null, int.MinValue, null, null);
        var adaptationSets = doc.SelectNodes("//*[local-name()='AdaptationSet']");
        if (adaptationSets == null)
        {
            return (null, null, null);
        }

        foreach (XmlNode adaptationSet in adaptationSets)
        {
            selection = TrySelectAudioTemplateFromAdaptationSet(adaptationSet, selection);
        }

        return (selection.Template, selection.MimeType, selection.Codecs);
    }

    private static DashTemplateSelection TrySelectAudioTemplateFromAdaptationSet(
        XmlNode adaptationSet,
        DashTemplateSelection selection)
    {
        var adaptationMime = adaptationSet.Attributes?["mimeType"]?.Value ?? string.Empty;
        var adaptationContentType = adaptationSet.Attributes?["contentType"]?.Value ?? string.Empty;
        var adaptationLooksAudio = adaptationContentType.Equals(AudioKeyword, StringComparison.OrdinalIgnoreCase)
                                   || adaptationMime.Contains(AudioKeyword, StringComparison.OrdinalIgnoreCase);

        var representations = adaptationSet.SelectNodes("./*[local-name()='Representation']");
        if (representations != null)
        {
            foreach (XmlNode representation in representations)
            {
                selection = TrySelectAudioRepresentationTemplate(
                    representation,
                    adaptationMime,
                    adaptationLooksAudio,
                    selection);
            }
        }

        if (selection.Template != null || !adaptationLooksAudio)
        {
            return selection;
        }

        var adaptationTemplate = adaptationSet.SelectSingleNode("./*[local-name()='SegmentTemplate']");
        if (adaptationTemplate == null)
        {
            return selection;
        }

        return new DashTemplateSelection(adaptationTemplate, 0, adaptationMime, string.Empty);
    }

    private static DashTemplateSelection TrySelectAudioRepresentationTemplate(
        XmlNode representation,
        string adaptationMime,
        bool adaptationLooksAudio,
        DashTemplateSelection selection)
    {
        var templateNode = representation.SelectSingleNode("./*[local-name()='SegmentTemplate']");
        if (templateNode == null)
        {
            return selection;
        }

        var representationMime = representation.Attributes?["mimeType"]?.Value;
        var representationCodecs = representation.Attributes?["codecs"]?.Value;
        var mimeCandidate = !string.IsNullOrWhiteSpace(representationMime)
            ? representationMime
            : adaptationMime;
        var representationLooksAudio = adaptationLooksAudio
            || (!string.IsNullOrWhiteSpace(mimeCandidate)
                && mimeCandidate.Contains(AudioKeyword, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(representationCodecs)
                && IsAudioCodec(representationCodecs));
        if (!representationLooksAudio)
        {
            return selection;
        }

        var bandwidth = ParseIntAttribute(representation.Attributes?["bandwidth"]?.Value, 0);
        if (selection.Template != null && bandwidth <= selection.Bandwidth)
        {
            return selection;
        }

        return new DashTemplateSelection(templateNode, bandwidth, mimeCandidate, representationCodecs);
    }

    private readonly record struct DashTemplateSelection(XmlNode? Template, int Bandwidth, string? MimeType, string? Codecs);

    private static (string InitUrl, string MediaTemplate, int StartNumber, int SegmentCount, string MimeType, string Codecs) BuildDashTemplateMetadata(
        XmlNode selectedTemplate,
        string? selectedMime,
        string? selectedCodecs,
        string manifestXml)
    {
        var initUrl = DecodeXmlUrl(selectedTemplate.Attributes?["initialization"]?.Value ?? string.Empty);
        var mediaTemplate = DecodeXmlUrl(selectedTemplate.Attributes?["media"]?.Value ?? string.Empty);
        var startNumber = ParseIntAttribute(selectedTemplate.Attributes?["startNumber"]?.Value, 1);
        if (startNumber <= 0)
        {
            startNumber = 1;
        }

        var segmentCount = CountDashSegments(selectedTemplate);
        if (segmentCount <= 0 && selectedTemplate.ParentNode != null)
        {
            segmentCount = CountDashSegments(selectedTemplate.ParentNode);
        }

        if (segmentCount <= 0)
        {
            segmentCount = 1;
        }

        var mimeType = !string.IsNullOrWhiteSpace(selectedMime)
            ? selectedMime
            : ExtractDashMimeType(manifestXml);

        var codecs = !string.IsNullOrWhiteSpace(selectedCodecs)
            ? selectedCodecs
            : ExtractDashCodecs(manifestXml);

        return (initUrl, mediaTemplate, startNumber, segmentCount, mimeType, codecs);
    }

    private static int CountDashSegments(XmlNode node)
    {
        var timeline = node.SelectSingleNode("./*[local-name()='SegmentTimeline']");
        if (timeline == null)
        {
            return 0;
        }

        var count = 0;
        var segments = timeline.SelectNodes("./*[local-name()='S']");
        if (segments == null || segments.Count == 0)
        {
            return 0;
        }

        foreach (XmlNode segment in segments)
        {
            var repeat = ParseIntAttribute(segment.Attributes?["r"]?.Value, 0);
            if (repeat < 0)
            {
                repeat = 0;
            }

            count += repeat + 1;
        }

        return count;
    }

    private static int ParseIntAttribute(string? rawValue, int fallback)
    {
        return int.TryParse(rawValue, out var parsed) ? parsed : fallback;
    }

    private static string DecodeXmlUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase).Trim();
    }

    private static string ReplaceNumberPlaceholder(string template, int number)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return template;
        }

        if (template.Contains("$Number$", StringComparison.OrdinalIgnoreCase))
        {
            return template.Replace("$Number$", number.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        var paddedMatch = MatchWithTimeout(template, "\\$Number%0(?<width>\\d+)d\\$", RegexOptions.IgnoreCase);
        if (paddedMatch.Success && int.TryParse(paddedMatch.Groups["width"].Value, out var width) && width > 0)
        {
            var padded = number.ToString().PadLeft(width, '0');
            return template.Replace(paddedMatch.Value, padded, StringComparison.OrdinalIgnoreCase);
        }

        return template;
    }

    private static string ExtractDashMimeType(string manifestXml)
    {
        if (string.IsNullOrWhiteSpace(manifestXml))
        {
            return string.Empty;
        }

        var mimeMatches = MatchesWithTimeout(manifestXml, "mimeType=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        var audioCandidate = mimeMatches
            .Select(static match => match.Groups.Count > 1 ? match.Groups[1].Value : string.Empty)
            .FirstOrDefault(candidate => candidate.Contains(AudioKeyword, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(audioCandidate))
        {
            return audioCandidate;
        }

        return mimeMatches.Count > 0 && mimeMatches[0].Groups.Count > 1
            ? mimeMatches[0].Groups[1].Value
            : string.Empty;
    }

    private static string ExtractDashCodecs(string manifestXml)
    {
        if (string.IsNullOrWhiteSpace(manifestXml))
        {
            return string.Empty;
        }

        var codecMatches = MatchesWithTimeout(manifestXml, "codecs=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        return codecMatches.Count > 0 && codecMatches[0].Groups.Count > 1
            ? codecMatches[0].Groups[1].Value
            : string.Empty;
    }

    private static bool IsAudioCodec(string codec)
    {
        return codec.Contains("flac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("ec-3", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("eac3", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("mp4a", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyFlacMimeType(string mimeType)
    {
        return !string.IsNullOrWhiteSpace(mimeType)
            && mimeType.Contains("flac", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTidalAtmosRequest(TidalDownloadRequest request)
    {
        return string.Equals(NormalizeTidalDownloadQuality(request.Quality), DolbyAtmosQuality, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAtmosManifest(TidalManifestInfo manifest)
    {
        // MimeType/Codecs alone are NOT sufficient: a live-captured genuine Tidal Atmos DASH
        // manifest (track 360943742, 2026-08-07) carries mimeType="audio/mp4" and codecs="ec-3"
        // -- neither contains an Atmos signal. The actual indicator on that manifest is the
        // Representation's id="EAC3_JOC" attribute, which only shows up when scanning the raw
        // manifest text. So RawText still has to be scanned -- but not verbatim: its
        // CDN-signed segment/init URLs embed long, effectively-random signing tokens that can
        // coincidentally contain "joc" as a substring, which previously misclassified a
        // genuinely stereo manifest as Atmos (see regression test
        // TidalManifestGate_IgnoresAtmosLookingSubstringInsideCdnSignedSegmentToken). Redact
        // those URLs before scanning so structural signals (id="EAC3_JOC",
        // <SupplementalProperty .../>, etc.) still match while opaque tokens cannot.
        return ContainsAtmosSignal(manifest.MimeType)
            || ContainsAtmosSignal(manifest.Codecs)
            || ContainsAtmosSignal(RedactDashManifestUrls(manifest.RawText));
    }

    private static string? RedactDashManifestUrls(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return rawText;
        }

        // Strips the value out of the two DASH attributes (and the BTS JSON "urls" array) known
        // to carry CDN-signed segment/init URLs, leaving the rest of the manifest's structural
        // markup intact for signal scanning.
        var redacted = ReplaceWithTimeout(rawText, "(initialization|media|sourceURL)=\"[^\"]*\"", "$1=\"\"", RegexOptions.IgnoreCase);
        return ReplaceWithTimeout(redacted, "\"urls\"\\s*:\\s*\\[[^\\]]*\\]", "\"urls\":[]", RegexOptions.IgnoreCase);
    }

    private static string ReplaceWithTimeout(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
        => Regex.Replace(input, pattern, replacement, options, RegexTimeout);

    private static bool ContainsAtmosSignal(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && (value.Contains("EAC3_JOC", StringComparison.OrdinalIgnoreCase)
                || value.Contains(DolbyAtmosQuality, StringComparison.OrdinalIgnoreCase)
                || value.Contains("ATMOS", StringComparison.OrdinalIgnoreCase)
                || value.Contains("JOC", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDownloadedCandidateAcceptable(
        string filePath,
        int expectedDurationSeconds,
        bool preserveManifestAudio,
        out double actualDurationSeconds)
    {
        return preserveManifestAudio
            ? IsAtmosDurationAcceptable(filePath, expectedDurationSeconds, out actualDurationSeconds)
            : IsDurationAcceptable(filePath, expectedDurationSeconds, out actualDurationSeconds);
    }

    private static bool IsDurationAcceptable(string filePath, int expectedDurationSeconds, out double actualDurationSeconds)
    {
        actualDurationSeconds = 0;
        if (!IOFile.Exists(filePath))
        {
            return false;
        }

        var validation = AudioDurationGuard.ValidateAgainstPreview(filePath, expectedDurationSeconds);
        return validation.Success;
    }

    private static bool IsAtmosDurationAcceptable(string filePath, int expectedDurationSeconds, out double actualDurationSeconds)
    {
        actualDurationSeconds = 0;
        if (!IOFile.Exists(filePath) || new FileInfo(filePath).Length == 0)
        {
            return false;
        }

        if (!TryReadFfprobeAtmosAudio(filePath, out actualDurationSeconds))
        {
            return false;
        }

        return expectedDurationSeconds <= 0
            || AudioDurationGuard.IsExpectedDurationAcceptable(actualDurationSeconds, expectedDurationSeconds);
    }

    private static bool TryReadFfprobeAtmosAudio(string filePath, out double durationSeconds)
    {
        durationSeconds = 0;
        var ffprobePath = ResolveFfprobePath();
        if (string.IsNullOrWhiteSpace(ffprobePath))
        {
            return false;
        }

        try
        {
            var startInfo = ExternalToolProcessStartInfo.CreateRedirected(ffprobePath);
            startInfo.ArgumentList.Add("-v");
            startInfo.ArgumentList.Add("error");
            startInfo.ArgumentList.Add("-select_streams");
            startInfo.ArgumentList.Add("a:0");
            startInfo.ArgumentList.Add("-show_entries");
            startInfo.ArgumentList.Add("stream=codec_name,codec_tag_string:format=duration");
            startInfo.ArgumentList.Add("-of");
            startInfo.ArgumentList.Add("json");
            startInfo.ArgumentList.Add(filePath);

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                return false;
            }

            var stdout = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                TryKillProcess(process);
                return false;
            }

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(stdout);
            return TryReadAtmosProbe(doc.RootElement, out durationSeconds);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return false;
        }
    }

    private static bool TryReadAtmosProbe(JsonElement root, out double durationSeconds)
    {
        durationSeconds = 0;
        if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
        {
            return false;
        }

        var stream = streams[0];
        var codec = stream.TryGetProperty("codec_name", out var codecElement)
            ? codecElement.GetString()
            : string.Empty;
        var codecTag = stream.TryGetProperty("codec_tag_string", out var codecTagElement)
            ? codecTagElement.GetString()
            : string.Empty;
        if (!IsAtmosAudioCodec(codec) && !IsAtmosAudioCodec(codecTag))
        {
            return false;
        }

        if (!root.TryGetProperty("format", out var format)
            || !format.TryGetProperty("duration", out var durationElement)
            || !double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds))
        {
            return false;
        }

        return durationSeconds > 0;
    }

    private static bool IsAtmosAudioCodec(string? codec)
    {
        return !string.IsNullOrWhiteSpace(codec)
            && (codec.Contains("eac3", StringComparison.OrdinalIgnoreCase)
                || codec.Contains("ec-3", StringComparison.OrdinalIgnoreCase));
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Killing a worker that already exited is expected during teardown; there is nothing
            // left to clean up, so the failure is intentionally ignored.
        }
    }

    private static string? ResolveFfmpegPath() => ExternalToolResolver.ResolveFfmpegPath();

    private static string? ResolveFfprobePath() => ExternalToolResolver.ResolveFfprobePath();

    private static async Task ConvertRetainedSourceAsync(string source, string outputPath, CancellationToken cancellationToken)
    {
        try { await ConvertTempToFlacAsync(source, outputPath, cancellationToken); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new DownloadFinalizationException(DownloadFinalizationStage.AudioConversion,
                "Audio downloaded; final verification will be retried.", ex);
        }
    }

    private static async Task ConvertTempToFlacAsync(
        string tempPath, string outputPath, CancellationToken cancellationToken)
    {
        if (!IOFile.Exists(tempPath)) throw new InvalidOperationException("Temporary audio file is missing.");
        var ffmpegPath = ResolveFfmpegPath();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
            throw new InvalidOperationException("ffmpeg not available; complete source retained for conversion retry.");

        var convertedPath = outputPath + ".converting.flac";
        var startInfo = ExternalToolProcessStartInfo.CreateRedirected(ffmpegPath);
        foreach (var argument in new[] { "-y", "-v", "error", "-i", tempPath, "-vn", "-c:a", "flac", convertedPath })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process; complete source retained.");
        // Drain both pipes before waiting, including when ffmpeg produces a large error banner.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            try { await process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0 || !IOFile.Exists(convertedPath) || new FileInfo(convertedPath).Length == 0)
                throw new InvalidOperationException($"ffmpeg conversion failed; complete source retained. Error: {stderr}");
            IOFile.Move(convertedPath, outputPath, overwrite: true);
            IOFile.Delete(tempPath);
        }
        finally { DownloadFileUtilities.TryDeleteFile(convertedPath); }
    }

    internal static bool TryParseManifest(string body, out string manifest)
    {
        manifest = "";
        try
        {
            var v2 = JsonSerializer.Deserialize<TidalApiResponseV2>(body, SerializerOptions);
            if (!string.IsNullOrWhiteSpace(v2?.Data?.Manifest))
            {
                manifest = ManifestPrefix + v2.Data.Manifest;
                return true;
            }
        }
        catch (JsonException)
        {
            manifest = "";
        }

        try
        {
            var direct = JsonSerializer.Deserialize<TidalPlaybackInfoResponse>(body, SerializerOptions);
            if (!string.IsNullOrWhiteSpace(direct?.Manifest))
            {
                manifest = ManifestPrefix + direct.Manifest;
                return true;
            }
        }
        catch (JsonException)
        {
            manifest = "";
        }

        try
        {
            var v1 = JsonSerializer.Deserialize<List<TidalApiResponse>>(body, SerializerOptions);
            var direct = v1?.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.OriginalTrackUrl));
            if (direct != null)
            {
                manifest = direct.OriginalTrackUrl;
                return true;
            }
        }
        catch (JsonException)
        {
            manifest = "";
        }

        return false;
    }

    private static string TryDecodeManifest(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return "";
        }

        if (payload.StartsWith(ManifestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            payload = payload[ManifestPrefix.Length..];
        }

        try
        {
            var decoded = Convert.FromBase64String(payload);
            return Encoding.UTF8.GetString(decoded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return payload;
        }
    }

    private async Task<IReadOnlyList<string>> GetDownloadUrlCandidatesAsync(
        long trackId,
        TidalDownloadRequest request,
        CancellationToken cancellationToken)
    {
        var quality = request.Quality;
        var providers = await _providerSource.GetRotatedProviderRecordsAsync(cancellationToken);
        if (providers.Count == 0)
        {
            throw new InvalidOperationException("Tidal API pool is empty");
        }

        var availableProviders = await GetReadyProvidersAsync(providers, cancellationToken);
        if (availableProviders.Count == 0)
        {
            throw new InvalidOperationException(DescribeUnavailableProviders(providers));
        }

        Exception? lastFailure = null;
        foreach (var provider in availableProviders)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var manifest = await ResolveProviderManifestAsync(provider, trackId, quality, stopwatch, cancellationToken);
                if (string.IsNullOrWhiteSpace(manifest))
                {
                    lastFailure = new InvalidOperationException(
                        $"Tidal provider {provider.DisplayName} returned no download manifest.");
                    continue;
                }

                EnsureTidalManifestMatchesRequestedQuality(manifest, quality, preserveManifestAudio: false);
                await _providerSource.RememberHealthSuccessAsync(provider, stopwatch.ElapsedMilliseconds, cancellationToken);
                await _providerSource.RememberSuccessAsync(provider, cancellationToken);
                request.ResolvedPublicProviderId = provider.Id;
                return [manifest.Trim()];
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stopwatch.Stop();
                lastFailure = ex;
                var category = ClassifyProviderFailure(ex);
                await _providerSource.RememberFailureAsync(provider, category, stopwatch.ElapsedMilliseconds, ResolveProviderCooldown(category, ex), cancellationToken);
                _logger.LogWarning(
                    ex,
                    "Tidal public provider {Provider} failed for track {TrackId} quality {Quality}.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider.DisplayName),
                    trackId,
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(quality));
            }
        }

        throw new InvalidOperationException(
            "All enabled Tidal download providers failed to return a usable manifest.",
            lastFailure);
    }

    private async Task<List<TidalPublicProvider>> GetReadyProvidersAsync(
        IReadOnlyList<TidalPublicProvider> providers,
        CancellationToken cancellationToken)
    {
        var availableProviders = new List<TidalPublicProvider>();
        foreach (var candidate in providers.Where(candidate => !IsProviderCoolingDown(candidate)))
        {
            var adapter = _publicProviderAdapters.Resolve(candidate);
            if (await adapter.IsReadyAsync(candidate, cancellationToken))
            {
                availableProviders.Add(candidate);
            }
        }
        return availableProviders;
    }

    private async Task<string?> ResolveProviderManifestAsync(
        TidalPublicProvider provider,
        long trackId,
        string quality,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var manifestCacheKey = BuildProviderManifestCacheKey(provider.Id, trackId, quality);
        string? manifest;
        if (ProviderManifestCache.TryGetValue(manifestCacheKey, out var cachedManifest)
            && cachedManifest.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(15))
        {
            manifest = cachedManifest.Manifest;
        }
        else
        {
            ProviderManifestCache.TryRemove(manifestCacheKey, out _);
            manifest = await FetchManifestFromProviderAsync(provider, trackId, quality, cancellationToken);
            if (!string.IsNullOrWhiteSpace(manifest)
                && ResolveManifestCacheExpiry(manifest) is { } cacheExpiry)
            {
                ProviderManifestCache[manifestCacheKey] = new CachedProviderManifest(manifest, cacheExpiry);
            }
        }

        stopwatch.Stop();
        if (string.IsNullOrWhiteSpace(manifest))
        {
            await _providerSource.RememberFailureAsync(provider, "empty_response", stopwatch.ElapsedMilliseconds, cancellationToken);
            return null;
        }

        return manifest;
    }

    private static string BuildProviderManifestCacheKey(string providerId, long trackId, string quality)
        => $"{providerId.Trim().ToLowerInvariant()}:{trackId}:{NormalizeTidalDownloadQuality(quality)}";

    internal static DateTimeOffset? ResolveManifestCacheExpiry(string manifest)
    {
        if (TryResolveManifestExpiry(manifest, out var expiresAtUtc))
        {
            return expiresAtUtc;
        }

        return TryDecodeManifest(manifest).Length == 0
            ? null
            : DateTimeOffset.UtcNow.Add(UnknownManifestExpiryTtl);
    }

    private static bool TryResolveManifestExpiry(string manifest, out DateTimeOffset expiresAtUtc)
    {
        expiresAtUtc = default;
        var decoded = TryDecodeManifest(manifest);
        var matches = MatchesWithTimeout(
            decoded,
            @"(?:[?&]|&amp;)(?:exp|expires)=([0-9]{10,13})",
            RegexOptions.IgnoreCase);
        var expiries = new List<DateTimeOffset>();
        foreach (Match match in matches)
        {
            if (!long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var raw))
            {
                continue;
            }

            if (raw > 9_999_999_999 && raw <= 253_402_300_799_999)
            {
                expiries.Add(DateTimeOffset.FromUnixTimeMilliseconds(raw));
            }
            else if (raw >= 0 && raw <= 253_402_300_799)
            {
                expiries.Add(DateTimeOffset.FromUnixTimeSeconds(raw));
            }
        }

        if (expiries.Count == 0)
        {
            return false;
        }

        expiresAtUtc = expiries.Min();
        return expiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(15);
    }

    private static HttpRequestMessage BuildBearerRequest(Uri uri, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private async Task<HttpResponseMessage> SendAuthenticatedTidalRequestAsync(
        Func<string, HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        var token = await _accessTokenProvider.GetAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("The authenticated Tidal session did not provide an access token.");
        }

        using (var request = requestFactory(token))
        {
            var response = await _client.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            response.Dispose();
        }

        if (!await _accessTokenProvider.RefreshRejectedTokenAsync(token, cancellationToken))
        {
            throw new HttpRequestException("The authenticated Tidal token was rejected and could not be refreshed.",
                null, HttpStatusCode.Unauthorized);
        }
        var refreshed = await _accessTokenProvider.GetAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(refreshed))
        {
            throw new InvalidOperationException("The authenticated Tidal session did not provide an access token.");
        }

        using var retryRequest = requestFactory(refreshed);
        return await _client.SendAsync(retryRequest, cancellationToken);
    }

    private async Task<string> GetVideoStreamUrlAsync(long videoId, int maxResolution, CancellationToken cancellationToken)
    {
        var url = $"https://api.tidal.com/v1/videos/{videoId}/playbackinfo?videoquality=HIGH&playbackmode=STREAM&assetpresentation=FULL";
        using var response = await SendAuthenticatedTidalRequestAsync(
            accessToken => BuildBearerRequest(new Uri(url), accessToken),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Tidal video playback info failed with status {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("manifest", out var manifestElement)
            || manifestElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("Tidal video playback info did not return a manifest.");
        }

        var masterPlaylistUrl = ExtractStreamUrlFromManifest(manifestElement.GetString() ?? string.Empty);
        if (string.IsNullOrWhiteSpace(masterPlaylistUrl))
        {
            throw new InvalidOperationException("Tidal video stream URL not available.");
        }

        return await SelectTidalVideoVariantAsync(masterPlaylistUrl, NormalizeTidalVideoMaxResolution(maxResolution), cancellationToken);
    }

    private async Task<string> SelectTidalVideoVariantAsync(
        string masterPlaylistUrl,
        int maxResolution,
        CancellationToken cancellationToken)
    {
        using var response = await _client.GetAsync(masterPlaylistUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Tidal video manifest failed with status {(int)response.StatusCode}.");
        }

        var playlist = await response.Content.ReadAsStringAsync(cancellationToken);
        var variants = ParseTidalVideoVariants(playlist, masterPlaylistUrl)
            .Where(variant => variant.Height <= maxResolution)
            .OrderByDescending(variant => variant.Height)
            .ThenByDescending(variant => variant.Bandwidth)
            .ToList();

        if (variants.Count == 0)
        {
            throw new InvalidOperationException($"Tidal video manifest does not contain a stream at or below {maxResolution}p.");
        }

        return variants[0].Url;
    }

    private static List<TidalVideoVariant> ParseTidalVideoVariants(string playlist, string masterPlaylistUrl)
    {
        var variants = new List<TidalVideoVariant>();
        if (string.IsNullOrWhiteSpace(playlist))
        {
            return variants;
        }

        var lines = playlist
            .Split(PlaylistLineSeparators, StringSplitOptions.None)
            .Select(static line => line.Trim())
            .ToList();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolutionMatch = MatchWithTimeout(line, @"RESOLUTION=\d+x(?<height>\d+)", RegexOptions.IgnoreCase);
            if (!resolutionMatch.Success || !int.TryParse(resolutionMatch.Groups["height"].Value, out var height))
            {
                continue;
            }

            var bandwidth = 0;
            var bandwidthMatch = MatchWithTimeout(line, @"(?:AVERAGE-)?BANDWIDTH=(?<bandwidth>\d+)", RegexOptions.IgnoreCase);
            if (bandwidthMatch.Success)
            {
                _ = int.TryParse(bandwidthMatch.Groups["bandwidth"].Value, out bandwidth);
            }

            var variantUrl = lines.Skip(i + 1)
                .FirstOrDefault(static candidate => !string.IsNullOrWhiteSpace(candidate) && !candidate.StartsWith('#'));
            if (string.IsNullOrWhiteSpace(variantUrl))
            {
                continue;
            }

            variants.Add(new TidalVideoVariant(height, bandwidth, ResolveTidalManifestUrl(masterPlaylistUrl, variantUrl)));
        }

        return variants;
    }

    private static string ResolveTidalManifestUrl(string masterPlaylistUrl, string variantUrl)
    {
        if (Uri.TryCreate(variantUrl, UriKind.Absolute, out var absolute))
        {
            return absolute.ToString();
        }

        if (Uri.TryCreate(masterPlaylistUrl, UriKind.Absolute, out var master)
            && Uri.TryCreate(master, variantUrl, out var resolved))
        {
            return resolved.ToString();
        }

        return variantUrl;
    }

    private static int NormalizeTidalVideoMaxResolution(int maxResolution)
        => maxResolution is 360 or 480 or 720 or 1080
            ? maxResolution
            : throw new InvalidOperationException($"Unsupported Tidal video max resolution: {maxResolution}.");

    private sealed record TidalVideoVariant(int Height, int Bandwidth, string Url);

    private static string ExtractStreamUrlFromManifest(string manifest)
    {
        var decoded = TryDecodeManifest(manifest);
        if (string.IsNullOrWhiteSpace(decoded))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(decoded);
            if (document.RootElement.TryGetProperty("urls", out var urls)
                && urls.ValueKind == JsonValueKind.Array)
            {
                var first = urls.EnumerateArray()
                    .Where(static item => item.ValueKind == JsonValueKind.String)
                    .Select(static item => item.GetString() ?? string.Empty)
                    .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
                if (!string.IsNullOrWhiteSpace(first))
                {
                    return first;
                }
            }
        }
        catch (JsonException)
        {
            var match = Regex.Match(decoded, @"https?:\/\/[^\s""'<>]+", RegexOptions.IgnoreCase, RegexTimeout);
            return match.Success ? match.Value : string.Empty;
        }

        return string.Empty;
    }

    private static async Task DownloadVideoStreamWithFfmpegAsync(
        string streamUrl,
        string outputPath,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            throw new InvalidOperationException("Tidal video stream URL is empty.");
        }

        var ffmpegPath = ResolveFfmpegPath();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("ffmpeg not available for Tidal video download.");
        }

        if (progressCallback != null)
        {
            await progressCallback(0, 0);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(streamUrl);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("copy");
        startInfo.ArgumentList.Add(outputPath);

        using var process = Process.Start(startInfo);
        if (process == null)
        {
            throw new InvalidOperationException("Failed to start ffmpeg process.");
        }

        await process.WaitForExitAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        if (process.ExitCode != 0 || !IOFile.Exists(outputPath))
        {
            DownloadFileUtilities.TryDeleteFile(outputPath);
            throw new InvalidOperationException($"Tidal video download failed: {DownloadFileUtilities.TruncateForLog(stderr)}");
        }

        if (progressCallback != null)
        {
            await progressCallback(100, 0);
        }
    }

    private static string DescribeUnavailableProviders(IReadOnlyList<TidalPublicProvider> providers)
    {
        var coolingDown = providers.Where(IsProviderCoolingDown).ToList();
        if (coolingDown.Count == 0)
        {
            return providers.Any(static provider => provider.RequiresVerification)
                ? "No Tidal download provider is currently available: download verification session is unavailable."
                : "No Tidal download provider is currently available.";
        }

        var soonest = coolingDown.Min(provider => provider.CooldownUntil!.Value);
        var reason = coolingDown
            .Select(provider => provider.FailureMessage)
            .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message))
            ?.Trim()
            ?? "Provider is unavailable.";
        var names = string.Join(", ", coolingDown.Select(provider => provider.DisplayName));
        return $"No Tidal download provider is currently available: {names} cooling down until "
            + $"{soonest.ToUniversalTime():HH:mm:ss} UTC ({reason})";
    }

    private static bool IsProviderCoolingDown(TidalPublicProvider provider)
        => provider.CooldownUntil.HasValue && provider.CooldownUntil.Value > DateTimeOffset.UtcNow;

    private static string ClassifyProviderFailure(Exception exception)
    {
        var message = exception.Message;
        if (message.Contains("429", StringComparison.OrdinalIgnoreCase)) return "rate_limited";
        if (exception is TimeoutException or HttpRequestException || message.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (message.Contains("preview", StringComparison.OrdinalIgnoreCase)
            || message.Contains("missing manifest", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no data", StringComparison.OrdinalIgnoreCase))
        {
            return "empty_response";
        }

        return "transient";
    }

    private static DateTimeOffset? ResolveProviderCooldown(string category, Exception exception)
    {
        if (category != "rate_limited")
        {
            return category is "empty_response" ? DateTimeOffset.UtcNow.AddMinutes(15) : null;
        }

        var retryAfter = ExtractRetryAfterSeconds(exception.Message);
        return retryAfter.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(retryAfter.Value, 60, 86400))
            : DateTimeOffset.UtcNow.AddMinutes(15);
    }

    private static string BuildZarzHttpFailureMessage(string providerName, HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        var retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds;
        if (!retryAfter.HasValue)
        {
            retryAfter = ExtractRetryAfterSeconds(body);
        }

        return retryAfter.HasValue
            ? $"{providerName} returned HTTP {status}; retry_after={Math.Ceiling(retryAfter.Value).ToString(CultureInfo.InvariantCulture)}."
            : $"{providerName} returned HTTP {status}.";
    }

    private static int? ExtractRetryAfterSeconds(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = MatchWithTimeout(value, "\"?retry_after\"?\\s*[:=]\\s*(\\d+)", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;
    }

    internal static bool BodyContainsPreviewAsset(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return TryFindStringProperty(document.RootElement, "assetPresentation", out var assetPresentation)
                && string.Equals(assetPresentation, "PREVIEW", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return body.Contains("PREVIEW", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool TryExtractZarzAtmosManifestUri(string body, out string manifestUri)
    {
        manifestUri = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!TryFindStringProperty(document.RootElement, "uri", out var uri)
                || string.IsNullOrWhiteSpace(uri))
            {
                return false;
            }

            if (TryFindStringArrayProperty(document.RootElement, "formats", out var formats)
                && !formats.Any(static format => string.Equals(format, "EAC3_JOC", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            manifestUri = uri;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryFindStringProperty(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        return element.ValueKind switch
        {
            JsonValueKind.Object => TryFindStringPropertyInObject(element, propertyName, out value),
            JsonValueKind.Array => TryFindStringPropertyInArray(element, propertyName, out value),
            _ => false
        };
    }

    private static bool TryFindStringPropertyInObject(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                value = property.Value.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(value);
            }

            if (TryFindStringProperty(property.Value, propertyName, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindStringPropertyInArray(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        foreach (var item in element.EnumerateArray())
        {
            if (TryFindStringProperty(item, propertyName, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindStringArrayProperty(JsonElement element, string propertyName, out IReadOnlyList<string> values)
    {
        values = Array.Empty<string>();
        return element.ValueKind switch
        {
            JsonValueKind.Object => TryFindStringArrayPropertyInObject(element, propertyName, out values),
            JsonValueKind.Array => TryFindStringArrayPropertyInArray(element, propertyName, out values),
            _ => false
        };
    }

    private static bool TryFindStringArrayPropertyInObject(JsonElement element, string propertyName, out IReadOnlyList<string> values)
    {
        values = Array.Empty<string>();
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Array)
            {
                values = property.Value.EnumerateArray()
                    .Where(static item => item.ValueKind == JsonValueKind.String)
                    .Select(static item => item.GetString() ?? string.Empty)
                    .Where(static item => !string.IsNullOrWhiteSpace(item))
                    .ToArray();
                return true;
            }

            if (TryFindStringArrayProperty(property.Value, propertyName, out values))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindStringArrayPropertyInArray(JsonElement element, string propertyName, out IReadOnlyList<string> values)
    {
        values = Array.Empty<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (TryFindStringArrayProperty(item, propertyName, out values))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeTidalDownloadQuality(string? quality)
        => TidalStereoQuality.ToTidalRequestQuality(quality);

    private static void EnsureTidalManifestMatchesRequestedQuality(
        string candidate,
        string requestedQuality,
        bool preserveManifestAudio)
    {
        if (preserveManifestAudio || !candidate.StartsWith(ManifestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var manifest = ParseManifest(candidate);
        var actual = ClassifyTidalManifestQuality(manifest);
        if (TidalManifestQualityMatchesRequest(TidalStereoQuality.Normalize(requestedQuality), actual))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Tidal manifest quality mismatch: requested {TidalStereoQuality.FormatRequested(requestedQuality)} but provider returned {FormatTidalManifestQuality(actual)}.");
    }

    private static bool TidalManifestQualityMatchesRequest(
        TidalStereoQualityTier requested,
        TidalManifestQuality actual)
    {
        return requested switch
        {
            TidalStereoQualityTier.Low or TidalStereoQualityTier.High
                => actual is TidalManifestQuality.Unknown or TidalManifestQuality.Lossy,
            TidalStereoQualityTier.CdLossless
                => actual is TidalManifestQuality.CdLossless,
            TidalStereoQualityTier.HiRes
                => actual is TidalManifestQuality.HiRes or TidalManifestQuality.MaxHiRes,
            TidalStereoQualityTier.MaxHiRes
                => actual is TidalManifestQuality.MaxHiRes,
            TidalStereoQualityTier.DolbyAtmos => true,
            _ => true
        };
    }

    private static TidalManifestQuality ClassifyTidalManifestQuality(TidalManifestInfo manifest)
    {
        if (IsAtmosManifest(manifest))
        {
            return TidalManifestQuality.Atmos;
        }

        var haystack = string.Join(
            ' ',
            manifest.MimeType,
            manifest.Codecs,
            manifest.RawText).Trim();
        if (string.IsNullOrWhiteSpace(haystack))
        {
            return TidalManifestQuality.Unknown;
        }

        var hasFlac = ContainsFlacSignal(haystack);
        if (!hasFlac && ContainsLossySignal(haystack))
        {
            return TidalManifestQuality.Lossy;
        }

        if (!hasFlac)
        {
            return TidalManifestQuality.Unknown;
        }

        var sampleRate = ExtractMaximumTidalManifestSampleRate(haystack);
        var bitDepth = ExtractMaximumTidalManifestBitDepth(haystack);
        if (sampleRate > 96000)
        {
            return TidalManifestQuality.MaxHiRes;
        }

        if (sampleRate > 48000 || bitDepth >= 24 || ContainsHiResSignal(haystack))
        {
            return TidalManifestQuality.HiRes;
        }

        return TidalManifestQuality.CdLossless;
    }

    private static bool ContainsFlacSignal(string value)
        => value.Contains("FLAC", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsHiResSignal(string value)
        => value.Contains("FLAC_HIRES", StringComparison.OrdinalIgnoreCase)
           || value.Contains("HIRES_LOSSLESS", StringComparison.OrdinalIgnoreCase)
           || value.Contains("HI_RES_LOSSLESS", StringComparison.OrdinalIgnoreCase)
           || value.Contains("HI-RES", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsLossySignal(string value)
        => value.Contains("MP4A", StringComparison.OrdinalIgnoreCase)
           || value.Contains("AAC", StringComparison.OrdinalIgnoreCase)
           || value.Contains("HEAAC", StringComparison.OrdinalIgnoreCase)
           || value.Contains("HE-AAC", StringComparison.OrdinalIgnoreCase)
           || value.Contains("AUDIO/MP4", StringComparison.OrdinalIgnoreCase)
           || value.Contains("M4A", StringComparison.OrdinalIgnoreCase);

    private static int ExtractMaximumTidalManifestSampleRate(string value)
    {
        var maximum = 0;
        foreach (var rate in MatchesWithTimeout(
                     value,
                     "(?:audioSamplingRate|sampleRate|samplingRate|sample_rate)\\s*[\"':=]+\\s*\"?(?<rate>\\d{4,6})",
                     RegexOptions.IgnoreCase)
                     .Select(match => int.TryParse(
                         match.Groups["rate"].Value,
                         NumberStyles.Integer,
                         CultureInfo.InvariantCulture,
                         out var parsed)
                         ? parsed
                         : (int?)null)
                     .Where(rate => rate is not null))
        {
            maximum = Math.Max(maximum, rate!.Value);
        }

        return maximum;
    }

    private static int ExtractMaximumTidalManifestBitDepth(string value)
    {
        var maximum = 0;
        foreach (var bits in MatchesWithTimeout(
                     value,
                     "(?:bitDepth|bitsPerSample|bit_depth)\\s*[\"':=]+\\s*\"?(?<bits>\\d{1,2})",
                     RegexOptions.IgnoreCase)
                     .Select(match => int.TryParse(
                         match.Groups["bits"].Value,
                         NumberStyles.Integer,
                         CultureInfo.InvariantCulture,
                         out var parsed)
                         ? parsed
                         : (int?)null)
                     .Where(bits => bits is not null))
        {
            maximum = Math.Max(maximum, bits!.Value);
        }

        return maximum;
    }

    private static string FormatTidalManifestQuality(TidalManifestQuality quality)
        => quality switch
        {
            TidalManifestQuality.Lossy => "lossy AAC/M4A",
            TidalManifestQuality.CdLossless => "Tidal CD Lossless",
            TidalManifestQuality.HiRes => "Tidal Hi-Res",
            TidalManifestQuality.MaxHiRes => "Tidal Max Hi-Res",
            TidalManifestQuality.Atmos => "Tidal Dolby Atmos",
            _ => "unverified Tidal quality"
        };

    private enum TidalManifestQuality
    {
        Unknown = 0,
        Lossy = 1,
        CdLossless = 2,
        HiRes = 3,
        MaxHiRes = 4,
        Atmos = 5
    }

    private sealed class ZarzBootstrapResponse
    {
        [JsonPropertyName("session_id")]
        public string? SessionId { get; set; }

        [JsonPropertyName("session_secret")]
        public string? SessionSecret { get; set; }

        [JsonPropertyName("expires_at")]
        public DateTimeOffset? ExpiresAt { get; set; }

        [JsonPropertyName("auth_url")]
        public string? AuthUrl { get; set; }

        [JsonPropertyName("challenge_url")]
        public string? ChallengeUrl { get; set; }

        [JsonPropertyName("challenge_id")]
        public string? ChallengeId { get; set; }
    }

    private sealed class ZarzTicketResponse
    {
        [JsonPropertyName("ticket_id")]
        public string? TicketId { get; set; }

        [JsonPropertyName("ticket")]
        public string? Ticket { get; set; }
    }

    private sealed class TidalSearchResponse
    {
        [JsonPropertyName("items")]
        public List<TidalTrack> Items { get; set; } = new();
    }

    private sealed class TidalTrack
    {
        [JsonIgnore]
        public Exception? CatalogQualityFailure { get; set; }

        [JsonPropertyName("releaseDate")]
        public string? ReleaseDate { get; set; }

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("isrc")]
        public string Isrc { get; set; } = "";

        [JsonPropertyName("trackNumber")]
        public int TrackNumber { get; set; }

        [JsonPropertyName("volumeNumber")]
        public int VolumeNumber { get; set; }

        [JsonPropertyName("duration")]
        public int Duration { get; set; }

        [JsonPropertyName("audioQuality")]
        public string AudioQuality { get; set; } = "";

        [JsonPropertyName("artist")]
        public TidalArtist? Artist { get; set; }

        [JsonPropertyName("artists")]
        public List<TidalArtist>? Artists { get; set; }

        [JsonPropertyName("album")]
        public TidalAlbum? Album { get; set; }

        [JsonPropertyName("audioModes")]
        public List<string>? AudioModes { get; set; }

        [JsonPropertyName("mediaMetadata")]
        public TidalMediaMetadata? MediaMetadata { get; set; }
    }

    private sealed record CachedTidalTrack(TidalTrack Track, DateTimeOffset ExpiresAtUtc);

    private sealed record CachedProviderManifest(string Manifest, DateTimeOffset ExpiresAtUtc);

    private sealed class TidalMediaMetadata
    {
        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();
    }

    private sealed class TidalArtist
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";
    }

    private sealed class TidalAlbum
    {
        [JsonPropertyName("releaseDate")]
        public string? ReleaseDate { get; set; }

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("cover")]
        public string Cover { get; set; } = "";
    }

    private sealed class TidalApiResponse
    {
        [JsonPropertyName("OriginalTrackUrl")]
        public string OriginalTrackUrl { get; set; } = "";
    }

    private sealed class TidalApiResponseV2
    {
        [JsonPropertyName("data")]
        public TidalApiResponseV2Data? Data { get; set; }
    }

    private sealed class TidalApiResponseV2Data
    {
        [JsonPropertyName("manifest")]
        public string Manifest { get; set; } = "";

        [JsonPropertyName("manifestMimeType")]
        public string ManifestMimeType { get; set; } = "";
    }

    private sealed class TidalPlaybackInfoResponse
    {
        [JsonPropertyName("manifest")]
        public string Manifest { get; set; } = "";

        [JsonPropertyName("manifestMimeType")]
        public string ManifestMimeType { get; set; } = "";
    }

    private sealed class TidalBtsManifest
    {
        [JsonPropertyName("mimeType")]
        public string MimeType { get; set; } = "";

        [JsonPropertyName("codecs")]
        public string Codecs { get; set; } = "";

        [JsonPropertyName("urls")]
        public List<string> Urls { get; set; } = new();
    }

    private sealed record TidalManifestInfo(
        string DirectUrl,
        string InitUrl,
        List<string> MediaUrls,
        string MimeType,
        string Codecs,
        string RawText)
    {
        public static readonly TidalManifestInfo Empty = new(
            string.Empty,
            string.Empty,
            new List<string>(),
            string.Empty,
            string.Empty,
            string.Empty);

        public void Deconstruct(out string directUrl, out string initUrl, out List<string> mediaUrls, out string mimeType)
        {
            directUrl = DirectUrl;
            initUrl = InitUrl;
            mediaUrls = MediaUrls;
            mimeType = MimeType;
        }
    }
}

internal sealed class TidalExistingFinalDestinationException : InvalidOperationException
{
    public TidalExistingFinalDestinationException(string filePath, string message)
        : base(message)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }
}
