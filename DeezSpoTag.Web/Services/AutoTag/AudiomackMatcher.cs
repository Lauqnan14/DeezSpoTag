using System.Globalization;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services.Audiomack;

namespace DeezSpoTag.Web.Services.AutoTag;

/// <summary>
/// AutoTag matcher for Audiomack. Anonymous by design: requests reuse the
/// app's existing self-healing two-legged OAuth signing (see
/// <see cref="AudiomackApiClient"/>) — no user credentials, no PlatformAuthService
/// entry. Matching is id/URL-first (embedded AUDIOMACK id/url tags, mirroring
/// Boomplay's match_by_id) and falls back to text search scored through the shared
/// OneTagger matching core. Only metadata Audiomack reliably provides is written;
/// the descriptor deliberately does not claim BPM, key or lyrics (Audiomack
/// exposes none), but it does claim ISRC — the payload carries <c>isrc</c> and the
/// matcher maps it.
/// </summary>
public sealed class AudiomackMatcher
{
    private static readonly string[] TrackIdTagKeys =
    {
        "AUDIOMACK_TRACK_ID",
        "AUDIOMACK_ID",
        "AUDIOMACKID"
    };

    private static readonly string[] UrlTagKeys =
    {
        "URL",
        "WWW",
        "SOURCEURL",
        "SOURCE_URL",
        "AUDIOMACK_URL"
    };

    private static readonly string[] AudiomackUrlTagKeys = ["AUDIOMACK_URL"];

    private readonly AudiomackApiClient _apiClient;
    private readonly ILogger<AudiomackMatcher> _logger;

    public AudiomackMatcher(AudiomackApiClient apiClient, ILogger<AudiomackMatcher> logger)
    {
        _apiClient = apiClient;
        _logger = logger;
    }

    public async Task<AutoTagMatchResult?> MatchAsync(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        AudiomackMatchConfig config,
        CancellationToken cancellationToken)
    {
        await ArtistAliasGateway.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        var resolvedConfig = NormalizeConfig(config);
        if (!TryGetCoherentTaggedIdentity(info, out var taggedTrackIds, out var taggedSongPaths, out var contradiction))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack matching aborted: {Reason}", contradiction);
            }
            return null;
        }

        // A tagged identity that resolves to a different song than another
        // Audiomack-specific tag claims is a contradiction, not a lookup miss.
        // It is decided before any lookup: neither an ID match nor text search
        // may silently pick a winner for contradictory tags.
        if (taggedTrackIds.Count > 0 && taggedSongPaths.Count > 0
            && !await TagsAgree(taggedTrackIds, taggedSongPaths, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Audiomack matching aborted: tagged id and tagged url disagree on the song");
            return null;
        }

        if (resolvedConfig.MatchById)
        {
            var byId = await TryMatchByIdAsync(info, resolvedConfig, matchingConfig, taggedTrackIds, taggedSongPaths, cancellationToken).ConfigureAwait(false);
            if (byId != null)
            {
                return byId;
            }
        }

        return await TryMatchBySearchAsync(info, matchingConfig, resolvedConfig, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutoTagMatchResult?> TryMatchByIdAsync(
        AutoTagAudioInfo info,
        AudiomackMatchConfig config,
        AutoTagMatchingConfig matchingConfig,
        IReadOnlyList<string> taggedTrackIds,
        IReadOnlyList<string> taggedSongPaths,
        CancellationToken cancellationToken)
    {
        var trackIds = taggedTrackIds;
        var songPaths = taggedSongPaths;

        // Coherent tagged track id(s) first, then tagged song paths.
        foreach (var trackId in trackIds)
        {
            var candidates = await _apiClient.SearchSongsAsync(trackId, config.SearchLimit, cancellationToken).ConfigureAwait(false);
            var exact = candidates.FirstOrDefault(candidate =>
                string.Equals(AudiomackIdNormalizer.NormalizeTrackId(candidate.Id), trackId, StringComparison.Ordinal)
                && !AudiomackTaxonomy.IsNonMusicCandidate(candidate));
            if (exact == null)
            {
                continue;
            }

            var hydrated = await HydrateSelectedAsync(exact, sourceInfo: info, matchingConfig: matchingConfig, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated is not null && AcceptHydratedIdMatch(hydrated, info, matchingConfig, trackIds, songPaths, "id") is { } idResult)
            {
                return idResult;
            }
        }

        // Path lookup: an embedded Audiomack URL carries the artist/song slugs.
        foreach (var parts in songPaths.Select(songPath => songPath.Split('/', 2)))
        {
            var song = await _apiClient.GetSongAsync(parts[0], parts[1], cancellationToken).ConfigureAwait(false);
            if (song == null)
            {
                continue;
            }

            var hydrated = await HydrateSelectedAsync(song, alreadyFetchedSong: true, sourceInfo: info, matchingConfig: matchingConfig, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated is not null && AcceptHydratedIdMatch(hydrated, info, matchingConfig, trackIds, songPaths, "url") is { } urlResult)
            {
                return urlResult;
            }
        }

        return null;
    }

    private AutoTagMatchResult? AcceptHydratedIdMatch(
        AudiomackSongCandidate hydrated,
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        IReadOnlyList<string> trackIds,
        IReadOnlyList<string> songPaths,
        string matchKind)
    {
        if (AudiomackTaxonomy.IsNonMusicCandidate(hydrated))
        {
            return null;
        }
        if (!TagsCorroborate(hydrated, trackIds, songPaths))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack {Kind}-match rejected: hydrated identity contradicts the tagged identity", matchKind);
            }
            return null;
        }
        if (!AudiomackIdNormalizer.TryGetSongIdentity(hydrated, out _, out _, out _))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack {Kind}-match rejected: incoherent-identity", matchKind);
            }
            return null;
        }
        if (!EvaluateCandidate(info, hydrated, matchingConfig, out var reason))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack {Kind}-match rejected: {Reason}", matchKind, reason);
            }
            return null;
        }
        return ToMatchResult(hydrated, accuracy: 1.0d, "id");
    }

    private static bool TagsCorroborate(
        AudiomackSongCandidate hydrated,
        IReadOnlyList<string> trackIds,
        IReadOnlyList<string> songPaths)
    {
        if (trackIds.Any(expectedId => !string.Equals(AudiomackIdNormalizer.NormalizeTrackId(hydrated.Id), expectedId, StringComparison.Ordinal)))
        {
            return false;
        }

        if (songPaths.Count > 0)
        {
            string? hydratedPath = null;
            if (AudiomackIdNormalizer.TryGetSongIdentity(hydrated, out _, out var path, out _) && path is not null)
            {
                hydratedPath = path;
            }
            else if (!string.IsNullOrWhiteSpace(hydrated.Url) || !string.IsNullOrWhiteSpace(hydrated.UrlSlug))
            {
                // Payload claims a URL but it cannot be validated: cannot corroborate.
                return false;
            }

            if (songPaths.Any(expectedPath => hydratedPath is not null
                && !string.Equals(hydratedPath, expectedPath, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves the tagged track id through the signed API and requires the
    /// result to describe the same song as the tagged URL. Audiomack song URLs
    /// carry no numeric id, so agreement can only be decided this way.
    /// </summary>
    private async Task<bool> TagsAgree(
        IReadOnlyList<string> trackIds,
        IReadOnlyList<string> songPaths,
        CancellationToken cancellationToken)
    {
        if (trackIds.Count == 0 || songPaths.Count == 0)
        {
            return true;
        }

        var taggedId = trackIds[0];
        var taggedPath = songPaths[0];
        var expected = new AudiomackSongCandidate(
            Id: taggedId, Title: null, Artist: null, Album: null, Genre: null, Mood: null,
            Isrc: null, Label: null, DurationSeconds: null, ArtworkUrl: null,
            ReleasedDate: null, Url: null, UrlSlug: null, ArtistSlug: null,
            UploaderName: null, AlbumId: null);

        var parts = taggedPath.Split('/', 2);
        var song = await _apiClient.GetSongAsync(parts[0], parts[1], cancellationToken).ConfigureAwait(false);
        if (song == null)
        {
            // The tagged URL no longer resolves; that is an unavailable
            // identifier, not proof of a contradiction.
            return true;
        }

        return AudiomackIdNormalizer.IsSameSong(expected, song, out _);
    }

    /// <summary>
    /// The embedded Audiomack-specific ID/URL tags must agree with each other
    /// before any lookup is attempted; otherwise no ID match is produced and
    /// the disagreement is not resolved silently through text search.
    /// </summary>
    private static bool TryGetCoherentTaggedIdentity(
        AutoTagAudioInfo info,
        out IReadOnlyList<string> trackIds,
        out IReadOnlyList<string> songPaths,
        out string contradiction)
    {
        contradiction = string.Empty;
        trackIds = ReadTagValues(info, TrackIdTagKeys)
            .Select(AudiomackIdNormalizer.NormalizeTrackId)
            .Where(value => value is not null)
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToList();

        var specificUrls = ReadTagValues(info, AudiomackUrlTagKeys);
        var genericUrls = ReadTagValues(info, UrlTagKeys.Where(key => !string.Equals(key, "AUDIOMACK_URL", StringComparison.OrdinalIgnoreCase)).ToArray());
        var usableUrls = specificUrls.Count > 0 ? specificUrls : genericUrls;
        songPaths = usableUrls
            .Select(url => AudiomackIdNormalizer.TryGetCanonicalSongPath(url, out var path) ? path : null)
            .Where(path => path is not null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (trackIds.Count > 1)
        {
            contradiction = "conflicting-tagged-track-ids";
            return false;
        }

        if (songPaths.Count > 1)
        {
            contradiction = "conflicting-tagged-song-urls";
            return false;
        }

        return true;
    }

    private async Task<AutoTagMatchResult?> TryMatchBySearchAsync(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        AudiomackMatchConfig config,
        CancellationToken cancellationToken)
    {
        var queries = await BuildSearchQueriesAsync(info, cancellationToken).ConfigureAwait(false);
        if (queries.Count == 0)
        {
            return null;
        }

        var candidates = await SearchCandidatesAsync(queries, config, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return null;
        }

        var usable = FilterUsableCandidates(info, matchingConfig, candidates);
        if (usable.Count == 0)
        {
            return null;
        }

        var unique = CollapseDuplicateCandidates(usable);
        var comparisonInfo = CreateAliasComparisonInfo(info);
        var selectors = CreateTrackSelectors();
        var ranked = OneTaggerMatching.MatchTrackRanked(
            comparisonInfo,
            unique.Select(pair => pair.Track).ToList(),
            matchingConfig,
            selectors,
            matchArtist: true);
        if (ranked.Count == 0)
        {
            return null;
        }

        var byTrack = unique.ToDictionary(pair => pair.Track,
            (IEqualityComparer<AutoTagTrack>)ReferenceEqualityComparer.Instance);
        var ordered = OrderCandidateSelections(ranked, byTrack, info);
        var completed = await HydrateSearchCandidatesAsync(
            ordered,
            info,
            matchingConfig,
            cancellationToken).ConfigureAwait(false);
        var finalRanked = RankCompletedCandidates(comparisonInfo, completed, matchingConfig, selectors, info);
        if (finalRanked.Count == 0)
        {
            return null;
        }

        var completedByTrack = completed.ToDictionary(pair => pair.Track);
        if (IsAmbiguousCompletedMatch(finalRanked, info, matchingConfig, completedByTrack))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack completed text-match ambiguous: equally supported different recordings");
            }
            return null;
        }

        return new AutoTagMatchResult
        {
            Accuracy = finalRanked[0].Accuracy,
            Track = finalRanked[0].Track,
            MatchStrategy = "text"
        };
    }

    private static async Task<List<string>> BuildSearchQueriesAsync(
        AutoTagAudioInfo info,
        CancellationToken cancellationToken)
    {
        var artist = OneTaggerMatching.CleanArtistSearching(
            info.Artists.Count > 0 ? string.Join(" ", info.Artists) : info.Artist);
        var cleanTitle = OneTaggerMatching.CleanTitle(info.Title);
        var query = $"{artist} {cleanTitle}".Trim();
        if (query.Length == 0)
        {
            return [];
        }

        var names = await ArtistAliasGateway.GetGroupNamesAsync(
            info.Artists.FirstOrDefault() ?? info.Artist, cancellationToken).ConfigureAwait(false);
        var queries = new List<string> { query };
        if (names.Count > 1)
        {
            queries.AddRange(names.Select(name =>
                $"{OneTaggerMatching.CleanArtistSearching(name)} {cleanTitle}".Trim()));
        }

        return queries
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<AudiomackSongCandidate>> SearchCandidatesAsync(
        List<string> queries,
        AudiomackMatchConfig config,
        CancellationToken cancellationToken)
    {
        var candidates = new List<AudiomackSongCandidate>();
        foreach (var aliasQuery in queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidates.AddRange(await _apiClient.SearchSongsAsync(
                aliasQuery,
                Math.Max(config.SearchLimit, 5),
                cancellationToken,
                strictErrors: queries.Count > 1).ConfigureAwait(false));
        }

        return candidates;
    }

    private List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)> FilterUsableCandidates(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        IEnumerable<AudiomackSongCandidate> candidates)
    {
        var usable = new List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)>();
        foreach (var candidate in candidates)
        {
            if (AudiomackTaxonomy.IsNonMusicCandidate(candidate) || !HasRecordingArtist(candidate))
            {
                continue;
            }

            var track = ToAutoTagTrack(candidate);
            if (track == null)
            {
                continue;
            }

            if (EvaluateCandidate(info, candidate, matchingConfig, out var reason))
            {
                usable.Add((candidate, track));
                continue;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack candidate {TrackId} rejected: {Reason}", candidate.Id, reason);
            }
        }

        return usable;
    }

    private static List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)> CollapseDuplicateCandidates(
        IEnumerable<(AudiomackSongCandidate Candidate, AutoTagTrack Track)> usable)
    {
        var unique = new List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)>();
        var seenIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in usable)
        {
            var key = AudiomackIdNormalizer.NormalizeTrackId(pair.Candidate.Id)
                ?? (AudiomackIdNormalizer.TryGetCanonicalSongPath(pair.Candidate.Url, out var path) ? path : pair.Candidate.UrlSlug);
            if (key is null || seenIdentities.Add(key))
            {
                unique.Add(pair);
            }
        }

        return unique;
    }

    private static OneTaggerMatching.TrackSelectors<AutoTagTrack> CreateTrackSelectors()
        => new(
            track => ArtistAliasGateway.ResolveTitleCredit(track.Title),
            _ => null,
            track => CanonicalArtistCredits(track.Artists.Count > 0 ? track.Artists : track.AlbumArtists),
            track => track.Duration,
            track => track.ReleaseDate);

    private static List<(OneTaggerMatching.MatchSelection<AutoTagTrack> Selection, (AudiomackSongCandidate Candidate, AutoTagTrack Track) Pair)> OrderCandidateSelections(
        List<OneTaggerMatching.MatchSelection<AutoTagTrack>> ranked,
        Dictionary<AutoTagTrack, (AudiomackSongCandidate Candidate, AutoTagTrack Track)> byTrack,
        AutoTagAudioInfo info)
    {
        // MatchTrackRanked can list the same track twice (exact fallback plus its
        // fuzzy entry). Hydrate each Audiomack identity exactly once.
        return ranked
            .DistinctBy(static selection => selection.Track)
            .Select(selection => (Selection: selection, Pair: byTrack[selection.Track]))
            .OrderByDescending(entry => HasMatchingIsrc(info, entry.Pair.Candidate))
            .ThenByDescending(entry => entry.Selection.Accuracy)
            .ThenByDescending(entry => MatchesKnownAlbum(info, entry.Pair.Candidate))
            .ToList();
    }

    private async Task<List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)>> HydrateSearchCandidatesAsync(
        List<(OneTaggerMatching.MatchSelection<AutoTagTrack> Selection, (AudiomackSongCandidate Candidate, AutoTagTrack Track) Pair)> ordered,
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        CancellationToken cancellationToken)
    {
        var completed = new List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)>();
        foreach (var entry in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hydrated = await HydrateSelectedAsync(
                entry.Pair.Candidate,
                sourceInfo: info,
                matchingConfig: matchingConfig,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated == null || AudiomackTaxonomy.IsNonMusicCandidate(hydrated))
            {
                continue;
            }

            // The completed metadata must still prove the selected recording and
            // pass every source gate; the pre-hydration score is never reused.
            if (!AudiomackIdNormalizer.TryGetSongIdentity(hydrated, out _, out _, out _))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Audiomack hydrated candidate rejected: incoherent-identity");
                }
                continue;
            }

            if (!AudiomackIdNormalizer.IsSameSong(entry.Pair.Candidate, hydrated, out _))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Audiomack hydrated candidate rejected: detail response conflicts with the selected identity");
                }
                continue;
            }

            if (!EvaluateCandidate(info, hydrated, matchingConfig, out var rejectionReason))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Audiomack hydrated candidate {TrackId} rejected: {Reason}; source ISRC {SourceIsrc}, provider ISRC {ProviderIsrc}",
                        hydrated.Id, rejectionReason, info.Isrc, hydrated.Isrc);
                }
                continue;
            }

            var finalTrack = ToAutoTagTrack(hydrated);
            if (finalTrack is not null)
            {
                completed.Add((hydrated, finalTrack));
            }
        }

        return completed;
    }

    private static List<OneTaggerMatching.MatchSelection<AutoTagTrack>> RankCompletedCandidates(
        AutoTagAudioInfo comparisonInfo,
        List<(AudiomackSongCandidate Candidate, AutoTagTrack Track)> completed,
        AutoTagMatchingConfig matchingConfig,
        OneTaggerMatching.TrackSelectors<AutoTagTrack> selectors,
        AutoTagAudioInfo sourceInfo)
    {
        var completedByTrack = completed.ToDictionary(pair => pair.Track);
        return OneTaggerMatching.MatchTrackRanked(
                comparisonInfo,
                completed.Select(pair => pair.Track).ToList(),
                matchingConfig,
                selectors,
                matchArtist: true)
            .DistinctBy(selection => selection.Track)
            .OrderByDescending(selection => HasMatchingIsrc(sourceInfo, completedByTrack[selection.Track].Candidate))
            .ThenByDescending(selection => selection.Accuracy)
            .ThenByDescending(selection => MatchesKnownAlbum(sourceInfo, completedByTrack[selection.Track].Candidate))
            .ToList();
    }

    private static bool IsAmbiguousCompletedMatch(
        List<OneTaggerMatching.MatchSelection<AutoTagTrack>> finalRanked,
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        Dictionary<AutoTagTrack, (AudiomackSongCandidate Candidate, AutoTagTrack Track)> completedByTrack)
        => finalRanked.Count > 1
           && matchingConfig.MultipleMatches == MultipleMatchesSort.Default
           && IsEquallySupported(
               finalRanked[0],
               finalRanked[1],
               info,
               completedByTrack[finalRanked[0].Track].Candidate,
               completedByTrack[finalRanked[1].Track].Candidate)
           && !SameIdentity(
               completedByTrack[finalRanked[0].Track].Candidate,
               completedByTrack[finalRanked[1].Track].Candidate);

    private static bool HasRecordingArtist(AudiomackSongCandidate candidate)
        => !string.IsNullOrWhiteSpace(candidate.Artist)
           || candidate.Artists.Any(value => !string.IsNullOrWhiteSpace(value));

    private static bool HasMatchingIsrc(AutoTagAudioInfo info, AudiomackSongCandidate candidate)
    {
        var source = AudiomackIdNormalizer.NormalizeIsrc(info.Isrc);
        var target = AudiomackIdNormalizer.NormalizeIsrc(candidate.Isrc);
        return source is not null && target is not null && string.Equals(source, target, StringComparison.Ordinal);
    }

    private static bool MatchesKnownAlbum(AutoTagAudioInfo info, AudiomackSongCandidate candidate)
        => !string.IsNullOrWhiteSpace(info.Album)
           && !string.IsNullOrWhiteSpace(candidate.Album)
           && string.Equals(info.Album.Trim(), candidate.Album.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsEquallySupported(
        OneTaggerMatching.MatchSelection<AutoTagTrack> first,
        OneTaggerMatching.MatchSelection<AutoTagTrack> second,
        AutoTagAudioInfo info,
        AudiomackSongCandidate firstCandidate,
        AudiomackSongCandidate secondCandidate)
        => OneTaggerMatching.ScoresEqual(first.Accuracy, second.Accuracy)
           && HasMatchingIsrc(info, firstCandidate) == HasMatchingIsrc(info, secondCandidate)
           && MatchesKnownAlbum(info, firstCandidate) == MatchesKnownAlbum(info, secondCandidate);

    private static bool SameIdentity(AudiomackSongCandidate first, AudiomackSongCandidate second)
        => AudiomackIdNormalizer.IsSameSong(first, second, out _);

    private static AutoTagMatchResult? ToMatchResult(
        AudiomackSongCandidate song,
        double accuracy,
        string strategy)
    {
        var track = ToAutoTagTrack(song);
        if (track == null)
        {
            return null;
        }

        return new AutoTagMatchResult
        {
            Accuracy = accuracy,
            Track = track,
            MatchStrategy = strategy
        };
    }

    internal static AutoTagTrack? ToAutoTagTrack(AudiomackSongCandidate song)
    {
        if (string.IsNullOrWhiteSpace(song.Title))
        {
            return null;
        }

        var artists = CollectArtists(song);
        var genres = AudiomackTaxonomy.CollectGenres(song, promoteStylesWhenEmpty: true, titleCase: true);
        var styles = AudiomackTaxonomy.CollectStyles(song, titleCase: true);
        var moods = AudiomackTaxonomy.CollectMoods(song, titleCase: true);
        TimeSpan? duration = song.DurationSeconds is > 0
            ? TimeSpan.FromSeconds(song.DurationSeconds.Value)
            : null;
        var track = new AutoTagTrack
        {
            Title = song.Title.Trim(),
            Artists = artists,
            Album = string.IsNullOrWhiteSpace(song.Album) ? null : song.Album.Trim(),
            Duration = duration,
            Genres = genres.ToList(),
            Styles = styles.ToList(),
            Mood = moods.Count == 0 ? null : string.Join(", ", moods),
            // Keep the provider's own mood labels for exact whole-label matching
            // elsewhere; the joined Mood string must not be re-split for that.
            MoodValues = moods,
            Label = string.IsNullOrWhiteSpace(song.Label) ? null : song.Label.Trim(),
            Isrc = string.IsNullOrWhiteSpace(song.Isrc) ? null : song.Isrc.Trim(),
            Barcode = string.IsNullOrWhiteSpace(song.Upc) ? null : song.Upc.Trim(),
            Explicit = ParseExplicit(song.Explicit),
            Art = song.ArtworkUrl,
            Url = song.Url,
            TrackId = song.Id,
            // Audiomack's own uploader id is the artist id. There is no distinct
            // album-artist id in its payload, so none is aliased into that field.
            ArtistId = string.IsNullOrWhiteSpace(song.UploaderId) ? null : song.UploaderId.Trim(),
            // Audiomack exposes a single album-scoped id (album_id); it is carried in
            // AlbumId only. It is not aliased into ReleaseId, because Audiomack has no
            // separate release entity to identify.
            AlbumId = song.AlbumId
        };

        if (!string.IsNullOrWhiteSpace(song.Album) && track.Artists.Count > 0)
        {
            track.AlbumArtists = new List<string>(track.Artists);
        }

        if (!string.IsNullOrWhiteSpace(song.ReleasedDate))
        {
            track.ReleaseDate = ParseReleasedDate(song.ReleasedDate);
        }

        return track;
    }

    private async Task<AudiomackSongCandidate?> HydrateSelectedAsync(
        AudiomackSongCandidate song,
        bool alreadyFetchedSong = false,
        AutoTagAudioInfo? sourceInfo = null,
        AutoTagMatchingConfig? matchingConfig = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveSlugs(song, out var artistSlug, out var songSlug))
        {
            return song;
        }

        var detailed = await HydrateFromDetailAsync(
            song,
            artistSlug,
            songSlug,
            alreadyFetchedSong,
            sourceInfo,
            matchingConfig,
            cancellationToken).ConfigureAwait(false);
        if (detailed is null)
        {
            return null;
        }

        // Only provider-declared mood proves a partial detail response is complete.
        // A mood inferred from an untyped display/user tag must not suppress the
        // public-page request that can supply authoritative Mood evidence.
        if (AudiomackTaxonomy.HasPageTaxonomy(detailed)
            && AudiomackTaxonomy.HasExplicitMoodEvidence(detailed))
        {
            return detailed;
        }

        return await HydrateFromPublicPageAsync(
            detailed,
            artistSlug,
            songSlug,
            sourceInfo,
            matchingConfig,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AudiomackSongCandidate?> HydrateFromDetailAsync(
        AudiomackSongCandidate song,
        string artistSlug,
        string songSlug,
        bool alreadyFetchedSong,
        AutoTagAudioInfo? sourceInfo,
        AutoTagMatchingConfig? matchingConfig,
        CancellationToken cancellationToken)
    {
        if (alreadyFetchedSong)
        {
            return song;
        }

        try
        {
            var detailed = await _apiClient.GetSongAsync(artistSlug, songSlug, cancellationToken).ConfigureAwait(false);
            if (detailed is null)
            {
                return song;
            }

            if (HasDurationConflict(detailed, sourceInfo, matchingConfig))
            {
                return null;
            }

            if (AudiomackTaxonomy.TryMerge(song, detailed, out var merged, out var reason))
            {
                return merged;
            }

            // The detail response describes a different song than the selected
            // candidate: this candidate must not survive hydration.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack detail overlay rejected: {Reason}", reason);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Audiomack selected song hydration failed ({ArtistSlug}/{SongSlug})", artistSlug, songSlug);
            }
            return song;
        }
    }

    private async Task<AudiomackSongCandidate?> HydrateFromPublicPageAsync(
        AudiomackSongCandidate song,
        string artistSlug,
        string songSlug,
        AutoTagAudioInfo? sourceInfo,
        AutoTagMatchingConfig? matchingConfig,
        CancellationToken cancellationToken)
    {
        try
        {
            var page = await _apiClient.GetPublicPageSongAsync(song, cancellationToken).ConfigureAwait(false);
            if (page is null)
            {
                return song;
            }

            if (HasDurationConflict(page, sourceInfo, matchingConfig))
            {
                return null;
            }

            if (AudiomackTaxonomy.TryMerge(song, page, out var merged, out var reason))
            {
                return merged;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Audiomack page overlay rejected: {Reason}", reason);
            }
            return song;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Audiomack public page hydration failed ({ArtistSlug}/{SongSlug})", artistSlug, songSlug);
            }
            return song;
        }
    }

    private bool HasDurationConflict(AudiomackSongCandidate candidate, AutoTagAudioInfo? source, AutoTagMatchingConfig? config)
    {
        var conflict = config?.MatchDuration == true && source?.DurationSeconds is > 0
            && candidate.DurationSeconds is > 0
            && Math.Abs(source.DurationSeconds.Value - candidate.DurationSeconds.Value) > config.MaxDurationDifferenceSeconds;
        if (conflict) _logger.LogDebug("Audiomack hydration rejected: duration-mismatch");
        return conflict;
    }

    private static bool TryResolveSlugs(
        AudiomackSongCandidate song,
        out string artistSlug,
        out string songSlug)
    {
        artistSlug = song.ArtistSlug?.Trim() ?? string.Empty;
        songSlug = song.UrlSlug?.Trim() ?? string.Empty;
        if (artistSlug.Length > 0 && songSlug.Length > 0)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(song.Url)
            && AudiomackIdNormalizer.TryExtractSongSlugs(song.Url, out var fromUrlArtist, out var fromUrlSong))
        {
            artistSlug = fromUrlArtist;
            songSlug = fromUrlSong;
            return true;
        }

        artistSlug = string.Empty;
        songSlug = string.Empty;
        return false;
    }

    private static List<string> CollectArtists(AudiomackSongCandidate song)
    {
        var artists = new List<string>();
        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length == 0
                    || artists.Any(existing => string.Equals(existing, part, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                artists.Add(part);
            }
        }

        Add(song.Artist);
        foreach (var value in song.Artists)
        {
            Add(value);
        }

        Add(song.Featuring);
        // Upload ownership never stands in for the recording artist; the
        // uploader id is still available as Audiomack's artist id.
        return artists;
    }

    /// <summary>
    /// Audiomack-local source-recording gates applied on every selection route,
    /// before hydration (cheap) and after hydration (final). An optional field
    /// that is missing is not a failure; a populated field that conflicts with
    /// the source recording always is.
    /// </summary>
    private static List<string> CanonicalArtistCredits(IEnumerable<string> artists)
        => artists.Select(ArtistAliasGateway.ResolveCredit).ToList();

    private static AutoTagAudioInfo CreateAliasComparisonInfo(AutoTagAudioInfo info)
        => new()
        {
            Title = ArtistAliasGateway.ResolveTitleCredit(info.Title), Artist = ArtistAliasGateway.ResolveCredit(info.Artist),
            Artists = CanonicalArtistCredits(info.Artists.Count > 0 ? info.Artists : new[] { info.Artist }.ToList()),
            Album = info.Album, DurationSeconds = info.DurationSeconds, Isrc = info.Isrc,
            TrackNumber = info.TrackNumber, FilePath = info.FilePath, Tags = info.Tags,
            HasEmbeddedTitle = info.HasEmbeddedTitle, HasEmbeddedArtist = info.HasEmbeddedArtist
        };

    public static bool EvaluateCandidate(
        AutoTagAudioInfo info,
        AudiomackSongCandidate candidate,
        AutoTagMatchingConfig config,
        out string? rejectionReason)
    {
        if (!EvaluateRecordingEvidence(info, candidate, config, out rejectionReason))
        {
            return false;
        }

        return EvaluateGuestEvidence(info, candidate, out rejectionReason);
    }

    private static bool EvaluateRecordingEvidence(
        AutoTagAudioInfo info,
        AudiomackSongCandidate candidate,
        AutoTagMatchingConfig config,
        out string? rejectionReason)
    {
        if (string.IsNullOrWhiteSpace(candidate.Title))
        {
            rejectionReason = "missing-recording-title";
            return false;
        }

        if (!HasRecordingArtist(candidate))
        {
            rejectionReason = "missing-recording-artist";
            return false;
        }

        if (DeezSpoTag.Core.Utils.TrackTitleMatcher.HasVersionDrift(info.Title, candidate.Title))
        {
            rejectionReason = "version-drift";
            return false;
        }

        if (config.MatchDuration
            && info.DurationSeconds is > 0
            && candidate.DurationSeconds is > 0
            && Math.Abs(info.DurationSeconds.Value - candidate.DurationSeconds.Value) > config.MaxDurationDifferenceSeconds)
        {
            rejectionReason = "duration-mismatch";
            return false;
        }

        List<string> sourceArtists;
        if (info.Artists.Count > 0)
        {
            sourceArtists = info.Artists;
        }
        else
        {
            sourceArtists = string.IsNullOrWhiteSpace(info.Artist)
                ? new List<string>()
                : new List<string> { info.Artist };
        }

        if (sourceArtists.Count > 0 && !OneTaggerMatching.MatchArtist(
                CanonicalArtistCredits(sourceArtists),
                CanonicalArtistCredits(CollectArtists(candidate)),
                config.Strictness))
        {
            rejectionReason = "recording-artist-mismatch";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(info.Title)
            && !MatchesRecordingTitle(info, candidate, config))
        {
            rejectionReason = "recording-title-mismatch";
            return false;
        }

        rejectionReason = null;
        return true;
    }

    private static bool MatchesRecordingTitle(
        AutoTagAudioInfo info,
        AudiomackSongCandidate candidate,
        AutoTagMatchingConfig config)
    {
        var track = ToAutoTagTrack(candidate);
        return track is null || OneTaggerMatching.MatchTrack(
            CreateAliasComparisonInfo(info),
            [track],
            config,
            CreateTrackSelectors(),
            matchArtist: true) is not null;
    }

    private static bool EvaluateGuestEvidence(
        AutoTagAudioInfo info,
        AudiomackSongCandidate candidate,
        out string? rejectionReason)
    {
        var sourceIsrc = AudiomackIdNormalizer.NormalizeIsrc(info.Isrc);
        var candidateIsrc = AudiomackIdNormalizer.NormalizeIsrc(candidate.Isrc);
        var sourceGuests = ParseSourceGuests(info);
        var candidateGuests = ParseCandidateGuests(candidate);
        if (sourceGuests.Count > 0 && candidateGuests.Count > 0 && !sourceGuests.Overlaps(candidateGuests))
        {
            rejectionReason = "conflicting-guest-credits";
            return false;
        }

        if (candidateGuests.Except(sourceGuests, StringComparer.Ordinal).Any()
            && (sourceIsrc is null || candidateIsrc is null
                || !string.Equals(sourceIsrc, candidateIsrc, StringComparison.Ordinal)))
        {
            // A candidate introducing guests the source does not name must prove
            // the identity through ISRC; a cleaned title alone never proves it.
            rejectionReason = "introduced-guest-requires-isrc";
            return false;
        }

        rejectionReason = null;
        return true;
    }

    private static HashSet<string> ParseSourceGuests(AutoTagAudioInfo info)
    {
        var guests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var guest in AudiomackIdNormalizer.ParseTitleFeaturedGuests(ArtistAliasGateway.ResolveTitleCredit(info.Title)))
        {
            guests.Add(guest);
        }

        foreach (var artistField in new[] { info.Artist }.Concat(info.Artists))
        {
            foreach (var guest in AudiomackIdNormalizer.ParseTitleFeaturedGuests(ArtistAliasGateway.ResolveCredit(artistField)))
            {
                guests.Add(guest);
            }
        }

        return guests;
    }

    private static HashSet<string> ParseCandidateGuests(AudiomackSongCandidate candidate)
    {
        var guests = new HashSet<string>(AudiomackIdNormalizer.ParseFeaturedGuests(ArtistAliasGateway.ResolveCredit(candidate.Featuring)), StringComparer.Ordinal);
        foreach (var field in new[] { ArtistAliasGateway.ResolveTitleCredit(candidate.Title), ArtistAliasGateway.ResolveCredit(candidate.Artist) }
                     .Concat(candidate.Artists.Select(ArtistAliasGateway.ResolveCredit)))
        {
            foreach (var guest in AudiomackIdNormalizer.ParseTitleFeaturedGuests(field))
            {
                guests.Add(guest);
            }
        }

        return guests;
    }

    /// <summary>
    /// Audiomack sends explicitness as "yes"/"no" (sometimes 1/0). Unknown shapes
    /// yield null so no explicit tag is written on a guess.
    /// </summary>
    private static bool? ParseExplicit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "yes" or "true" or "1" or "explicit" => true,
            "no" or "false" or "0" or "clean" or "none" => false,
            _ => null
        };
    }

    private static DateTime? ParseReleasedDate(string raw)    {
        if (DateTime.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var released))
        {
            return released;
        }

        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) || unix <= 0)
        {
            return null;
        }

        try
        {
            return unix > 9_999_999_999
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix).UtcDateTime
                : DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static List<string> ReadTagValues(AutoTagAudioInfo info, string[] tagKeys)
    {
        return tagKeys
            .SelectMany(key => info.Tags.TryGetValue(key, out var tagged) && tagged is { Count: > 0 }
                ? tagged.Where(value => !string.IsNullOrWhiteSpace(value))
                : (IEnumerable<string>)Array.Empty<string>())
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static AudiomackMatchConfig NormalizeConfig(AudiomackMatchConfig? config)
    {
        var resolved = config ?? new AudiomackMatchConfig();
        if (resolved.SearchLimit < 5)
        {
            resolved.SearchLimit = 5;
        }
        else if (resolved.SearchLimit > 30)
        {
            resolved.SearchLimit = 30;
        }

        return resolved;
    }
}
