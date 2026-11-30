namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class ItunesMatcher
{
    private readonly ItunesClient _client;
    public ItunesMatcher(ItunesClient client)
    {
        _client = client;
    }

    public async Task<AutoTagMatchResult?> MatchAsync(AutoTagAudioInfo info, AutoTagMatchingConfig config, ItunesMatchConfig itunesConfig, CancellationToken cancellationToken)
    {
        var (idMatch, availableIdRelease, authoritativeLookupMiss) = await TryMatchByIdAsync(
            info, config, itunesConfig, cancellationToken);
        if (idMatch != null)
        {
            return idMatch;
        }

        var query = $"{info.Artist} {OneTaggerMatching.CleanTitle(info.Title)}";
        var results = await _client.SearchAsync(query, itunesConfig.Country, itunesConfig.SearchLimit, cancellationToken, required: config.PreferAvailableRelease);
        if (results?.Results == null || results.Results.Count == 0)
        {
            return availableIdRelease is null ? null : new AutoTagMatchResult
            { Accuracy = 1, Track = ToAutoTagTrack(availableIdRelease), MatchStrategy = "id" };
        }

        var candidates = results.Results
            .Select(r => r.ToTrackInfo(itunesConfig))
            .OfType<ItunesTrackInfo>()
            .ToList();
        if (availableIdRelease is not null) candidates.Add(availableIdRelease);
        if (candidates.Count == 0)
        {
            return null;
        }

        var existingArtistId = AutoTagIdentityTags.ReadAppleArtistId(info);
        if (!string.IsNullOrWhiteSpace(existingArtistId))
        {
            var artistIdMatches = candidates
                .Where(candidate => string.Equals(candidate.ArtistId, existingArtistId, StringComparison.Ordinal))
                .ToList();
            if (artistIdMatches.Count > 0)
            {
                candidates = artistIdMatches;
            }
        }

        var selected = AutoTagMatchSelection.MatchPreferredTrack(
            info, candidates, config,
            new OneTaggerMatching.TrackSelectors<ItunesTrackInfo>(
                track => track.Title, _ => null, track => track.Artists,
                track => track.Duration, track => track.ReleaseDate),
            track => track.ReleaseType, track => track.TrackTotal);
        var match = selected is null ? null : new AutoTagMatchResult
        {
            Accuracy = selected.Accuracy, Track = ToAutoTagTrack(selected.Track)
        };
        if (match != null)
        {
            match.MatchStrategy = authoritativeLookupMiss ? "text_fallback" : "text";
        }

        return match;
    }

    private async Task<(AutoTagMatchResult? IdMatch, ItunesTrackInfo? AvailableIdRelease, bool AuthoritativeLookupMiss)> TryMatchByIdAsync(
        AutoTagAudioInfo info,
        AutoTagMatchingConfig config,
        ItunesMatchConfig itunesConfig,
        CancellationToken cancellationToken)
    {
        if (!itunesConfig.MatchById)
        {
            return (null, null, false);
        }

        var existingTrackId = AutoTagIdentityTags.ReadAppleTrackId(info);
        if (!long.TryParse(existingTrackId, out var numericTrackId) || numericTrackId <= 0)
        {
            return (null, null, false);
        }

        var lookup = await _client.LookupTrackAsync(existingTrackId, itunesConfig.Country, cancellationToken, required: config.PreferAvailableRelease);
        var lookupTrack = lookup?.ToTrackInfo(itunesConfig);
        if (lookupTrack != null
            && AutoTagReleaseCategory.MatchesPreference(
                lookupTrack.ReleaseType,
                lookupTrack.TrackTotal,
                config.PreferredReleaseType))
        {
            return (new AutoTagMatchResult
            {
                Accuracy = 1.0,
                Track = ToAutoTagTrack(lookupTrack),
                MatchStrategy = "id"
            }, null, false);
        }

        return (null, config.PreferAvailableRelease ? lookupTrack : null, lookupTrack is null);
    }

    private static AutoTagTrack ToAutoTagTrack(ItunesTrackInfo track)
    {
        var other = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(track.ArtistId))
        {
            other["ITUNES_ARTIST_ID"] = new List<string> { track.ArtistId };
        }
        if (!string.IsNullOrWhiteSpace(track.AlbumArtistId))
        {
            other["ITUNES_ALBUM_ARTIST_ID"] = new List<string> { track.AlbumArtistId };
        }
        if (!string.IsNullOrWhiteSpace(track.TrackId))
        {
            other[AutoTagIdentityTags.AppleTrackId] = new List<string> { track.TrackId };
            other[AutoTagIdentityTags.ItunesTrackId] = new List<string> { track.TrackId };
        }
        if (!string.IsNullOrWhiteSpace(track.ReleaseId))
        {
            other["APPLE_ALBUM_ID"] = new List<string> { track.ReleaseId };
        }
        if (!string.IsNullOrWhiteSpace(track.Copyright))
        {
            other["copyright"] = new List<string> { track.Copyright };
        }
        if (!string.IsNullOrWhiteSpace(track.TrackId))
        {
            other["source"] = new List<string> { "iTunes" };
            other["sourceId"] = new List<string> { track.TrackId };
        }

        return new AutoTagTrack
        {
            Title = track.Title,
            Artists = track.Artists.ToList(),
            AlbumArtists = track.AlbumArtists.ToList(),
            Album = track.Album,
            Url = track.Url,
            TrackId = track.TrackId,
            ReleaseId = track.ReleaseId,
            RecordingId = track.TrackId,
            ArtistId = track.ArtistId,
            AlbumArtistId = track.AlbumArtistId,
            AlbumId = track.ReleaseId,
            ReleaseCountry = track.ReleaseCountry,
            Duration = track.Duration,
            Genres = track.Genres.ToList(),
            ReleaseDate = track.ReleaseDate,
            TrackNumber = track.TrackNumber,
            TrackTotal = track.TrackTotal,
            ReleaseType = AutoTagReleaseCategory.Resolve(track.ReleaseType, track.TrackTotal),
            DiscNumber = track.DiscNumber,
            DiscTotal = track.DiscTotal,
            Isrc = track.Isrc,
            Label = track.Label,
            Explicit = track.Explicit,
            Art = track.Art,
            Other = other
        };
    }
}
