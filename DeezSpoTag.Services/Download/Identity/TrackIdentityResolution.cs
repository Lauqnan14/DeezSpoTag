using System.Collections.Generic;
using DeezSpoTag.Services.Download.Fallback;

namespace DeezSpoTag.Services.Download.Identity;

public sealed record TrackIdentityResolutionRequest(
    string? SourcePlatform,
    string? SourceUrl,
    string? Title,
    string? Artist,
    string? Album,
    string? Isrc,
    int? DurationMs,
    string? SpotifyId = null,
    string? DeezerId = null,
    string? AppleId = null,
    string? QobuzId = null,
    string? TidalId = null,
    string? AmazonId = null,
    IReadOnlyCollection<string>? TargetPlatforms = null,
    string? Storefront = null,
    string? Language = null,
    string? MediaUserToken = null,
    string? PreferredReleaseType = null,
    IReadOnlyCollection<string>? RequiredPlatforms = null,
    string? YouTubeMusicId = null,
    string? YouTubeMusicUrl = null,
    /// <summary>
    ///     The YouTube Music SONG entry resolved for a selected video, carried separately from the
    ///     original selection so retries and restarts can reuse a trusted saved answer.
    /// </summary>
    string? ResolvedYouTubeSongId = null,
    string? ResolvedYouTubeSongUrl = null,
    int? ResolvedYouTubeSongDurationMs = null,
    /// <summary>
    ///     Set only by trusted queue reconstruction. A browser-supplied download request never
    ///     supplies this, so a forged song identity cannot be injected through the request body.
    /// </summary>
    bool TrustPersistedSongIdentity = false,
    /// <summary>The exact item the reader selected; preserved as provenance, never as the matrix identity.</summary>
    string? OriginalYouTubeMusicId = null,
    string? OriginalYouTubeMusicUrl = null,
    /// <summary>
    /// Quality facts already saved with a persisted Tidal identity, when known. Seeded
    /// into the matrix state so a platform whose lookup is skipped (ID already
    /// present) does not lose the tier established when the identity was solved.
    /// </summary>
    string? TidalAudioQuality = null,
    IReadOnlyList<string>? TidalMediaTags = null,
    IReadOnlyList<string>? TidalAudioModes = null);

public sealed record PlatformIdentityCandidate(
    string Platform,
    string? Id,
    string? Url,
    string Source,
    bool Accepted,
    string? Reason = null,
    double Score = 0d,
    string? CoverUrl = null,
    /// <summary>
    /// Shared classifier class of a failed lookup, when the operational cause is known. A
    /// clean unresolved result keeps this null so absence verdicts can never borrow it.
    /// </summary>
    string? FailureClass = null,
    /// <summary>The HTTP status the lookup observed, when a status was the cause.</summary>
    int? HttpStatusCode = null,
    /// <summary>The outcome of the provider lookup, when the adapter can establish it.</summary>
    EngineLookupStatus? LookupStatus = null,
    /// <summary>Per-route completion evidence; null means legacy/unknown, never completed absence.</summary>
    IReadOnlyList<LookupRouteEvidence>? LookupEvidence = null);

/// <summary>Why a returned candidate was not accepted, without changing acceptance rules.</summary>
public enum LookupCandidateDisposition
{
    Accepted,
    DefinitivelyDifferent,
    Unresolved
}

/// <summary>A sanitized per-candidate verdict from an unchanged native recording validator.</summary>
public sealed record LookupCandidateEvidence(
    string RouteKey,
    string? ProviderId,
    LookupCandidateDisposition Disposition,
    string Reason);

/// <summary>Evidence for one native provider route within a single lookup invocation.</summary>
public sealed record LookupRouteEvidence(
    string RouteKey,
    bool RequiredForNegative,
    bool Completed,
    bool Exhausted,
    string? FailureClass = null,
    int? HttpStatusCode = null,
    string? Detail = null,
    /// <summary>Provider-supplied retry-after instant, when the response carried one.</summary>
    DateTimeOffset? RetryAfterUtc = null,
    /// <summary>True when this route stopped at a local cooldown before dispatching a request.</summary>
    bool DeferredBeforeRequest = false,
    /// <summary>Per-candidate verdicts from the unchanged validator; never acceptance rules.</summary>
    IReadOnlyList<LookupCandidateEvidence>? Candidates = null);

/// <summary>A provider lookup result that carries value and per-route completion evidence together.</summary>
public sealed record CatalogLookupResult<T>(
    T? Value,
    IReadOnlyList<LookupRouteEvidence> Evidence,
    Exception? Failure = null) where T : class;

public sealed record TrackIdentityResolution(
    string? Title,
    string? Artist,
    string? Album,
    string? Isrc,
    int? DurationMs,
    string? SpotifyId,
    string? SpotifyUrl,
    string? DeezerId,
    string? DeezerUrl,
    string? AppleId,
    string? AppleUrl,
    string? AppleAlbumId,
    string? AppleAlbumName,
    string? AppleArtistName,
    string? AppleIsrc,
    int? AppleDurationMs,
    string? QobuzId,
    string? QobuzUrl,
    string? TidalId,
    string? TidalUrl,
    string? AmazonId,
    string? AmazonUrl,
    IReadOnlyList<PlatformIdentityCandidate> Candidates,
    string? YouTubeMusicId = null,
    string? YouTubeMusicUrl = null,
    /// <summary>The validated YouTube Music song/art-track entry used for this recording.</summary>
    string? ResolvedYouTubeSongId = null,
    string? ResolvedYouTubeSongUrl = null,
    int? ResolvedYouTubeSongDurationMs = null,
    string? OriginalYouTubeMusicId = null,
    string? OriginalYouTubeMusicUrl = null,
    /// <summary>Deezer album containing the accepted Deezer recording, when the resolver observed one.</summary>
    string? DeezerAlbumId = null,
    /// <summary>Title of <see cref="DeezerAlbumId"/> as returned by the accepted Deezer recording.</summary>
    string? DeezerAlbumTitle = null,
    /// <summary>Cover artwork for <see cref="DeezerAlbumId"/>, when the accepted Deezer recording carried one.</summary>
    string? DeezerAlbumCoverUrl = null,
    /// <summary>
    /// Tidal quality tier of the accepted/saved Tidal recording, when the matrix
    /// established it. Lets later audio steps answer impossible quality requests
    /// for the saved identity without dispatching or searching again.
    /// </summary>
    string? TidalAudioQuality = null,
    IReadOnlyList<string>? TidalMediaTags = null,
    IReadOnlyList<string>? TidalAudioModes = null)
{
    public static TrackIdentityResolution Empty(TrackIdentityResolutionRequest request)
        => new(
            request.Title,
            request.Artist,
            request.Album,
            request.Isrc,
            request.DurationMs,
            request.SpotifyId,
            null,
            request.DeezerId,
            null,
            request.AppleId,
            null,
            null,
            request.Album,
            null,
            request.Isrc,
            request.DurationMs,
            request.QobuzId,
            null,
            request.TidalId,
            null,
            request.AmazonId,
            null,
            Array.Empty<PlatformIdentityCandidate>(),
            request.YouTubeMusicId,
            request.YouTubeMusicUrl,
            request.ResolvedYouTubeSongId,
            request.ResolvedYouTubeSongUrl,
            request.ResolvedYouTubeSongDurationMs,
            request.OriginalYouTubeMusicId,
            request.OriginalYouTubeMusicUrl,
            null,
            null,
            null,
            request.TidalAudioQuality,
            request.TidalMediaTags,
            request.TidalAudioModes);
}

public interface ITrackIdentityResolver
{
    Task<TrackIdentityResolution> ResolveAsync(
        TrackIdentityResolutionRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Resolves the request and, when supported, awaits <paramref name="onValidatedProgress"/>
    /// with an immutable snapshot each time a provider produces an accepted identity, so a
    /// ready saved-ID step need not wait for unrelated platforms.
    /// </summary>
    /// <remarks>
    /// The default keeps every existing implementation unchanged: it returns one complete
    /// result and never publishes progress. Snapshots contain only validated identities;
    /// a platform with no entry is unfinished, never an empty identity.
    /// </remarks>
    Task<TrackIdentityResolution> ResolveAsync(
        TrackIdentityResolutionRequest request,
        Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
        CancellationToken cancellationToken)
        => ResolveAsync(request, cancellationToken);
}
