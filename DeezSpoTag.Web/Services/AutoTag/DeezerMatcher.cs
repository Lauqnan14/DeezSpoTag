using System.Globalization;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class DeezerMatcher
{
    private const string CoverImageType = "cover";
    private static readonly string[] TrackIdTagKeys =
    {
        "DEEZER_TRACK_ID",
        "DEEZERID",
        "DEEZER_ID"
    };

    private readonly DeezerClient _client;
    private readonly ILogger<DeezerMatcher> _logger;
    private static readonly HashSet<string> InvolvedPeopleRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "author",
        "engineer",
        "mixer",
        "producer",
        "writer",
        "musicpublisher",
        "lyricist",
        "arranger"
    };

    public DeezerMatcher(DeezerClient client, ILogger<DeezerMatcher> logger)
    {
        _client = client;
        _logger = logger;
    }

    public Task<AutoTagMatchResult?> MatchAsync(AutoTagAudioInfo info, AutoTagMatchingConfig config, DeezerConfig deezerConfig, CancellationToken cancellationToken)
        => _client.WithRequiredResultsAsync(config.PreferAvailableRelease,
            () => MatchCoreAsync(info, config, deezerConfig, cancellationToken));

    private async Task<AutoTagMatchResult?> MatchCoreAsync(AutoTagAudioInfo info, AutoTagMatchingConfig config, DeezerConfig deezerConfig, CancellationToken cancellationToken)
    {
        AutoTagMatchResult? availableRelease = null;
        var effectiveInfo = BuildEffectiveInfo(info);

        if (deezerConfig.MatchById)
        {
            var existingTrackId = AutoTagTagValueReader.ReadFirstTagValue(effectiveInfo, TrackIdTagKeys);
            if (long.TryParse(existingTrackId, out var trackIdFromTag) && trackIdFromTag > 0)
            {
                var idSelection = ClassifyReleaseMatch(
                    await TryMatchByTrackIdAsync(trackIdFromTag, deezerConfig, cancellationToken),
                    config,
                    "id");
                if (idSelection.Preferred != null)
                {
                    return idSelection.Preferred;
                }

                availableRelease ??= idSelection.Available;
            }
        }

        var isrc = effectiveInfo.Isrc;
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var isrcSelection = ClassifyReleaseMatch(
                await TryMatchByIsrcAsync(effectiveInfo, isrc, config, deezerConfig, cancellationToken),
                config,
                "isrc");
            if (isrcSelection.Preferred != null)
            {
                return isrcSelection.Preferred;
            }

            availableRelease ??= isrcSelection.Available;
        }

        var metadataSelection = ClassifyReleaseMatch(
            await TryMatchByMetadataAsync(effectiveInfo, config, deezerConfig, cancellationToken),
            config,
            "text");
        if (metadataSelection.Preferred != null)
        {
            return metadataSelection.Preferred;
        }

        availableRelease ??= metadataSelection.Available;

        var searchSelection = ClassifyReleaseMatch(
            await TryMatchBySearchAsync(effectiveInfo, config, deezerConfig, cancellationToken),
            config,
            "text");
        if (searchSelection.Preferred != null)
        {
            return searchSelection.Preferred;
        }

        return config.PreferAvailableRelease ? availableRelease ?? searchSelection.Available : null;
    }

    private static (AutoTagMatchResult? Preferred, AutoTagMatchResult? Available) ClassifyReleaseMatch(
        AutoTagMatchResult? match,
        AutoTagMatchingConfig config,
        string matchStrategy)
    {
        if (match == null)
        {
            return (null, null);
        }

        if (IsPreferredRelease(match, config))
        {
            match.MatchStrategy = matchStrategy;
            return (match, null);
        }

        return (null, config.PreferAvailableRelease ? match : null);
    }

    private static bool IsPreferredRelease(AutoTagMatchResult? match, AutoTagMatchingConfig config)
        => match != null
           && AutoTagReleaseCategory.MatchesPreference(
               match.Track.ReleaseType,
               match.Track.TrackTotal,
               config.PreferredReleaseType);

    private async Task<AutoTagMatchResult?> TryMatchBySearchAsync(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig config,
        DeezerConfig deezerConfig,
        CancellationToken cancellationToken)
    {
        var query = $"{info.Artist} {OneTaggerMatching.CleanTitle(info.Title)}".Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var results = await _client.SearchTracksAsync(query, cancellationToken);
        if (results == null || results.Data.Count == 0)
        {
            return null;
        }

        var tracks = results.Data.Select(t => t.ToTrackInfo()).ToList();
        return await TryBuildMatchFromCandidatesAsync(info, tracks, config, deezerConfig, cancellationToken);
    }

    private async Task<AutoTagMatchResult?> TryMatchByTrackIdAsync(long trackId, DeezerConfig deezerConfig, CancellationToken cancellationToken)
    {
        DeezerTrackInfo? track = null;
        try
        {
            var full = await _client.GetTrackAsync(trackId, cancellationToken);
            if (full != null)
            {
                track = ToTrackInfo(full);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_client.RequiredResults)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Deezer ID lookup failed for track ID {TrackId}.", trackId);
            }
        }

        if (track == null)
        {
            return null;
        }

        return await BuildMatchResultAsync(track, 1.0, deezerConfig, cancellationToken);
    }

    private async Task<AutoTagMatchResult?> TryMatchByIsrcAsync(
        AutoTagAudioInfo info,
        string isrc,
        AutoTagMatchingConfig config,
        DeezerConfig deezerConfig,
        CancellationToken cancellationToken)
    {
        try
        {
            var results = await _client.SearchTracksByIsrcAsync(isrc, cancellationToken);
            var tracks = results?.Data.Select(track => track.ToTrackInfo()).ToList();
            return tracks is { Count: > 0 }
                ? await TryBuildMatchFromCandidatesAsync(info, tracks, config, deezerConfig, cancellationToken)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_client.RequiredResults)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Deezer ISRC lookup failed for {Isrc}.", isrc);
            }
        }

        return null;
    }

    private async Task<AutoTagMatchResult> BuildMatchResultAsync(
        DeezerTrackInfo track,
        double accuracy,
        DeezerConfig deezerConfig,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(track.ArtHash))
        {
            track.ArtUrl = DeezerClient.BuildImageUrl(CoverImageType, track.ArtHash, deezerConfig.ArtResolution);
        }

        await ExtendTrackAsync(track, cancellationToken);
        return new AutoTagMatchResult { Accuracy = accuracy, Track = ToAutoTagTrack(track) };
    }

    private async Task<AutoTagMatchResult?> TryMatchByMetadataAsync(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig config,
        DeezerConfig deezerConfig,
        CancellationToken cancellationToken)
    {
        var artist = FirstNonEmpty((info.Artist ?? string.Empty).Trim(), info.Artists.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)));
        var title = OneTaggerMatching.CleanTitle(info.Title);
        var album = (info.Album ?? string.Empty).Trim();
        var releaseYearHint = ParseYear(AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_RELEASE_DATE", "SHAZAM_META_RELEASE_DATE", "SHAZAM_META_RELEASED", "SHAZAM_META_YEAR"));
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        foreach (var query in BuildMetadataQueries(artist, title, album))
        {
            try
            {
                var results = await _client.SearchTracksAsync(query, cancellationToken);
                if (results == null || results.Data.Count == 0)
                {
                    continue;
                }

                var tracks = FilterMetadataCandidates(
                    results.Data.Select(track => track.ToTrackInfo()).ToList(),
                    album,
                    releaseYearHint);
                var matchResult = await TryBuildMatchFromCandidatesAsync(info, tracks, config, deezerConfig, cancellationToken);
                if (matchResult != null)
                {
                    return matchResult;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !_client.RequiredResults)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Deezer metadata query failed for {Query}.", query);
                }
            }
        }

        return null;
    }

    private async Task<AutoTagMatchResult?> TryBuildMatchFromCandidatesAsync(
        AutoTagAudioInfo info,
        IReadOnlyCollection<DeezerTrackInfo> tracks,
        AutoTagMatchingConfig config,
        DeezerConfig deezerConfig,
        CancellationToken cancellationToken)
    {
        AutoTagMatchResult? availableRelease = null;
        var remaining = tracks.ToList();
        while (remaining.Count > 0)
        {
            var match = OneTaggerMatching.MatchTrack(
                info,
                remaining,
                config,
                new OneTaggerMatching.TrackSelectors<DeezerTrackInfo>(
                    track => track.Title,
                    track => track.Version,
                    track => track.Artists,
                    track => track.Duration,
                    track => track.ReleaseDate),
                matchArtist: true);
            if (match == null)
            {
                return config.PreferAvailableRelease ? availableRelease : null;
            }

            var resolved = await BuildMatchResultAsync(match.Track, match.Accuracy, deezerConfig, cancellationToken);
            if (IsPreferredRelease(resolved, config))
            {
                return resolved;
            }

            if (config.PreferAvailableRelease) availableRelease ??= resolved;
            remaining.Remove(match.Track);
        }

        return config.PreferAvailableRelease ? availableRelease : null;
    }

    private static AutoTagAudioInfo BuildEffectiveInfo(AutoTagAudioInfo info)
    {
        var effective = new AutoTagAudioInfo
        {
            Title = info.Title,
            Artist = info.Artist,
            Artists = info.Artists.ToList(),
            Album = info.Album,
            DurationSeconds = info.DurationSeconds,
            Isrc = info.Isrc,
            TrackNumber = info.TrackNumber,
            Tags = info.Tags.ToDictionary(pair => pair.Key, pair => pair.Value.ToList(), StringComparer.OrdinalIgnoreCase),
            HasEmbeddedTitle = info.HasEmbeddedTitle,
            HasEmbeddedArtist = info.HasEmbeddedArtist
        };

        effective.Title = FirstNonEmpty(effective.Title, AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_TITLE")) ?? effective.Title;
        var hintedArtist = FirstNonEmpty(effective.Artist, AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_ARTIST"));
        if (!string.IsNullOrWhiteSpace(hintedArtist))
        {
            effective.Artist = hintedArtist;
            if (effective.Artists.Count == 0)
            {
                effective.Artists = new List<string> { hintedArtist };
            }
        }

        effective.Album = FirstNonEmpty(effective.Album, AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_ALBUM"));
        effective.Isrc = FirstNonEmpty(effective.Isrc, AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_ISRC", "ISRC"));
        if (!effective.DurationSeconds.HasValue)
        {
            effective.DurationSeconds = ParseDurationSeconds(AutoTagTagValueReader.ReadFirstTagValue(info, "SHAZAM_DURATION_MS", "SHAZAM_META_DURATION", "SHAZAM_META_TIME", "SHAZAM_META_LENGTH"));
        }

        return effective;
    }

    private static int? ParseDurationSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains(':'))
        {
            var parts = trimmed.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                return null;
            }

            var totalSeconds = 0;
            foreach (var part in parts)
            {
                if (!int.TryParse(part, out var parsed) || parsed < 0)
                {
                    return null;
                }

                totalSeconds = checked((totalSeconds * 60) + parsed);
            }

            return totalSeconds > 0 ? totalSeconds : null;
        }

        if (!long.TryParse(trimmed, out var numeric) || numeric <= 0)
        {
            return null;
        }

        if (numeric <= 1000)
        {
            return (int)numeric;
        }

        return (int)Math.Round(numeric / 1000d);
    }

    private static int? ParseYear(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length >= 4 && int.TryParse(trimmed[..4], out var year) && year is >= 1000 and <= 9999)
        {
            return year;
        }

        return null;
    }

    private static bool AlbumLooksCompatible(string expectedAlbum, string? candidateAlbum)
    {
        if (string.IsNullOrWhiteSpace(expectedAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
        {
            return false;
        }

        var expected = NormalizeAlbum(expectedAlbum);
        var candidate = NormalizeAlbum(candidateAlbum);
        if (expected.Length == 0 || candidate.Length == 0)
        {
            return false;
        }

        return expected == candidate
            || expected.Contains(candidate, StringComparison.Ordinal)
            || candidate.Contains(expected, StringComparison.Ordinal);
    }

    private static string NormalizeAlbum(string value)
    {
        var cleaned = new string(value
            .ToLowerInvariant()
            .Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
            .ToArray());
        return string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private async Task ExtendTrackAsync(DeezerTrackInfo track, CancellationToken cancellationToken)
    {
        await ExtendTrackMetadataAsync(track, cancellationToken);
        await ExtendAlbumMetadataAsync(track, cancellationToken);
    }

    private static IEnumerable<string> BuildMetadataQueries(string artist, string title, string album)
    {
        var queries = new List<string>();
        if (!string.IsNullOrWhiteSpace(album))
        {
            queries.Add($"artist:\"{artist}\" track:\"{title}\" album:\"{album}\"");
        }

        queries.Add($"artist:\"{artist}\" track:\"{title}\"");
        if (!string.IsNullOrWhiteSpace(album))
        {
            queries.Add($"{artist} {title} {album}");
        }

        queries.Add($"{artist} {title}");
        return queries.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static List<DeezerTrackInfo> FilterMetadataCandidates(
        List<DeezerTrackInfo> tracks,
        string album,
        int? releaseYearHint)
    {
        if (!string.IsNullOrWhiteSpace(album))
        {
            var albumCandidates = tracks
                .Where(track => AlbumLooksCompatible(album, track.Album))
                .ToList();
            if (albumCandidates.Count > 0)
            {
                tracks = albumCandidates;
            }
        }

        if (releaseYearHint.HasValue)
        {
            var yearCandidates = tracks
                .Where(track => track.ReleaseDate.HasValue && track.ReleaseDate.Value.Year == releaseYearHint.Value)
                .ToList();
            if (yearCandidates.Count > 0)
            {
                tracks = yearCandidates;
            }
        }

        return tracks;
    }

    private async Task ExtendTrackMetadataAsync(DeezerTrackInfo track, CancellationToken cancellationToken)
    {
        if (!long.TryParse(track.TrackId, out var trackId))
        {
            return;
        }

        try
        {
            var full = await _client.GetTrackAsync(trackId, cancellationToken);
            if (full == null)
            {
                return;
            }

            track.TrackNumber = full.TrackPosition;
            track.DiscNumber = full.DiskNumber;
            if (full.Bpm.HasValue && full.Bpm.Value > 1.0)
            {
                track.Bpm = (long)full.Bpm.Value;
            }
            if (full.Gain.HasValue)
            {
                track.ReplayGain = full.Gain.Value.ToString(CultureInfo.InvariantCulture);
            }
            track.Isrc = full.Isrc;
            track.ReleaseDate = TryParseDate(full.ReleaseDate);
            track.Copyright ??= Normalize(full.Copyright);
            ApplyContributorRoles(track, full.Contributors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_client.RequiredResults)
        {
            _logger.LogWarning(ex, "Failed extending Deezer track ID {TrackId}.", trackId);
        }
    }

    private async Task ExtendAlbumMetadataAsync(DeezerTrackInfo track, CancellationToken cancellationToken)
    {
        if (!long.TryParse(track.ReleaseId, out var releaseId))
        {
            return;
        }

        try
        {
            var album = await _client.GetAlbumAsync(releaseId, cancellationToken);
            if (album == null)
            {
                return;
            }

            track.Genres = album.Genres.Data.Select(genre => genre.Name).ToList();
            track.TrackTotal = album.NbTracks;
            track.ReleaseType = AutoTagReleaseCategory.Resolve(album.RecordType, album.NbTracks);
            track.Label = album.Label;
            track.AlbumArtists = album.Contributors.Select(artist => artist.Name).ToList();
            track.AlbumArtistId ??= album.Artist?.Id > 0 ? album.Artist.Id.ToString(CultureInfo.InvariantCulture) : null;
            track.Barcode ??= Normalize(album.Upc);
            track.Copyright ??= Normalize(album.Copyright);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_client.RequiredResults)
        {
            _logger.LogWarning(ex, "Failed extending Deezer album ID {AlbumId}.", releaseId);
        }
    }

    private static DateTime? TryParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DeezerTrackInfo ToTrackInfo(DeezerTrackFull track)
    {
        var artists = track.Contributors
            .Select(artist => artist.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (artists.Count == 0 && !string.IsNullOrWhiteSpace(track.Artist?.Name))
        {
            artists.Add(track.Artist.Name);
        }

        return new DeezerTrackInfo
        {
            Title = string.IsNullOrWhiteSpace(track.TitleShort) ? track.Title : track.TitleShort,
            Version = track.TitleVersion,
            Artists = artists,
            Album = track.Album?.Title,
            ArtHash = !string.IsNullOrWhiteSpace(track.Album?.Md5Image) ? track.Album.Md5Image : track.Md5Image,
            Url = track.Link,
            TrackId = track.Id.ToString(),
            ReleaseId = track.Album?.Id.ToString() ?? string.Empty,
            ArtistId = track.Artist?.Id > 0 ? track.Artist.Id.ToString(CultureInfo.InvariantCulture) : null,
            Duration = TimeSpan.FromSeconds(track.Duration),
            Isrc = track.Isrc,
            ReleaseDate = TryParseDate(track.ReleaseDate),
            TrackNumber = track.TrackPosition,
            DiscNumber = track.DiskNumber,
            Bpm = track.Bpm.HasValue && track.Bpm.Value > 1.0 ? (long)track.Bpm.Value : null,
            ReplayGain = track.Gain.HasValue ? track.Gain.Value.ToString(CultureInfo.InvariantCulture) : null,
            Copyright = Normalize(track.Copyright),
            Source = "Deezer",
            SourceId = track.Id.ToString(CultureInfo.InvariantCulture),
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values
            .Select(static value => value?.Trim())
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static readonly char[] LyricsLineSeparators = ['\r', '\n'];

    private static List<string> SplitLyricsLines(string value)
    {
        return value
            .Split(LyricsLineSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static AutoTagTrack ToAutoTagTrack(DeezerTrackInfo track)
    {
        var other = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (track.SyncedLyrics.Count > 0)
        {
            other["syncedLyrics"] = track.SyncedLyrics;
            other["lyrics"] = track.SyncedLyrics;
        }

        if (!string.IsNullOrWhiteSpace(track.UnsyncedLyrics))
        {
            var unsyncedLines = SplitLyricsLines(track.UnsyncedLyrics);
            if (unsyncedLines.Count == 0)
            {
                unsyncedLines = new List<string> { track.UnsyncedLyrics };
            }

            other["unsyncedLyrics"] = unsyncedLines;
            if (!other.ContainsKey("lyrics"))
            {
                other["lyrics"] = unsyncedLines;
            }
        }

        AddOtherIfNotEmpty(other, "barcode", track.Barcode);
        AddOtherIfNotEmpty(other, "replayGain", track.ReplayGain);
        AddOtherIfNotEmpty(other, "copyright", track.Copyright);
        AddOtherIfNotEmpty(other, "source", track.Source);
        AddOtherIfNotEmpty(other, "sourceId", track.SourceId);
        AddOtherListIfAny(other, "composer", track.Composers);
        AddOtherListIfAny(other, "involvedPeople", track.InvolvedPeople);

        return new AutoTagTrack
        {
            Title = track.Title,
            Version = track.Version,
            Artists = track.Artists.ToList(),
            AlbumArtists = track.AlbumArtists.ToList(),
            Album = track.Album,
            Art = track.ArtUrl,
            Url = track.Url,
            TrackId = track.TrackId,
            ReleaseId = track.ReleaseId,
            RecordingId = track.TrackId,
            ArtistId = track.ArtistId,
            AlbumArtistId = track.AlbumArtistId,
            AlbumId = track.ReleaseId,
            Barcode = track.Barcode,
            Duration = track.Duration,
            Genres = track.Genres.ToList(),
            Label = track.Label,
            Isrc = track.Isrc,
            ReleaseDate = track.ReleaseDate,
            TrackNumber = track.TrackNumber,
            DiscNumber = track.DiscNumber,
            TrackTotal = track.TrackTotal,
            ReleaseType = AutoTagReleaseCategory.Resolve(track.ReleaseType, track.TrackTotal),
            Bpm = track.Bpm,
            Explicit = track.Explicit,
            Other = other
        };
    }

    private static void ApplyContributorRoles(DeezerTrackInfo track, IEnumerable<DeezerArtist> contributors)
    {
        foreach (var contributor in contributors)
        {
            var name = Normalize(contributor.Name);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var role = Normalize(contributor.Role);
            if (string.Equals(role, "composer", StringComparison.OrdinalIgnoreCase))
            {
                if (!track.Composers.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    track.Composers.Add(name);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(role) || !InvolvedPeopleRoles.Contains(role))
            {
                continue;
            }

            var formatted = $"{role}: {name}";
            if (!track.InvolvedPeople.Contains(formatted, StringComparer.OrdinalIgnoreCase))
            {
                track.InvolvedPeople.Add(formatted);
            }
        }
    }

    private static void AddOtherIfNotEmpty(Dictionary<string, List<string>> other, string key, string? value)
    {
        var normalized = Normalize(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        other[key] = new List<string> { normalized };
    }

    private static void AddOtherListIfAny(Dictionary<string, List<string>> other, string key, IEnumerable<string> values)
    {
        var normalized = values
            .Select(Normalize)
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalized.Count == 0)
        {
            return;
        }

        other[key] = normalized;
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

}
