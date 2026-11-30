using System.Globalization;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class SpotifyClient
{
    private readonly SpotifyPathfinderMetadataClient _pathfinderMetadataClient;
    private readonly SpotifyMetadataService _metadataService;
    private readonly ILogger<SpotifyClient> _logger;

    public SpotifyClient(
        SpotifyPathfinderMetadataClient pathfinderMetadataClient,
        SpotifyMetadataService metadataService,
        ILogger<SpotifyClient> logger)
    {
        _pathfinderMetadataClient = pathfinderMetadataClient;
        _metadataService = metadataService;
        _logger = logger;
    }

    public async Task<List<SpotifyTrackInfo>> SearchTracksAsync(string query, int limit, CancellationToken cancellationToken, bool required = false)
    {
        var summaries = await _pathfinderMetadataClient.SearchTracksAsync(query, limit, cancellationToken, required);
        if (summaries.Count == 0)
        {
            return new List<SpotifyTrackInfo>();
        }

        try
        {
            using var hydrateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            hydrateTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            summaries = await _metadataService.HydrateTrackIsrcsAsync(summaries, hydrateTimeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Spotify track ISRC hydration timed out; continuing with search results.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Spotify track ISRC hydration failed.");
        }

        return summaries.Select(ToTrackInfo).ToList();
    }

    public async Task<SpotifyTrackInfo> EnrichTrackWithPathfinderAsync(SpotifyTrackInfo track, CancellationToken cancellationToken, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(track.TrackId))
        {
            return track;
        }

        var sourceUrl = string.IsNullOrWhiteSpace(track.Url)
            ? $"https://open.spotify.com/track/{track.TrackId}"
            : track.Url;

        try
        {
            var metadata = await _metadataService.FetchByUrlAsync(
                sourceUrl,
                cancellationToken,
                hydrateTracks: false);
            if (metadata == null || metadata.TrackList.Count == 0)
            {
                if (required) throw new InvalidDataException("Spotify did not return the requested recording details.");
                return track;
            }

            var summary = metadata.TrackList.FirstOrDefault(item =>
                item.Id.Equals(track.TrackId, StringComparison.OrdinalIgnoreCase))
                ?? metadata.TrackList[0];
            ApplySummary(track, summary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !required)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Spotify pathfinder enrichment failed for {TrackId}.", track.TrackId);
            }
        }

        return track;
    }

    private static SpotifyTrackInfo ToTrackInfo(SpotifyTrackSummary summary)
    {
        var artists = SplitArtists(summary.Artists);

        return new SpotifyTrackInfo
        {
            Title = summary.Name,
            Artists = artists,
            Album = summary.Album,
            AlbumArtist = summary.AlbumArtist,
            Url = summary.SourceUrl,
            TrackId = summary.Id,
            ReleaseId = summary.AlbumId ?? string.Empty,
            ArtistId = summary.ArtistIds is { Count: > 0 } ? summary.ArtistIds[0] : string.Empty,
            AlbumArtistId = ResolveAlbumArtistId(summary, artists),
            Duration = summary.DurationMs.HasValue ? TimeSpan.FromMilliseconds(summary.DurationMs.Value) : TimeSpan.Zero,
            Art = summary.ImageUrl,
            Isrc = summary.Isrc,
            ReleaseDate = TryParseDate(summary.ReleaseDate),
            Explicit = summary.Explicit,
            TrackNumber = summary.TrackNumber,
            DiscNumber = summary.DiscNumber,
            TrackTotal = summary.TrackTotal,
            ReleaseType = summary.ReleaseType,
            Label = summary.Label,
            Copyright = summary.CopyrightText,
            Genres = summary.Genres?.ToList() ?? new List<string>()
        };
    }

    private static List<string> SplitArtists(string? artists)
    {
        return artists
            ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList() ?? new List<string>();
    }

    private static string ResolveAlbumArtistId(SpotifyTrackSummary summary, List<string> artists)
    {
        if (string.IsNullOrWhiteSpace(summary.AlbumArtist) || summary.ArtistIds == null)
        {
            return string.Empty;
        }

        for (var index = 0; index < artists.Count && index < summary.ArtistIds.Count; index++)
        {
            if (string.Equals(artists[index], summary.AlbumArtist, StringComparison.OrdinalIgnoreCase))
            {
                return summary.ArtistIds[index];
            }
        }

        return string.Empty;
    }

    private static DateTime? TryParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        if (value.Length == 4 && int.TryParse(value, out var year) && year is > 0 and < 10000)
        {
            return new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        return null;
    }

    private static void ApplySummary(SpotifyTrackInfo track, SpotifyTrackSummary summary)
    {
        var artists = SplitArtists(summary.Artists);
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            track.Title = summary.Name;
        }

        if (artists.Count > 0)
        {
            track.Artists = artists;
        }

        if (string.IsNullOrWhiteSpace(track.Album))
        {
            track.Album = summary.Album;
        }

        if (string.IsNullOrWhiteSpace(track.AlbumArtist))
        {
            track.AlbumArtist = summary.AlbumArtist;
        }

        if (!string.IsNullOrWhiteSpace(summary.ReleaseType))
        {
            track.ReleaseType = summary.ReleaseType;
        }

        if (!string.IsNullOrWhiteSpace(summary.AlbumId))
        {
            track.ReleaseId = summary.AlbumId;
        }

        if (track.Duration == TimeSpan.Zero && summary.DurationMs.HasValue)
        {
            track.Duration = TimeSpan.FromMilliseconds(summary.DurationMs.Value);
        }

        if (string.IsNullOrWhiteSpace(track.Art))
        {
            track.Art = summary.ImageUrl;
        }

        if (string.IsNullOrWhiteSpace(track.Isrc))
        {
            track.Isrc = summary.Isrc;
        }

        track.ReleaseDate ??= TryParseDate(summary.ReleaseDate);
        track.Explicit ??= summary.Explicit;
        track.TrackNumber ??= summary.TrackNumber;
        track.DiscNumber ??= summary.DiscNumber;
        track.TrackTotal ??= summary.TrackTotal;

        if (string.IsNullOrWhiteSpace(track.Label))
        {
            track.Label = summary.Label;
        }

        if (string.IsNullOrWhiteSpace(track.Copyright))
        {
            track.Copyright = summary.CopyrightText;
        }

        if ((track.Genres == null || track.Genres.Count == 0) && summary.Genres is { Count: > 0 })
        {
            track.Genres = summary.Genres.ToList();
        }
    }
}
