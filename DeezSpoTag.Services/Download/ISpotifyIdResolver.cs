using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Matching;

namespace DeezSpoTag.Services.Download;

public interface ISpotifyIdResolver
{
    Task<string?> ResolveTrackIdAsync(
        string title,
        string artist,
        string? album,
        string? isrc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Typed counterpart used by the identity matrix. Legacy implementations cannot attest
    /// route completion, so a null result stays unanswered rather than becoming absence.
    /// </summary>
    async Task<CatalogLookupResult<string>> ResolveLookupAsync(TrackMatchSource source, CancellationToken ct)
    {
        var track = await ResolveTrackIdAsync(source.Title ?? string.Empty, source.Artist ?? string.Empty,
            source.Album, source.Isrc, ct).ConfigureAwait(false);
        // A legacy implementation cannot attest completion. A null must stay unanswered with
        // explicit identity_unresolved evidence, never an invented completed absence.
        var evidence = track is null
            ? new[] { new LookupRouteEvidence("spotify:legacy", true, false, false, FallbackFailureClassifier.IdentityUnresolved) }
            : Array.Empty<LookupRouteEvidence>();
        return new CatalogLookupResult<string>(track, evidence);
    }
}
