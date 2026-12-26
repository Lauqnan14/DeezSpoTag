using System.Linq;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Metadata;

namespace DeezSpoTag.Web.Services;

public sealed class SpotifyMetadataResolver : IMetadataResolver
{
    private const string SpotifySource = "spotify";
    private static readonly string[] BlockedGenres = ["other", "others"];
    private readonly ISpotifyIdResolver _spotifyIdResolver;
    private readonly SpotifyMetadataService _metadataService;

    public SpotifyMetadataResolver(
        ISpotifyIdResolver spotifyIdResolver,
        SpotifyMetadataService metadataService,
        ILogger<SpotifyMetadataResolver> logger)
    {
        _spotifyIdResolver = spotifyIdResolver;
        _metadataService = metadataService;
        _ = logger;
    }

    public string SourceKey => "spotify";

    public async Task ResolveTrackAsync(Track track, DeezSpoTagSettings settings, CancellationToken cancellationToken)
    {
        var spotifyId = string.Equals(track.Source, SpotifySource, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(track.SourceId)
            ? track.SourceId
            : await ResolveSpotifyIdAsync(track, cancellationToken);
        if (string.IsNullOrWhiteSpace(spotifyId))
        {
            return;
        }

        var normalizedSpotifyId = spotifyId.Trim();
        ApplySpotifyIdentity(track, normalizedSpotifyId);

        var metadata = await _metadataService.FetchByUrlAsync($"https://open.spotify.com/track/{normalizedSpotifyId}", cancellationToken);
        var summary = metadata?.TrackList?.FirstOrDefault();
        if (summary == null || !string.Equals(summary.Id, normalizedSpotifyId, StringComparison.Ordinal))
        {
            return;
        }

        ApplySummary(track, summary);
        ApplySpotifyIdentity(track, normalizedSpotifyId);
    }

    private async Task<string?> ResolveSpotifyIdAsync(Track track, CancellationToken cancellationToken)
    {
        var title = track.Title ?? string.Empty;
        var artist = track.MainArtist?.Name ?? track.ArtistString ?? string.Empty;
        var album = track.Album?.Title;
        return await _spotifyIdResolver.ResolveTrackIdAsync(title, artist, album, track.ISRC, cancellationToken);
    }

    private static void ApplySummary(Track track, SpotifyTrackSummary summary)
    {
        ApplyTitleAndIsrc(track, summary);
        var artistName = ResolveArtistName(track, summary);
        ApplyArtist(track, artistName);
        ApplyAlbum(track, summary, artistName);
        if (summary.TrackNumber is > 0) track.TrackNumber = summary.TrackNumber.Value;
        if (summary.DiscNumber is > 0) track.DiscNumber = summary.DiscNumber.Value;
        if (track.Album != null && summary.TrackTotal is > 0) track.Album.TrackTotal = summary.TrackTotal.Value;
        ApplyExplicit(track, summary);
        ApplyLabelAndGenres(track, summary);
        ApplyCopyright(track, summary);
    }

    private static void ApplySpotifyIdentity(Track track, string spotifyId)
    {
        if (string.IsNullOrWhiteSpace(spotifyId))
        {
            return;
        }

        var normalizedId = spotifyId.Trim();
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            return;
        }

        var spotifyUrl = $"https://open.spotify.com/track/{normalizedId}";
        track.Source = SpotifySource;
        track.SourceId = normalizedId;
        track.Urls["spotify_track_id"] = normalizedId;
        track.Urls["spotify_id"] = normalizedId;
        track.Urls[SpotifySource] = spotifyUrl;
    }

    private static void ApplyTitleAndIsrc(Track track, SpotifyTrackSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(summary.Name))
        {
            track.Title = summary.Name;
        }

        if (!string.IsNullOrWhiteSpace(summary.Isrc))
        {
            track.ISRC = summary.Isrc;
        }
    }

    private static string? ResolveArtistName(Track track, SpotifyTrackSummary summary)
    {
        return summary.Artists ?? track.MainArtist?.Name ?? track.ArtistString;
    }

    private static void ApplyArtist(Track track, string? artistName)
    {
        if (!string.IsNullOrWhiteSpace(artistName))
        {
            track.MainArtist = new Artist(artistName);
            track.Artist["Main"] = new List<string> { artistName };
            track.Artists = new List<string> { artistName };
        }
    }

    private static void ApplyAlbum(Track track, SpotifyTrackSummary summary, string? artistName)
    {
        var albumTitle = summary.Album ?? track.Album?.Title;
        if (!string.IsNullOrWhiteSpace(albumTitle))
        {
            track.Album ??= new Album(albumTitle);
            track.Album.Title = albumTitle;
            if (!string.IsNullOrWhiteSpace(artistName))
            {
                track.Album.MainArtist = new Artist(artistName);
                track.Album.Artist["Main"] = new List<string> { artistName };
                track.Album.Artists = new List<string> { artistName };
            }
        }
    }

    private static void ApplyExplicit(Track track, SpotifyTrackSummary summary)
    {
        if (summary.Explicit.HasValue)
        {
            track.Explicit = summary.Explicit.Value;
            if (track.Album != null && !track.Album.Explicit.HasValue)
            {
                track.Album.Explicit = summary.Explicit.Value;
            }
        }
    }

    private static void ApplyLabelAndGenres(Track track, SpotifyTrackSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(summary.Label))
        {
            track.Album ??= new Album(summary.Album ?? string.Empty);
            track.Album.Label = summary.Label;
        }

        if (summary.Genres is { Count: > 0 })
        {
            track.Album ??= new Album(summary.Album ?? string.Empty);
            track.Album.Genre = GenreTagAliasNormalizer.DedupeValues(summary.Genres, BlockedGenres);
        }
    }

    private static void ApplyCopyright(Track track, SpotifyTrackSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(summary.CopyrightText))
        {
            track.Copyright = summary.CopyrightText;
            if (track.Album != null && string.IsNullOrWhiteSpace(track.Album.Copyright))
            {
                track.Album.Copyright = summary.CopyrightText;
            }
        }
    }

}
