using System.Globalization;
using System.Text.Json;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Matching;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.Extensions.Caching.Memory;

namespace DeezSpoTag.Web.Services;

public sealed class TrackIdentityResolver : ITrackIdentityResolver
{
    /// <summary>
    ///     The six engine ids are aliased to the one canonical definition.
    /// </summary>
    /// <remarks>
    ///     These were private byte-identical copies. This resolver decides which engine a track id
    ///     belongs to and then resolves it, so a copy that drifted from the vocabulary the stored
    ///     columns were written with would classify every id as unknown and resolve nothing. The
    ///     short names are kept because this file uses them throughout; the value is defined once.
    /// </remarks>
    private const string Spotify = DownloadTagSourceHelper.SpotifySource;

    private const string Deezer = DownloadTagSourceHelper.DeezerSource;

    private const string Apple = DownloadTagSourceHelper.AppleSource;

    private const string Qobuz = DownloadTagSourceHelper.QobuzSource;

    private const string Tidal = DownloadTagSourceHelper.TidalSource;

    private const string Amazon = DownloadTagSourceHelper.AmazonSource;
    private const string SoundCloud = "soundcloud";
    private const string DefaultStorefront = "us";
    private const string DefaultLanguage = "en-US";
    private static readonly TimeSpan ProviderResolveTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RequiredCatalogResolveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AmazonResolveTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan AppleResolveTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AppleIsrcResolveTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SpotifyResolveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SoundCloudResolveTimeout = TimeSpan.FromSeconds(15);
    private static readonly MemoryCache AppleIdentityCache = new(new MemoryCacheOptions { SizeLimit = 512 });

    // Operational failures belong to the recording lookup, not the singleton resolver.
    // Keep the 15 → 60 → 240 minute safeguards for equivalent retries without borrowing
    // another recording's route coverage. Provider-wide cooldowns remain in the transport.
    private readonly object _qobuzOperationalFailureGate = new();
    private readonly Dictionary<(TrackMatchSource Source, bool Strict, string? Query), QobuzOperationalFailure>
        _qobuzOperationalFailures = new();

    private sealed class QobuzOperationalFailure
    {
        public DateTimeOffset UntilUtc;
        public string? Reason;
        public IReadOnlyList<LookupRouteEvidence>? Evidence;
        public int _qobuzOperationalFailureStreak;
    }

    private static (TrackMatchSource Source, bool Strict, string? Query) QobuzFailureKey(IdentityState state)
        => (ToMatchSource(state), state.IsYouTubeSource, state.ConversionQuery);

    private readonly ISpotifyIdResolver _spotifyIdResolver;
    private readonly SpotifyMetadataService _spotifyMetadataService;
    private readonly TidalDownloadService _tidalDownloadService;
    private readonly QobuzTrackResolver _qobuzTrackResolver;
    private readonly AmazonMusicMetadataService _amazonMusicMetadataService;
    private readonly AppleMusicCatalogService _appleCatalogService;
    private readonly AuthenticatedDeezerService _authenticatedDeezerService;
    private readonly DeezerClient _deezerClient;

    /// <summary>
    ///     Optional so a deployment without the SoundCloud engine still resolves every other platform.
    /// </summary>
    private readonly ISoundCloudClient? _soundCloudClient;
    private readonly ILogger<TrackIdentityResolver> _logger;
    private readonly DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient? _youtubeClient;

    public TrackIdentityResolver(
        ISpotifyIdResolver spotifyIdResolver,
        SpotifyMetadataService spotifyMetadataService,
        TidalDownloadService tidalDownloadService,
        QobuzTrackResolver qobuzTrackResolver,
        AmazonMusicMetadataService amazonMusicMetadataService,
        AppleMusicCatalogService appleCatalogService,
        AuthenticatedDeezerService authenticatedDeezerService,
        DeezerClient deezerClient,
        ISoundCloudClient? soundCloudClient,
        ILogger<TrackIdentityResolver> logger,
        DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient? youtubeClient = null)
    {
        _spotifyIdResolver = spotifyIdResolver;
        _spotifyMetadataService = spotifyMetadataService;
        _tidalDownloadService = tidalDownloadService;
        _qobuzTrackResolver = qobuzTrackResolver;
        _amazonMusicMetadataService = amazonMusicMetadataService;
        _appleCatalogService = appleCatalogService;
        _authenticatedDeezerService = authenticatedDeezerService;
        _deezerClient = deezerClient;
        _soundCloudClient = soundCloudClient;
        _logger = logger;
        _youtubeClient = youtubeClient;
    }

    public async Task<TrackIdentityResolution> ResolveAsync(
        TrackIdentityResolutionRequest request,
        CancellationToken cancellationToken)
        => await ResolveAsync(request, null, cancellationToken);

    public async Task<TrackIdentityResolution> ResolveAsync(
        TrackIdentityResolutionRequest request,
        Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
        CancellationToken cancellationToken)
    {
        var state = IdentityState.FromRequest(request);
        SeedDirectIdentities(state, request);
        await HydrateSourceMetadataAsync(state, request, cancellationToken);
        // The recovery pass may only use an ISRC that the first matrix pass itself established;
        // anything hydrated before the pass, or browser-supplied (excluded below), does not count.
        var isrcBeforePass = state.Isrc;

        var targets = ResolveTargets(request);
        var candidates = new List<PlatformIdentityCandidate>();
        var resolutionTasks = new List<Task<IdentityResolutionAttempt>>();

        // Progressive publication: each provider's accepted identity - or definitive
        // negative - is handed to the caller as soon as that provider finishes, so a ready
        // step need not wait for unrelated platforms. Snapshots are freshly built immutable
        // records; a platform with no entry is unfinished, never an empty identity. A YouTube
        // origin is excluded because its IDs are not trusted until the cross-validation below.
        using var publishGate = new SemaphoreSlim(1, 1);
        var publishedState = state.Clone();
        var publishedCandidates = new List<PlatformIdentityCandidate>();
        var publishedPositives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var publishedNegatives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var canPublish = onValidatedProgress is not null && !state.IsYouTubeSource;

        async Task PublishAsync(IdentityState attemptState, IReadOnlyList<PlatformIdentityCandidate> attemptCandidates)
        {
            if (!canPublish)
            {
                return;
            }

            await publishGate.WaitAsync(cancellationToken);
            try
            {
                var accepted = new List<PlatformIdentityCandidate>();
                foreach (var candidate in attemptCandidates)
                {
                    if (string.IsNullOrWhiteSpace(candidate.Platform))
                    {
                        continue;
                    }

                    if (candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id))
                    {
                        if (publishedPositives.Add(candidate.Platform))
                        {
                            accepted.Add(candidate);
                        }
                    }
                    else if (candidate.LookupStatus is EngineLookupStatus.CompletedEmpty
                             or EngineLookupStatus.CompletedQualityUnavailable)
                    {
                        // A definitive negative is also an answer: release a step waiting on
                        // this platform instead of making it wait for unrelated providers.
                        if (publishedNegatives.Add(candidate.Platform))
                        {
                            accepted.Add(candidate);
                        }
                    }
                }

                if (accepted.Count == 0)
                {
                    return;
                }

                publishedState.MergeMissingFrom(attemptState);
                publishedCandidates.AddRange(accepted);
                await onValidatedProgress!(
                    publishedState.ToResolution(publishedCandidates.ToArray()),
                    cancellationToken);
            }
            finally
            {
                publishGate.Release();
            }
        }

        async Task<IdentityResolutionAttempt> WithProgressAsync(Task<IdentityResolutionAttempt> attemptTask)
        {
            var attempt = await attemptTask;
            await PublishAsync(attempt.State, attempt.Candidates);
            return attempt;
        }

        if (ShouldResolve(targets, Spotify) && string.IsNullOrWhiteSpace(state.SpotifyId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveSpotifyAsync(localState, local, token), cancellationToken));
        }

        if (ShouldResolve(targets, Deezer) && string.IsNullOrWhiteSpace(state.DeezerId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveDeezerAsync(localState, local, token), cancellationToken));
        }

        if (ShouldResolve(targets, Apple) && string.IsNullOrWhiteSpace(state.AppleId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveAppleAsync(localState, request, local, token), cancellationToken));
        }

        if (ShouldResolve(targets, Qobuz) && string.IsNullOrWhiteSpace(state.QobuzId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveQobuzAsync(localState, local, token, request.RequiredPlatforms?.Contains(Qobuz, StringComparer.OrdinalIgnoreCase) == true), cancellationToken));
        }

        if (!state.IsYouTubeSource && ShouldResolve(targets, Tidal) && string.IsNullOrWhiteSpace(state.TidalId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveTidalAsync(localState, local, token, request.RequiredPlatforms?.Contains(Tidal, StringComparer.OrdinalIgnoreCase) == true), cancellationToken));
        }

        if (!state.IsYouTubeSource && ShouldResolve(targets, Amazon) && string.IsNullOrWhiteSpace(state.AmazonId))
        {
            resolutionTasks.Add(RunResolverAsync(state, (localState, local, token) => ResolveAmazonAsync(localState, local, token), cancellationToken));
        }

        // A YouTube origin never searches for a replacement video: its exact source video is
        // already its identity. Other origins may resolve an outbound YouTube identity through
        // the same validated operation playlist sync uses.
        if (!state.IsYouTubeSource && ShouldResolve(targets, YouTubeMusic) && string.IsNullOrWhiteSpace(state.YouTubeMusicId))
        {
            resolutionTasks.Add(RunResolverAsync(
                state,
                (localState, localCandidates, token) => ResolveYouTubeMusicTargetAsync(localState, localCandidates, token),
                cancellationToken));
        }

        var results = await Task.WhenAll(resolutionTasks.Select(WithProgressAsync));
        foreach (var result in results)
        {
            if (!state.IsYouTubeSource || result.Candidates.Any(candidate => candidate.Accepted)) state.MergeMissingFrom(result.State);
            candidates.AddRange(result.Candidates);
        }

        if (state.IsYouTubeSource)
        {
            var recordingIds = results.Select(result => result.State.Isrc).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => TrackCandidateValidator.NormalizeIsrc(value)).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (recordingIds.Length > 1) throw new InvalidOperationException("Conflicting recording identities across catalogs. Download blocked.");
            if (recordingIds.Length == 1)
            {
                state.Isrc = recordingIds[0];
                if (ShouldResolve(targets, Tidal)) await ResolveTidalAsync(state, candidates, cancellationToken,
                    request.RequiredPlatforms?.Contains(Tidal, StringComparer.OrdinalIgnoreCase) == true);
                if (ShouldResolve(targets, Amazon)) await ResolveAmazonAsync(state, candidates, cancellationToken);
            }
            else
            {
                if (ShouldResolve(targets, Tidal)) candidates.Add(Rejected(Tidal, "verified-recording-isrc-required"));
                if (ShouldResolve(targets, Amazon)) candidates.Add(Rejected(Amazon, "verified-recording-isrc-required"));
            }
        }
        else if (string.IsNullOrWhiteSpace(request.Isrc))
        {
            // Non-YouTube origins get one bounded ISRC-assisted recovery pass: only when the
            // first pass itself established a new, non-conflicting validated ISRC (never a
            // browser-supplied one, which was already available to the first pass), and only
            // for the ISRC-gated targets that stayed unresolved. Successful targets are never
            // repeated and no metadata-search cascade is started.
            var discoveredIds = results
                // Provenance is bound to accepted first-pass results: only an accepted candidate
                // pairs an attempt state ISRC with a verified recording. A rejected attempt or a
                // merely populated shared-state field is never consulted.
                .Where(result => result.Candidates.Any(candidate => candidate.Accepted))
                .Select(result => result.State.Isrc)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => TrackCandidateValidator.NormalizeIsrc(value))
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (discoveredIds.Length == 1
                && string.IsNullOrWhiteSpace(isrcBeforePass))
            {
                state.Isrc = discoveredIds[0];
                if (ShouldResolve(targets, Tidal) && string.IsNullOrWhiteSpace(state.TidalId))
                {
                    var before = candidates.Count;
                    await ResolveTidalAsync(state, candidates, cancellationToken,
                        request.RequiredPlatforms?.Contains(Tidal, StringComparer.OrdinalIgnoreCase) == true);
                    await PublishAsync(state, candidates.Skip(before).ToArray());
                }
                if (ShouldResolve(targets, Amazon) && string.IsNullOrWhiteSpace(state.AmazonId))
                {
                    var before = candidates.Count;
                    await ResolveAmazonAsync(state, candidates, cancellationToken);
                    await PublishAsync(state, candidates.Skip(before).ToArray());
                }
            }
        }

        return state.ToResolution(candidates);
    }

    private static async Task<IdentityResolutionAttempt> RunResolverAsync(
        IdentityState source,
        Func<IdentityState, List<PlatformIdentityCandidate>, CancellationToken, Task> resolver,
        CancellationToken cancellationToken)
    {
        var state = source.Clone();
        var candidates = new List<PlatformIdentityCandidate>();
        await resolver(state, candidates, cancellationToken);
        return new IdentityResolutionAttempt(state, candidates);
    }

    private sealed record IdentityResolutionAttempt(
        IdentityState State,
        List<PlatformIdentityCandidate> Candidates);

    /// <summary>
    ///     The canonical matrix key for the YouTube Music identity. "youtube" stays accepted as
    ///     the existing alias; the key never joins the downloadable engine order or quality enums.
    /// </summary>
    private const string YouTubeMusic = "ytmusic";

    private static HashSet<string> ResolveTargets(TrackIdentityResolutionRequest request)
    {
        if (request.TargetPlatforms is not { Count: > 0 })
        {
            return new HashSet<string>([Spotify, Deezer, Apple, Qobuz, Tidal, Amazon, YouTubeMusic], StringComparer.OrdinalIgnoreCase);
        }

        return request.TargetPlatforms
            .Where(static platform => !string.IsNullOrWhiteSpace(platform))
            // "youtube" is the existing alias for the canonical ytmusic matrix key.
            .Select(static platform => string.Equals(platform.Trim(), "youtube", StringComparison.OrdinalIgnoreCase) ? YouTubeMusic : platform.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool ShouldResolve(HashSet<string> targets, string platform)
        => targets.Contains(platform);

    private static void SeedDirectIdentities(IdentityState state, TrackIdentityResolutionRequest request)
    {
        var sourceUrl = request.SourceUrl;
        state.SpotifyId ??= EngineLinkParser.TryExtractSpotifyTrackId(sourceUrl, EngineLinkParser.RegexTimeout);
        state.DeezerId ??= EngineLinkParser.TryExtractDeezerTrackId(sourceUrl);
        state.AppleId ??= AppleIdParser.Resolve(null, sourceUrl);
        state.QobuzId ??= EngineLinkParser.TryExtractQobuzTrackId(sourceUrl);
        state.TidalId ??= EngineLinkParser.TryExtractTidalTrackId(sourceUrl);
        state.AmazonId ??= EngineLinkParser.TryExtractAmazonTrackId(sourceUrl, EngineLinkParser.RegexTimeout);
    }

    /// <summary>
    /// A saved, validated Spotify identity identifies the exact recording. The page's source URL
    /// may belong to another provider (Shazam/Deezer/Amazon); it must not shadow the saved ID and
    /// silently prevent duration/title/ISRC hydration.
    /// </summary>
    internal static string? ResolveSpotifyHydrationUrl(string? sourceUrl, string? savedSpotifyUrl, string? savedSpotifyId)
    {
        var sourceSpotifyId = EngineLinkParser.TryExtractSpotifyTrackId(sourceUrl, EngineLinkParser.RegexTimeout);
        return !string.IsNullOrWhiteSpace(sourceSpotifyId)
            ? sourceUrl
            : FirstNonEmpty(savedSpotifyUrl, BuildSpotifyUrl(savedSpotifyId));
    }

    /// <summary>A saved Deezer ID may fill any missing required fact, even with an ISRC present.</summary>
    internal static bool ShouldHydrateDeezerFacts(
        string? deezerId, string? isrc, string? title, string? artist, string? album, int? durationMs)
        => !string.IsNullOrWhiteSpace(deezerId)
            && (string.IsNullOrWhiteSpace(isrc)
                || string.IsNullOrWhiteSpace(title)
                || string.IsNullOrWhiteSpace(artist)
                || string.IsNullOrWhiteSpace(album)
                || !durationMs.HasValue);

    /// <summary>
    /// Reads a duration from a by-ID Apple catalog response only when that response describes the
    /// SAME validated recording and is not a preview-length asset. Conflicting ISRC/title/artist
    /// evidence is rejected instead of overwriting trusted source facts.
    /// </summary>
    internal static int? ReadValidatedAppleDuration(
        JsonElement root, string? isrc, string? title, string? artist, string? album)
    {
        if (!root.TryGetProperty("data", out var data))
        {
            return null;
        }
        var element = data.ValueKind == JsonValueKind.Array
            ? (data.GetArrayLength() > 0 ? data[0] : default)
            : data;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("id", out var idElement)
            || !element.TryGetProperty("attributes", out var attributes)
            || attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var id = idElement.GetString();
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        var candidate = ReadAppleCandidate(element, attributes, id);
        if (candidate.DurationMs is not > 0
            || AudioDurationGuard.IsCommonPreviewLength(candidate.DurationMs.Value / 1000d))
        {
            return null;
        }
        var validation = TrackCandidateValidator.Validate(
            new TrackMatchSource(isrc, title, artist, album, null),
            new TrackMatchCandidate(candidate.Id, candidate.Isrc, candidate.Title,
                candidate.ArtistName, candidate.AlbumName, candidate.DurationMs),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: true,
                AllowMissingCandidateArtist: false,
                RequireCandidateDurationWhenSourceHasDuration: false,
                MaxIsrcDurationDifferenceMs: 20_000,
                MaxMetadataDurationDifferenceMs: 8_000));
        return validation.Accepted ? candidate.DurationMs : null;
    }

    private async Task HydrateSavedAppleDurationAsync(
        IdentityState state, TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state.AppleId) || state.DurationMs.HasValue)
        {
            return;
        }
        var storefront = string.IsNullOrWhiteSpace(request.Storefront)
            ? DefaultStorefront : request.Storefront!.Trim();
        var language = string.IsNullOrWhiteSpace(request.Language)
            ? DefaultLanguage : request.Language!.Trim();
        try
        {
            using var lookupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookupTimeout.CancelAfter(AppleIsrcResolveTimeout);
            using var doc = await _appleCatalogService.GetSongAsync(
                state.AppleId.Trim(), storefront, language, lookupTimeout.Token)
                .WaitAsync(lookupTimeout.Token);
            var duration = ReadValidatedAppleDuration(
                doc.RootElement, state.Isrc, state.Title, state.Artist, state.Album);
            if (duration is > 0)
            {
                state.DurationMs ??= duration;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed hydrating saved Apple duration.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out hydrating saved Apple duration.");
        }
    }

    private async Task HydrateSourceMetadataAsync(
        IdentityState state,
        TrackIdentityResolutionRequest request,
        CancellationToken cancellationToken)
    {
        var source = NormalizePlatform(request.SourcePlatform);
        if (state.IsYouTubeSource)
        {
            var id = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(request.SourceUrl) ?? throw new ArgumentException("A canonical YouTube video URL is required.");
            using var metadataDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            metadataDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            var client = _youtubeClient ?? throw new InvalidOperationException("YouTube metadata client unavailable.");
            var track = await client.GetSongMetadataAsync(id, metadataDeadline.Token);
            if (string.IsNullOrWhiteSpace(track.Artist) || track.DurationSeconds is not > 0) throw new InvalidOperationException("YouTube recording artist/duration could not be verified. Download blocked.");

            // Download-only: a cross-platform catalogue match needs the corresponding SONG entry,
            // not the selected video. A ytmusic-only matrix (playlist-style identity) never runs
            // this step, and playback never calls this resolver at all.
            var catalogueTargets = ResolveTargets(request);
            catalogueTargets.IntersectWith([Spotify, Deezer, Apple, Qobuz, Tidal, Amazon]);
            var song = track;
            if (catalogueTargets.Count > 0)
            {
                song = await ResolveDownloadSongAsync(client, track, request, metadataDeadline.Token);
            }

            state.ConversionQuery = song.VideoId == track.VideoId
                ? track.ConversionQuery
                : DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.BuildConversionQuery(
                    song.Title, song.Title + " · " + song.Artist);
            state.Title = song.Title; state.Artist = song.Artist; state.Album = song.Album; state.DurationMs = song.DurationSeconds * 1000;
            state.ResolvedYouTubeSongId = song.VideoId;
            state.ResolvedYouTubeSongUrl = $"https://music.youtube.com/watch?v={song.VideoId}";
            state.ResolvedYouTubeSongDurationMs = song.DurationSeconds * 1000;
            state.YouTubeMusicId = song.VideoId;
            state.YouTubeMusicUrl = state.ResolvedYouTubeSongUrl;
            state.OriginalYouTubeMusicId = track.VideoId;
            state.OriginalYouTubeMusicUrl = $"https://music.youtube.com/watch?v={track.VideoId}";
            // Display metadata and foreign IDs supplied by the browser are not trusted recording evidence.
            state.SpotifyUrl = state.DeezerUrl = state.AppleUrl = state.QobuzUrl = state.TidalUrl = state.AmazonUrl = null;
            state.Isrc = null; state.SpotifyId = null; state.DeezerId = null; state.AppleId = null; state.QobuzId = null; state.TidalId = null; state.AmazonId = null;
            return;
        }
        if ((source == Spotify || !string.IsNullOrWhiteSpace(state.SpotifyId))
            && (string.IsNullOrWhiteSpace(state.Isrc)
                || string.IsNullOrWhiteSpace(state.Title)
                || string.IsNullOrWhiteSpace(state.Artist)
                || !state.DurationMs.HasValue
                || string.IsNullOrWhiteSpace(state.Album)))
        {
            await HydrateSpotifyMetadataAsync(state, request.SourceUrl, cancellationToken);
        }

        if ((source == Tidal || !string.IsNullOrWhiteSpace(state.TidalId))
            && (string.IsNullOrWhiteSpace(state.Isrc)
                || string.IsNullOrWhiteSpace(state.Title)
                || string.IsNullOrWhiteSpace(state.Artist)
                || !state.DurationMs.HasValue
                || string.IsNullOrWhiteSpace(state.Album)))
        {
            await HydrateTidalMetadataAsync(state, request.SourceUrl, cancellationToken);
        }

        // A saved Deezer identity is the exact selected recording. Fill any required fact it can
        // supply even when an ISRC is already present; a missing duration here also weakens other
        // providers' candidate validation, so it must not be gated on a blank ISRC.
        if (ShouldHydrateDeezerFacts(state.DeezerId, state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs)
            || (!string.IsNullOrWhiteSpace(state.DeezerId) && string.IsNullOrWhiteSpace(state.DeezerAlbumId)))
        {
            // The second arm resolves the Deezer album identity for an exact seeded
            // recording even when every scalar fact is already present.
            await HydrateDeezerIsrcAsync(state, cancellationToken);
        }

        // Last resort for a missing recording duration only: a saved Apple ID may supply it when
        // the Apple response describes the same validated recording and is not a preview asset.
        if (!state.DurationMs.HasValue && !string.IsNullOrWhiteSpace(state.AppleId))
        {
            await HydrateSavedAppleDurationAsync(state, request, cancellationToken);
        }

        if (source == SoundCloud
            && (string.IsNullOrWhiteSpace(state.Isrc)
                || string.IsNullOrWhiteSpace(state.Title)
                || string.IsNullOrWhiteSpace(state.Artist)))
        {
            await HydrateSoundCloudMetadataAsync(state, request.SourceUrl, cancellationToken);
        }
    }

    /// <summary>
    ///     Resolves the exact selected item to its YouTube Music song entry. A trusted queue
    ///     reconstruction may reuse a previously validated persisted entry without another search;
    ///     an initial UI request always resolves afresh, so a client-supplied identity is never
    ///     trusted as proof of a recording.
    /// </summary>
    private async Task<DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchResult> ResolveDownloadSongAsync(
        DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient client,
        DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchResult selected,
        TrackIdentityResolutionRequest request,
        CancellationToken cancellationToken)
    {
        var persistedId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(request.ResolvedYouTubeSongUrl)
            ?? (string.IsNullOrWhiteSpace(request.ResolvedYouTubeSongId) ? null : request.ResolvedYouTubeSongId.Trim());
        if (request.TrustPersistedSongIdentity
            && persistedId is not null
            && request.ResolvedYouTubeSongDurationMs is > 0
            && !string.IsNullOrWhiteSpace(request.Title)
            && !string.IsNullOrWhiteSpace(request.Artist))
        {
            return new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchResult(
                persistedId,
                request.Title.Trim(),
                request.Artist.Trim(),
                request.Album?.Trim(),
                (int)Math.Round(request.ResolvedYouTubeSongDurationMs.Value / 1000d));
        }

        var resolution = await PlatformTrackIdentityResolver
            .ResolveDownloadSongAsync(client, selected, cancellationToken)
            .ConfigureAwait(false);
        if (resolution.Song is not null)
        {
            return resolution.Song;
        }

        throw new InvalidOperationException(
            $"YouTube Music song entry for the selected video could not be resolved ({resolution.Reason}). Download blocked.");
    }

    /// <summary>
    ///     Populates source metadata from a SoundCloud track so Deezer resolution has something to work with.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This only fills the shared identity state. It deliberately does not resolve Deezer itself:
    ///         <see cref="ResolveDeezerAsync" /> already performs the ISRC lookup before the metadata fallback,
    ///         and that ordering must not be duplicated here.
    ///     </para>
    ///     <para>
    ///         Artist comes from <see cref="SoundCloudTrack.PreferredArtist" />, so the recording artist
    ///         outranks the uploader handle. <c>release</c> is not read: SoundCloud's <c>release_title</c> is the
    ///         track title, not an album, so treating it as one would reject valid Deezer candidates.
    ///     </para>
    /// </remarks>
    private async Task HydrateSoundCloudMetadataAsync(
        IdentityState state,
        string? sourceUrl,
        CancellationToken cancellationToken)
    {
        if (_soundCloudClient is null || string.IsNullOrWhiteSpace(sourceUrl))
        {
            return;
        }

        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(SoundCloudResolveTimeout);

            var track = await _soundCloudClient
                .ResolveTrackAsync(sourceUrl, providerTimeout.Token)
                .ConfigureAwait(false);

            if (track is null)
            {
                return;
            }

            state.Title ??= NullIfBlank(track.Title);
            state.Artist ??= NullIfBlank(track.PreferredArtist);
            state.Isrc ??= NullIfBlank(track.Isrc);
            state.DurationMs ??= track.DurationMs > 0 ? track.DurationMs : null;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Hydrated SoundCloud source {Url} as urn={Urn} title={Title} artist={Artist} isrc={Isrc}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(SoundCloudUrlRedactor.Redact(sourceUrl)),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Urn),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Title),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.PreferredArtist),
                    string.IsNullOrEmpty(track.Isrc) ? "(none)" : "(present)");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SoundCloudException ex)
        {
            // A SoundCloud outage must not fail the whole resolution, and the reason is worth distinguishing:
            // an unreachable provider and a URL that resolves to no track leave the state empty either way, and
            // the downstream Deezer resolution then reports unresolved instead of guessing. Only the domain's
            // own failures are absorbed, so a programming error still surfaces.
            _logger.LogDebug(
                ex,
                "Central identity resolver could not hydrate SoundCloud source metadata ({Reason}).",
                ex.Reason);
        }
    }

    private async Task HydrateSpotifyMetadataAsync(
        IdentityState state,
        string? sourceUrl,
        CancellationToken cancellationToken)
    {
        var spotifyUrl = ResolveSpotifyHydrationUrl(sourceUrl, state.SpotifyUrl, state.SpotifyId);
        if (string.IsNullOrWhiteSpace(spotifyUrl))
        {
            return;
        }

        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(SpotifyResolveTimeout);
            var metadata = await _spotifyMetadataService.FetchByUrlAsync(spotifyUrl, providerTimeout.Token)
                .WaitAsync(providerTimeout.Token);
            var track = metadata?.TrackList.FirstOrDefault();
            if (track == null)
            {
                return;
            }

            state.SpotifyId ??= track.Id;
            state.SpotifyUrl ??= track.SourceUrl;
            state.Title ??= track.Name;
            state.Artist ??= track.Artists;
            state.Album ??= track.Album;
            state.Isrc ??= track.Isrc;
            state.DurationMs ??= track.DurationMs;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed hydrating Spotify metadata.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out hydrating Spotify metadata.");
        }
    }

    private async Task HydrateTidalMetadataAsync(IdentityState state, string? sourceUrl, CancellationToken cancellationToken)
    {
        var tidalInput = FirstNonEmpty(state.TidalId, sourceUrl, state.TidalUrl);
        if (string.IsNullOrWhiteSpace(tidalInput))
        {
            return;
        }

        try
        {
            var track = await _tidalDownloadService.ResolveTrackMetadataAsync(tidalInput, cancellationToken);
            if (track == null)
            {
                return;
            }

            state.TidalId ??= track.Id.ToString(CultureInfo.InvariantCulture);
            state.TidalUrl ??= track.Url;
            state.Title ??= track.Title;
            state.Artist ??= track.Artist;
            state.Album ??= track.Album;
            state.Isrc ??= track.Isrc;
            state.DurationMs ??= track.DurationSeconds > 0 ? track.DurationSeconds * 1000 : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed hydrating Tidal metadata.");
        }
    }

    private async Task HydrateDeezerIsrcAsync(IdentityState state, CancellationToken cancellationToken)
    {
        try
        {
            if (!long.TryParse(state.DeezerId, NumberStyles.None, CultureInfo.InvariantCulture, out var deezerId))
            {
                return;
            }

            // Public Deezer catalogue metadata needs no ARL. Login-gated audio, gateway
            // and lyrics paths keep their established authentication checks.
            var track = await _deezerClient.GetTrack(deezerId.ToString(CultureInfo.InvariantCulture), cancellationToken)
                .WaitAsync(cancellationToken);
            if (track is null) return;
            state.Isrc ??= track.Isrc?.Trim();
            state.Title ??= track.Title;
            state.Artist ??= track.Artist?.Name;
            state.Album ??= track.Album?.Title;
            if (track.Duration > 0) state.DurationMs ??= track.Duration * 1000;
            // This is the exact seeded Deezer recording, so its parent album is
            // authoritative Deezer album identity, not a search guess.
            if (track.Album is { Id: > 0 })
            {
                state.DeezerAlbumId = track.Album.Id.ToString(CultureInfo.InvariantCulture);
                state.DeezerAlbumTitle = FirstNonEmpty(track.Album.Title, state.DeezerAlbumTitle);
                state.DeezerAlbumCoverUrl = FirstNonEmpty(
                    track.Album.CoverXl, track.Album.CoverBig, track.Album.CoverMedium, state.DeezerAlbumCoverUrl);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed hydrating Deezer ISRC.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out hydrating Deezer ISRC.");
        }
    }

    private async Task ResolveSpotifyAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken)
    {
        if (!HasSearchSignal(state))
        {
            return;
        }

        string? id;
        string? coverUrl = null;
        CatalogLookupResult<string>? lookup = null;
        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(SpotifyResolveTimeout);
            var providerToken = providerTimeout.Token;
            if (state.IsYouTubeSource)
            {
                var verified = await (_spotifyIdResolver as SpotifyIdResolver ?? throw new InvalidOperationException("Strict Spotify resolver unavailable.")).ResolveVerifiedTrackAsync(state.Title ?? "", state.Artist ?? "", state.Album, state.Isrc, state.DurationMs, providerToken, state.ConversionQuery);
                id = verified?.Id;
                coverUrl = verified?.ImageUrl;
                state.Isrc ??= verified?.Isrc;
                if (verified is not null)
                    state.SetMatchedMetadata(verified.Name, verified.Subtitle, null, verified.Isrc, verified.DurationMs);
            }
            else
            {
                lookup = await _spotifyIdResolver.ResolveLookupAsync(
                    new TrackMatchSource(state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs),
                    providerToken);
                id = lookup.Value;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out resolving Spotify identity.");
            candidates.Add(Rejected(Spotify, "spotify-timeout"));
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Spotify identity.");
            candidates.Add(RejectedFailedLookup(Spotify, "spotify-error", ex));
            return;
        }

        var spotifyEvidence = lookup is null
            ? null
            : IncludeFailure(lookup.Evidence, lookup.Failure);
        if (string.IsNullOrWhiteSpace(id))
        {
            candidates.Add(spotifyEvidence is null
                ? Rejected(Spotify, "spotify-unresolved")
                : RejectedWithEvidence(Spotify, "spotify-unresolved", spotifyEvidence));
            return;
        }

        state.SpotifyId = id.Trim();
        state.SpotifyUrl = BuildSpotifyUrl(state.SpotifyId);
        candidates.Add(Accepted(Spotify, state.SpotifyId, state.SpotifyUrl, "spotify-resolver",
            coverUrl: coverUrl,
            lookupStatus: spotifyEvidence is null
                ? null
                : FallbackFailureClassifier.ResolveLookupStatus(true, spotifyEvidence),
            lookupEvidence: spotifyEvidence));
    }

    private async Task ResolveDeezerAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken)
    {
        try
        {
            // Public Deezer catalogue reads need no ARL and must not spend the lookup deadline
            // on a fresh authentication round trip. The session's existing country candidates
            // still supply any account-country fallback. "deezer-auth-missing" is reserved for
            // gateway/lyrics/audio operations, not public catalogue matching.
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(ProviderResolveTimeout);
            var providerToken = providerTimeout.Token;
            _logger.LogDebug("Deezer public catalogue lookup (authenticated service wired: {Wired}).",
                _authenticatedDeezerService is not null);
            var evidence = new List<LookupRouteEvidence>();
            string? id = null;
            string? deezerAlbumId = null;
            string? deezerAlbumTitle = null;
            string? deezerAlbumCoverUrl = null;
            if (!string.IsNullOrWhiteSpace(state.Isrc))
            {
                // Cancellation-aware PUBLIC API read; the gateway overload requires an ARL.
                var track = await _deezerClient.GetTrack($"isrc:{state.Isrc.Trim()}", providerToken)
                    .WaitAsync(providerToken);
                // A returned exact-identifier answer (including null) completed this route. Keep
                // each returned row's validator verdict so an under-specified row cannot become
                // a conclusive empty answer merely because the route itself completed.
                var isrcVerdicts = new List<LookupCandidateEvidence>();
                var validation = track == null
                    ? null
                    : ValidateDeezerCandidate(state, track.Id, track.Isrc, track.TitleShort, track.Artist?.Name, track.Album?.Title, track.Duration);
                if (track is not null && validation is not null && HasDeezerCandidateFacts(track))
                {
                    isrcVerdicts.Add(BuildDeezerCandidateEvidence(
                        "deezer:isrc", state, track.Id, track.Isrc, track.TitleShort,
                        track.Artist?.Name, track.Duration, validation));
                }
                evidence.Add(new LookupRouteEvidence("deezer:isrc", true, true, true,
                    Candidates: isrcVerdicts));
                if (validation?.Accepted == true)
                {
                    id = track!.Id;
                    if (track.Album is { Id: > 0 })
                    {
                        deezerAlbumId = track.Album.Id.ToString(CultureInfo.InvariantCulture);
                        deezerAlbumTitle = FirstNonEmpty(track.Album.Title);
                        deezerAlbumCoverUrl = FirstNonEmpty(track.Album.CoverXl, track.Album.CoverBig, track.Album.CoverMedium);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(id)
                && !string.IsNullOrWhiteSpace(state.Title)
                && !string.IsNullOrWhiteSpace(state.Artist))
            {
                var bestCandidate = await ResolveDeezerByMetadataAsync(state, providerToken, evidence);
                if (bestCandidate is not null)
                {
                    id = bestCandidate.Id;
                    deezerAlbumId = NormalizeDeezerAlbumId(bestCandidate.AlbumId);
                    deezerAlbumTitle = FirstNonEmpty(bestCandidate.Album);
                    deezerAlbumCoverUrl = FirstNonEmpty(bestCandidate.AlbumCoverUrl);
                }
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                candidates.Add(Rejected(Deezer, "deezer-unresolved",
                    FallbackFailureClassifier.ResolveLookupStatus(false, evidence), evidence));
                return;
            }

            string? coverUrl = null;
            state.DeezerId = id;
            state.DeezerUrl = BuildDeezerUrl(id);
            if (!string.IsNullOrWhiteSpace(deezerAlbumId))
            {
                state.DeezerAlbumId = deezerAlbumId;
                state.DeezerAlbumTitle = FirstNonEmpty(deezerAlbumTitle, state.DeezerAlbumTitle);
                state.DeezerAlbumCoverUrl = FirstNonEmpty(deezerAlbumCoverUrl, state.DeezerAlbumCoverUrl);
            }
            if (state.IsYouTubeSource && !string.IsNullOrWhiteSpace(state.DeezerId))
            {
                var recording = await _deezerClient.GetTrack(state.DeezerId, providerToken).WaitAsync(providerToken);
                if (recording is null || recording.Id != state.DeezerId)
                    throw new InvalidOperationException("Deezer returned a different recording ID.");
                coverUrl = FirstNonEmpty(recording.Album?.CoverXl, recording.Album?.CoverBig, recording.Album?.CoverMedium);
                if (recording.Album is { Id: > 0 })
                {
                    state.DeezerAlbumId = recording.Album.Id.ToString(CultureInfo.InvariantCulture);
                    state.DeezerAlbumTitle = FirstNonEmpty(recording.Album.Title, state.DeezerAlbumTitle);
                    state.DeezerAlbumCoverUrl = FirstNonEmpty(coverUrl, state.DeezerAlbumCoverUrl);
                }
                state.Isrc ??= recording.Isrc;
                state.SetMatchedMetadata(recording.Title, recording.Artist?.Name, recording.Album?.Title, recording.Isrc, recording.Duration * 1000);
            }
            candidates.Add(Accepted(Deezer, state.DeezerId, state.DeezerUrl, "deezer-native",
                coverUrl: FirstNonEmpty(coverUrl, state.DeezerAlbumCoverUrl),
                lookupStatus: FallbackFailureClassifier.ResolveLookupStatus(true, evidence),
                lookupEvidence: evidence));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller cancellation is never a provider answer.
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Deezer identity.");
            candidates.Add(Rejected(Deezer, "deezer-error",
                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
                [new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("deezer:catalog", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(ex), null,
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message))]));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out resolving Deezer identity.");
            candidates.Add(Rejected(Deezer, "deezer-timeout",
                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
                [new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("deezer:catalog", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ProviderTimeout)]));
        }
    }

    private async Task<DeezerIdentityCandidate?> ResolveDeezerByMetadataAsync(
        IdentityState state, CancellationToken cancellationToken, List<LookupRouteEvidence>? evidence = null)
    {
        // Caller cancellation is never a completed empty catalogue, even when a public client
        // converts a transport cancellation into a non-throwing empty result.
        cancellationToken.ThrowIfCancellationRequested();
        var query = state.ConversionQuery ?? string.Join(' ', new[] { state.Artist, state.Title, state.Album }
            .Where(static value => !string.IsNullOrWhiteSpace(value)));
        var countries = _deezerClient.CountryCandidates;
        var candidateLimit = state.IsYouTubeSource ? 4 : 25;
        for (var countryIndex = 0; countryIndex < (state.IsYouTubeSource ? Math.Min(1, countries.Count) : countries.Count); countryIndex++)
        {
            var country = countries[countryIndex];
            List<DeezSpoTag.Integrations.Deezer.Track> tracks;
            try
            {
                var hadMalformedRows = false;
                tracks = await _deezerClient.SearchTracksForCountryAsync(
                    query,
                    candidateLimit,
                    country,
                    cancellationToken,
                    observed => hadMalformedRows = observed);
                var routeKey = $"deezer:catalog:{country}";
                var verdicts = new List<LookupCandidateEvidence>();
                if (hadMalformedRows)
                {
                    verdicts.Add(new LookupCandidateEvidence(
                        routeKey, null, LookupCandidateDisposition.Unresolved, "missing_candidate_id"));
                }
                var bestCandidate = await ResolveBestDeezerMetadataCandidateAsync(
                    state, tracks, cancellationToken, routeKey, verdicts);
                // A full window may hide further rows, so it is completed but not exhausted.
                evidence?.Add(new LookupRouteEvidence(routeKey, true, true,
                    tracks.Count < candidateLimit, Candidates: verdicts));
                if (bestCandidate is not null && !string.IsNullOrWhiteSpace(bestCandidate.Id))
                {
                    return bestCandidate;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !state.IsYouTubeSource && countryIndex + 1 < countries.Count)
            {
                _logger.LogDebug(
                    ex,
                    "Configured-country Deezer metadata search failed; retrying authenticated country.");
                evidence?.Add(new LookupRouteEvidence($"deezer:catalog:{country}", true, false, false,
                    FallbackFailureClassifier.Classify(ex), null, Core.Security.LogSanitizer.OneLine(ex.Message)));
                continue;
            }
        }

        return null;
    }

    private async Task<DeezerIdentityCandidate?> ResolveBestDeezerMetadataCandidateAsync(
        IdentityState state,
        IReadOnlyCollection<DeezSpoTag.Integrations.Deezer.Track> tracks,
        CancellationToken cancellationToken,
        string? routeKey = null,
        List<LookupCandidateEvidence>? candidateEvidence = null)
    {
        DeezerIdentityCandidate? bestCandidate = null;
        var bestScore = double.MinValue;
        var referenceCandidate = state.IsYouTubeSource ? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(tracks,
            state.ConversionQuery!, track => track.Title ?? "", track => track.MainArtist?.Name ?? track.Artist?.Name, track => track.Id ?? "") : null;
        if (state.IsYouTubeSource && referenceCandidate is null) return null;
        foreach (var track in state.IsYouTubeSource ? new[] { referenceCandidate! } : tracks.Take(15))
        {
            var candidate = BuildDeezerSearchCandidate(track);
            if (state.IsYouTubeSource || !string.IsNullOrWhiteSpace(state.Isrc))
            {
                candidate = await HydrateDeezerCandidateAsync(track, cancellationToken, state.IsYouTubeSource);
            }

            var validation = ValidateDeezerCandidate(
                state,
                candidate.Id,
                candidate.Isrc,
                candidate.Title,
                candidate.Artist,
                candidate.Album,
                candidate.DurationSeconds);
            if (routeKey is not null && candidateEvidence is not null)
            {
                candidateEvidence.Add(BuildDeezerCandidateEvidence(
                    routeKey, state, candidate.Id, candidate.Isrc, candidate.Title,
                    candidate.Artist, candidate.DurationSeconds, validation));
            }
            if (validation.Accepted && validation.Score > bestScore)
            {
                bestScore = validation.Score;
                bestCandidate = candidate;
            }
        }

        return bestCandidate;
    }

    private static DeezerIdentityCandidate BuildDeezerSearchCandidate(
        DeezSpoTag.Integrations.Deezer.Track track)
        => new(
            track.Id,
            FirstNonEmpty(track.Isrc, track.ISRC),
            track.Title,
            track.MainArtist?.Name ?? track.Artist?.Name,
            track.Album?.Title,
            track.Duration,
            NormalizeDeezerAlbumId(track.Album?.Id),
            FirstNonEmpty(track.Album?.CoverMedium, track.Album?.Pic?.GetURL(250)));

    private static string? NormalizeDeezerAlbumId(string? albumId)
        => !string.IsNullOrWhiteSpace(albumId)
            && long.TryParse(albumId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed.ToString(CultureInfo.InvariantCulture)
                : null;

    private async Task<DeezerIdentityCandidate> HydrateDeezerCandidateAsync(
        Track track,
        CancellationToken cancellationToken, bool requireExactId = false)
    {
        var id = track.Id;
        var title = track.Title;
        var artist = track.Artist?.Name ?? track.MainArtist?.Name;
        var album = track.Album?.Title;
        var albumId = NormalizeDeezerAlbumId(track.Album?.Id);
        var albumCoverUrl = FirstNonEmpty(track.Album?.CoverMedium, track.Album?.Pic?.GetURL(250));
        var isrc = FirstNonEmpty(track.Isrc, track.ISRC);
        var durationSeconds = track.Duration;

        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                var full = await _deezerClient.GetTrackAsync(id)
                    .WaitAsync(cancellationToken);
                if (full is null || (requireExactId && full.Id != id)) throw new InvalidOperationException("Deezer returned a different recording ID.");
                title = FirstNonEmpty(full.TitleShort, full.Title, title);
                artist = FirstNonEmpty(full.Artist?.Name, artist);
                album = FirstNonEmpty(full.Album?.Title, album);
                if (full.Album is { Id: > 0 })
                {
                    albumId = full.Album.Id.ToString(CultureInfo.InvariantCulture);
                    albumCoverUrl = FirstNonEmpty(full.Album.CoverXl, full.Album.CoverBig, full.Album.CoverMedium, albumCoverUrl);
                }
                isrc = FirstNonEmpty(full.Isrc, isrc);
                durationSeconds = full.Duration > 0 ? full.Duration : durationSeconds;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Central identity resolver failed hydrating Deezer search candidate {TrackId}.", id);
                if (requireExactId) throw;
            }
        }

        return new DeezerIdentityCandidate(id, isrc, title, artist, album, durationSeconds, albumId, albumCoverUrl);
    }

    private static TrackCandidateValidationResult ValidateDeezerCandidate(
        IdentityState state,
        string? id,
        string? isrc,
        string? title,
        string? artist,
        string? album,
        int durationSeconds)
    {
        return TrackCandidateValidator.Validate(
            new TrackMatchSource(state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs),
            new TrackMatchCandidate(
                id,
                isrc,
                title,
                artist,
                album,
                durationSeconds > 0 ? durationSeconds * 1000 : null),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: true,
                AllowMissingCandidateArtist: false,
                RequireCandidateDurationWhenSourceHasDuration: true,
                MaxIsrcDurationDifferenceMs: 20_000,
                MaxMetadataDurationDifferenceMs: 8_000));
    }

    private static bool HasDeezerCandidateFacts(DeezSpoTag.Core.Models.Deezer.ApiTrack track)
        => (!string.IsNullOrWhiteSpace(track.Id) && track.Id != "0")
           || !string.IsNullOrWhiteSpace(track.Title)
           || !string.IsNullOrWhiteSpace(track.TitleShort)
           || !string.IsNullOrWhiteSpace(track.Isrc)
           || !string.IsNullOrWhiteSpace(track.Artist?.Name)
           || track.Duration > 0;

    private static LookupCandidateEvidence BuildDeezerCandidateEvidence(
        string routeKey,
        IdentityState state,
        string? id,
        string? isrc,
        string? title,
        string? artist,
        int durationSeconds,
        TrackCandidateValidationResult validation)
    {
        var source = new TrackMatchSource(state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs);
        var candidate = new TrackMatchCandidate(
            id, isrc, title, artist, null, durationSeconds > 0 ? durationSeconds * 1000 : null);
        var complete = !string.IsNullOrWhiteSpace(id)
            && !string.IsNullOrWhiteSpace(title)
            && !string.IsNullOrWhiteSpace(artist)
            && durationSeconds > 0
            && (string.IsNullOrWhiteSpace(state.Isrc) || !string.IsNullOrWhiteSpace(isrc));
        return new LookupCandidateEvidence(
            routeKey,
            id,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, complete),
            validation.Reason);
    }

    private sealed record DeezerIdentityCandidate(
        string? Id,
        string? Isrc,
        string? Title,
        string? Artist,
        string? Album,
        int DurationSeconds,
        string? AlbumId = null,
        string? AlbumCoverUrl = null);

    private async Task ResolveAppleAsync(
        IdentityState state,
        TrackIdentityResolutionRequest request,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken)
    {
        var hasConfiguredStorefront = !string.IsNullOrWhiteSpace(request.Storefront);
        var storefront = hasConfiguredStorefront ? request.Storefront!.Trim() : DefaultStorefront;
        var language = string.IsNullOrWhiteSpace(request.Language) ? DefaultLanguage : request.Language.Trim();
        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(AppleResolveTimeout);
            var providerToken = providerTimeout.Token;
            if (!hasConfiguredStorefront)
            {
                storefront = await _appleCatalogService.ResolveStorefrontAsync(storefront, request.MediaUserToken, providerToken)
                    .WaitAsync(providerToken);
            }
            var evidence = new List<LookupRouteEvidence>();
            var cacheKey = BuildAppleIdentityCacheKey(state, storefront, language);
            if (!string.IsNullOrWhiteSpace(cacheKey)
                && AppleIdentityCache.TryGetValue(cacheKey, out AppleIdentityCandidate? cachedCandidate)
                && cachedCandidate != null)
            {
                ApplyAppleCandidate(state, cachedCandidate, storefront);
                candidates.Add(Accepted(Apple, state.AppleId, state.AppleUrl, "apple-catalog-cache", coverUrl: cachedCandidate.CoverUrl));
                return;
            }

            AppleIdentityCandidate? appleCandidate = null;
            var searchedMetadata = HasAppleMetadataSearchSignal(state);
            if (searchedMetadata)
            {
                appleCandidate = await ResolveAppleCandidateBySearchAsync(state, storefront, language, providerToken, evidence);
            }

            appleCandidate ??= await TryResolveAppleCandidateByIsrcAsync(state, storefront, language, request.MediaUserToken, providerToken, evidence);
            if (!searchedMetadata
                && (appleCandidate == null || ShouldSearchForExactAppleAlbum(state.Album, appleCandidate.AlbumName)))
            {
                var searchCandidate = await ResolveAppleCandidateBySearchAsync(state, storefront, language, providerToken, evidence);
                if (searchCandidate != null
                    && (!ShouldSearchForExactAppleAlbum(state.Album, searchCandidate.AlbumName)
                        || appleCandidate == null))
                {
                    appleCandidate = searchCandidate;
                }
            }
            if (appleCandidate == null || string.IsNullOrWhiteSpace(appleCandidate.Id))
            {
                candidates.Add(Rejected(Apple, "apple-unresolved",
                    FallbackFailureClassifier.ResolveLookupStatus(false, evidence), evidence));
                return;
            }

            ApplyAppleCandidate(state, appleCandidate, storefront);
            if (!string.IsNullOrWhiteSpace(cacheKey))
            {
                AppleIdentityCache.Set(cacheKey, appleCandidate, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30),
                    Size = 1
                });
            }
            candidates.Add(Accepted(Apple, state.AppleId, state.AppleUrl, "apple-catalog",
                coverUrl: appleCandidate.CoverUrl,
                lookupStatus: FallbackFailureClassifier.ResolveLookupStatus(true, evidence),
                lookupEvidence: evidence));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Apple identity.");
            candidates.Add(Rejected(Apple, "apple-error",
                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
                [new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("apple:catalog", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(ex), null,
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message))]));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out resolving Apple identity.");
            candidates.Add(Rejected(Apple, "apple-timeout",
                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
                [new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("apple:catalog", true, false, false,
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ProviderTimeout)]));
        }
    }

    private async Task<AppleIdentityCandidate?> ResolveAppleCandidateByIsrcAsync(
        IdentityState state,
        string storefront,
        string language,
        string? mediaUserToken,
        CancellationToken cancellationToken,
        List<LookupCandidateEvidence>? candidateEvidence = null)
    {
        if (string.IsNullOrWhiteSpace(state.Isrc))
        {
            return null;
        }

        using var doc = await _appleCatalogService.GetSongByIsrcAsync(
            state.Isrc,
            storefront,
            language,
            cancellationToken,
            mediaUserToken);
        var candidate = FindBestAppleCandidateFromData(doc.RootElement, state, "apple:isrc", candidateEvidence);
        return candidate == null
            ? null
            : await HydrateAppleCandidateAsync(candidate, state, storefront, language, mediaUserToken, cancellationToken);
    }

    private async Task<AppleIdentityCandidate?> TryResolveAppleCandidateByIsrcAsync(
        IdentityState state,
        string storefront,
        string language,
        string? mediaUserToken,
        CancellationToken cancellationToken,
        List<LookupRouteEvidence>? evidence = null)
    {
        if (string.IsNullOrWhiteSpace(state.Isrc))
        {
            return null;
        }

        try
        {
            using var lookupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookupTimeout.CancelAfter(AppleIsrcResolveTimeout);
            var verdicts = new List<LookupCandidateEvidence>();
            var candidate = await ResolveAppleCandidateByIsrcAsync(
                state,
                storefront,
                language,
                mediaUserToken,
                lookupTimeout.Token,
                verdicts).WaitAsync(lookupTimeout.Token);
            evidence?.Add(new LookupRouteEvidence("apple:isrc", true, true, true,
                Candidates: verdicts));
            return candidate;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver Apple ISRC lookup did not complete quickly; falling back to Apple search.");
            // A timed-out or failed ISRC read is unanswered evidence, never a clean absence.
            evidence?.Add(new LookupRouteEvidence("apple:isrc", true, false, false,
                FallbackFailureClassifier.Classify(ex),
                ex is HttpRequestException { StatusCode: { } status } ? (int)status : null,
                Core.Security.LogSanitizer.OneLine(ex.Message)));
            return null;
        }
    }

    private static bool HasAppleMetadataSearchSignal(IdentityState state)
        => !string.IsNullOrWhiteSpace(state.Title)
           && !string.IsNullOrWhiteSpace(state.Artist)
           && (state.IsYouTubeSource || !string.IsNullOrWhiteSpace(state.Album));

    private static void ApplyAppleCandidate(IdentityState state, AppleIdentityCandidate appleCandidate, string storefront)
    {
        state.AppleId = appleCandidate.Id.Trim();
        state.AppleUrl = BuildAppleUrl(state.AppleId, storefront);
        state.AppleAlbumId = appleCandidate.AlbumId;
        state.AppleAlbumName = appleCandidate.AlbumName;
        state.AppleArtistName = appleCandidate.ArtistName;
        state.AppleIsrc = appleCandidate.Isrc;
        if (state.IsYouTubeSource) state.Isrc ??= appleCandidate.Isrc;
        state.AppleDurationMs = appleCandidate.DurationMs;
        state.SetMatchedMetadata(appleCandidate.Title, appleCandidate.ArtistName, appleCandidate.AlbumName, appleCandidate.Isrc, appleCandidate.DurationMs);
    }

    private static string? BuildAppleIdentityCacheKey(IdentityState state, string storefront, string language)
    {
        var title = TrackTitleMatcher.NormalizeText(state.Title);
        var artist = TrackTitleMatcher.NormalizeText(state.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var album = TrackTitleMatcher.NormalizeText(state.Album);
        var isrc = string.IsNullOrWhiteSpace(state.Isrc) ? string.Empty : state.Isrc.Trim().ToUpperInvariant();
        var durationBucket = state.DurationMs is > 0
            ? (state.DurationMs.Value / 1000).ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        return $"apple:identity:{storefront}:{language}:{title}:{artist}:{album}:{isrc}:{durationBucket}:{state.PreferredReleaseType}:{state.IsYouTubeSource}";
    }

    private async Task<AppleIdentityCandidate?> ResolveAppleCandidateBySearchAsync(
        IdentityState state,
        string storefront,
        string language,
        CancellationToken cancellationToken,
        List<LookupRouteEvidence>? evidence = null)
    {
        if (string.IsNullOrWhiteSpace(state.Title) || string.IsNullOrWhiteSpace(state.Artist))
        {
            return null;
        }

        var candidateLimit = state.IsYouTubeSource ? 4 : 25;
        var term = state.ConversionQuery ?? string.Join(' ', new[] { state.Title, state.Artist, state.Album }.Where(static part => !string.IsNullOrWhiteSpace(part)));
        using var doc = await _appleCatalogService.SearchAsync(
            term,
            limit: candidateLimit,
            storefront: storefront,
            language: language,
            cancellationToken,
            new AppleMusicCatalogService.AppleSearchOptions(
                TypesOverride: "songs,albums",
                IncludeRelationshipsTracks: false));

        // Count the same songs array the candidate parser reads (results.songs.data). A missing
        // or malformed array is NOT an empty catalogue: it stays an unanswered/failed route.
        var returnedRows = AppleSearchSongCount(doc.RootElement);
        var verdicts = new List<LookupCandidateEvidence>();
        var candidate = returnedRows.HasValue
            ? FindBestAppleCandidateFromSearch(doc.RootElement, state, "apple:search", verdicts)
            : null;
        var hasUnresolvedRow = verdicts.Any(item =>
            item.Disposition == LookupCandidateDisposition.Unresolved);
        var route = !returnedRows.HasValue
            ? new LookupRouteEvidence("apple:search", true, false, false,
                FallbackFailureClassifier.IdentityUnresolved, null,
                "Apple search response had no usable songs array.")
            : candidate is null && hasUnresolvedRow
                ? new LookupRouteEvidence("apple:validation", true, false, false,
                    FallbackFailureClassifier.IdentityUnresolved, Candidates: verdicts)
                : new LookupRouteEvidence("apple:search", true, true, returnedRows.Value < candidateLimit,
                    Candidates: verdicts);
        evidence?.Add(route);

        return candidate == null
            ? null
            : await HydrateAppleCandidateAsync(candidate, state, storefront, language, null, cancellationToken);
    }

    private async Task<AppleIdentityCandidate> HydrateAppleCandidateAsync(
        AppleIdentityCandidate candidate,
        IdentityState state,
        string storefront,
        string language,
        string? mediaUserToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate.Id))
        {
            return candidate;
        }

        try
        {
            using var hydrateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            hydrateTimeout.CancelAfter(AppleIsrcResolveTimeout);
            using var doc = await _appleCatalogService.GetSongAsync(
                candidate.Id,
                storefront,
                language,
                hydrateTimeout.Token,
                mediaUserToken).WaitAsync(hydrateTimeout.Token);
            var hydrated = FindBestAppleCandidateFromData(doc.RootElement, state, "apple:hydrate", null);
            if (state.IsYouTubeSource && hydrated?.Id != candidate.Id) throw new InvalidOperationException("Apple returned a different recording ID.");
            return hydrated == null
                ? candidate
                : candidate with
                {
                    CoverUrl = FirstNonEmpty(hydrated.CoverUrl, candidate.CoverUrl),
                    AlbumId = FirstNonEmpty(hydrated.AlbumId, candidate.AlbumId),
                    AlbumName = FirstNonEmpty(hydrated.AlbumName, candidate.AlbumName),
                    ArtistName = FirstNonEmpty(hydrated.ArtistName, candidate.ArtistName),
                    Isrc = FirstNonEmpty(hydrated.Isrc, candidate.Isrc),
                    DurationMs = hydrated.DurationMs ?? candidate.DurationMs
                };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed hydrating Apple song identity {AppleId}.", candidate.Id);
            if (state.IsYouTubeSource) throw;
            return candidate;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out hydrating Apple song identity {AppleId}; using search identity.", candidate.Id);
            if (state.IsYouTubeSource) throw;
            return candidate;
        }
    }

    /// <summary>Null means the response shape was unusable; an empty array is a valid zero.</summary>
    private static int? AppleSearchSongCount(JsonElement root)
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

        return data.GetArrayLength();
    }

    private static AppleIdentityCandidate? FindBestAppleCandidateFromSearch(
        JsonElement root,
        IdentityState state,
        string routeKey,
        List<LookupCandidateEvidence>? candidateEvidence)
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

        return FindBestAppleCandidate(data, state, allowVariantIsrc: true, routeKey, candidateEvidence);
    }

    private static AppleIdentityCandidate? FindBestAppleCandidateFromData(
        JsonElement root,
        IdentityState state,
        string routeKey,
        List<LookupCandidateEvidence>? candidateEvidence)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return FindBestAppleCandidate(data, state, allowVariantIsrc: false, routeKey, candidateEvidence);
    }

    private static AppleIdentityCandidate? FindBestAppleCandidate(
        JsonElement data,
        IdentityState state,
        bool allowVariantIsrc,
        string routeKey,
        List<LookupCandidateEvidence>? candidateEvidence)
    {
        AppleIdentityCandidate? bestCandidate = null;
        var bestScore = double.MinValue;
        string? convertedId = null;
        if (state.IsYouTubeSource)
        {
            var links = data.EnumerateArray().Where(item => item.TryGetProperty("id", out _) && item.TryGetProperty("attributes", out _))
                .Select(item => ReadAppleCandidate(item, item.GetProperty("attributes"), item.GetProperty("id").GetString()!)).ToList();
            convertedId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(links, state.ConversionQuery!,
                item => item.Title ?? "", item => item.ArtistName, item => item.Id)?.Id;
            if (convertedId is null) return null;
        }
        foreach (var item in data.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)
                || !item.TryGetProperty("attributes", out var attributes)
                || attributes.ValueKind != JsonValueKind.Object)
            {
                candidateEvidence?.Add(new LookupCandidateEvidence(
                    routeKey, null, LookupCandidateDisposition.Unresolved, "missing_candidate_id"));
                continue;
            }

            if (state.IsYouTubeSource && id != convertedId) continue;
            var candidate = ReadAppleCandidate(item, attributes, id);
            var source = new TrackMatchSource(
                state.Isrc,
                state.Title,
                state.Artist,
                state.Album,
                state.DurationMs);
            var matchCandidate = new TrackMatchCandidate(
                candidate.Id,
                candidate.Isrc,
                candidate.Title,
                candidate.ArtistName,
                candidate.AlbumName,
                candidate.DurationMs);
            var validation = TrackCandidateValidator.Validate(
                source,
                matchCandidate,
                new TrackCandidateValidationOptions(
                    StrictWithoutIsrc: true,
                    AllowMissingCandidateArtist: false,
                    RequireCandidateDurationWhenSourceHasDuration: state.IsYouTubeSource,
                    MaxIsrcDurationDifferenceMs: 20_000,
                    MaxMetadataDurationDifferenceMs: 8_000));
            if (!state.IsYouTubeSource && !validation.Accepted && allowVariantIsrc
                && string.Equals(validation.Reason, "isrc_mismatch", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(state.Album)
                && !string.IsNullOrWhiteSpace(candidate.AlbumName)
                && TrackTitleMatcher.TitlesMatch(state.Album, candidate.AlbumName)
                && TrackTitleMatcher.RecordingTitlesMatch(state.Title ?? string.Empty, candidate.Title ?? string.Empty))
            {
                // Apple may expose a catalogue variant ISRC for the same recording. That
                // tolerance never erases an explicit live/remix/version contradiction.
                validation = TrackCandidateValidator.Validate(
                    source with { Isrc = null },
                    matchCandidate with { Isrc = null },
                    new TrackCandidateValidationOptions(
                        StrictWithoutIsrc: true,
                        AllowMissingCandidateArtist: false,
                        RequireCandidateDurationWhenSourceHasDuration: true,
                        MaxMetadataDurationDifferenceMs: 8_000));
            }
            candidateEvidence?.Add(new LookupCandidateEvidence(
                routeKey,
                candidate.Id,
                FallbackFailureClassifier.ClassifyCandidateRejection(
                    source,
                    matchCandidate,
                    validation,
                    !string.IsNullOrWhiteSpace(candidate.Id)
                        && !string.IsNullOrWhiteSpace(candidate.Title)
                        && !string.IsNullOrWhiteSpace(candidate.ArtistName)
                        && candidate.DurationMs is > 0
                        && (string.IsNullOrWhiteSpace(source.Isrc) || !string.IsNullOrWhiteSpace(candidate.Isrc))),
                validation.Reason));
            var score = validation.Accepted
                ? ApplyAppleAlbumSelectionWeight(validation.Score, state.Album, candidate.AlbumName)
                : validation.Score;
            if (validation.Accepted && score > bestScore)
            {
                bestScore = score;
                bestCandidate = candidate with { Score = score };
            }
        }

        return bestCandidate;
    }

    private static double ApplyAppleAlbumSelectionWeight(double score, string? sourceAlbum, string? candidateAlbum)
    {
        if (string.IsNullOrWhiteSpace(sourceAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
        {
            return score;
        }

        var source = NormalizeAppleAlbumForExactMatch(sourceAlbum);
        var candidate = NormalizeAppleAlbumForExactMatch(candidateAlbum);
        if (string.Equals(source, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return score + 50d;
        }

        return score - 25d;
    }

    private static bool ShouldSearchForExactAppleAlbum(string? sourceAlbum, string? candidateAlbum)
        => !string.IsNullOrWhiteSpace(sourceAlbum)
           && !string.IsNullOrWhiteSpace(candidateAlbum)
           && !string.Equals(
               NormalizeAppleAlbumForExactMatch(sourceAlbum),
               NormalizeAppleAlbumForExactMatch(candidateAlbum),
               StringComparison.OrdinalIgnoreCase);

    private static string NormalizeAppleAlbumForExactMatch(string value)
        => TrackTitleMatcher.RemoveAtmosVersionMarker(value).Trim();

    private static AppleIdentityCandidate ReadAppleCandidate(JsonElement item, JsonElement attributes, string id)
    {
        return new AppleIdentityCandidate(
            Id: id,
            Title: ReadString(attributes, "name"),
            ArtistName: ReadString(attributes, "artistName"),
            AlbumName: ReadString(attributes, "albumName"),
            Isrc: ReadString(attributes, "isrc"),
            DurationMs: ReadInt(attributes, "durationInMillis"),
            AlbumId: TryExtractAppleAlbumId(item),
            Score: 0d,
            CoverUrl: AppleCatalogJsonHelper.ResolveArtwork(attributes));
    }

    private static string? TryExtractAppleAlbumId(JsonElement item)
    {
        if (!item.TryGetProperty("relationships", out var relationships)
            || relationships.ValueKind != JsonValueKind.Object
            || !relationships.TryGetProperty("albums", out var albums)
            || albums.ValueKind != JsonValueKind.Object
            || !albums.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            return null;
        }

        return data[0].TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    private sealed record AppleIdentityCandidate(
        string Id,
        string? Title,
        string? ArtistName,
        string? AlbumName,
        string? Isrc,
        int? DurationMs,
        string? AlbumId,
        double Score,
        string? CoverUrl = null);

    /// <summary>
    /// Escalating backoff for consecutive operational Qobuz failures: 15, 60, then 240 minutes.
    /// Extracted as a pure policy so regression tests can pin the ladder without a resolver.
    /// </summary>
    internal static TimeSpan QobuzOperationalBackoffDelay(int consecutiveFailureCount)
    {
        var streak = Math.Max(1, consecutiveFailureCount);
        var minutes = streak switch
        {
            1 => 15,
            2 => 60,
            _ => 240
        };
        return TimeSpan.FromMinutes(minutes);
    }

    private void RecordQobuzOperationalFailure(
        IdentityState state,
        string reason,
        IReadOnlyList<LookupRouteEvidence>? evidence)
    {
        lock (_qobuzOperationalFailureGate)
        {
            var key = QobuzFailureKey(state);
            if (!_qobuzOperationalFailures.TryGetValue(key, out var failure))
            {
                // Bound memory in the singleton; discard the oldest retry window first.
                if (_qobuzOperationalFailures.Count >= 512)
                    _qobuzOperationalFailures.Remove(_qobuzOperationalFailures.MinBy(pair => pair.Value.UntilUtc).Key);
                _qobuzOperationalFailures[key] = failure = new QobuzOperationalFailure();
            }
            failure._qobuzOperationalFailureStreak++;
            failure.UntilUtc = DateTimeOffset.UtcNow.Add(
                QobuzOperationalBackoffDelay(failure._qobuzOperationalFailureStreak));
            failure.Reason = reason;
            failure.Evidence = evidence is { Count: > 0 } ? evidence.ToList() : null;
        }
    }

    private async Task ResolveQobuzAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken,
        bool required = false)
    {
        if (!HasSearchSignal(state))
        {
            return;
        }

        string? cachedFailureReason;
        IReadOnlyList<LookupRouteEvidence>? cachedFailureEvidence;
        var cachedFailureUntilUtc = default(DateTimeOffset);
        lock (_qobuzOperationalFailureGate)
        {
            _qobuzOperationalFailures.TryGetValue(QobuzFailureKey(state), out var failure);
            var coolingDown = failure is not null && DateTimeOffset.UtcNow < failure.UntilUtc;
            cachedFailureReason = coolingDown ? failure!.Reason : null;
            cachedFailureEvidence = coolingDown ? failure!.Evidence : null;
            cachedFailureUntilUtc = failure?.UntilUtc ?? default;
        }
        if (cachedFailureReason is not null)
        {
            // The replay dispatched no Qobuz request: mark incomplete routes as locally deferred
            // until the cached operational-cooldown instant so saved-plan attempts classify this
            // file's Qobuz step as provider-deferred rather than a fresh catalogue failure.
            var replayEvidence = cachedFailureEvidence is { Count: > 0 } cached
                ? cached.Select(route => route with
                {
                    RetryAfterUtc = route.RetryAfterUtc is { } existing && existing > cachedFailureUntilUtc
                        ? existing
                        : cachedFailureUntilUtc,
                    DeferredBeforeRequest = !route.Completed || route.DeferredBeforeRequest
                }).ToList()
                : new List<LookupRouteEvidence>
                {
                    new("qobuz:operational-cooldown", true, false, false,
                        cachedFailureReason.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                            ? FallbackFailureClassifier.ProviderTimeout
                            : FallbackFailureClassifier.ProviderTransient,
                        null, cachedFailureReason, cachedFailureUntilUtc, DeferredBeforeRequest: true)
                };
            candidates.Add(RejectedWithEvidence(Qobuz, cachedFailureReason, replayEvidence));
            return;
        }

        QobuzTrackResolution? resolved;
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? qobuzLookupEvidence = null;
        DeezSpoTag.Services.Download.Fallback.EngineLookupStatus? qobuzLookupStatus = null;
        var qobuzWatch = System.Diagnostics.Stopwatch.StartNew();
        var accumulatedQobuzEvidence = new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Qobuz native catalogue reads are individually slow (measured 0.4-1.3 s per request)
            // and even a negative needs several authoritative routes plus native pages. The old
            // 3 s optional budget expired before any route evidence was recorded, turning a real
            // "still answering" into an unexplained qobuz-timeout. Use the existing mandatory
            // catalog budget for both; no new timeout value is invented.
            providerTimeout.CancelAfter(RequiredCatalogResolveTimeout);
            var providerToken = providerTimeout.Token;
            var lookup = await _qobuzTrackResolver.ResolveLookupAsync(
                state.Isrc,
                state.Title,
                state.Artist,
                state.Album,
                state.DurationMs,
                providerToken, rejectAmbiguous: state.IsYouTubeSource, conversionQuery: state.ConversionQuery,
                evidenceSink: accumulatedQobuzEvidence).WaitAsync(providerToken);
            resolved = lookup.Value;
            qobuzLookupEvidence = IncludeFailure(lookup.Evidence, lookup.Failure);
            if (lookup.Failure is not null)
            {
                var failureReason =
                    $"qobuz catalog lookup failed: {DeezSpoTag.Core.Security.LogSanitizer.OneLine(lookup.Failure.Message)}";
                RecordQobuzOperationalFailure(state, failureReason, qobuzLookupEvidence);
                candidates.Add(RejectedWithEvidence(Qobuz, failureReason, qobuzLookupEvidence));
                return;
            }
            qobuzLookupStatus = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
                .ResolveLookupStatus(resolved is not null, qobuzLookupEvidence);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex,
                "Qobuz identity diagnostic: elapsed={ElapsedMs}ms inheritedCancel={Inherited} routes={Routes} requiredBudget={Budget}s",
                qobuzWatch.ElapsedMilliseconds, cancellationToken.IsCancellationRequested,
                accumulatedQobuzEvidence.Count, RequiredCatalogResolveTimeout.TotalSeconds);
            // Completed sibling routes cannot prove absence when the overall lookup expired.
            // Keep their evidence and add the deadline as its own incomplete required route.
            var timeoutEvidence = accumulatedQobuzEvidence.ToList();
            timeoutEvidence.Add(new LookupRouteEvidence("qobuz:identity-timeout", true, false, false,
                FallbackFailureClassifier.ProviderTimeout, Detail: "Qobuz identity lookup timed out"));
            RecordQobuzOperationalFailure(state, "qobuz-timeout", timeoutEvidence);
            candidates.Add(RejectedWithEvidence(Qobuz, "qobuz-timeout", timeoutEvidence));
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Qobuz identity.");
            // Keep the typed, sanitized catalogue cause. Reducing every failure to
            // "qobuz-error" erased a 401/403 outage and made it look like an absence.
            var genericFailureReason =
                $"qobuz catalog lookup failed: {DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message)}";
            RecordQobuzOperationalFailure(state, genericFailureReason, accumulatedQobuzEvidence);
            candidates.Add(Rejected(Qobuz, genericFailureReason));
            return;
        }

        if (resolved?.Track.Id is not > 0)
        {
            // An ID-less answer stays unanswered unless typed per-route evidence proved
            // every required route completed. Never derive completion from "unresolved" text.
            candidates.Add(RejectedWithEvidence(Qobuz, "qobuz-unresolved", qobuzLookupEvidence));
            return;
        }

        state.QobuzId = resolved.Track.Id.ToString(CultureInfo.InvariantCulture);
        state.QobuzUrl = BuildQobuzUrl(state.QobuzId);
        // A real answer means the route recovered: clear the operational backoff so the next
        // outage starts a fresh escalation instead of inheriting the old streak.
        lock (_qobuzOperationalFailureGate)
        {
            var key = QobuzFailureKey(state);
            if (_qobuzOperationalFailures.TryGetValue(key, out var failure))
            {
                failure._qobuzOperationalFailureStreak = 0;
                _qobuzOperationalFailures.Remove(key);
            }
        }
        state.Isrc ??= resolved.Track.ISRC;
        state.Title ??= resolved.Track.Title;
        state.Album ??= resolved.Track.Album?.Title;
        state.SetMatchedMetadata(
            string.IsNullOrWhiteSpace(resolved.Track.Version) ? resolved.Track.Title : $"{resolved.Track.Title} ({resolved.Track.Version})",
            resolved.Track.Performer?.Name ?? resolved.Track.Album?.Artists.FirstOrDefault()?.Name,
            resolved.Track.Album?.Title, resolved.Track.ISRC, resolved.Track.Duration * 1000);
        candidates.Add(Accepted(Qobuz, state.QobuzId, state.QobuzUrl, resolved.Source, resolved.Score,
            FirstNonEmpty(resolved.Track.Album?.Image?.Mega, resolved.Track.Album?.Image?.ExtraLarge, resolved.Track.Album?.Image?.Large, resolved.Track.Album?.Image?.Medium, resolved.Track.Album?.Image?.Small),
            DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Resolved, qobuzLookupEvidence));
    }

    private async Task ResolveTidalAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken,
        bool required = false)
    {
        if (string.IsNullOrWhiteSpace(state.Title) || string.IsNullOrWhiteSpace(state.Artist))
        {
            return;
        }

        var durationSeconds = state.DurationMs is > 0
            ? Math.Max(1, (int)Math.Round(state.DurationMs.Value / 1000d))
            : 0;
        string? tidalUrl;
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? tidalLookupEvidence = null;
        DeezSpoTag.Services.Download.Fallback.EngineLookupStatus? tidalLookupStatus = null;
        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(required ? RequiredCatalogResolveTimeout : ProviderResolveTimeout);
            var providerToken = providerTimeout.Token;
            var tidalLookup = await _tidalDownloadService.ResolveTrackIdentityLookupAsync(
                state.Title,
                state.Artist,
                state.Isrc ?? string.Empty,
                durationSeconds,
                providerToken).WaitAsync(providerToken);
            tidalUrl = tidalLookup.Value;
            tidalLookupEvidence = IncludeFailure(tidalLookup.Evidence, tidalLookup.Failure);
            tidalLookupStatus = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
                .ResolveLookupStatus(tidalUrl is not null, tidalLookupEvidence);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out resolving Tidal identity.");
            candidates.Add(Rejected(Tidal, "tidal-timeout"));
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Tidal identity.");
            candidates.Add(Rejected(Tidal,
                $"tidal catalog lookup failed: {DeezSpoTag.Core.Security.LogSanitizer.OneLine(ex.Message)}"));
            return;
        }

        if (string.IsNullOrWhiteSpace(tidalUrl))
        {
            candidates.Add(RejectedWithEvidence(Tidal, "tidal-unresolved", tidalLookupEvidence));
            return;
        }

        string? coverUrl = null;
        if (state.IsYouTubeSource)
        {
            var recording = await _tidalDownloadService.ResolveTrackMetadataAsync(tidalUrl, cancellationToken);
            if (recording is null || !string.Equals(TrackCandidateValidator.NormalizeIsrc(recording.Isrc), TrackCandidateValidator.NormalizeIsrc(state.Isrc), StringComparison.Ordinal)
                || !TrackCandidateValidator.Validate(new(state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs), new(recording.Id.ToString(), recording.Isrc, recording.Title, recording.Artist, recording.Album, recording.DurationSeconds * 1000), new(RequireCandidateDurationWhenSourceHasDuration: true)).Accepted)
            { candidates.Add(Rejected(Tidal, "recording-verification-failed")); return; }
            coverUrl = recording.CoverUrl;
            state.SetMatchedMetadata(recording.Title, recording.Artist, recording.Album, recording.Isrc, recording.DurationSeconds * 1000);
        }
        state.TidalUrl = tidalUrl;
        state.TidalId = EngineLinkParser.TryExtractTidalTrackId(tidalUrl);

        // Capture the accepted track's quality tier with its identity, through the
        // same cached native details call download-time validation uses. Best effort:
        // a facts failure never rejects the accepted identity.
        if (long.TryParse(state.TidalId, out var acceptedTidalId) && acceptedTidalId > 0)
        {
            try
            {
                var facts = await _tidalDownloadService.GetQualityFactsByIdAsync(acceptedTidalId, cancellationToken);
                if (facts is not null)
                {
                    state.TidalAudioQuality = facts.AudioQuality;
                    state.TidalMediaTags = facts.MediaTags.ToList();
                    state.TidalAudioModes = facts.AudioModes.ToList();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Central identity resolver could not capture Tidal quality facts for {TrackId}.", acceptedTidalId);
            }
        }
        candidates.Add(Accepted(Tidal, state.TidalId, state.TidalUrl, "tidal-native", coverUrl: coverUrl,
            lookupStatus: tidalLookupStatus, lookupEvidence: tidalLookupEvidence));
    }

    /// <summary>
    /// Resolves the outbound YouTube Music identity for a non-YouTube origin through the
    /// shared validated operation playlist sync uses. A failed lookup records its classified
    /// operational cause and never becomes a clean unresolved identity or conclusive absence;
    /// a missing optional client is a failed route, not an error that fails the matrix.
    /// </summary>
    private async Task ResolveYouTubeMusicTargetAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken)
    {
        if (_youtubeClient is null)
        {
            candidates.Add(new PlatformIdentityCandidate(
                YouTubeMusic, null, null, "central", false, "youtube-client-unavailable",
                FailureClass: FallbackFailureClassifier.ProviderManifestUnavailable));
            return;
        }
        if (!HasSearchSignal(state))
        {
            candidates.Add(Rejected(YouTubeMusic, "insufficient-search-signal"));
            return;
        }

        try
        {
            var matched = await DeezSpoTag.Web.Services.PlatformTrackIdentityResolver
                .ResolveMatchedYouTubeSongOnlyAsync(_youtubeClient, ToMatchSource(state), cancellationToken)
                .ConfigureAwait(false);
            if (matched is null)
            {
                // Both searches completed with no validated match: a clean empty answer.
                candidates.Add(new PlatformIdentityCandidate(
                    YouTubeMusic, null, null, "central", false, "no-validated-match"));
                return;
            }

            state.YouTubeMusicId = matched.VideoId;
            state.YouTubeMusicUrl = $"https://music.youtube.com/watch?v={matched.VideoId}";
            candidates.Add(new PlatformIdentityCandidate(
                YouTubeMusic, matched.VideoId, state.YouTubeMusicUrl, "central", true, "matched"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // The lookup could not answer: the classified cause is retained as evidence and
            // the route stays unanswered - never a clean empty match and never absence.
            candidates.Add(new PlatformIdentityCandidate(
                YouTubeMusic, null, null, "central", false, "lookup-failed",
                FailureClass: FallbackFailureClassifier.Classify(ex)));
        }
    }

    private static TrackMatchSource ToMatchSource(IdentityState state)
        => new(state.Isrc, state.Title, state.Artist, state.Album, state.DurationMs);

    private async Task ResolveAmazonAsync(
        IdentityState state,
        List<PlatformIdentityCandidate> candidates,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state.Title) || string.IsNullOrWhiteSpace(state.Artist))
        {
            return;
        }

        AmazonCatalogItem? resolved;
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? amazonLookupEvidence = null;
        DeezSpoTag.Services.Download.Fallback.EngineLookupStatus? amazonLookupStatus = null;
        try
        {
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(AmazonResolveTimeout);
            var providerToken = providerTimeout.Token;
            var amazonLookup = await _amazonMusicMetadataService.ResolveTrackLookupAsync(
                state.Title,
                state.Artist,
                state.Album,
                state.DurationMs,
                state.Isrc,
                providerToken).WaitAsync(providerToken);
            resolved = amazonLookup.Value;
            amazonLookupEvidence = IncludeFailure(amazonLookup.Evidence, amazonLookup.Failure);
            // Judge the same evidence the candidate carries, including a typed failure that
            // had to be appended: an operational failure must never look like completed-empty.
            amazonLookupStatus = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
                .ResolveLookupStatus(resolved is not null, amazonLookupEvidence);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Central identity resolver timed out resolving Amazon identity.");
            candidates.Add(Rejected(Amazon, "amazon-timeout"));
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Central identity resolver failed resolving Amazon identity.");
            candidates.Add(RejectedFailedLookup(Amazon, "amazon-error", ex));
            return;
        }

        if (resolved == null || string.IsNullOrWhiteSpace(resolved.Id))
        {
            candidates.Add(Rejected(Amazon, "amazon-unresolved", amazonLookupStatus, amazonLookupEvidence));
            return;
        }

        if (state.IsYouTubeSource)
        {
            var source = ToMatchSource(state);
            var match = new TrackMatchCandidate(resolved.Id, resolved.Isrc, resolved.Title,
                resolved.Artist, resolved.Album, resolved.DurationMs);
            var sourceIsrc = TrackCandidateValidator.NormalizeIsrc(source.Isrc);
            var candidateIsrc = TrackCandidateValidator.NormalizeIsrc(match.Isrc);
            var isrcContradiction = !string.Equals(candidateIsrc, sourceIsrc, StringComparison.Ordinal);
            // A missing candidate ISRC (when the source has one) or a required candidate
            // duration is absent evidence, not proof of a different recording. When the
            // source itself has no ISRC, retain the previous metadata-validation path.
            var missingEvidence =
                (!string.IsNullOrEmpty(sourceIsrc) && string.IsNullOrEmpty(candidateIsrc))
                || (source.DurationMs is > 0 && match.DurationMs is not > 0);
            var validation = missingEvidence
                ? new TrackCandidateValidationResult(false, "missing_recording_evidence", 0)
                : TrackCandidateValidator.Validate(source, match,
                    new(RequireCandidateDurationWhenSourceHasDuration: true));
            if (isrcContradiction && validation.Accepted)
            {
                validation = new TrackCandidateValidationResult(false, "isrc_mismatch", 0);
            }
            if (isrcContradiction || !validation.Accepted)
            {
                var disposition = FallbackFailureClassifier.ClassifyCandidateRejection(
                    source, match, validation, !missingEvidence);
                var unresolved = disposition == LookupCandidateDisposition.Unresolved;
                var evidence = amazonLookupEvidence?.ToList() ?? [];
                evidence.Add(new LookupRouteEvidence("amazon:recording-verification", true, true, true,
                    unresolved ? FallbackFailureClassifier.IdentityUnresolved : null,
                    Candidates: [new("amazon:recording-verification", resolved.Id, disposition, validation.Reason)]));
                candidates.Add(RejectedWithEvidence(Amazon,
                    unresolved ? "recording-evidence-missing" : "recording-verification-failed", evidence));
                return;
            }
        }
        state.SetMatchedMetadata(resolved.Title, resolved.Artist, resolved.Album, resolved.Isrc, resolved.DurationMs);
        state.AmazonId = resolved.Id;
        state.AmazonUrl = resolved.Url;
        state.Isrc ??= resolved.Isrc;
        candidates.Add(Accepted(Amazon, state.AmazonId, state.AmazonUrl, "amazon-native", coverUrl: resolved.CoverUrl,
            lookupStatus: amazonLookupStatus, lookupEvidence: amazonLookupEvidence));
    }

    private static PlatformIdentityCandidate Accepted(
        string platform,
        string? id,
        string? url,
        string source,
        double score = 1d,
        string? coverUrl = null,
        DeezSpoTag.Services.Download.Fallback.EngineLookupStatus? lookupStatus = null,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? lookupEvidence = null)
    {
        // A validated positive may win despite a sibling route failing. Keep that failure on
        // the accepted candidate too, so diagnostics survive without ever changing acceptance.
        var selected = FallbackFailureClassifier.SelectLookupFailure(lookupEvidence);
        return new PlatformIdentityCandidate(platform, id, url, source, true, null, score, coverUrl,
            selected?.FailureClass, selected?.HttpStatusCode, lookupStatus, lookupEvidence);
    }

    private static PlatformIdentityCandidate Rejected(string platform, string reason,
        DeezSpoTag.Services.Download.Fallback.EngineLookupStatus? lookupStatus = null,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? lookupEvidence = null)
        => new(platform, null, null, "central", false, reason,
            LookupStatus: lookupStatus, LookupEvidence: lookupEvidence);

    private static PlatformIdentityCandidate RejectedFailedLookup(string platform, string reason, Exception failure)
        => new(
            platform, null, null, "central", false, reason,
            FailureClass: FallbackFailureClassifier.Classify(failure),
            HttpStatusCode: FindHttpStatus(failure));

    /// <summary>
    /// One interpretation of native evidence for a rejected candidate: the status comes from
    /// the shared reducer and the diagnostic fields from its single selected failure route.
    /// </summary>
    private static PlatformIdentityCandidate RejectedWithEvidence(
        string platform,
        string reason,
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence)
    {
        var selected = FallbackFailureClassifier.SelectLookupFailure(evidence);
        return Rejected(platform, reason,
            FallbackFailureClassifier.ResolveLookupStatus(false, evidence ?? []), evidence) with
        {
            FailureClass = selected?.FailureClass,
            HttpStatusCode = selected?.HttpStatusCode
        };
    }

    /// <summary>
    /// A typed failure is inspected even when other routes answered: if it is not already
    /// represented by a classified route, append it so it can never be read as completed-empty.
    /// </summary>
    private static IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence> IncludeFailure(
        IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence,
        Exception? failure)
    {
        var routes = evidence?.ToList() ?? new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
        if (failure is null)
        {
            return routes;
        }

        var detail = DeezSpoTag.Core.Security.LogSanitizer.OneLine(failure.Message);
        if (!routes.Any(route =>
            !string.IsNullOrWhiteSpace(route.FailureClass)
            && string.Equals(route.Detail, detail, StringComparison.Ordinal)))
        {
            routes.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                "provider:failure", true, false, false,
                FallbackFailureClassifier.Classify(failure), FindHttpStatus(failure), detail));
        }

        return routes;
    }

    private static int? FindHttpStatus(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Http.HttpRequestException { StatusCode: { } status })
            {
                return (int)status;
            }
        }
        return null;
    }

    private static bool HasSearchSignal(IdentityState state)
        => !string.IsNullOrWhiteSpace(state.Isrc)
           || (!string.IsNullOrWhiteSpace(state.Title) && !string.IsNullOrWhiteSpace(state.Artist));

    private static string? NormalizePlatform(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string? NormalizeDeezerTrackId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        return long.TryParse(normalized, out var numeric) && numeric > 0
            ? numeric.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) && number > 0
            ? number
            : null;

    private static string? BuildSpotifyUrl(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : $"https://open.spotify.com/track/{Uri.EscapeDataString(id.Trim())}";

    private static string? BuildDeezerUrl(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : $"https://www.deezer.com/track/{Uri.EscapeDataString(id.Trim())}";

    private static string? BuildAppleUrl(string? id, string storefront)
        => string.IsNullOrWhiteSpace(id) ? null : $"https://music.apple.com/{storefront}/song/{Uri.EscapeDataString(id.Trim())}?i={Uri.EscapeDataString(id.Trim())}";

    private static string? BuildQobuzUrl(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : $"https://play.qobuz.com/track/{Uri.EscapeDataString(id.Trim())}";

    private sealed class IdentityState
    {
        public bool IsYouTubeSource { get; set; }
        private TrackMatchSource? MatchedMetadata { get; set; }

        // Keep source metadata intact for all recording checks. Only presentation uses the verified catalog.
        public void SetMatchedMetadata(string? title, string? artist, string? album, string? isrc, int? durationMs)
        {
            if (!IsYouTubeSource || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) || durationMs is not > 0)
                return;
            if (MatchedMetadata is null || (string.IsNullOrWhiteSpace(MatchedMetadata.Album) && !string.IsNullOrWhiteSpace(album)))
                MatchedMetadata = new TrackMatchSource(isrc, title, artist, album, durationMs);
        }
        public string? ConversionQuery { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? Isrc { get; set; }
        public int? DurationMs { get; set; }
        public string? SpotifyId { get; set; }
        public string? SpotifyUrl { get; set; }
        public string? DeezerId { get; set; }
        public string? DeezerUrl { get; set; }
        public string? DeezerAlbumId { get; set; }
        public string? DeezerAlbumTitle { get; set; }
        public string? DeezerAlbumCoverUrl { get; set; }
        public string? AppleId { get; set; }
        public string? AppleUrl { get; set; }
        public string? AppleAlbumId { get; set; }
        public string? AppleAlbumName { get; set; }
        public string? AppleArtistName { get; set; }
        public string? AppleIsrc { get; set; }
        public int? AppleDurationMs { get; set; }
        public string? QobuzId { get; set; }
        public string? QobuzUrl { get; set; }
        public string? TidalId { get; set; }
        public string? TidalUrl { get; set; }
        public string? TidalAudioQuality { get; set; }
        public List<string>? TidalMediaTags { get; set; }
        public List<string>? TidalAudioModes { get; set; }
        public string? AmazonId { get; set; }
        public string? AmazonUrl { get; set; }
        public string? PreferredReleaseType { get; set; }
        public string? YouTubeMusicId { get; set; }
        public string? YouTubeMusicUrl { get; set; }
        public string? ResolvedYouTubeSongId { get; set; }
        public string? ResolvedYouTubeSongUrl { get; set; }
        public int? ResolvedYouTubeSongDurationMs { get; set; }
        public string? OriginalYouTubeMusicId { get; set; }
        public string? OriginalYouTubeMusicUrl { get; set; }

        public static IdentityState FromRequest(TrackIdentityResolutionRequest request)
        {
            var isYouTubeSource = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(request.SourceUrl) is not null
                || request.SourcePlatform is "ytmusic" or "youtube";
            return new IdentityState
            {
                IsYouTubeSource = isYouTubeSource,
                Title = EmptyToNull(request.Title),
                Artist = EmptyToNull(request.Artist),
                Album = EmptyToNull(request.Album),
                Isrc = EmptyToNull(request.Isrc),
                DurationMs = request.DurationMs is > 0 ? request.DurationMs : null,
                SpotifyId = EmptyToNull(request.SpotifyId),
                SpotifyUrl = BuildSpotifyUrl(request.SpotifyId),
                DeezerId = NormalizeDeezerTrackId(request.DeezerId),
                DeezerUrl = BuildDeezerUrl(request.DeezerId),
                AppleId = EmptyToNull(request.AppleId),
                AppleUrl = BuildAppleUrl(request.AppleId, DefaultStorefront),
                AppleAlbumName = EmptyToNull(request.Album),
                AppleIsrc = EmptyToNull(request.Isrc),
                AppleDurationMs = request.DurationMs is > 0 ? request.DurationMs : null,
                QobuzId = EmptyToNull(request.QobuzId),
                QobuzUrl = BuildQobuzUrl(request.QobuzId),
                TidalId = EmptyToNull(request.TidalId),
                TidalUrl = string.IsNullOrWhiteSpace(request.TidalId) ? null : $"https://tidal.com/browse/track/{request.TidalId.Trim()}",
                TidalAudioQuality = EmptyToNull(request.TidalAudioQuality),
                TidalMediaTags = request.TidalMediaTags is { Count: > 0 } ? new List<string>(request.TidalMediaTags) : null,
                TidalAudioModes = request.TidalAudioModes is { Count: > 0 } ? new List<string>(request.TidalAudioModes) : null,
                AmazonId = EngineLinkParser.NormalizeAmazonTrackId(request.AmazonId),
                AmazonUrl = string.IsNullOrWhiteSpace(request.AmazonId) ? null : $"https://music.amazon.com/tracks/{request.AmazonId.Trim()}",
                PreferredReleaseType = request.PreferredReleaseType?.Trim().ToLowerInvariant(),
                // The matrix YouTube identity is the validated SONG; the exact selected item is
                // retained separately as provenance. A browser cannot seed either field.
                YouTubeMusicId = isYouTubeSource
                    ? (request.TrustPersistedSongIdentity ? EmptyToNull(request.ResolvedYouTubeSongId) : null)
                    : NormalizeSeededYouTubeId(request.YouTubeMusicId, request.YouTubeMusicUrl),
                YouTubeMusicUrl = isYouTubeSource
                    ? (request.TrustPersistedSongIdentity ? NormalizeSeededYouTubeUrl(request.ResolvedYouTubeSongUrl) : null)
                    : NormalizeSeededYouTubeUrl(request.YouTubeMusicUrl),
                OriginalYouTubeMusicId = isYouTubeSource
                    ? DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(request.SourceUrl)
                    : NormalizeSeededYouTubeId(request.OriginalYouTubeMusicId, request.OriginalYouTubeMusicUrl),
                OriginalYouTubeMusicUrl = isYouTubeSource
                    ? request.SourceUrl
                    : NormalizeSeededYouTubeUrl(request.OriginalYouTubeMusicUrl),
                ResolvedYouTubeSongId = request.TrustPersistedSongIdentity ? EmptyToNull(request.ResolvedYouTubeSongId) : null,
                ResolvedYouTubeSongUrl = request.TrustPersistedSongIdentity ? NormalizeSeededYouTubeUrl(request.ResolvedYouTubeSongUrl) : null,
                ResolvedYouTubeSongDurationMs = request.TrustPersistedSongIdentity && request.ResolvedYouTubeSongDurationMs is > 0
                    ? request.ResolvedYouTubeSongDurationMs
                    : null
            };
        }

        public IdentityState Clone()
            => new()
            {
                IsYouTubeSource = IsYouTubeSource,
                ConversionQuery = ConversionQuery,
                MatchedMetadata = MatchedMetadata,
                Title = Title,
                Artist = Artist,
                Album = Album,
                Isrc = Isrc,
                DurationMs = DurationMs,
                SpotifyId = SpotifyId,
                SpotifyUrl = SpotifyUrl,
                DeezerId = DeezerId,
                DeezerUrl = DeezerUrl,
                DeezerAlbumId = DeezerAlbumId,
                DeezerAlbumTitle = DeezerAlbumTitle,
                DeezerAlbumCoverUrl = DeezerAlbumCoverUrl,
                AppleId = AppleId,
                AppleUrl = AppleUrl,
                AppleAlbumId = AppleAlbumId,
                AppleAlbumName = AppleAlbumName,
                AppleArtistName = AppleArtistName,
                AppleIsrc = AppleIsrc,
                AppleDurationMs = AppleDurationMs,
                QobuzId = QobuzId,
                QobuzUrl = QobuzUrl,
                TidalId = TidalId,
                TidalUrl = TidalUrl,
                TidalAudioQuality = TidalAudioQuality,
                TidalMediaTags = TidalMediaTags is null ? null : new List<string>(TidalMediaTags),
                TidalAudioModes = TidalAudioModes is null ? null : new List<string>(TidalAudioModes),
                AmazonId = AmazonId,
                AmazonUrl = AmazonUrl,
                PreferredReleaseType = PreferredReleaseType,
                YouTubeMusicId = YouTubeMusicId,
                YouTubeMusicUrl = YouTubeMusicUrl,
                ResolvedYouTubeSongId = ResolvedYouTubeSongId,
                ResolvedYouTubeSongUrl = ResolvedYouTubeSongUrl,
                ResolvedYouTubeSongDurationMs = ResolvedYouTubeSongDurationMs
            };

        public void MergeMissingFrom(IdentityState candidate)
        {
            if (candidate.MatchedMetadata is { } metadata)
                SetMatchedMetadata(metadata.Title, metadata.Artist, metadata.Album, metadata.Isrc, metadata.DurationMs);
            Title ??= candidate.Title;
            Artist ??= candidate.Artist;
            Album ??= candidate.Album;
            Isrc ??= candidate.Isrc;
            DurationMs ??= candidate.DurationMs;
            SpotifyId ??= candidate.SpotifyId;
            SpotifyUrl ??= candidate.SpotifyUrl;
            DeezerId ??= candidate.DeezerId;
            DeezerUrl ??= candidate.DeezerUrl;
            DeezerAlbumId ??= candidate.DeezerAlbumId;
            DeezerAlbumTitle ??= candidate.DeezerAlbumTitle;
            DeezerAlbumCoverUrl ??= candidate.DeezerAlbumCoverUrl;
            AppleId ??= candidate.AppleId;
            AppleUrl ??= candidate.AppleUrl;
            AppleAlbumId ??= candidate.AppleAlbumId;
            AppleAlbumName ??= candidate.AppleAlbumName;
            AppleArtistName ??= candidate.AppleArtistName;
            AppleIsrc ??= candidate.AppleIsrc;
            AppleDurationMs ??= candidate.AppleDurationMs;
            QobuzId ??= candidate.QobuzId;
            QobuzUrl ??= candidate.QobuzUrl;
            TidalId ??= candidate.TidalId;
            TidalUrl ??= candidate.TidalUrl;
            TidalAudioQuality ??= candidate.TidalAudioQuality;
            if (TidalMediaTags is null && candidate.TidalMediaTags is not null)
            {
                TidalMediaTags = new List<string>(candidate.TidalMediaTags);
            }
            if (TidalAudioModes is null && candidate.TidalAudioModes is not null)
            {
                TidalAudioModes = new List<string>(candidate.TidalAudioModes);
            }
            AmazonId ??= candidate.AmazonId;
            AmazonUrl ??= candidate.AmazonUrl;
            // A YouTube origin never adopts a clone's video identity: the exact source video
            // is authoritative, so only non-YouTube origins fill a missing identity here.
            if (!IsYouTubeSource)
            {
                YouTubeMusicId ??= candidate.YouTubeMusicId;
                YouTubeMusicUrl ??= candidate.YouTubeMusicUrl;
                OriginalYouTubeMusicId ??= candidate.OriginalYouTubeMusicId;
                OriginalYouTubeMusicUrl ??= candidate.OriginalYouTubeMusicUrl;
            }
        }

        public TrackIdentityResolution ToResolution(IReadOnlyList<PlatformIdentityCandidate> candidates)
            => new(
                MatchedMetadata?.Title ?? Title,
                MatchedMetadata?.Artist ?? Artist,
                MatchedMetadata?.Album ?? Album,
                MatchedMetadata?.Isrc ?? Isrc,
                MatchedMetadata?.DurationMs ?? DurationMs,
                SpotifyId,
                SpotifyUrl ?? BuildSpotifyUrl(SpotifyId),
                DeezerId,
                DeezerUrl ?? BuildDeezerUrl(DeezerId),
                AppleId,
                AppleUrl ?? BuildAppleUrl(AppleId, DefaultStorefront),
                AppleAlbumId,
                AppleAlbumName,
                AppleArtistName,
                AppleIsrc,
                AppleDurationMs,
                QobuzId,
                QobuzUrl ?? BuildQobuzUrl(QobuzId),
                TidalId,
                TidalUrl ?? (string.IsNullOrWhiteSpace(TidalId) ? null : $"https://tidal.com/browse/track/{TidalId}"),
                AmazonId,
                AmazonUrl ?? (string.IsNullOrWhiteSpace(AmazonId) ? null : $"https://music.amazon.com/tracks/{AmazonId}"),
                candidates,
                YouTubeMusicId,
                YouTubeMusicUrl,
                ResolvedYouTubeSongId,
                ResolvedYouTubeSongUrl,
                ResolvedYouTubeSongDurationMs,
                OriginalYouTubeMusicId,
                OriginalYouTubeMusicUrl,
                DeezerAlbumId,
                DeezerAlbumTitle,
                DeezerAlbumCoverUrl,
                TidalAudioQuality,
                TidalMediaTags,
                TidalAudioModes);

        private static string? EmptyToNull(string? value)
            => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>A seeded YouTube identity is only honored when it is a real video id.</summary>
        private static string? NormalizeSeededYouTubeId(string? youTubeMusicId, string? youTubeMusicUrl)
            => NullIfBlank(DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(youTubeMusicUrl))
                ?? (string.IsNullOrWhiteSpace(youTubeMusicId)
                    || DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId($"https://music.youtube.com/watch?v={youTubeMusicId.Trim()}") is null
                        ? null
                        : youTubeMusicId.Trim());

        /// <summary>A seeded YouTube URL is only honored when it carries a real video id.</summary>
        private static string? NormalizeSeededYouTubeUrl(string? youTubeMusicUrl)
            => DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(youTubeMusicUrl) is null
                ? null
                : youTubeMusicUrl!.Trim();
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
