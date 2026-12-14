using System.Net;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Matching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DeezSpoTag.Services.Metadata.Qobuz;

public sealed class QobuzTrackResolver
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly string[] VersionMarkers =
    {
        "remaster", "remastered", "deluxe", "bonus", "single",
        "album version", "radio edit", "original mix", "extended",
        "club mix", "remix", "live", "acoustic", "demo"
    };

    private static readonly string[] AlbumReleaseTypeSuffixes =
    {
        "single", "ep"
    };

    private readonly IQobuzMetadataService _metadataService;
    private readonly QobuzApiConfig _config;
    private readonly ILogger<QobuzTrackResolver> _logger;

    public QobuzTrackResolver(
        IQobuzMetadataService metadataService,
        IOptions<QobuzApiConfig> options,
        ILogger<QobuzTrackResolver> logger)
    {
        _metadataService = metadataService;
        _config = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Identity/validation facts that make two discovery questions equivalent. Quality is
    /// deliberately absent: a track identity is the same question at every saved quality.
    /// </summary>
    internal static string IdentitySignature(string? isrc, string? title, string? artist, string? album, int? durationMs)
        => string.Join('\u001f',
            isrc?.Trim() ?? string.Empty,
            title?.Trim() ?? string.Empty,
            artist?.Trim() ?? string.Empty,
            album?.Trim() ?? string.Empty,
            durationMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);


    public async Task<QobuzTrackResolution?> ResolveTrackAsync(
        string? isrc,
        string? title,
        string? artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken, bool rejectAmbiguous = false, string? conversionQuery = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null,
        QobuzDiscoveryContext? sharedDiscovery = null,
        bool fallbackSearchEnabled = false)
    {
        var failures = new List<Exception>();
        // A caller-supplied context is scoped to one saved-plan walk (one retry generation) and
        // shared by equivalent quality steps. Falling back to a fresh scope keeps every existing
        // standalone caller's behaviour: discovery is per-invocation unless explicitly shared.
        var scope = sharedDiscovery?.For(IdentitySignature(isrc, title, artist, album, durationMs));
        var queryCache = scope?.TrackQueries
            ?? new Dictionary<string, Task<List<QobuzTrack>>>(StringComparer.Ordinal);
        candidateEvidence ??= new List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>();
        QobuzTrackResolution? PreserveFailureIfUnresolved(QobuzTrackResolution? result)
        {
            if (result == null && failures.Count > 0)
            {
                throw new AggregateException("Qobuz catalog lookup failed: "
                    + string.Join("; ", failures.Select(static failure => failure.Message)), failures);
            }
            return result;
        }

        var expectedDurationSec = durationMs.HasValue && durationMs.Value > 0
            ? (int)Math.Round(durationMs.Value / 1000d)
            : 0;

        if (!string.IsNullOrWhiteSpace(conversionQuery))
        {
            var links = await SearchTracksSafeAsync(conversionQuery, cancellationToken, failures, evidence, queryCache, scope: scope);
            var distinctLinks = links.DistinctBy(static track => track.Id).ToList();
            if (distinctLinks.Count > 4)
            {
                // The conversion work bound is not a statement that the remaining candidates
                // were examined; keep the route unanswered for completeness.
                evidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                    "qobuz:conversion-window", true, true, false, null, null,
                    $"{distinctLinks.Count - 4} returned candidates were outside the work window"));
            }
            var verified = new List<QobuzTrack>();
            var albumPages = new Dictionary<string, Task<List<QobuzTrack>>>(StringComparer.Ordinal);
            foreach (var link in distinctLinks.Take(4))
            {
                var candidate = await VerifySearchCandidateAsync(link, albumPages, cancellationToken, evidence: evidence);
                if (candidate?.Id == link.Id
                    && PickBestCandidate([candidate], isrc, title, artist, album, expectedDurationSec, rejectAmbiguous, candidateEvidence) is not null)
                    verified.Add(candidate);
            }
            var converted = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(verified, conversionQuery,
                item => item.Title ?? "", GetTrackArtist, item => item.Id.ToString());
            return PreserveFailureIfUnresolved(converted is null ? null : PickBestCandidate([converted], isrc, title, artist, album, expectedDurationSec, rejectAmbiguous, candidateEvidence));
        }

        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var metadataQuery = string.Join(' ', new[] { title, artist }
                .Where(static value => !string.IsNullOrWhiteSpace(value)));
            var exactFailures = new List<Exception>();
            var metadataFailures = new List<Exception>();
            using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var lookupToken = lookupCancellation.Token;
            // Keep the authoritative ISRC route evidence in a single-writer snapshot. Metadata
            // discovery writes to the shared sink concurrently; waiting for the whole shared
            // list before deciding an ISRC negative lets a slow sibling consume the deadline.
            var exactEvidence = new List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>();
            static bool ConclusiveIsrcNegative(
                IReadOnlyList<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence> rows)
                => rows.Any(static route => route.RouteKey == "qobuz:official-isrc"
                    && route.RequiredForNegative && route.Completed && route.Exhausted)
                && rows.Any(static route => route.RouteKey == "qobuz:catalog-isrc"
                    && route.RequiredForNegative && route.Completed && route.Exhausted)
                && rows.Where(static route => route.RequiredForNegative)
                    .All(static route => route.Completed && route.Exhausted
                        && string.IsNullOrWhiteSpace(route.FailureClass));

            // A saved preference that allows fallback search makes metadata discovery a
            // required route, not an optional race. An ISRC-only negative cannot prove that
            // no equivalent recording is reachable through those permitted routes, so the
            // early negative must wait for them. A disabled preference permits the approved
            // ISRC-only negative and must never silently start extra search work.
            static bool IsRequiredMetadataRoute(
                DeezSpoTag.Services.Download.Identity.LookupRouteEvidence route)
                => route.RequiredForNegative
                   && route.RouteKey is "qobuz:official-search" or "qobuz:catalog-search";

            bool MetadataDiscoveryComplete(
                IEnumerable<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence> rows)
            {
                if (!fallbackSearchEnabled || string.IsNullOrWhiteSpace(metadataQuery)) return true;
                var metadata = rows.Where(IsRequiredMetadataRoute).ToList();
                return metadata.Count > 0 && metadata.All(route =>
                    route.Completed && route.Exhausted && string.IsNullOrWhiteSpace(route.FailureClass));
            }

            async Task<QobuzTrackResolution?> ResolveExactAsync()
            {
                var exact = await TryFindTrackByISRCAsync(isrc, lookupToken, exactFailures, exactEvidence, scope);
                if (exact is null)
                {
                    return null;
                }

                var selected = PickBestCandidate([exact], isrc, title, artist, album,
                    expectedDurationSec, rejectAmbiguous, candidateEvidence);
                return selected is not null && IsExactIsrcMatch(selected.Track, isrc)
                    && !HasContradictoryMetadata(selected.Track, title, artist, expectedDurationSec)
                    ? BuildResolution(selected.Track, "isrc", Math.Max(selected.Score, 20))
                    : null;
            }

            async Task<QobuzTrackResolution?> ResolveMetadataAsync()
            {
                var tracks = await SearchTracksSafeAsync(metadataQuery, lookupToken, metadataFailures, evidence, queryCache,
                    items => items.Any(track => IsValidatedPositive(track, isrc, title, artist, expectedDurationSec)), scope: scope);
                return PickBestCandidate(tracks, isrc, title, artist, album, expectedDurationSec, rejectAmbiguous, candidateEvidence);
            }

            var exactTask = ResolveExactAsync();
            Task<QobuzTrackResolution?>? metadataTask = null;
            var pending = new List<Task<QobuzTrackResolution?>> { exactTask };
            try
            {
                // Cached/synchronous exact matches retain their cheap short-circuit. For a
                // pending catalog request, run the already-supported metadata lookup alongside
                // it so a slow ISRC miss cannot consume the entire shared identity deadline.
                if (exactTask.IsCompleted)
                {
                    var exact = await exactTask;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (exact is not null) return exact;
                    // A cached/synchronous ISRC answer can already be conclusive before the
                    // metadata route is started only when the saved preference does not require
                    // that route. With fallback search enabled the required discovery must run.
                    if (exactFailures.Count == 0 && metadataFailures.Count == 0
                        && ConclusiveIsrcNegative(exactEvidence)
                        && MetadataDiscoveryComplete(exactEvidence))
                    {
                        return null;
                    }
                    pending.Clear();
                }
                if (!string.IsNullOrWhiteSpace(metadataQuery))
                {
                    metadataTask = ResolveMetadataAsync();
                    pending.Add(metadataTask);
                }
                _ = Task.WhenAll(pending).ContinueWith(static task => { _ = task.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                while (pending.Count > 0)
                {
                    var completed = await Task.WhenAny(pending).WaitAsync(cancellationToken);
                    pending.Remove(completed);
                    var result = await completed;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result is not null) return result;
                    // Both authoritative ISRC routes have answered exhaustively with no match
                    // and no operational failure. Title/album discovery cannot add an identity
                    // with the same ISRC, so waiting for it would only turn a conclusive
                    // negative into a bare deadline timeout. Cancel only the internal lookup;
                    // the caller's cancellation and resolution deadline stay authoritative.
                    if (ReferenceEquals(completed, exactTask)
                        && exactFailures.Count == 0 && metadataFailures.Count == 0
                        && ConclusiveIsrcNegative(exactEvidence)
                        // The required metadata answer for THIS step must already have finished
                        // negatively. A completed positive answer is handled by the pending loop;
                        // a still-pending route must never be skipped just to beat a deadline.
                        && (!fallbackSearchEnabled || string.IsNullOrWhiteSpace(metadataQuery)
                            || metadataTask?.IsCompletedSuccessfully == true && metadataTask.Result is null)
                        && MetadataDiscoveryComplete(evidence ?? []))
                    {
                        return null;
                    }
                }
            }
            finally
            {
                lookupCancellation.Cancel();
                if (exactEvidence.Count > 0) evidence?.AddRange(exactEvidence);
            }
            failures.AddRange(exactFailures);
            failures.AddRange(metadataFailures);

            // Every authoritative route has now answered exhaustively and none was accepted.
            // Album and title-only discovery cannot add evidence to that negative; continuing
            // only spends requests and can expire the identity deadline before a verdict is
            // recorded. Stop here so the conclusive negative is returned in full, not as a
            // bare timeout. Incomplete coverage never takes this branch.
            if (failures.Count == 0
                && evidence is not null
                && evidence.Any(static route => route.RequiredForNegative)
                && evidence.Where(static route => route.RequiredForNegative)
                    .All(static route => route.Completed && route.Exhausted)
                && MetadataDiscoveryComplete(evidence))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(metadataQuery)) return PreserveFailureIfUnresolved(null);
            var albumVariant = BuildAlbumTitleVariants(album).OrderBy(static value => value.Length).FirstOrDefault();
            var albumQuery = string.Join(' ', new[] { albumVariant, artist }
                .Where(static value => !string.IsNullOrWhiteSpace(value)));
            if (string.IsNullOrWhiteSpace(albumQuery)) return PreserveFailureIfUnresolved(null);
            var albumCandidates = await SearchAlbumTracksSafeAsync(albumQuery, cancellationToken, failures, album, artist, evidence, scope);
            var albumMatch = PickBestCandidate(albumCandidates,
                isrc, title, artist, album, expectedDurationSec, rejectAmbiguous, candidateEvidence);
            if (albumMatch is not null) return albumMatch;
            // A title-only query can expose catalog results hidden by artist tokenization.
            // It is discovery only; require exact ISRC plus independently verified identity.
            bool AccessBlocked() => failures.Any(failure =>
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.Classify(failure)
                    is "authentication_required" or "provider_verification_required" or "provider_rate_limited");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) || expectedDurationSec <= 0 || AccessBlocked())
                return PreserveFailureIfUnresolved(null);
            bool SameRecording(QobuzTrack track) => track.Id > 0 && IsExactIsrcMatch(track, isrc)
                && track.Duration > 0 && Math.Abs((long)track.Duration - expectedDurationSec) <= 2
                && TrackTitleMatcher.StrictArtistsMatch(artist, GetTrackArtist(track))
                && TrackTitleMatcher.RecordingTitlesMatch(title, GetTrackMatchTitle(track));
            var alternate = await SearchTracksSafeAsync(title.Trim(), cancellationToken, failures, evidence, queryCache, scope: scope);
            var verified = new List<QobuzTrack>();
            var albumPages = new Dictionary<string, Task<List<QobuzTrack>>>(StringComparer.Ordinal);
            foreach (var link in alternate.Where(SameRecording).DistinctBy(track => track.Id).Take(4))
            {
                var details = await VerifySearchCandidateAsync(link, albumPages, cancellationToken, failures, evidence);
                if (AccessBlocked()) return PreserveFailureIfUnresolved(null);
                if (details?.Id == link.Id && SameRecording(details)) verified.Add(details);
            }
            return PreserveFailureIfUnresolved(PickBestCandidate(verified,
                isrc, title, artist, album, expectedDurationSec, rejectAmbiguous: true, candidateEvidence));
        }

        var candidates = new Dictionary<int, QobuzTrack>();
        await CollectAlbumCandidatesAsync(candidates, title, artist, album, cancellationToken, failures, evidence, scope);
        await CollectCandidatesAsync(candidates, title, artist, album, requireArtist: !string.IsNullOrWhiteSpace(isrc), cancellationToken, failures, evidence, queryCache, candidateEvidence);

        var best = PickBestCandidate(candidates.Values, isrc, title, artist, album, expectedDurationSec, rejectAmbiguous, candidateEvidence);
        return PreserveFailureIfUnresolved(best);
    }

    /// <summary>
    /// Typed counterpart of <see cref="ResolveTrackAsync"/> used by the identity matrix.
    /// The existing algorithm and validator remain authoritative. This method carries the
    /// native routes' real completion evidence; a null result is a completed absence only
    /// when those required routes all answered, otherwise it stays unanswered.
    /// </summary>
    public async Task<CatalogLookupResult<QobuzTrackResolution>> ResolveLookupAsync(
        string? isrc,
        string? title,
        string? artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken,
        bool rejectAmbiguous = false,
        string? conversionQuery = null,
        QobuzDiscoveryContext? sharedDiscovery = null,
        List<LookupRouteEvidence>? evidenceSink = null,
        bool fallbackSearchEnabled = false)
    {
        // A caller-supplied sink keeps partial route evidence even when its own deadline cancels
        // the awaited task: completion and failure must be distinguishable from an unanswered run.
        var evidence = evidenceSink ?? new List<LookupRouteEvidence>();
        var candidateEvidence = new List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>();
        try
        {
            var value = await ResolveTrackAsync(isrc, title, artist, album, durationMs,
                cancellationToken, rejectAmbiguous, conversionQuery, evidence, candidateEvidence,
                sharedDiscovery, fallbackSearchEnabled);
            if (candidateEvidence.Count > 0)
            {
                if (evidence.Count > 0)
                {
                    evidence[^1] = evidence[^1] with { Candidates = candidateEvidence };
                }
                else
                {
                    evidence.Add(new LookupRouteEvidence("qobuz:candidate", false, true, true,
                        Candidates: candidateEvidence));
                }
            }
            if (value is null && evidence.Count == 0)
            {
                // No native route ran (e.g. blank inputs). An unanswered lookup is never absence.
                evidence.Add(new LookupRouteEvidence("qobuz:track-search", true, false, false,
                    FallbackFailureClassifier.IdentityUnresolved));
            }

            return new CatalogLookupResult<QobuzTrackResolution>(value, evidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (evidence.Count == 0)
            {
                evidence.Add(new LookupRouteEvidence("qobuz:track-search", true, false, false,
                    FallbackFailureClassifier.Classify(ex),
                    ex is System.Net.Http.HttpRequestException { StatusCode: { } status } ? (int)status : null,
                    Core.Security.LogSanitizer.OneLine(ex.Message),
                    FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex)));
            }

            return new CatalogLookupResult<QobuzTrackResolution>(null, evidence, ex);
        }
    }

    private async Task<QobuzTrack?> VerifySearchCandidateAsync(QobuzTrack link,
        Dictionary<string, Task<List<QobuzTrack>>> albumPages, CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null)
    {
        try
        {
            return await _metadataService.GetTrack(link.Id, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            var albumUrl = link.Album?.Url;
            if (string.IsNullOrWhiteSpace(albumUrl)
                && link.Album?.Id is { Length: > 0 and <= 64 } albumId
                && albumId.All(char.IsAsciiLetterOrDigit))
            {
                var store = QobuzStoreManager.NormalizeStore(_config.DefaultStore, "us-en");
                albumUrl = $"https://www.qobuz.com/{store}/album/-/{albumId}";
            }
            if (!Uri.TryCreate(albumUrl, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !(uri.Host.Equals("qobuz.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".qobuz.com", StringComparison.OrdinalIgnoreCase))
                || !uri.AbsolutePath.Contains("/album/", StringComparison.Ordinal)) return null;
            try
            {
                if (!albumPages.TryGetValue(uri.AbsoluteUri, out var pageTask))
                {
                    pageTask = _metadataService.GetAlbumPageTracks(uri.AbsoluteUri, cancellationToken);
                    albumPages.Add(uri.AbsoluteUri, pageTask);
                }
                var tracks = await pageTask;
                var native = tracks.SingleOrDefault(track => track.Id == link.Id);
                if (native is null)
                {
                    // A plausible track candidate whose album page did not confirm that same
                    // id stays REQUIRED and UNANSWERED. It must never close a negative.
                    evidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence(
                        $"qobuz:album-verify:{link.Id}", true, false, false,
                        FallbackFailureClassifier.IdentityUnresolved, null,
                        "album page did not confirm the candidate track id"));
                }
                // Bind the page to the search recording before preserving search-only ISRC/artwork.
                if (native is null || string.IsNullOrWhiteSpace(link.Title)
                    || string.IsNullOrWhiteSpace(GetTrackArtist(link)) || link.Duration <= 0
                    || PickBestCandidate([native], null, GetTrackMatchTitle(link), GetTrackArtist(link),
                        null, link.Duration, true) is null
                    || (!string.IsNullOrWhiteSpace(native.ISRC) && !string.IsNullOrWhiteSpace(link.ISRC)
                        && !IsExactIsrcMatch(native, link.ISRC))) return null;
                native.ISRC ??= link.ISRC;
                if (native.Album is null) native.Album = link.Album;
                if (native.Album is not null)
                {
                    native.Album.Image ??= link.Album?.Image;
                    native.Album.Url ??= albumUrl;
                }
                return native;
            }
            catch (Exception pageException) when (pageException is not OperationCanceledException)
            {
                failures?.Add(pageException);
                _logger.LogWarning(pageException, "Qobuz native verification failed for {TrackId}", link.Id);
                return null;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failures?.Add(exception);
            _logger.LogWarning(exception, "Qobuz track verification failed for {TrackId}", link.Id);
            return null;
        }
    }

    public async Task<QobuzTrackResolution?> ValidateTrackIdAsync(
        QobuzTrackId trackId,
        string? isrc,
        string? title,
        string? artist,
        string? album,
        int? durationMs,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var direct = await TryGetTrackAsync(trackId.Value, cancellationToken);
            var expectedSeconds = durationMs is > 0 ? (int)Math.Round(durationMs.Value / 1000d) : 0;
            if (direct?.Id == trackId.Value && IsExactIsrcMatch(direct, isrc)
                && !HasContradictoryMetadata(direct, title, artist, expectedSeconds))
            {
                return BuildResolution(direct, "direct_url", Math.Max(
                    ScoreCandidate(direct, title, artist, album, expectedSeconds, preferHiRes: true), 20));
            }
            return await ResolveTrackAsync(isrc, title, artist, album, durationMs, cancellationToken);
        }

        var track = await TryGetTrackAsync(trackId.Value, cancellationToken);
        if (track == null || track.Id <= 0)
        {
            return null;
        }

        var expectedDurationSec = durationMs.HasValue && durationMs.Value > 0
            ? (int)Math.Round(durationMs.Value / 1000d)
            : 0;
        if (HasContradictoryMetadata(track, title, artist, expectedDurationSec))
        {
            return null;
        }

        var score = ScoreCandidate(track, title, artist, album, expectedDurationSec, preferHiRes: true);
        var hasAuthoritativeMetadataMatch = HasAuthoritativeMetadataMatch(
            track,
            title,
            artist,
            album,
            expectedDurationSec,
            score);
        if (!hasAuthoritativeMetadataMatch)
        {
            return null;
        }

        return BuildResolution(track, "direct_url", score);
    }

    private async Task CollectCandidatesAsync(
        Dictionary<int, QobuzTrack> candidates,
        string? title,
        string? artist,
        string? album,
        bool requireArtist,
        CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        IDictionary<string, Task<List<QobuzTrack>>>? queryCache = null,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        foreach (var query in BuildQueries(title, artist, album, requireArtist))
        {
            await CollectQueryAsync(candidates, query, cancellationToken, failures, evidence, queryCache, candidateEvidence);

            if (requireArtist)
            {
                continue;
            }

            foreach (var store in ResolveStores())
            {
                var autosuggest = await SearchAutosuggestSafeAsync(query, store, cancellationToken, failures);
                foreach (var track in autosuggest.Where(static t => t.Id <= 0))
                {
                    candidateEvidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                        "qobuz:candidate", null,
                        DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved,
                        "missing_candidate_id"));
                }
                foreach (var track in autosuggest.Where(static t => t.Id > 0))
                {
                    candidates[track.Id] = track;
                }
            }
        }
    }

    private async Task CollectAlbumCandidatesAsync(
        Dictionary<int, QobuzTrack> candidates,
        string? title,
        string? artist,
        string? album,
        CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        QobuzDiscoveryContext.DiscoveryScope? scope = null)
    {
        foreach (var query in BuildAlbumQueries(title, artist, album))
        {
            var albumTracks = await SearchAlbumTracksSafeAsync(query, cancellationToken, failures, album, artist, evidence, scope);
            foreach (var track in albumTracks.Where(static track => track.Id > 0))
            {
                candidates[track.Id] = track;
            }
        }
    }

    private async Task<QobuzTrack?> TryFindTrackByISRCAsync(string isrc, CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        QobuzDiscoveryContext.DiscoveryScope? scope = null)
    {
        try
        {
            var normalizedIsrc = isrc.Trim();
            var isrcKey = "isrc|" + normalizedIsrc;
            var lookup = scope is null
                ? await _metadataService.FindTrackByIsrcLookupAsync(isrc, cancellationToken)
                : await scope.Isrc(normalizedIsrc, async () =>
                {
                    var result = await _metadataService.FindTrackByIsrcLookupAsync(isrc, cancellationToken);
                    scope.RememberEvidence(isrcKey, result.Evidence);
                    return result;
                });
            if (evidence is not null)
            {
                evidence.AddRange(scope is null ? lookup.Evidence : scope.EvidenceFor(isrcKey) ?? []);
            }
            if (lookup.Failure is not null)
            {
                throw lookup.Failure;
            }
            return lookup.Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures?.Add(ex);
            if (IsRateLimit(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Qobuz ISRC lookup throttled for {Isrc}; continuing with alternate Qobuz resolution.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
                return null;
            }

            _logger.LogWarning(ex, "Qobuz ISRC lookup failed for {Isrc}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(isrc));
            return null;
        }
    }

    private async Task<QobuzTrack?> TryGetTrackAsync(int trackId, CancellationToken cancellationToken)
    {
        try
        {
            return await _metadataService.GetTrack(trackId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsRateLimit(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Qobuz track lookup throttled for id {TrackId}; continuing with alternate Qobuz resolution.",
                    trackId);
                return null;
            }

            _logger.LogWarning(ex, "Qobuz track lookup failed for id {TrackId}", trackId);
            return null;
        }
    }

    private async Task CollectQueryAsync(
        Dictionary<int, QobuzTrack> candidates,
        string query,
        CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        IDictionary<string, Task<List<QobuzTrack>>>? queryCache = null,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        var results = await SearchTracksSafeAsync(query, cancellationToken, failures, evidence, queryCache);
        foreach (var track in results.Where(static t => t.Id <= 0))
        {
            candidateEvidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                "qobuz:candidate", null,
                DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved,
                "missing_candidate_id"));
        }
        foreach (var track in results.Where(static t => t.Id > 0))
        {
            candidates[track.Id] = track;
        }
    }

    private async Task<List<QobuzTrack>> SearchTracksSafeAsync(string query, CancellationToken cancellationToken,
        ICollection<Exception>? failures = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        IDictionary<string, Task<List<QobuzTrack>>>? queryCache = null,
        Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen = null,
        QobuzDiscoveryContext.DiscoveryScope? scope = null)
    {
        // The same native question is issued once within a generation. Different queries,
        // versions and pages stay independent; no result is reused in a new retry generation.
        // An early-stop lookup has different (deliberately smaller) coverage, so it never shares
        // cache credit with a full-coverage lookup.
        var cacheKey = (stopWhen is null ? "track|" : "track-stop|") + query.Trim().ToLowerInvariant();
        if (queryCache is null)
        {
            return await SearchTracksOnceAsync(query, cancellationToken, failures, evidence, stopWhen);
        }

        // A cache hit still needs the original route evidence: every quality step must carry its
        // own completion record even though the native work is shared.
        var captured = scope is null ? evidence : new List<LookupRouteEvidence>();
        var pending = GetOrAddQuery(queryCache, cacheKey, async () =>
        {
            var tracks = await SearchTracksOnceAsync(query, cancellationToken, failures, captured, stopWhen);
            scope?.RememberEvidence(cacheKey, captured ?? (IReadOnlyList<LookupRouteEvidence>)[]);
            return tracks;
        });
        var result = await pending;
        if (scope is not null)
        {
            evidence?.AddRange(scope.EvidenceFor(cacheKey) ?? []);
        }
        return result;
    }

    /// <summary>Atomic for a shared cache so equivalent concurrent requests collapse onto one task.</summary>
    private static Task<List<QobuzTrack>> GetOrAddQuery(
        IDictionary<string, Task<List<QobuzTrack>>> cache, string key,
        Func<Task<List<QobuzTrack>>> factory)
    {
        lock (cache)
        {
            if (cache.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var task = factory();
            cache[key] = task;
            // Register after insertion so an already-faulted task evicts itself reliably.
            _ = task.ContinueWith(static (completed, state) =>
            {
                if (completed.IsFaulted || completed.IsCanceled)
                {
                    var (dictionary, cacheKey) = ((IDictionary<string, Task<List<QobuzTrack>>>, string))state!;
                    lock (dictionary)
                    {
                        if (dictionary.TryGetValue(cacheKey, out var cached) && ReferenceEquals(cached, completed))
                        {
                            dictionary.Remove(cacheKey);
                        }
                    }
                }
            }, (cache, key), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<List<QobuzTrack>> SearchTracksOnceAsync(string query, CancellationToken cancellationToken,
        ICollection<Exception>? failures,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence,
        Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen = null)
    {
        try
        {
            var lookup = await _metadataService.SearchTracksLookupWithStopAsync(query, cancellationToken, stopWhen);
            if (evidence is not null)
            {
                evidence.AddRange(lookup.Evidence);
            }
            // A sibling source failure never discards candidates returned by another source.
            // The caller validates every returned row; only when there is no usable value is
            // the operational failure kept as unanswered evidence.
            if (lookup.Value is { Count: > 0 })
            {
                return lookup.Value;
            }
            if (lookup.Failure is not null)
            {
                failures?.Add(lookup.Failure);
            }
            return lookup.Value ?? new List<QobuzTrack>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures?.Add(ex);
            if (IsRateLimit(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Qobuz track search throttled for query {Query}; continuing with alternate Qobuz resolution.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(query));
                return new List<QobuzTrack>();
            }

            _logger.LogWarning(ex, "Qobuz track search failed for query {Query}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(query));
            return new List<QobuzTrack>();
        }
    }

    private async Task<List<QobuzTrack>> SearchAlbumTracksSafeAsync(string query, CancellationToken cancellationToken,
        ICollection<Exception>? failures = null, string? expectedAlbum = null, string? expectedArtist = null,
        List<DeezSpoTag.Services.Download.Identity.LookupRouteEvidence>? evidence = null,
        QobuzDiscoveryContext.DiscoveryScope? scope = null)
    {
        try
        {
            var albumKey = query.Trim().ToLowerInvariant() + "|"
                + (expectedAlbum ?? string.Empty).Trim().ToLowerInvariant() + "|"
                + (expectedArtist ?? string.Empty).Trim().ToLowerInvariant();
            var albumCacheKey = "album|" + albumKey;
            var lookup = scope is null
                ? await _metadataService.SearchAlbumTracksLookupAsync(query, cancellationToken, expectedAlbum, expectedArtist)
                : await scope.Album(albumKey, async () =>
                {
                    var result = await _metadataService.SearchAlbumTracksLookupAsync(query, cancellationToken, expectedAlbum, expectedArtist);
                    scope.RememberEvidence(albumCacheKey, result.Evidence);
                    return result;
                });
            if (evidence is not null)
            {
                evidence.AddRange(scope is null ? lookup.Evidence : scope.EvidenceFor(albumCacheKey) ?? []);
            }
            foreach (var route in lookup.Evidence.Where(static route =>
                route.RequiredForNegative
                && !string.IsNullOrWhiteSpace(route.FailureClass)
                && !route.RouteKey.StartsWith("qobuz:legacy-", StringComparison.Ordinal)))
            {
                failures?.Add(new InvalidOperationException($"{route.RouteKey}: {route.Detail} ({route.FailureClass})"));
            }
            return lookup.Value ?? new List<QobuzTrack>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures?.Add(ex);
            if (IsRateLimit(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Qobuz album track search throttled for query {Query}; continuing with alternate Qobuz resolution.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(query));
                return new List<QobuzTrack>();
            }

            _logger.LogWarning(ex, "Qobuz album track search failed for query {Query}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(query));
            return new List<QobuzTrack>();
        }
    }

    private async Task<List<QobuzTrack>> SearchAutosuggestSafeAsync(
        string query,
        string store,
        CancellationToken cancellationToken,
        ICollection<Exception>? failures = null)
    {
        try
        {
            return await _metadataService.SearchTracksAutosuggest(query, store, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures?.Add(ex);
            if (IsRateLimit(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Qobuz autosuggest throttled for query {Query} store {Store}; continuing with alternate Qobuz resolution.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(query),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(store));
                return new List<QobuzTrack>();
            }

            _logger.LogWarning(ex, "Qobuz autosuggest failed for query {Query} store {Store}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(query), DeezSpoTag.Core.Security.LogSanitizer.OneLine(store));
            return new List<QobuzTrack>();
        }
    }

    private static bool IsRateLimit(Exception exception)
        => exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };

    private QobuzTrackResolution? PickBestCandidate(
        IEnumerable<QobuzTrack> candidates,
        string? expectedIsrc,
        string? expectedTitle,
        string? expectedArtist,
        string? expectedAlbum,
        int expectedDurationSec, bool rejectAmbiguous = false,
        List<DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence>? candidateEvidence = null)
    {
        var acceptedRecordings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        QobuzTrack? bestTrack = null;
        var bestScore = int.MinValue;
        void Record(QobuzTrack item, string routeKey,
            DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition disposition, string reason)
            => candidateEvidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                routeKey, item.Id > 0
                    ? item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null, disposition, reason));

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(expectedIsrc)
                && !string.IsNullOrWhiteSpace(candidate.ISRC)
                && !IsExactIsrcMatch(candidate, expectedIsrc))
            {
                Record(candidate, "qobuz:candidate",
                    DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent, "isrc_mismatch");
                continue;
            }

            var candidateTitle = GetTrackMatchTitle(candidate);
            if (string.IsNullOrWhiteSpace(candidateTitle))
            {
                // A row without a usable title cannot be contradicted by one; it is unresolved.
                Record(candidate, "qobuz:candidate",
                    DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved, "missing_candidate_title");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(expectedTitle)
                && !TrackTitleMatcher.RecordingTitlesMatch(expectedTitle, candidateTitle))
            {
                Record(candidate, "qobuz:candidate",
                    DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent, "title_mismatch");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(expectedIsrc) && IsExactIsrcMatch(candidate, expectedIsrc)
                && HasContradictoryMetadata(candidate, expectedTitle, expectedArtist, expectedDurationSec))
            {
                Record(candidate, "qobuz:candidate",
                    DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent, "contradictory_metadata");
                continue;
            }

            var score = ScoreCandidate(candidate, expectedTitle, expectedArtist, expectedAlbum, expectedDurationSec, preferHiRes: true);
            var validation = TrackCandidateValidator.Validate(
                new TrackMatchSource(
                    expectedIsrc,
                    expectedTitle,
                    expectedArtist,
                    expectedAlbum,
                    expectedDurationSec > 0 ? expectedDurationSec * 1000 : null),
                BuildTrackMatchCandidate(candidate),
                new TrackCandidateValidationOptions(
                    StrictWithoutIsrc: true,
                    AllowMissingCandidateArtist: false,
                    RequireCandidateDurationWhenSourceHasDuration: true,
                    MaxIsrcDurationDifferenceMs: 20_000,
                    MaxMetadataDurationDifferenceMs: 8_000));
            if (!validation.Accepted)
            {
                Record(candidate, "qobuz:candidate",
                    DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ClassifyCandidateRejection(
                        new DeezSpoTag.Services.Matching.TrackMatchSource(
                            expectedIsrc, expectedTitle, expectedArtist, expectedAlbum,
                            expectedDurationSec > 0 ? expectedDurationSec * 1000 : (int?)null),
                        BuildTrackMatchCandidate(candidate), validation,
                        !string.IsNullOrWhiteSpace(candidate.ISRC)
                            && !string.IsNullOrWhiteSpace(candidate.Title)
                            && candidate.Duration > 0),
                    validation.Reason ?? "unknown");
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Rejected Qobuz candidate id={TrackId} reason={Reason} score={Score}",
                        candidate.Id,
                        validation.Reason,
                        score);
                }
                continue;
            }

            acceptedRecordings.Add(!string.IsNullOrWhiteSpace(candidate.ISRC) ? candidate.ISRC : candidate.Id.ToString());
            if (score > bestScore)
            {
                bestScore = score;
                bestTrack = candidate;
            }
        }

        if (bestTrack == null || (rejectAmbiguous && acceptedRecordings.Count > 1))
        {
            if (rejectAmbiguous && acceptedRecordings.Count > 1)
            {
                candidateEvidence?.Add(new DeezSpoTag.Services.Download.Identity.LookupCandidateEvidence(
                    "qobuz:candidate", null,
                    DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved,
                    "ambiguous_recordings"));
            }
            return null;
        }

        return BuildResolution(bestTrack, "metadata", bestScore);
    }

    private static bool HasAuthoritativeMetadataMatch(
        QobuzTrack candidate,
        string? expectedTitle,
        string? expectedArtist,
        string? expectedAlbum,
        int expectedDurationSec,
        int score)
    {
        var validation = TrackCandidateValidator.Validate(
            new TrackMatchSource(
                null,
                expectedTitle,
                expectedArtist,
                expectedAlbum,
                expectedDurationSec > 0 ? expectedDurationSec * 1000 : null),
            BuildTrackMatchCandidate(candidate),
            new TrackCandidateValidationOptions(
                StrictWithoutIsrc: true,
                AllowMissingCandidateArtist: false,
                RequireCandidateDurationWhenSourceHasDuration: true,
                MaxMetadataDurationDifferenceMs: 8_000));
        return validation.Accepted && score >= 14;
    }

    private static QobuzTrackResolution BuildResolution(QobuzTrack track, string source, int score)
        => new(track, source, score);

    private static string GetTrackMatchTitle(QobuzTrack track)
    {
        var title = track.Title ?? string.Empty;
        return string.IsNullOrWhiteSpace(track.Version)
            || title.Contains(track.Version, StringComparison.OrdinalIgnoreCase)
                ? title : $"{title} ({track.Version})";
    }

    private static TrackMatchCandidate BuildTrackMatchCandidate(QobuzTrack track)
        => new(
            track.Id > 0 ? track.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty,
            track.ISRC,
            GetTrackMatchTitle(track),
            GetTrackArtist(track),
            track.Album?.Title,
            track.Duration > 0 ? track.Duration * 1000 : null);

    private static int ScoreCandidate(
        QobuzTrack candidate,
        string? expectedTitle,
        string? expectedArtist,
        string? expectedAlbum,
        int expectedDurationSec,
        bool preferHiRes)
    {
        var score = 0;

        if (TitlesMatch(expectedTitle, GetTrackMatchTitle(candidate)))
        {
            score += 8;
        }

        if (ArtistsMatch(expectedArtist, GetTrackArtist(candidate)))
        {
            score += 6;
        }

        if (AlbumMatches(expectedAlbum, candidate.Album?.Title))
        {
            score += 4;
        }

        if (expectedDurationSec > 0 && candidate.Duration > 0)
        {
            var delta = Math.Abs(candidate.Duration - expectedDurationSec);
            if (delta <= 2)
            {
                score += 4;
            }
            else if (delta <= 5)
            {
                score += 2;
            }
            else if (delta <= 10)
            {
                score += 1;
            }
            else
            {
                score -= 4;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate.ISRC))
        {
            score += 1;
        }

        if (preferHiRes && candidate.MaximumBitDepth >= 24)
        {
            score += 1;
        }

        if (preferHiRes && candidate.MaximumSamplingRate >= 96)
        {
            score += 1;
        }

        return score;
    }

    private IEnumerable<string> ResolveStores()
    {
        var configured = _config.PreferredStores ?? new List<string>();
        if (configured.Count == 0)
        {
            yield return QobuzStoreManager.NormalizeStore(_config.DefaultStore, "us-en");
            yield break;
        }

        foreach (var store in configured
                     .Where(static s => !string.IsNullOrWhiteSpace(s))
                     .Select(store => QobuzStoreManager.NormalizeStore(store, _config.DefaultStore))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return store;
        }
    }

    /// <summary>
    /// Conservative, evidence-free check used only to stop further discovery. It requires the
    /// same identity facts the validator uses; it never accepts a raw search row by itself.
    /// </summary>
    private static bool IsValidatedPositive(
        QobuzTrack track, string? isrc, string? title, string? artist, int expectedDurationSec)
    {
        if (track.Id <= 0 || HasContradictoryMetadata(track, title, artist, expectedDurationSec))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            return IsExactIsrcMatch(track, isrc);
        }
        return !string.IsNullOrWhiteSpace(title)
            && !string.IsNullOrWhiteSpace(artist)
            && TrackTitleMatcher.RecordingTitlesMatch(title, GetTrackMatchTitle(track))
            && ExactIsrcArtistsCompatible(artist, title, track);
    }

    private static bool IsExactIsrcMatch(QobuzTrack track, string isrc)
    {
        return track.Id > 0
            && !string.IsNullOrWhiteSpace(track.ISRC)
            && string.Equals(track.ISRC.Trim(), isrc.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasContradictoryMetadata(
        QobuzTrack track,
        string? expectedTitle,
        string? expectedArtist,
        int expectedDurationSec)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(expectedTitle);
        var hasArtist = !string.IsNullOrWhiteSpace(expectedArtist);
        if (hasTitle && !TrackTitleMatcher.RecordingTitlesMatch(expectedTitle, GetTrackMatchTitle(track)))
        {
            return true;
        }

        if (hasArtist && !ExactIsrcArtistsCompatible(expectedArtist, expectedTitle, track))
        {
            return true;
        }

        if (expectedDurationSec <= 0 || track.Duration <= 0)
        {
            return false;
        }

        return Math.Abs(track.Duration - expectedDurationSec) > 20;
    }

    private static HashSet<string> BuildQueries(string? title, string? artist, string? album, bool requireArtist)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            seen.Add($"{artist.Trim()} {title.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(artist)
            && !string.IsNullOrWhiteSpace(title)
            && !string.IsNullOrWhiteSpace(album))
        {
            seen.Add($"{artist.Trim()} {title.Trim()} {album.Trim()}");
            seen.Add($"{title.Trim()} {artist.Trim()} {album.Trim()}");
        }

        if (!requireArtist && !string.IsNullOrWhiteSpace(title))
        {
            seen.Add(title.Trim());
        }

        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            seen.Add($"{title.Trim()} {artist.Trim()}");
        }

        return seen;
    }

    private static HashSet<string> BuildAlbumQueries(string? title, string? artist, string? album)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var albumVariants = BuildAlbumTitleVariants(album);
        if (albumVariants.Count == 0 && !string.IsNullOrWhiteSpace(title))
        {
            albumVariants = BuildAlbumTitleVariants(title);
        }

        if (albumVariants.Count == 0)
        {
            return seen;
        }

        foreach (var albumVariant in albumVariants)
        {
            if (!string.IsNullOrWhiteSpace(artist))
            {
                seen.Add($"{artist.Trim()} {albumVariant}");
                seen.Add($"{albumVariant} {artist.Trim()}");
            }
            else
            {
                seen.Add(albumVariant);
            }
        }

        return seen;
    }

    private static List<string> BuildAlbumTitleVariants(string? album)
    {
        var normalized = TrackTitleMatcher.NormalizeText(album);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new List<string>();
        }

        var variants = new List<string> { normalized };
        // Search the release title without its soundtrack annotation, retaining edition
        // qualifiers and the artist qualification supplied by the existing query builder.
        AddAlbumVariant(variants, TrackTitleMatcher.NormalizeText(Regex.Replace(normalized,
            @"\s*[\(\[]\s*(?:original\s+)?(?:(?:motion\s+picture|movie|film|television|tv|video\s+game)\s+)?soundtrack\s*[\)\]]",
            " ", RegexOptions.IgnoreCase, RegexTimeout)));
        foreach (var suffix in AlbumReleaseTypeSuffixes)
        {
            AddAlbumVariant(variants, RemoveReleaseTypeSuffix(normalized, suffix));
        }

        return variants
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddAlbumVariant(List<string> variants, string value)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && !variants.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            variants.Add(value);
        }
    }

    private static string RemoveReleaseTypeSuffix(string value, string suffix)
    {
        var escapedSuffix = Regex.Escape(suffix);
        var withoutBracketedSuffix = Regex.Replace(
            value,
            $@"\s*[\(\[]\s*{escapedSuffix}\s*[\)\]]\s*$",
            string.Empty,
            RegexOptions.IgnoreCase,
            RegexTimeout).Trim();

        return Regex.Replace(
            withoutBracketedSuffix,
            $@"\s*[-–—]\s*{escapedSuffix}\s*$",
            string.Empty,
            RegexOptions.IgnoreCase,
            RegexTimeout).Trim();
    }

    private static bool TitlesMatch(string? expected, string? actual)
    {
        if (TrackTitleMatcher.HasVersionDrift(expected, actual))
        {
            return false;
        }

        var normalizedExpected = TrackTitleMatcher.NormalizeText(expected);
        var normalizedActual = TrackTitleMatcher.NormalizeText(actual);
        if (string.IsNullOrWhiteSpace(normalizedExpected) || string.IsNullOrWhiteSpace(normalizedActual))
        {
            return false;
        }

        if (normalizedExpected == normalizedActual)
        {
            return true;
        }

        var cleanExpected = CleanTitle(normalizedExpected);
        var cleanActual = CleanTitle(normalizedActual);
        if (cleanExpected == cleanActual)
        {
            return true;
        }

        return cleanExpected.Contains(cleanActual, StringComparison.Ordinal)
            || cleanActual.Contains(cleanExpected, StringComparison.Ordinal);
    }

    private static bool ArtistsMatch(string? expected, string? actual)
    {
        return TrackTitleMatcher.ArtistsMatch(expected, actual);
    }

    private static bool ExactIsrcArtistsCompatible(string? expectedArtist, string? expectedTitle, QobuzTrack track)
    {
        var catalogArtist = GetTrackArtist(track);
        return ArtistsMatch(expectedArtist, catalogArtist)
            || TrackTitleMatcher.ArtistIsNamedInRecordingCredit(expectedArtist, expectedTitle)
            || TrackTitleMatcher.ArtistIsNamedInRecordingCredit(expectedArtist, GetTrackMatchTitle(track));
    }

    private static bool AlbumMatches(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        var normalizedExpected = CleanTitle(TrackTitleMatcher.NormalizeText(expected));
        var normalizedActual = CleanTitle(TrackTitleMatcher.NormalizeText(actual));
        if (string.IsNullOrWhiteSpace(normalizedExpected) || string.IsNullOrWhiteSpace(normalizedActual))
        {
            return false;
        }

        return normalizedExpected == normalizedActual
            || normalizedExpected.Contains(normalizedActual, StringComparison.Ordinal)
            || normalizedActual.Contains(normalizedExpected, StringComparison.Ordinal);
    }

    private static string GetTrackArtist(QobuzTrack track)
        => track.Performer?.Name
           ?? track.Album?.Artists?.FirstOrDefault()?.Name
           ?? string.Empty;

    private static string CleanTitle(string title)
    {
        var cleaned = title;
        cleaned = RemoveTrailingVersionSection(cleaned, '(', ')');
        cleaned = RemoveTrailingVersionSection(cleaned, '[', ']');
        cleaned = Regex.Replace(cleaned, @"\s+-\s+(remaster(?:ed)?|single version|radio edit|live|acoustic|demo|remix)$", string.Empty, RegexOptions.IgnoreCase, RegexTimeout);
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.None, RegexTimeout);
        return cleaned.Trim();
    }

    private static string RemoveTrailingVersionSection(string value, char startChar, char endChar)
    {
        var cleaned = value;
        while (true)
        {
            var startIdx = cleaned.LastIndexOf(startChar);
            var endIdx = cleaned.LastIndexOf(endChar);
            if (startIdx < 0 || endIdx <= startIdx)
            {
                return cleaned.Trim();
            }

            var content = cleaned[(startIdx + 1)..endIdx].ToLowerInvariant();
            if (!VersionMarkers.Any(pattern => content.Contains(pattern, StringComparison.Ordinal)))
            {
                return cleaned.Trim();
            }

            cleaned = (cleaned[..startIdx] + cleaned[(endIdx + 1)..]).Trim();
        }
    }

}

public sealed record QobuzTrackResolution(QobuzTrack Track, string Source, int Score);

public readonly struct QobuzTrackId
{
    private QobuzTrackId(int value)
    {
        Value = value;
    }

    public int Value { get; }

    public static bool TryCreate(long value, out QobuzTrackId trackId)
    {
        if (value <= 0 || value > int.MaxValue)
        {
            trackId = default;
            return false;
        }

        trackId = new QobuzTrackId((int)value);
        return true;
    }
}
