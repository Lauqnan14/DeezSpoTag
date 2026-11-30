using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;

namespace DeezSpoTag.Services.Metadata.Qobuz;

public interface IQobuzMetadataService
{
    Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct);

    /// <summary>
    /// Legacy adapters cannot attest route completion. A positive is preserved; a null stays
    /// unanswered with explicit identity_unresolved evidence so it can never become an absence
    /// verdict. Production implementations override this with real per-route evidence.
    /// </summary>
    async Task<CatalogLookupResult<QobuzTrack>> FindTrackByIsrcLookupAsync(string isrc, CancellationToken ct)
    {
        var value = await FindTrackByISRC(isrc, ct).ConfigureAwait(false);
        var evidence = value is null
            ? new[] { new LookupRouteEvidence("qobuz:legacy-isrc", true, false, false, FallbackFailureClassifier.IdentityUnresolved) }
            : Array.Empty<LookupRouteEvidence>();
        return new CatalogLookupResult<QobuzTrack>(value, evidence);
    }

    Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct);
    Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct);
    Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct);
    Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct);

    /// <summary>
    /// Raw track discovery with per-source evidence. Legacy adapters report an unanswered
    /// route; production implementations carry each native source's completion or failure.
    /// </summary>
    /// <summary>
    /// Raw track discovery with per-source evidence. Legacy adapters report an unanswered
    /// route; production implementations carry each native source's completion or failure.
    /// </summary>
    async Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupAsync(string query, CancellationToken ct)
    {
        var tracks = await SearchTracks(query, ct).ConfigureAwait(false);
        var evidence = tracks is null || tracks.Count == 0
            ? new[] { new LookupRouteEvidence("qobuz:legacy-track-search", true, false, false, FallbackFailureClassifier.IdentityUnresolved) }
            : Array.Empty<LookupRouteEvidence>();
        return new CatalogLookupResult<List<QobuzTrack>>(tracks ?? new List<QobuzTrack>(), evidence);
    }

    /// <summary>
    /// Same discovery with an optional validated-positive predicate. Legacy adapters fall back
    /// to the full-coverage overload; the production service stages routes and stops early.
    /// </summary>
    Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupWithStopAsync(
        string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen)
        => SearchTracksLookupAsync(query, ct);

    /// <summary>
    /// Album-track discovery with per-album evidence. A failed album page is isolated so
    /// later albums are still examined, and its failure remains visible to the caller.
    /// </summary>
    async Task<CatalogLookupResult<List<QobuzTrack>>> SearchAlbumTracksLookupAsync(
        string query, CancellationToken ct, string? expectedAlbum = null, string? expectedArtist = null)
    {
        var tracks = await SearchAlbumTracks(query, ct).ConfigureAwait(false);
        var evidence = tracks is null || tracks.Count == 0
            ? new[] { new LookupRouteEvidence("qobuz:legacy-album-search", true, false, false, FallbackFailureClassifier.IdentityUnresolved) }
            : Array.Empty<LookupRouteEvidence>();
        return new CatalogLookupResult<List<QobuzTrack>>(tracks ?? new List<QobuzTrack>(), evidence);
    }

    Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct);
    Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct);
    Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct);
    Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct);
    Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct);
    Task<List<QobuzTrack>> GetAlbumPageTracks(string albumUrl, CancellationToken ct)
        => Task.FromResult(new List<QobuzTrack>());
    Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct);
}
