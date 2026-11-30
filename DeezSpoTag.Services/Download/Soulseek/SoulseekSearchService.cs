using DeezSpoTag.Core.Models.Soulseek;
using DeezSpoTag.Integrations.Soulseek;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Soulseek;

/// <summary>
///     Runs Soulseek searches through slskd and turns the responses into DeezSpoTag candidates.
/// </summary>
/// <remarks>
///     <para>
///         This owns the search lifecycle only: build the query, start it, poll until slskd says it finished
///         or the timeout expires, normalize the responses, and record the outcome. Deciding which candidate
///         wins is <see cref="ISoulseekResultScoringService"/>'s job, and moving a file is
///         <see cref="ISoulseekTransferService"/>'s.
///     </para>
///     <para>
///         The stale search is always deleted, including when polling times out, so a cancelled download does
///         not leave the search running inside slskd forever.
///     </para>
/// </remarks>
public sealed class SoulseekSearchService : ISoulseekSearchService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);

    /// <summary>Bounded allowance for response reads and remote cancellation finalization.</summary>
    public static readonly TimeSpan ResponseCollectionGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     A second read window used only when the polling counts say peers answered but the final response
    ///     list came back empty. A genuinely empty search pays the first window once; only the anomaly pays
    ///     the second.
    /// </summary>
    public static readonly TimeSpan ResponseSecondChanceGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Persists and publishes a search that ended because its results could not be read.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     The record is marked failed and nothing else about it is changed: the peer and file counts observed while
    ///     polling stay, so a reloaded search still shows the network answered, and the remote search is left in slskd
    ///     because deleting it would destroy the only copy of the results this attempt could not read.
    /// </para>
    /// <para>
    ///     The final realtime events carry the code and the safe message, so a client watching the live search stops
    ///     polling and says what happened instead of waiting for results that are not coming.
    /// </para>
    /// </remarks>
    private async Task RecordRetrievalFailureAsync(
        Guid searchId,
        string searchText,
        string? queueUuid,
        int fileCount,
        int responseCount,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        await _repository.RecordSearchFailedAsync(
                searchId,
                fileCount,
                responseCount,
                ResponseRetrievalFailedCode,
                ResponseRetrievalFailedMessage,
                cancellationToken)
            .ConfigureAwait(false);

        var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;
        _realtime.PublishSearchUpdate(new SoulseekSearchProgress(
            searchId,
            queueUuid,
            searchText,
            SoulseekSearchStage.Failed,
            Completed: false,
            TimedOut: false,
            responseCount,
            elapsed,
            Results: null,
            Final: true,
            ErrorCode: ResponseRetrievalFailedCode,
            Error: ResponseRetrievalFailedMessage));

        _realtime.PublishSearchResult(new SoulseekSearchOutcome(
            searchId,
            searchText,
            [],
            Best: null,
            Completed: false,
            TimedOut: false,
            responseCount,
            queueUuid,
            ResponseRetrievalFailedCode,
            ResponseRetrievalFailedMessage));
    }

    /// <summary>Returns the local poll window for a given slskd timeout.</summary>
    public static TimeSpan ResolvePollTimeout(TimeSpan remoteTimeout) => remoteTimeout + ResponseCollectionGrace;

    /// <summary>
    ///     Cancellation sources for searches currently in flight, so a caller can cancel one without the
    ///     service having to be addressed by anything other than its search id.
    /// </summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<Guid, CancellationTokenSource> ActiveSearches { get; } = new();

    /// <summary>
    ///     The ranked set for searches that are still running, keyed by search id.
    /// </summary>
    /// <remarks>
    ///     The repository only receives candidates when a search finishes, so a client polling for progress
    ///     mid-search would otherwise be told the search does not exist. This is the same data, kept live,
    ///     and it is removed as soon as the search ends so the persisted record becomes the single source of
    ///     truth again.
    /// </remarks>
    public static System.Collections.Concurrent.ConcurrentDictionary<Guid, IReadOnlyList<SoulseekCandidate>> LiveResults { get; } = new();

    /// <summary>
    ///     The live peer and file counts for each running search.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         These are the only figures a running search can honestly report, because slskd does not publish a
    ///         search's file responses until it finalizes. They are kept here so a client polling for progress is
    ///         given the real counts and a 200, rather than the candidate count standing in for a peer count.
    ///     </para>
    /// </remarks>
    public static System.Collections.Concurrent.ConcurrentDictionary<Guid, (int ResponseCount, int FileCount)> LiveCounts { get; } = new();

    /// <summary>Cancels an in-flight search. Returns false when it is not active, so the caller can 404.</summary>
    public static bool TryCancelSearch(Guid searchId)
    {
        if (ActiveSearches.TryGetValue(searchId, out var source))
        {
            try
            {
                source.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<SoulseekCandidate>> RankAsync(
        SoulseekSearchTarget target,
        IEnumerable<SoulseekRawCandidate> raw,
        SoulseekSearchMode mode,
        string? requiredQualityCode = null,
        CancellationToken cancellationToken = default)
    {
        // The whole accumulated set is scored every tick, so the live ordering is always exactly what the
        // scorer would produce for that set. No merge logic that could disagree with the final ranking.
        var candidates = await _scoring.ScoreAsync(
                target,
                raw.ToList(),
                mode,
                allowedQualities: null,
                allowUnknownQuality: null,
                requiredQualityCode,
                cancellationToken)
            .ConfigureAwait(false);

        return candidates;
    }

    private static bool IsSearchFinished(SlskdSearch? search) => search is null || search.IsComplete;

    private readonly ISlskdClient _client;
    private readonly ISoulseekCredentialProvider _credentials;
    private readonly ISoulseekConnectionService _connection;
    private readonly ISoulseekResultScoringService _scoring;
    private readonly SoulseekSettingsService _settings;
    private readonly SoulseekRepository _repository;
    private readonly ISoulseekRealtimePublisher _realtime;
    private readonly ILogger<SoulseekSearchService> _logger;

    /// <summary>The services required to run and record Soulseek searches.</summary>
    public sealed class Dependencies
    {
        public required ISlskdClient Client { get; init; }
        public required ISoulseekCredentialProvider Credentials { get; init; }
        public required ISoulseekConnectionService Connection { get; init; }
        public required ISoulseekResultScoringService Scoring { get; init; }
        public required SoulseekSettingsService Settings { get; init; }
        public required SoulseekRepository Repository { get; init; }
        public required ILogger<SoulseekSearchService> Logger { get; init; }
        public ISoulseekRealtimePublisher? Realtime { get; init; }
    }

    /// <summary>Initializes a new instance of the <see cref="SoulseekSearchService"/> class.</summary>
    public SoulseekSearchService(Dependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);

        _client = dependencies.Client;
        _credentials = dependencies.Credentials;
        _connection = dependencies.Connection;
        _scoring = dependencies.Scoring;
        _settings = dependencies.Settings;
        _repository = dependencies.Repository;
        _logger = dependencies.Logger;
        _realtime = dependencies.Realtime ?? NullSoulseekRealtimePublisher.Instance;
    }

    private sealed class SearchObservationState(
        SoulseekSearchTarget target,
        Guid searchId,
        string searchText,
        SoulseekSearchMode mode,
        string? queueUuid,
        string? requiredQualityCode,
        DateTimeOffset startedAt)
    {
        public SoulseekSearchTarget Target { get; } = target;
        public Guid SearchId { get; } = searchId;
        public string SearchText { get; } = searchText;
        public SoulseekSearchMode Mode { get; } = mode;
        public string? QueueUuid { get; } = queueUuid;
        public string? RequiredQualityCode { get; } = requiredQualityCode;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public Dictionary<string, SoulseekRawCandidate> Collected { get; } = new(StringComparer.Ordinal);
        public SlskdCredentials? Credentials { get; set; }
        public int ResponseCount { get; set; }
        public int LastFileCount { get; set; }
        public bool Completed { get; set; }
        public bool RemoteSearchRemovable { get; set; }
        public bool SearchVanished { get; set; }
    }

    /// <inheritdoc />
    public async Task<SoulseekSearchOutcome> SearchAsync(
        SoulseekSearchTarget target,
        SoulseekSearchMode mode = SoulseekSearchMode.Manual,
        string? queueUuid = null,
        string? requiredQualityCode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        // A cached "available" is right for the reader's eye and wrong for granting a new search. The cache
        // exists so a burst of reads does not hammer slskd; new work still probes. Using it here meant a
        // background download could start a search up to twenty seconds after slskd lost its login.
        var eligibility = await _connection.GetEligibilityAsync(cancellationToken).ConfigureAwait(false);
        if (!eligibility.IsUsable)
        {
            throw new SoulseekUnavailableException(eligibility.Message);
        }

        var settings = _settings.GetSettings();
        var credentials = await _credentials.GetCredentialsAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new SoulseekUnavailableException("Soulseek is not configured.");

        // Seconds everywhere inside this application, including the local poll deadline below. slskd is the
        // one exception: it forwards this to Soulseek.NET's SearchOptions.SearchTimeout, which is in
        // milliseconds. Sending seconds hands it a value a thousand times too small, so a 30 second search
        // was closed after 30 milliseconds and almost no peer had time to respond. Convert here, at the
        // boundary, and nowhere else.
        var remoteTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.SearchTimeoutSeconds, 5, 600));

        // A bounded sequence, not a retry loop. The first query that returns an accepted candidate ends the
        // search, so a successful download costs exactly one remote search; a query that returns nothing may be
        // followed by the title alone, once. Every attempt carries the same mode, the same queue UUID, the same
        // quality the caller asked for and the same cancellation, so relaxing the query cannot relax anything
        // else about it.
        var queries = BuildSearchTexts(target);
        if (queries.Count == 0)
        {
            // Nothing to ask the network: no artist and no title. Refused here rather than searched for as an
            // empty string, which would return the network's whole index and then be scored against nothing.
            throw new ArgumentException("A Soulseek search needs an artist or a title.", nameof(target));
        }

        SoulseekSearchOutcome? last = null;

        for (var index = 0; index < queries.Count; index++)
        {
            if (index > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var search = await _client.StartSearchAsync(
                    credentials,
                    new SlskdSearchRequest
                    {
                        SearchText = queries[index],
                        SearchTimeout = (int)remoteTimeout.TotalMilliseconds,
                        MaximumPeerQueueLength = settings.MaximumPeerQueueLength,
                        MinimumPeerUploadSpeed = (int)Math.Min(settings.MinimumPeerUploadSpeedBytesPerSecond, int.MaxValue),
                        // slskd pre-filters peers; letting it do the cheap rejects keeps the response set small.
                        FilterResponses = true
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (search.Id == Guid.Empty)
            {
                throw new SoulseekUnavailableException("slskd did not return a search identifier.");
            }

            last = await ObserveAsync(target, search.Id, queries[index], mode, queueUuid, requiredQualityCode, cancellationToken)
                .ConfigureAwait(false);

            // A search whose responses could not be read ends the sequence here. Relaxing the query would mean
            // asking the network again about a track it already answered, and the relaxed query's empty result
            // would then be reported as the outcome of the first search. The remote search is kept, so retrying
            // the same search id still finds those results.
            if (last.Failed)
            {
                throw new SoulseekUnavailableException(last.Error ?? ResponseRetrievalFailedMessage);
            }

            if (last.Best is not null)
            {
                return last;
            }
        }

        // Nothing was accepted by any query. The last outcome is returned so the existing no-match reporting
        // and its diagnostics are unchanged - this loop adds an attempt, it does not add a new way of failing.
        // The query list cannot be empty here: that case is refused above, so every path through the loop has
        // run at least one real search and `last` is its outcome.
        return last!;
    }

    /// <summary>
    ///     The code carried by a search whose finalized responses could not be read.
    /// </summary>
    /// <remarks>
    ///     Its own code rather than <c>no_network_responses</c>, because peers did respond: that classification is
    ///     derived from having no responses at all, and reusing it would report a search that had answers as one
    ///     where the network was silent.
    /// </remarks>
    public const string ResponseRetrievalFailedCode = "response_retrieval_failed";

    /// <summary>
    ///     The sentence shown when a search's results could not be retrieved.
    /// </summary>
    /// <remarks>
    ///     Written for the reader and free of internals: the underlying exception is a transport or slskd detail,
    ///     and this string is rendered in the search panel and persisted beside the record.
    /// </remarks>
    public const string ResponseRetrievalFailedMessage =
        "Soulseek search results could not be retrieved. Try the search again.";

    /// <summary>
    ///     Watches an already-started search, publishing ranked results as they arrive.
    /// </summary>
    /// <remarks>
    ///     Split from <see cref="SearchAsync" /> so a caller that must return before the search ends can start
    ///     the remote search itself and hand the id here. Both paths run exactly this loop, so collection,
    ///     scoring, publication and cleanup have a single implementation.
    /// </remarks>
    public async Task<SoulseekSearchOutcome> ObserveAsync(
        SoulseekSearchTarget target,
        Guid searchId,
        string searchText,
        SoulseekSearchMode mode,
        string? queueUuid,
        string? requiredQualityCode = null,
        CancellationToken cancellationToken = default)
    {
        var state = new SearchObservationState(
            target, searchId, searchText, mode, queueUuid, requiredQualityCode, DateTimeOffset.UtcNow);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ActiveSearches[searchId] = linked;

        // Register before the first poll so an immediate results request sees the live view, not a 404.
        LiveResults[searchId] = [];
        LiveCounts[searchId] = (0, 0);
        try
        {
            return await ObserveToCompletionAsync(state, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // slskd's side is handled in the finally; this keeps the row from reading as in-flight forever.
            await RecordSearchInterruptedAsync(state, SearchCancelledCode, SearchCancelledMessage)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception observationFailure) when (observationFailure is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(observationFailure, "Soulseek search {SearchId} was interrupted.", searchId);
            }

            await RecordSearchInterruptedAsync(state, SearchObservationFailedCode, SearchObservationFailedMessage)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            ActiveSearches.TryRemove(searchId, out _);
            LiveResults.TryRemove(searchId, out _);
            LiveCounts.TryRemove(searchId, out _);

            // Completed, timed-out and cancelled searches are removed only after their responses were read,
            // except cancellation deliberately abandons them. Retrieval failures keep the only remote copy.
            if (state.Credentials is not null && (state.RemoteSearchRemovable || linked.IsCancellationRequested))
            {
                await TryDeleteSearchAsync(state.Credentials, searchId, CancellationToken.None).ConfigureAwait(false);
            }
            else if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Soulseek search {SearchId} was left in slskd because its responses were never captured.",
                    searchId);
            }
        }
    }

    private async Task<SoulseekSearchOutcome> ObserveToCompletionAsync(
        SearchObservationState state,
        CancellationToken cancellationToken)
    {
        // Include the initial write in the lifecycle finally, including cancellation during that write.
        await _repository.RecordSearchStartedAsync(
                state.SearchId, state.SearchText, state.Mode, state.QueueUuid, cancellationToken)
            .ConfigureAwait(false);
        var credentials = await RequireCredentialsAsync(cancellationToken).ConfigureAwait(false);
        state.Credentials = credentials;
        var settings = _settings.GetSettings();
        var remoteTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.SearchTimeoutSeconds, 5, 600));
        _realtime.PublishSearchUpdate(new SoulseekSearchProgress(
            state.SearchId, state.QueueUuid, state.SearchText, SoulseekSearchStage.Searching));

        await PollSearchAsync(state, credentials, ResolvePollTimeout(remoteTimeout), cancellationToken)
            .ConfigureAwait(false);
        if (state.SearchVanished)
        {
            throw new SoulseekUnavailableException("slskd no longer has the search being observed.");
        }

        if (!state.Completed)
        {
            // The local deadline passed first. Cancel the remote search and wait for slskd to finalize it,
            // so the responses remain readable.
            var stopped = await PollUntilCompleteAsync(
                    credentials, state.SearchId, TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false);
            state.LastFileCount = Math.Max(state.LastFileCount, stopped.FileCount);
        }

        if (!await CaptureResponsesAsync(state, credentials, cancellationToken).ConfigureAwait(false))
        {
            return await RecordRetrievalFailureOutcomeAsync(state).ConfigureAwait(false);
        }

        return await RecordCompletedSearchAsync(state).ConfigureAwait(false);
    }

    private async Task PollSearchAsync(
        SearchObservationState state,
        SlskdCredentials credentials,
        TimeSpan pollTimeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + pollTimeout;
        while (true)
        {
            // Only the lightweight status is read while the search runs. slskd holds response objects in
            // memory until finalization; the live counts are enough for progress and the arrival histogram.
            try
            {
                var remote = await _client
                    .GetSearchAsync(credentials, state.SearchId, includeResponses: false, cancellationToken)
                    .ConfigureAwait(false);
                if (remote is not null)
                {
                    state.LastFileCount = Math.Max(state.LastFileCount, remote.FileCount);
                    state.ResponseCount = Math.Max(state.ResponseCount, remote.ResponseCount);
                    LiveCounts[state.SearchId] = (remote.ResponseCount, remote.FileCount);
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(
                            "Soulseek search {SearchId} progress: {ResponseCount} peer(s), {FileCount} file(s).",
                            state.SearchId,
                            remote.ResponseCount,
                            remote.FileCount);
                    }
                }

                _realtime.PublishSearchUpdate(new SoulseekSearchProgress(
                    state.SearchId,
                    state.QueueUuid,
                    state.SearchText,
                    cancellationToken.IsCancellationRequested ? SoulseekSearchStage.Cancelled : SoulseekSearchStage.Searching,
                    false,
                    false,
                    state.ResponseCount,
                    (DateTimeOffset.UtcNow - state.StartedAt).TotalSeconds,
                    LiveResults.TryGetValue(state.SearchId, out var live) ? live : []));
                if (IsSearchFinished(remote))
                {
                    state.Completed = remote is not null;
                    state.SearchVanished = remote is null;
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad read must not abandon a search that is still returning results.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Soulseek search {SearchId} could not be read this tick.", state.SearchId);
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> CaptureResponsesAsync(
        SearchObservationState state,
        SlskdCredentials credentials,
        CancellationToken cancellationToken)
    {
        // A failed read deliberately leaves the remote search in place: it is the only recoverable copy.
        var responsesCaptured = false;
        var responseFilesCaptured = false;
        try
        {
            var finalResponses = await FetchResponsesAsync(credentials, state.SearchId, cancellationToken)
                .ConfigureAwait(false);
            if (!finalResponses.Any(response => response.Files.Count > 0) && state.LastFileCount > 0)
            {
                finalResponses = await FetchResponsesAsync(
                        credentials, state.SearchId, ResponseSecondChanceGrace, cancellationToken)
                    .ConfigureAwait(false);
            }

            responsesCaptured = true;
            responseFilesCaptured = finalResponses.Any(response => response.Files.Count > 0);
            foreach (var raw in Flatten(finalResponses))
            {
                state.Collected[raw.Identity] = raw;
            }

            // Keep observed counts on retrieval failure; do not rewrite real answers as network silence.
            if (state.LastFileCount == 0 || responseFilesCaptured)
            {
                state.ResponseCount = finalResponses.Count;
            }

            return responseFilesCaptured || state.LastFileCount == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(
                    ex,
                    "Soulseek search {SearchId} could not read its finalized responses; the remote search is kept so the results remain recoverable.",
                    state.SearchId);
            }

            return responsesCaptured && (responseFilesCaptured || state.LastFileCount == 0);
        }
    }

    private async Task<SoulseekSearchOutcome> RecordRetrievalFailureOutcomeAsync(SearchObservationState state)
    {
        // Peers answered and their files were never retrieved. That is not an empty result set, and carrying
        // on would overwrite a real record of peers and files with a successful search that never happened.
        if (state.LastFileCount > 0)
        {
            state.RemoteSearchRemovable = false;
        }

        await RecordRetrievalFailureAsync(
                state.SearchId,
                state.SearchText,
                state.QueueUuid,
                state.LastFileCount,
                state.ResponseCount,
                state.StartedAt,
                CancellationToken.None)
            .ConfigureAwait(false);
        return new SoulseekSearchOutcome(
            state.SearchId,
            state.SearchText,
            [],
            Best: null,
            Completed: false,
            TimedOut: false,
            state.ResponseCount,
            state.QueueUuid,
            ResponseRetrievalFailedCode,
            ResponseRetrievalFailedMessage);
    }

    private async Task<SoulseekSearchOutcome> RecordCompletedSearchAsync(SearchObservationState state)
    {
        var candidates = await RankAsync(
                state.Target, state.Collected.Values, state.Mode, state.RequiredQualityCode, CancellationToken.None)
            .ConfigureAwait(false);
        var best = _scoring.SelectBest(candidates);
        await _repository.ReplaceCandidatesAsync(state.SearchId, candidates, CancellationToken.None).ConfigureAwait(false);
        await _repository.RecordSearchCompletedAsync(
                state.SearchId,
                new SoulseekSearchCompletion(
                    state.Completed,
                    !state.Completed,
                    state.LastFileCount,
                    state.ResponseCount,
                    candidates.Count,
                    best is null ? null : candidates.ToList().IndexOf(best)),
                CancellationToken.None)
            .ConfigureAwait(false);
        state.RemoteSearchRemovable = true;

        var outcome = new SoulseekSearchOutcome(
            state.SearchId,
            state.SearchText,
            candidates,
            best,
            state.Completed,
            TimedOut: !state.Completed,
            state.ResponseCount,
            state.QueueUuid);
        _realtime.PublishSearchUpdate(new SoulseekSearchProgress(
            state.SearchId,
            state.QueueUuid,
            state.SearchText,
            state.Completed ? SoulseekSearchStage.Completed : SoulseekSearchStage.TimedOut,
            outcome.Completed,
            outcome.TimedOut,
            state.ResponseCount,
            (DateTimeOffset.UtcNow - state.StartedAt).TotalSeconds,
            candidates,
            Final: true));
        _realtime.PublishSearchResult(outcome);
        return outcome;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SlskdDirectory>> BrowseAsync(
        string username,
        string? directory = null,
        CancellationToken cancellationToken = default)
    {
        var credentials = await RequireCredentialsAsync(cancellationToken).ConfigureAwait(false);
        return await _client.BrowseUserDirectoryAsync(credentials, username, directory, cancellationToken).ConfigureAwait(false);
    }


    /// <inheritdoc />
    public async Task<int> CleanupStaleSearchesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        var credentials = await _credentials.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        var deleted = 0;

        if (credentials is not null)
        {
            var searches = await _client.ListSearchesAsync(credentials, cancellationToken).ConfigureAwait(false);
            var cutoff = DateTimeOffset.UtcNow - olderThan;

            foreach (var search in searches.Where(search => search.EndedAt is { } ended && ended < cutoff))
            {
                if (await _client.DeleteSearchAsync(credentials, search.Id, cancellationToken).ConfigureAwait(false))
                {
                    deleted++;
                }
            }
        }

        deleted += await _repository
            .DeleteSearchesOlderThanAsync(DateTimeOffset.UtcNow - olderThan, cancellationToken)
            .ConfigureAwait(false);

        return deleted;
    }

    /// <summary>
    ///     The Soulseek queries for a track, in the order they may be tried.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Soulseek has no structured query: this is the token string peers match against, and a peer indexes
    ///         its files as plain words. The first query is therefore the artist and the title joined by one
    ///         space, and never with a separator - a query carrying " - " asks for a phrase almost no peer stores,
    ///         which is how "Nick Drake - Time Has Told Me" returned nothing at all while the file was there.
    ///     </para>
    ///     <para>
    ///         The album and the year stay out: they narrow the result set, and on this network that loses more
    ///         good matches than it rejects bad ones.
    ///     </para>
    ///     <para>
    ///         The second query is the title alone, for when the words are indexed in an order the first query
    ///         misses. There is deliberately no third. An artist-only query returns thousands of unrelated files,
    ///         and a downloader left to choose from those chooses wrongly - which is worse than finding nothing,
    ///         because the reader is told they got the track.
    ///     </para>
    /// </remarks>
    public static IReadOnlyList<string> BuildSearchTexts(SoulseekSearchTarget target)
    {
        var artist = Collapse(target.Artist);
        var title = Collapse(target.Title);
        var queries = new List<string>(2);

        if (artist.Length > 0
            && title.Length > 0
            && !string.Equals(artist, title, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add($"{artist} {title}");
            queries.Add(title);
        }
        else if (title.Length > 0)
        {
            // No artist, or an artist that is the title: the relaxed query would be the same words, so there is
            // nothing to relax and asking twice would be a duplicate remote search.
            queries.Add(title);
        }
        else if (artist.Length > 0)
        {
            // No title to lose by asking for the artist on its own, and it is the only query there is.
            queries.Add(artist);
        }

        return queries
            .Where(query => query.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    ///     Builds the Soulseek search text for a track: the first query of the bounded sequence.
    /// </summary>
    /// <remarks>
    ///     Kept for callers that only ever run one search. It is the same text, so a caller that uses it is not
    ///     querying differently from one that iterates the sequence.
    /// </remarks>
    public static string BuildSearchText(SoulseekSearchTarget target)
    {
        var queries = BuildSearchTexts(target);
        return queries.Count > 0 ? queries[0] : string.Empty;
    }

    /// <summary>
    ///     The code carried by a search that ended because it was cancelled or could not finish being watched.
    /// </summary>
    /// <remarks>
    ///     The searches' own codes so a reloaded history says what happened, and the terminal-only cleanup can
    ///     see these rows as theirs to prune.
    /// </remarks>
    public const string SearchCancelledCode = "search_cancelled";

    public const string SearchCancelledMessage = "The search was cancelled.";

    public const string SearchObservationFailedCode = "search_observation_failed";

    public const string SearchObservationFailedMessage =
        "Soulseek search could not be watched to completion. Try the search again.";

    /// <summary>
    ///     Persists the terminal outcome of a search that was cancelled or whose observation threw, and stops
    ///     any page still watching from polling a search that will never advance.
    /// </summary>
    /// <remarks>
    ///     Best effort by construction: a repository or transport failure inside an interruption must never
    ///     mask the original exception, so anything it raises is logged and dropped.
    /// </remarks>
    private async Task RecordSearchInterruptedAsync(
        SearchObservationState state,
        string code,
        string message)
    {
        try
        {
            await _repository
                .RecordSearchFailedAsync(
                    state.SearchId, state.LastFileCount, state.ResponseCount, code, message, CancellationToken.None)
                .ConfigureAwait(false);

            _realtime.PublishSearchUpdate(new SoulseekSearchProgress(
                state.SearchId,
                state.QueueUuid,
                state.SearchText,
                code == SearchCancelledCode ? SoulseekSearchStage.Cancelled : SoulseekSearchStage.Failed,
                Completed: false,
                TimedOut: false,
                state.ResponseCount,
                (DateTimeOffset.UtcNow - state.StartedAt).TotalSeconds,
                Results: null,
                Final: true,
                ErrorCode: code,
                Error: message));
        }
        catch (Exception interruptionRecording) when (interruptionRecording is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    interruptionRecording,
                    "Could not record the interrupted Soulseek search {SearchId}.",
                    state.SearchId);
            }
        }
    }

    /// <summary>
    ///     Reads the responses for a finished search, retrying while they come back empty.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A search can report itself complete before its responses are readable. slskd attaches them
    ///         during finalisation, so a read taken the instant <c>endedAt</c> appears can legitimately come
    ///         back empty, and a search that has genuinely found nothing is indistinguishable from that at
    ///         the first read.
    ///     </para>
    ///     <para>
    ///         So an empty result is re-read for a bounded window rather than believed immediately. This is a
    ///         second line of defence behind the poll window: it costs nothing when responses exist, and it
    ///         still ends on time when they never do, because the window is the same short grace.
    ///     </para>
    /// </remarks>
    private async Task<IReadOnlyList<SlskdSearchResponse>> FetchResponsesAsync(
        SlskdCredentials credentials,
        Guid searchId,
        CancellationToken cancellationToken)
        => await FetchResponsesAsync(credentials, searchId, ResponseCollectionGrace, cancellationToken).ConfigureAwait(false);

    private async Task<IReadOnlyList<SlskdSearchResponse>> ReadResponsesOnceAsync(
        SlskdCredentials credentials,
        Guid searchId,
        CancellationToken windowToken,
        IReadOnlyList<SlskdSearchResponse>? lastResponses,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetSearchResponsesAsync(credentials, searchId, windowToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (lastResponses is not null)
            {
                return lastResponses;
            }

            throw new SoulseekUnavailableException("slskd response collection timed out.");
        }
    }

    private async Task<IReadOnlyList<SlskdSearchResponse>> FetchResponsesAsync(
        SlskdCredentials credentials,
        Guid searchId,
        TimeSpan grace,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + grace;
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(grace);
        IReadOnlyList<SlskdSearchResponse>? lastResponses = null;

        while (true)
        {
            IReadOnlyList<SlskdSearchResponse> responses;
            responses = await ReadResponsesOnceAsync(
                    credentials, searchId, window.Token, lastResponses, cancellationToken)
                .ConfigureAwait(false);
            lastResponses = responses;
            if (responses.Count > 0 || DateTimeOffset.UtcNow >= deadline)
            {
                return responses;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Soulseek search {SearchId} reported complete with no responses yet; re-reading.", searchId);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return responses;
            // Delay uses the caller token so expiry after a successful empty read returns that empty set,
            // allowing the counts-based second collection window rather than misclassifying it as an outage.
            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, cancellationToken).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow >= deadline) return responses;
        }
    }

    private async Task<(bool Completed, int FileCount)> PollUntilCompleteAsync(
        SlskdCredentials credentials,
        Guid searchId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var stopping = false;

        while (true)
        {
            var search = await _client.GetSearchAsync(credentials, searchId, includeResponses: false, cancellationToken)
                .ConfigureAwait(false);

            if (search is null)
            {
                throw new SoulseekUnavailableException("slskd no longer has the search being finalized.");
            }

            if (search.IsComplete)
            {
                return (!stopping, search.FileCount);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                if (stopping)
                {
                    throw new SoulseekUnavailableException("slskd did not finalize the stopped search in time.");
                }
                await _client.CancelSearchAsync(credentials, searchId, cancellationToken).ConfigureAwait(false);
                stopping = true;
                deadline = DateTimeOffset.UtcNow + ResponseCollectionGrace;
                continue;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Flattens the per-peer responses into raw candidates, dropping locked files.
    /// </summary>
    /// <remarks>
    ///     A locked file is one the peer will not release, so it can never be downloaded. Carrying peer health
    ///     onto each candidate is what lets the scorer compare peers without re-reading the response.
    /// </remarks>
    private static List<SoulseekRawCandidate> Flatten(IReadOnlyList<SlskdSearchResponse> responses)
    {
        var candidates = new List<SoulseekRawCandidate>();

        foreach (var response in responses)
        {
            if (string.IsNullOrWhiteSpace(response.Username))
            {
                continue;
            }

            foreach (var file in response.Files)
            {
                if (file.IsLocked || string.IsNullOrWhiteSpace(file.Filename))
                {
                    continue;
                }

                candidates.Add(new SoulseekRawCandidate(
                    response.Username,
                    file.Filename,
                    file.Size,
                    file.Extension,
                    file.BitRate,
                    file.BitDepth,
                    file.SampleRate,
                    file.Length,
                    file.IsVariableBitRate,
                    IsLocked: false,
                    response.QueueLength,
                    response.HasFreeUploadSlot,
                    response.UploadSpeed));
            }
        }

        return candidates;
    }

    private async Task TryDeleteSearchAsync(SlskdCredentials credentials, Guid searchId, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteSearchAsync(credentials, searchId, cancellationToken).ConfigureAwait(false);
        }
        catch (SlskdApiException ex)
        {
            // A search that slskd already dropped is the outcome we wanted, not a failure.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Could not delete Soulseek search {SearchId}.", searchId);
            }
        }
    }

    private async Task<SlskdCredentials> RequireCredentialsAsync(CancellationToken cancellationToken)
        => await _credentials.GetCredentialsAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new SoulseekUnavailableException("Soulseek is not configured.");

    private static string Collapse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(value.Length);
        var lastWasSpace = false;
        foreach (var character in value.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            builder.Append(character);
            lastWasSpace = false;
        }

        return builder.ToString();
    }
}

/// <summary>
///     Raised when Soulseek cannot be used for a download right now.
/// </summary>
/// <remarks>
///     A distinct exception type lets the engine report "slskd is not connected" in the activity log instead
///     of surfacing a generic transport error.
/// </remarks>
public sealed class SoulseekUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="SoulseekUnavailableException"/> class.</summary>
    public SoulseekUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SoulseekUnavailableException"/> class.</summary>
    public SoulseekUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
