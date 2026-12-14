using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using Microsoft.Extensions.Options;
namespace DeezSpoTag.Services.Metadata.Qobuz;

public sealed class QobuzMetadataService : IQobuzMetadataService
{
    private const string ArtistProperty = "artist";
    private readonly IQobuzApiClient _apiClient;
    private readonly QobuzArtistService _artistService;
    private readonly QobuzApiConfig _config;
    public QobuzMetadataService(IQobuzApiClient apiClient, QobuzArtistService artistService, IOptions<QobuzApiConfig> options)
    {
        _apiClient = apiClient;
        _artistService = artistService;
        _config = options.Value;
    }

    public Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct)
        => FindTrackByIsrcCoreAsync(isrc, ct, null);

    public async Task<CatalogLookupResult<QobuzTrack>> FindTrackByIsrcLookupAsync(
        string isrc, CancellationToken ct)
    {
        var evidence = new List<LookupRouteEvidence>();
        try
        {
            var value = await FindTrackByIsrcCoreAsync(isrc, ct, evidence);
            return new CatalogLookupResult<QobuzTrack>(value, evidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CatalogLookupResult<QobuzTrack>(null, evidence, ex);
        }
    }

    private async Task<QobuzTrack?> FindTrackByIsrcCoreAsync(
        string isrc, CancellationToken ct, List<LookupRouteEvidence>? evidence)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        var normalizedIsrc = isrc.Trim();
        using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lookupCancellation.Token;
        var tasks = new List<(string Key, bool Required, Task<(QobuzTrack? Track, bool Exhaustive, IReadOnlyList<LookupCandidateEvidence> Candidates)> Task)>
        {
            ("qobuz:official-isrc", true, FindExactIsrcFromOfficialSearchAsync(normalizedIsrc, normalizedIsrc, token)),
            ("qobuz:catalog-isrc", true, FindExactIsrcFromCatalogSearchAsync(normalizedIsrc, normalizedIsrc, token)),
            ("qobuz:autosuggest-isrc", false, FindExactIsrcFromAutosuggestAsync(normalizedIsrc, normalizedIsrc, token))
        };
        // Observe sibling failures even when an exact result lets us return early.
        _ = Task.WhenAll(tasks.Select(entry => entry.Task)).ContinueWith(static task => { _ = task.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var failures = new List<Exception>();
        var succeeded = false;
        try
        {
            while (tasks.Count > 0)
            {
                var completed = await Task.WhenAny(tasks.Select(entry => entry.Task)).WaitAsync(ct);
                var entry = tasks.First(item => item.Task == completed);
                tasks.Remove(entry);
                try
                {
                    var page = await completed;
                    ct.ThrowIfCancellationRequested();
                    succeeded = true;
                    evidence?.Add(new LookupRouteEvidence(entry.Key, entry.Required, true, page.Exhaustive,
                        Candidates: page.Candidates));
                    if (page.Track != null) return page.Track;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OperationCanceledException
                    && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                {
                    failures.Add(ex);
                    evidence?.Add(new LookupRouteEvidence(entry.Key, entry.Required, false, false,
                        FallbackFailureClassifier.Classify(ex), FindHttpStatus(ex), Core.Security.LogSanitizer.OneLine(ex.Message),
                        FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex)));
                }
            }
            if (!succeeded) throw new AggregateException("Qobuz catalog lookup failed for every search source.", failures);
            return null;
        }
        finally { lookupCancellation.Cancel(); }
    }

    public async Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(upc))
        {
            return null;
        }

        var query = $"upc:{upc.Trim()}";
        var response = await _apiClient.SearchAlbumsAsync(query, limit: 20, offset: 0, ct);
        var candidates = response?.Albums?.Items ?? new List<QobuzAlbum>();

        return candidates.FirstOrDefault(album =>
            string.Equals(album.UPC, upc, StringComparison.OrdinalIgnoreCase)
            || string.Equals(album.Barcode, upc, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var response = await _apiClient.SearchArtistsAsync(name, limit: 20, offset: 0, ct);
        return response?.Artists?.Items.FirstOrDefault();
    }

    public async Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<QobuzTrack>();
        }

        var results = await CollectSuccessfulSourcesAsync(new[]
        {
            SearchOfficialTracksAsync(query, ct),
            SearchCatalogTracks(query, ct),
            SearchTracksAutosuggest(query, _config.DefaultStore, ct)
        }, ct);
        var merged = new Dictionary<int, QobuzTrack>();
        foreach (var track in results.SelectMany(static tracks => tracks).Where(static track => track.Id > 0))
        {
            AddSearchCandidate(merged, track);
        }

        return merged.Values.ToList();
    }

    /// <summary>
    /// Raw track discovery carrying each native source's completion or failure. A successful
    /// source (including an empty page) answers its route; a failed source stays unanswered.
    /// </summary>
    public Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupAsync(string query, CancellationToken ct)
        => SearchTracksLookupWithStopAsync(query, ct, null);

    public async Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupWithStopAsync(
        string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new CatalogLookupResult<List<QobuzTrack>>(new List<QobuzTrack>(), []);
        }

        var evidence = new List<LookupRouteEvidence>();
        var results = new List<QobuzTrack>();
        Exception? failure = null;

        // With no validated-positive predicate, keep the existing concurrent discovery so a
        // complete negative does not pay three sequential latencies. When a caller can recognise
        // a usable identity, stage the authoritative source first and start siblings only if it
        // did not already answer: a first-page positive must not enumerate the whole catalogue.
        var stages = new (string Key, bool Required, Func<CancellationToken, Task<NativePages<QobuzTrack>>> Start)[]
        {
            ("qobuz:official-search", true, token => SearchOfficialPageAsync(query, token, stopWhen)),
            ("qobuz:catalog-search", true, token => SearchCatalogPageAsync(query, token, stopWhen)),
            ("qobuz:autosuggest-search", false, token => SearchAutosuggestPageAsync(query, token))
        };
        if (stopWhen is null)
        {
            var pending = stages.Select(stage => (stage, Task: stage.Start(ct))).ToArray();
            foreach (var (stage, task) in pending)
            {
                failure ??= (await RecordStageAsync(stage.Key, stage.Required, task, results, evidence, ct)).Failure;
            }
            return new CatalogLookupResult<List<QobuzTrack>>(results, evidence, failure);
        }

        foreach (var stage in stages)
        {
            ct.ThrowIfCancellationRequested();
            var recorded = await RecordStageAsync(stage.Key, stage.Required, stage.Start(ct), results, evidence, ct);
            failure ??= recorded.Failure;
            // A real provider throttle means the origin is cooling down. Do not launch further
            // pages or sibling routes against it; local deferrals are recorded separately and
            // never manufacture provider-response evidence.
            if (recorded.Page.Failure is not null
                && string.Equals(FallbackFailureClassifier.Classify(recorded.Page.Failure),
                    FallbackFailureClassifier.ProviderRateLimited, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (recorded.Page.StoppedEarly)
            {
                break;
            }
        }
        return new CatalogLookupResult<List<QobuzTrack>>(results, evidence, failure);
    }

    private static async Task<(NativePages<QobuzTrack> Page, Exception? Failure)> RecordStageAsync(
        string routeKey, bool required, Task<NativePages<QobuzTrack>> task,
        List<QobuzTrack> results, List<LookupRouteEvidence> evidence, CancellationToken ct)
    {
        try
        {
            var page = await task.WaitAsync(ct);
            // Candidates read before a later page failed are preserved; only completion is
            // downgraded. An early stop means coverage is intentionally incomplete in favour
            // of an already accepted identity, never a false absence.
            results.AddRange(page.Items);
            evidence.Add(page.Failure is not null
                ? new LookupRouteEvidence(routeKey, required, false, false,
                    FallbackFailureClassifier.Classify(page.Failure), FindHttpStatus(page.Failure),
                    Core.Security.LogSanitizer.OneLine(page.Failure.Message),
                    FallbackFailureClassifier.GetRetryAfterUtc(page.Failure), FallbackFailureClassifier.IsDeferredBeforeRequest(page.Failure))
                : new LookupRouteEvidence(routeKey, required, true, page.Exhaustive));
            return (page, required ? page.Failure : null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException
            && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            evidence.Add(new LookupRouteEvidence(routeKey, required, false, false,
                FallbackFailureClassifier.Classify(ex), FindHttpStatus(ex), Core.Security.LogSanitizer.OneLine(ex.Message),
                FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex)));
            return (new NativePages<QobuzTrack>(new List<QobuzTrack>(), false, ex), required ? ex : null);
        }
    }

    private static bool IsExhaustive<T>(QobuzSearchList<T> list)
        => list.TotalSpecified && list.Total <= list.Offset + list.Items.Count;

    // Safety net only: every real walk ends on a native total, an answered short page or a
    // cancellation. Hitting this cap means bounded work, never proven coverage.
    private const int MaxNativePages = 20;

    /// <summary>Partial native coverage plus the precise reason it could not be completed.</summary>
    private sealed record NativePages<T>(
        List<T> Items, bool Exhaustive, Exception? Failure, bool StoppedEarly = false);

    /// <summary>
    /// Walks contiguous native pages of a Qobuz search. The next offset advances by the raw
    /// consumed window (items actually returned), never by a filtered or validated count.
    /// Exhaustion is asserted only from an authoritative native total accounting for every
    /// consumed row. A missing/inconsistent total, a non-progressing page, a failed page or the
    /// safety cap leaves coverage unproved; successfully read candidates are still returned with
    /// the failure so a validated positive can win and the exact cause survives in evidence.
    /// Cancellation is never swallowed.
    /// </summary>
    private static async Task<NativePages<T>> CollectNativePagesAsync<T>(
        Func<int, CancellationToken, Task<QobuzSearchList<T>?>> fetchPage,
        string routeKey,
        CancellationToken ct,
        Func<IReadOnlyList<T>, bool>? stopWhen = null)
    {
        var items = new List<T>();
        var offset = 0;
        int? firstTotal = null;
        for (var page = 0; page < MaxNativePages; page++)
        {
            ct.ThrowIfCancellationRequested();
            QobuzSearchList<T>? list;
            try
            {
                list = RequireValidSearchList(await fetchPage(offset, ct), routeKey);
            }
            catch (OperationCanceledException ex)
            {
                // A deadline cancellation is an incomplete route, not an absent recording. Keep
                // every page already read and the reason so the matrix records an unanswered
                // route instead of no evidence at all. User cancellation is still observed by the
                // higher resolver, which checks the caller's own token and rethrows.
                return new NativePages<T>(items, false, ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new NativePages<T>(items, false, ex);
            }

            if (list.Offset != offset)
            {
                // The page did not answer the requested native window (or the provider ignored
                // offset). Keep what was read, but never claim coverage of unexamined rows.
                return new NativePages<T>(items, false, null);
            }
            if (firstTotal is null)
            {
                firstTotal = list.TotalSpecified ? list.Total : null;
            }
            else if (!list.TotalSpecified || list.Total != firstTotal.Value)
            {
                // A total that disappears or changes mid-walk cannot establish coverage.
                return new NativePages<T>(items, false, null);
            }

            items.AddRange(list.Items);
            // A validated positive already answers the identity question: do not spend further
            // requests enumerating pages (or sibling routes) that cannot improve that answer.
            if (stopWhen is not null && stopWhen(items))
            {
                return new NativePages<T>(items, false, null, StoppedEarly: true);
            }
            if (IsExhaustive(list))
            {
                return new NativePages<T>(items, true, null);
            }
            if (!list.TotalSpecified)
            {
                return new NativePages<T>(items, false, null);
            }

            var next = offset + list.Items.Count;
            if (next <= offset)
            {
                return new NativePages<T>(items, false, null);
            }
            offset = next;
        }
        return new NativePages<T>(items, false, null);
    }

    private Task<NativePages<QobuzTrack>> SearchOfficialPageAsync(
        string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen = null)
        => CollectNativePagesAsync(
            async (offset, token) => (await _apiClient.SearchTracksAsync(query, limit: 50, offset: offset, token))?.Tracks,
            "qobuz:official-search", ct, stopWhen);

    private Task<NativePages<QobuzTrack>> SearchCatalogPageAsync(
        string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen = null)
        => CollectNativePagesAsync(
            async (offset, token) => (await _apiClient.SearchCatalogAsync(query, limit: 20, offset: offset, token))?.Tracks,
            "qobuz:catalog-search", ct, stopWhen);

    private async Task<NativePages<QobuzTrack>> SearchAutosuggestPageAsync(
        string query, CancellationToken ct)
    {
        // Autosuggest returns a raw JSON array with no total; it can answer but never prove
        // that every matching row was examined.
        var tracks = await SearchTracksAutosuggest(query, _config.DefaultStore, ct);
        return new NativePages<QobuzTrack>(tracks, false, null);
    }

    private async Task<List<QobuzTrack>> SearchOfficialTracksAsync(string query, CancellationToken ct)
    {
        var response = await _apiClient.SearchTracksAsync(query, limit: 50, offset: 0, ct);
        return response?.Tracks?.Items ?? new List<QobuzTrack>();
    }

    private static async Task<List<T>> CollectSuccessfulSourcesAsync<T>(
        IEnumerable<Task<T>> sources, CancellationToken ct)
    {
        var tasks = sources.ToArray();
        // Observe every source, including siblings of a successful request.
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            if (tasks.Any(static task => task.IsCanceled))
            {
                throw new OperationCanceledException("Qobuz catalog source was cancelled.", ct);
            }
        }

        ct.ThrowIfCancellationRequested();
        var results = tasks.Where(static task => task.IsCompletedSuccessfully)
            .Select(static task => task.Result).ToList();
        if (results.Count == 0)
        {
            throw new AggregateException("Qobuz catalog lookup failed for every search source.",
                tasks.Where(static task => task.Exception != null)
                    .SelectMany(static task => task.Exception!.InnerExceptions));
        }

        return results;
    }

    private async Task<(QobuzTrack? Track, bool Exhaustive, IReadOnlyList<LookupCandidateEvidence> Candidates)> FindExactIsrcFromOfficialSearchAsync(
        string query,
        string isrc,
        CancellationToken cancellationToken)
    {
        var page = await CollectNativePagesAsync(
            async (offset, token) => (await _apiClient.SearchTracksAsync(query, limit: 20, offset: offset, token))?.Tracks,
            "qobuz:official-isrc", cancellationToken,
            items => FindExactIsrc(items, isrc) is not null);
        var track = FindExactIsrc(page.Items, isrc);
        var candidates = BuildIsrcCandidateEvidence(page.Items, isrc, "qobuz:official-isrc");
        if (track is not null) return (track, page.Exhaustive, candidates);
        if (page.Failure is not null) throw page.Failure;
        return (null, page.Exhaustive, candidates);
    }

    private async Task<(QobuzTrack? Track, bool Exhaustive, IReadOnlyList<LookupCandidateEvidence> Candidates)> FindExactIsrcFromCatalogSearchAsync(
        string query,
        string isrc,
        CancellationToken cancellationToken)
    {
        var page = await CollectNativePagesAsync(
            async (offset, token) => (await _apiClient.SearchCatalogAsync(query, limit: 20, offset: offset, token))?.Tracks,
            "qobuz:catalog-isrc", cancellationToken,
            items => FindExactIsrc(items, isrc) is not null);
        var track = FindExactIsrc(page.Items, isrc);
        var candidates = BuildIsrcCandidateEvidence(page.Items, isrc, "qobuz:catalog-isrc");
        if (track is not null) return (track, page.Exhaustive, candidates);
        if (page.Failure is not null) throw page.Failure;
        return (null, page.Exhaustive, candidates);
    }

    private async Task<(QobuzTrack? Track, bool Exhaustive, IReadOnlyList<LookupCandidateEvidence> Candidates)> FindExactIsrcFromAutosuggestAsync(
        string query,
        string isrc,
        CancellationToken cancellationToken)
    {
        var tracks = await SearchTracksAutosuggest(query, _config.DefaultStore, cancellationToken);
        return (FindExactIsrc(tracks, isrc), false, BuildIsrcCandidateEvidence(tracks, isrc, "qobuz:autosuggest-isrc"));
    }

    private static IReadOnlyList<LookupCandidateEvidence> BuildIsrcCandidateEvidence(
        IReadOnlyList<QobuzTrack> tracks,
        string isrc,
        string routeKey)
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(isrc, null, null, null, null);
        return tracks.Select(track =>
        {
            var candidate = new DeezSpoTag.Services.Matching.TrackMatchCandidate(
                track.Id > 0 ? track.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                track.ISRC, track.Title, track.Performer?.Name ?? track.Album?.Artists.FirstOrDefault()?.Name,
                track.Album?.Title, track.Duration > 0 ? track.Duration * 1000 : null);
            var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, candidate);
            var complete = track.Id > 0 && !string.IsNullOrWhiteSpace(track.ISRC)
                && !string.IsNullOrWhiteSpace(track.Title) && track.Duration > 0;
            return new LookupCandidateEvidence(
                routeKey,
                candidate.ProviderId,
                FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, complete),
                validation.Reason);
        }).ToList();
    }

    private static QobuzTrack? FindExactIsrc(IEnumerable<QobuzTrack>? tracks, string isrc)
        => tracks?.FirstOrDefault(track =>
            track.Id > 0
            && !string.IsNullOrWhiteSpace(track.ISRC)
            && string.Equals(track.ISRC, isrc, StringComparison.OrdinalIgnoreCase));

    public async Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct)
        => (await SearchAlbumTracksLookupAsync(query, ct)).Value ?? new List<QobuzTrack>();

    public async Task<CatalogLookupResult<List<QobuzTrack>>> SearchAlbumTracksLookupAsync(
        string query, CancellationToken ct, string? expectedAlbum = null, string? expectedArtist = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new CatalogLookupResult<List<QobuzTrack>>(new List<QobuzTrack>(), []);
        }

        NativePages<QobuzAlbum> albumPages;
        try
        {
            albumPages = await CollectNativePagesAsync(
                async (offset, token) => (await _apiClient.SearchAlbumsAsync(query, limit: 10, offset: offset, token))?.Albums,
                "qobuz:album-search", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CatalogLookupResult<List<QobuzTrack>>(null,
                [new LookupRouteEvidence("qobuz:album-search", true, false, false,
                    FallbackFailureClassifier.Classify(ex), FindHttpStatus(ex), Core.Security.LogSanitizer.OneLine(ex.Message),
                        FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex))], ex);
        }
        if (albumPages.Failure is not null)
        {
            var ex = albumPages.Failure;
            return new CatalogLookupResult<List<QobuzTrack>>(null,
                [new LookupRouteEvidence("qobuz:album-search", true, false, false,
                    FallbackFailureClassifier.Classify(ex), FindHttpStatus(ex), Core.Security.LogSanitizer.OneLine(ex.Message),
                        FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex))], ex);
        }
        var albums = albumPages.Items;
        var albumExhaustive = albumPages.Exhaustive;
        if (albums.Count == 0)
        {
            return new CatalogLookupResult<List<QobuzTrack>>(new List<QobuzTrack>(),
                [new LookupRouteEvidence("qobuz:album-search", true, true, albumExhaustive)]);
        }

        var results = new Dictionary<int, QobuzTrack>();
        var evidence = new List<LookupRouteEvidence>
        {
            new("qobuz:album-search", true, true, albumExhaustive)
        };
        foreach (var album in albums.Where(static album => !string.IsNullOrWhiteSpace(album.Url)))
        {
            try
            {
                var singleTrackAlbum = await BuildSingleTrackAlbumCandidateAsync(album, ct);
                if (singleTrackAlbum?.Id > 0)
                {
                    results.TryAdd(singleTrackAlbum.Id, singleTrackAlbum);
                    continue;
                }

                var pageTracks = await _apiClient.GetAlbumPageTracksAsync(album.Url!, ct);
                foreach (var track in pageTracks.Where(static track => track.Id > 0))
                {
                    MergeAlbumMetadata(track, album);
                    results.TryAdd(track.Id, track);
                }
                // Exploratory HTML album pages have no native total/paging metadata and are
                // supplemental discovery. They must never become an impossible required
                // exhaustion obligation; a plausible track that still needs verification is
                // recorded separately by VerifySearchCandidateAsync as required/unanswered.
                evidence.Add(new LookupRouteEvidence($"qobuz:album-page:{album.Id}", false, true, false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One inaccessible album/page must not hide valid later candidates. Keep the
                // route as unanswered evidence for the terminal availability decision.
                evidence.Add(new LookupRouteEvidence($"qobuz:album-page:{album.Id}", false, false, false,
                    FallbackFailureClassifier.Classify(ex), FindHttpStatus(ex), Core.Security.LogSanitizer.OneLine(ex.Message),
                        FallbackFailureClassifier.GetRetryAfterUtc(ex), FallbackFailureClassifier.IsDeferredBeforeRequest(ex)));
            }
        }

        return new CatalogLookupResult<List<QobuzTrack>>(results.Values.ToList(), evidence);
    }

    private static int? FindHttpStatus(Exception exception)
        => exception is System.Net.Http.HttpRequestException { StatusCode: { } status } ? (int)status : null;

    /// <summary>
    /// An HTTP 200 is only an answer when the body actually carries a usable result page. A
    /// missing root, a null/malformed items shape or a provider claiming rows it did not
    /// return leaves the route unanswered; only a valid page (including a genuinely empty one)
    /// may contribute to a completed negative.
    /// </summary>
    private static QobuzSearchList<T> RequireValidSearchList<T>(QobuzSearchList<T>? list, string routeKey)
    {
        if (list is null)
        {
            throw new InvalidOperationException($"{routeKey}: response omitted the required results list.");
        }

        if (!list.ItemsSpecified || list.Items is null)
        {
            throw new InvalidOperationException($"{routeKey}: response omitted a valid items array.");
        }

        // A provider that reports matches but returns an empty page did not answer the query.
        if (list.Total > 0 && list.Items.Count == 0)
        {
            throw new InvalidOperationException($"{routeKey}: provider reported results but returned no page items.");
        }

        return list;
    }

    public async Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<QobuzTrack>();
        }

        var resolvedStore = string.IsNullOrWhiteSpace(store) ? _config.DefaultStore : store;
        var response = await _apiClient.SearchAutosuggestAsync(resolvedStore, query, ct);
        // A missing document or a missing tracks member is not an empty catalogue: the route
        // did not answer and must stay unanswered for the terminal availability decision.
        if (response is null || response.Tracks.ValueKind == System.Text.Json.JsonValueKind.Undefined
            || response.Tracks.ValueKind == System.Text.Json.JsonValueKind.Null)
        {
            throw new InvalidOperationException("qobuz:autosuggest-isrc: response omitted the tracks list.");
        }

        return ParseAutosuggestTracks(response.Tracks);
    }

    private static List<QobuzTrack> ParseAutosuggestTracks(System.Text.Json.JsonElement tracksElement)
    {
        var results = new List<QobuzTrack>();
        if (tracksElement.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            AddAutosuggestTracks(results, tracksElement);
            return results;
        }

        if (tracksElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return results;
        }

        if (!tracksElement.TryGetProperty("items", out var items) || items.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return results;
        }

        AddAutosuggestTracks(results, items);
        return results;
    }

    private static void AddAutosuggestTracks(List<QobuzTrack> results, System.Text.Json.JsonElement items)
    {
        foreach (var item in items.EnumerateArray())
        {
            if (!TryParseAutosuggestTrack(item, out var track))
            {
                continue;
            }

            results.Add(track);
        }
    }

    private static bool TryParseAutosuggestTrack(System.Text.Json.JsonElement item, out QobuzTrack track)
    {
        track = new QobuzTrack();
        if (!TryReadInt32(item, "id", out var id))
        {
            return false;
        }

        track.Id = id;
        track.Title = ReadString(item, "title");
        track.Duration = ReadInt32OrDefault(item, "duration");
        track.ISRC = ReadString(item, "isrc");
        track.MaximumBitDepth = ReadInt32OrDefault(item, "maximum_bit_depth");
        track.MaximumSamplingRate = ReadDoubleOrDefault(item, "maximum_sampling_rate");
        track.HiRes = ReadTrue(item, "hires");
        track.Performer = ResolvePerformer(item);
        track.Album = ResolveAlbum(item);
        return true;
    }

    private static QobuzArtist? ResolvePerformer(System.Text.Json.JsonElement item)
    {
        var performerName = ReadNestedString(item, "performer", "name")
            ?? ReadNestedString(item, ArtistProperty, "name")
            ?? ReadString(item, ArtistProperty)
            ?? ReadNestedString(item, "album", ArtistProperty, "name");
        if (string.IsNullOrWhiteSpace(performerName))
        {
            return null;
        }

        return new QobuzArtist
        {
            Id = ReadNestedInt32OrDefault(item, "performer", "id"),
            Name = performerName
        };
    }

    private static QobuzAlbum? ResolveAlbum(System.Text.Json.JsonElement item)
    {
        if (item.TryGetProperty("album", out var albumTitleValue)
            && albumTitleValue.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var autosuggestAlbumTitle = albumTitleValue.GetString();
            return string.IsNullOrWhiteSpace(autosuggestAlbumTitle)
                ? null
                : new QobuzAlbum { Title = autosuggestAlbumTitle };
        }

        if (!item.TryGetProperty("album", out var albumElement)
            || albumElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        var albumId = ReadString(albumElement, "id");
        var albumTitle = ReadString(albumElement, "title");
        if (string.IsNullOrWhiteSpace(albumId) && string.IsNullOrWhiteSpace(albumTitle))
        {
            return null;
        }

        var album = new QobuzAlbum
        {
            Id = albumId,
            Title = albumTitle,
            MaximumBitDepth = ReadInt32OrDefault(albumElement, "maximum_bit_depth"),
            MaximumSamplingRate = ReadDoubleOrDefault(albumElement, "maximum_sampling_rate"),
            HiRes = ReadTrue(albumElement, "hires"),
            Streamable = ReadTrue(albumElement, "streamable"),
            Downloadable = ReadTrue(albumElement, "downloadable"),
            Purchasable = ReadTrue(albumElement, "purchasable")
        };
        var artistName = ReadNestedString(albumElement, ArtistProperty, "name");
        if (!string.IsNullOrWhiteSpace(artistName))
        {
            album.Artists.Add(new QobuzArtist
            {
                Id = ReadNestedInt32OrDefault(albumElement, ArtistProperty, "id"),
                Name = artistName
            });
        }

        return album;
    }

    private async Task<List<QobuzTrack>> SearchCatalogTracks(string query, CancellationToken cancellationToken)
    {
        var response = await _apiClient.SearchCatalogAsync(query, limit: 20, offset: 0, cancellationToken);
        if (response == null)
        {
            return new List<QobuzTrack>();
        }

        var results = new Dictionary<int, QobuzTrack>();
        foreach (var track in response.Tracks?.Items.Where(track => track.Id > 0) ?? Enumerable.Empty<QobuzTrack>())
        {
            AddSearchCandidate(results, track);
        }

        foreach (var album in response.Albums?.Items ?? Enumerable.Empty<QobuzAlbum>())
        {
            var track = await BuildSingleTrackAlbumCandidateAsync(album, cancellationToken);
            if (track?.Id > 0)
            {
                AddSearchCandidate(results, track);
            }
        }

        return results.Values.ToList();
    }

    private static void AddSearchCandidate(Dictionary<int, QobuzTrack> results, QobuzTrack track)
    {
        if (results.TryAdd(track.Id, track)) return;
        var existing = results[track.Id];
        // Keep native URL/artwork returned for the exact same track and album.
        if (existing.Album?.Id is { Length: > 0 } albumId && track.Album?.Id == albumId)
        {
            MergeAlbumMetadata(existing, track.Album);
            existing.Album.Image ??= track.Album.Image;
        }
    }

    private async Task<QobuzTrack?> BuildSingleTrackAlbumCandidateAsync(
        QobuzAlbum album,
        CancellationToken cancellationToken)
    {
        if (album.TracksCount != 1 || string.IsNullOrWhiteSpace(album.Url))
        {
            return null;
        }

        var trackIds = await _apiClient.GetAlbumPageTrackIdsAsync(album.Url, cancellationToken);
        if (trackIds.Count != 1)
        {
            return null;
        }

        var artist = album.Artists.FirstOrDefault();
        return new QobuzTrack
        {
            Id = trackIds[0],
            Title = album.Title,
            Duration = album.Duration,
            MaximumBitDepth = album.MaximumBitDepth,
            MaximumSamplingRate = album.MaximumSamplingRate,
            HiRes = album.HiRes,
            ParentalWarning = album.ParentalWarning,
            TrackNumber = 1,
            MediaNumber = 1,
            Performer = artist,
            Album = album
        };
    }

    private static void MergeAlbumMetadata(QobuzTrack track, QobuzAlbum album)
    {
        if (track.Album == null)
        {
            track.Album = album;
            return;
        }

        track.Album.Id ??= album.Id;
        track.Album.QobuzId = track.Album.QobuzId > 0 ? track.Album.QobuzId : album.QobuzId;
        track.Album.Title ??= album.Title;
        track.Album.Version ??= album.Version;
        track.Album.Url ??= album.Url;
        track.Album.Duration = track.Album.Duration > 0 ? track.Album.Duration : album.Duration;
        track.Album.TracksCount = track.Album.TracksCount > 0 ? track.Album.TracksCount : album.TracksCount;
        track.Album.MaximumBitDepth = track.Album.MaximumBitDepth > 0 ? track.Album.MaximumBitDepth : album.MaximumBitDepth;
        track.Album.MaximumSamplingRate = track.Album.MaximumSamplingRate > 0 ? track.Album.MaximumSamplingRate : album.MaximumSamplingRate;
        track.Album.HiRes = track.Album.HiRes || album.HiRes;
        track.Album.Streamable = track.Album.Streamable || album.Streamable;
        track.Album.Downloadable = track.Album.Downloadable || album.Downloadable;
        track.Album.Purchasable = track.Album.Purchasable || album.Purchasable;

        if (track.Album.Artists.Count == 0 && album.Artists.Count > 0)
        {
            track.Album.Artists.AddRange(album.Artists);
        }
    }

    private static string? ReadString(System.Text.Json.JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? ReadNestedString(System.Text.Json.JsonElement element, params string[] path)
    {
        var current = element;
        if (!path.All(segment =>
            current.ValueKind == System.Text.Json.JsonValueKind.Object
            && current.TryGetProperty(segment, out current)))
        {
            return null;
        }

        return current.ValueKind == System.Text.Json.JsonValueKind.String ? current.GetString() : null;
    }

    private static int ReadInt32OrDefault(System.Text.Json.JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return 0;
        }

        return ReadInt32OrDefault(value);
    }

    private static int ReadInt32OrDefault(System.Text.Json.JsonElement value)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var numericValue))
        {
            return numericValue;
        }

        if (value.ValueKind == System.Text.Json.JsonValueKind.String
            && int.TryParse(value.GetString(), out var stringValue))
        {
            return stringValue;
        }

        return 0;
    }

    private static int ReadNestedInt32OrDefault(System.Text.Json.JsonElement element, params string[] path)
    {
        var current = element;
        if (!path.All(segment => current.TryGetProperty(segment, out current)))
        {
            return 0;
        }

        return ReadInt32OrDefault(current);
    }

    private static double ReadDoubleOrDefault(System.Text.Json.JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number
            ? value.GetDouble()
            : 0d;
    }

    private static bool ReadTrue(System.Text.Json.JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;
    }

    private static bool TryReadInt32(System.Text.Json.JsonElement element, string property, out int value)
    {
        value = default;
        return element.TryGetProperty(property, out var propertyValue)
               && propertyValue.ValueKind == System.Text.Json.JsonValueKind.Number
               && propertyValue.TryGetInt32(out value);
    }

    public async Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<QobuzAlbum>();
        }

        var response = await _apiClient.SearchAlbumsAsync(query, limit: 50, offset: 0, ct);
        return response?.Albums?.Items ?? new List<QobuzAlbum>();
    }

    public async Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<QobuzArtist>();
        }

        var response = await _apiClient.SearchArtistsAsync(query, limit: 50, offset: 0, ct);
        return response?.Artists?.Items ?? new List<QobuzArtist>();
    }

    public async Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct)
    {
        return await _artistService.GetArtistWithDiscographyAsync(artistId, store, ct);
    }

    public async Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct)
    {
        var artist = await _artistService.GetArtistWithDiscographyAsync(artistId, store, ct);
        return artist?.Albums?.Items ?? new List<QobuzAlbum>();
    }

    public Task<List<QobuzTrack>> GetAlbumPageTracks(string albumUrl, CancellationToken ct)
        => _apiClient.GetAlbumPageTracksAsync(albumUrl, ct);

    public async Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct)
    {
        if (trackId <= 0)
        {
            return null;
        }

        return await _apiClient.GetTrackAsync(trackId, ct);
    }

}
