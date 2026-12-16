using DeezSpoTag.Services.Download.Fallback;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Spotify's catalog surface for Fallback Search seed discovery. Wraps the existing
/// Pathfinder track search and returns raw candidates; recording/version validation
/// stays centralized in <see cref="EngineFallbackSearchService"/>.
/// </summary>
public sealed class FallbackSpotifySeedResolver(SpotifyPathfinderMetadataClient pathfinder)
    : IFallbackSpotifySeedResolver
{
    public async Task<IReadOnlyList<FallbackSeed>> SearchTracksAsync(
        string title,
        string artist,
        string? album,
        string? isrc,
        int? durationMs,
        CancellationToken cancellationToken)
    {
        _ = durationMs;
        var queries = new List<string>();
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            queries.Add($"isrc:{isrc.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            queries.Add($"{artist.Trim()} {title.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            queries.Add(title.Trim());
        }

        if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(album))
        {
            queries.Add($"{title.Trim()} {album.Trim()}");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seeds = new List<FallbackSeed>();
        foreach (var query in queries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tracks = await pathfinder.SearchTracksAsync(query, 25, cancellationToken);
            foreach (var track in tracks)
            {
                if (string.IsNullOrWhiteSpace(track.Id) || !seen.Add(track.Id))
                {
                    continue;
                }

                seeds.Add(new FallbackSeed(
                    "spotify",
                    track.Id.Trim(),
                    string.IsNullOrWhiteSpace(track.SourceUrl) ? $"https://open.spotify.com/track/{track.Id.Trim()}" : track.SourceUrl.Trim(),
                    track.Name,
                    track.Artists,
                    track.Album,
                    track.Isrc,
                    track.DurationMs));
            }

            // Every query runs: a page of rejected rows must never end the seed search.
        }

        return seeds;
    }
}
