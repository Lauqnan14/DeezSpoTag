using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// The identity work one queued row needs: a resolver request built from its persisted
/// payload, and the durable preparation evidence a validated result becomes.
/// </summary>
public interface IQueueIdentityPreparationRequestSource
{
    TrackIdentityResolutionRequest? BuildRequest(
        DownloadQueueItem item,
        DeezSpoTagSettings settings,
        IReadOnlyCollection<string> targets);

    MatrixPreparationProgress ToPreparationProgress(TrackIdentityResolution resolution, string? stage);
}

/// <summary>
/// The injectable side of the shared preparation lifecycle: consumers join the flight for a
/// recording revision instead of running their own matrix pass.
/// </summary>
public interface IQueueIdentityPreparationCoordinator
{
    /// <summary>Asks the preparation loop to re-evaluate the window promptly.</summary>
    void Wake();

    /// <summary>
    /// Joins (or starts) the shared preparation flight and returns its validated progress.
    /// A canceled caller stops waiting without canceling the other consumers.
    /// </summary>
    Task<TrackIdentityResolution?> PrepareAsync(
        TrackIdentityResolutionRequest request,
        string recordingRevision,
        CancellationToken callerToken);

    /// <summary>
    /// Joins the flight for a named preparation stage. The bounded metadata-recovery pass uses
    /// its own stage so it never duplicates, or is mistaken for, the original matrix pass.
    /// Implementations that predate stages keep the original-stage behavior.
    /// </summary>
    Task<TrackIdentityResolution?> PrepareAsync(
        TrackIdentityResolutionRequest request,
        string recordingRevision,
        string stage,
        CancellationToken callerToken)
        => PrepareAsync(request, recordingRevision, callerToken);
}

/// <summary>
/// Production adapter over the existing intent reconstruction and matrix-outcome helpers in
/// <see cref="DownloadIntentService" />. Stateless, so one instance serves the whole host.
/// </summary>
public sealed class QueueIdentityPreparationRequestSource : IQueueIdentityPreparationRequestSource
{
    public TrackIdentityResolutionRequest? BuildRequest(
        DownloadQueueItem item,
        DeezSpoTagSettings settings,
        IReadOnlyCollection<string> targets)
        => DownloadIntentService.BuildPreparationRequest(item, settings, targets);

    public MatrixPreparationProgress ToPreparationProgress(TrackIdentityResolution resolution, string? stage)
        => DownloadIntentService.BuildPreparationProgress(resolution, stage);
}

/// <summary>
/// Shared background lifecycle that prepares platform identities for the next few queued
/// tracks, ahead of and independently of the audio worker.
/// </summary>
/// <remarks>
/// <para>
/// It reads the existing pre-resolution window, resolves one track at a time with the existing
/// within-track provider concurrency, and persists each validated platform result through
/// <see cref="DownloadQueueRepository.MergeMatrixPreparationAsync" /> so a ready saved-ID step
/// can dispatch without waiting for unrelated platforms.
/// </para>
/// <para>
/// Concurrent consumers of the same recording share one flight keyed by the exact recording
/// revision and preparation stage. A flight never downloads, never requests a ticket or media,
/// and never changes the quality order. It performs no catalog polling: it re-evaluates on queue
/// changes and on its own completed work.
/// </para>
/// </remarks>
public sealed class QueueIdentityPreparationService : BackgroundService, IQueueIdentityPreparationCoordinator
{
    /// <summary>How many upcoming tracks are prepared ahead of acquisition.</summary>
    public const int LookaheadWindow = 5;

    private const string OriginalStage = "original";
    /// <summary>Flight stage of the bounded metadata identity-recovery pass.</summary>
    public const string MetadataRecoveryFlightStage = "metadata-recovery";
    private const int MaxRetainedFlights = 64;
    private static readonly TimeSpan IdleRecheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(20);
    private static readonly string[] QueueMovementStatuses =
    [
        "queued", "resolving", "paused", "completed", "failed", "canceled", "cancelled", "unavailable"
    ];

    private readonly DownloadQueueRepository _queueRepository;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DownloadQueueWakeSignal _audioQueueWakeSignal;
    private readonly IDownloadQueueExecutionGate _executionGate;
    private readonly ITrackIdentityResolver _identityResolver;
    private readonly IQueueIdentityPreparationRequestSource _requestSource;
    private readonly ILogger<QueueIdentityPreparationService> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<FlightKey, Flight> _flights = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _subscribed;

    public QueueIdentityPreparationService(
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        DownloadQueueWakeSignal audioQueueWakeSignal,
        IDownloadQueueExecutionGate executionGate,
        ITrackIdentityResolver identityResolver,
        IQueueIdentityPreparationRequestSource requestSource,
        ILogger<QueueIdentityPreparationService> logger)
    {
        _queueRepository = queueRepository;
        _settingsService = settingsService;
        _audioQueueWakeSignal = audioQueueWakeSignal;
        _executionGate = executionGate;
        _identityResolver = identityResolver;
        _requestSource = requestSource;
        _logger = logger;
    }

    /// <summary>Asks the preparation loop to re-evaluate the window promptly.</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // A wake is already pending; it is coalesced.
            }
        }
    }

    /// <summary>
    /// Joins (or starts) the shared preparation flight for this exact recording revision and
    /// returns its validated progress. A canceled caller stops waiting without canceling the
    /// other consumers; the host owns the operation's cancellation.
    /// </summary>
    public Task<TrackIdentityResolution?> PrepareAsync(
        TrackIdentityResolutionRequest request,
        string recordingRevision,
        CancellationToken callerToken)
        => PrepareAsync(request, recordingRevision, OriginalStage, callerToken);

    /// <inheritdoc />
    public async Task<TrackIdentityResolution?> PrepareAsync(
        TrackIdentityResolutionRequest request,
        string recordingRevision,
        string stage,
        CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(recordingRevision))
        {
            return null;
        }

        var flight = GetOrCreateFlight(
            recordingRevision.Trim(),
            string.IsNullOrWhiteSpace(stage) ? OriginalStage : stage.Trim(),
            request,
            persist: null);

        // Returns as soon as this caller's targets are answered; the flight keeps preparing
        // the remaining platforms for everyone else. Cancellation of this caller propagates
        // to it alone and never cancels the shared flight.
        return await flight.WaitForTargetsAsync(request.TargetPlatforms, callerToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SubscribeToQueueChanges();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var prepared = false;
                try
                {
                    prepared = await PrepareWindowOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Queue identity preparation cycle failed.");
                }

                if (!prepared)
                {
                    // No eligible work: fall through to the wake wait below, which also
                    // bounds idle polling - there is no additional fixed delay.
                }

                try
                {
                    await _wake.WaitAsync(IdleRecheckInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            UnsubscribeFromQueueChanges();
            await DrainFlightsAsync();
        }
    }

    /// <summary>
    /// Bounded idle wait: returns as soon as a wake arrives, or after the idle interval so a
    /// churned queue state is still re-evaluated. A wake arriving during an idle stretch must
    /// not wait out the remainder of a fixed delay, and the loop never leaves an extra
    /// semaphore waiter behind.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeFromQueueChanges();
        await _shutdown.CancelAsync();
        // The caller's deadline bounds the drain; the 20-second cap is only a fallback.
        await DrainFlightsAsync(cancellationToken);
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        UnsubscribeFromQueueChanges();
        _wake.Dispose();
        _shutdown.Dispose();
        base.Dispose();
    }

    private void SubscribeToQueueChanges()
    {
        if (_subscribed)
        {
            return;
        }

        DownloadQueueRepository.QueueStateChanged += OnQueueStateChanged;
        _subscribed = true;
    }

    private void UnsubscribeFromQueueChanges()
    {
        if (!_subscribed)
        {
            return;
        }

        DownloadQueueRepository.QueueStateChanged -= OnQueueStateChanged;
        _subscribed = false;
    }

    private void OnQueueStateChanged(DownloadQueueRepository.QueueStateChangedEvent stateChanged)
    {
        // Progress ticks keep the same status; only queue movement changes the window.
        if (QueueMovementStatuses.Contains(stateChanged.Status, StringComparer.OrdinalIgnoreCase))
        {
            Wake();
        }
    }

    /// <summary>Runs one bounded window pass. Returns whether any row had preparation work.</summary>
    private async Task<bool> PrepareWindowOnceAsync(CancellationToken cancellationToken)
    {
        if (!await IsExecutionAllowedAsync(cancellationToken))
        {
            // A user pause (or any closed gate) stops preparation; it never bypasses it.
            return false;
        }

        var settings = _settingsService.LoadSettings();
        var newestFirst = string.Equals(settings.QueueOrder, "recent", StringComparison.OrdinalIgnoreCase);
        var rows = await _queueRepository.GetPreResolutionWindowAsync(newestFirst, 25, cancellationToken);
        var retryDelay = TimeSpan.FromSeconds(Math.Max(1, settings.RetryDelaySeconds));
        // The Atmos path is deferred and keeps its current behavior; shared preparation
        // serves the primary (stereo) queue only.
        var primaryRows = rows.Where(item => !IsAtmosRow(item)).ToList();
        var window = QueuePreResolutionPlanner.SelectWindow(
            primaryRows, settings.QueueOrder, LookaheadWindow, retryDelay, DateTimeOffset.UtcNow);

        var prepared = false;
        foreach (var item in window)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The queue can move while a long lookup runs: re-check the gate and the row
            // itself before starting the next track instead of acting on a stale window.
            if (!await IsExecutionAllowedAsync(cancellationToken))
            {
                break;
            }

            var fresh = await _queueRepository.GetByUuidAsync(item.QueueUuid, cancellationToken);
            if (fresh is null || !IsStillPreparable(fresh, DateTimeOffset.UtcNow))
            {
                continue;
            }

            prepared |= await PrepareRowAsync(fresh, _settingsService.LoadSettings(), cancellationToken);
        }

        return prepared;
    }

    private async Task<bool> IsExecutionAllowedAsync(CancellationToken cancellationToken)
        => (await _executionGate.EvaluateDownloadExecutionAsync(cancellationToken)).Allowed;

    private static bool IsStillPreparable(DownloadQueueItem item, DateTimeOffset now)
        => (string.Equals(item.Status, "queued", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Status, "resolving", StringComparison.OrdinalIgnoreCase))
           && (item.RetryNextAtUtc is null || item.RetryNextAtUtc <= now);

    private static bool IsAtmosRow(DownloadQueueItem item)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        var marker = payload["multiQualityAtmosSecondary"] ?? payload["MultiQualityAtmosSecondary"];
        if (marker is JsonValue value && value.TryGetValue<bool>(out var secondary) && secondary)
        {
            return true;
        }

        var contentType = payload["ContentType"]?.ToString() ?? item.ContentType;
        return DownloadExecutionPlan.IsAtmosRequest(contentType, payload["Quality"]?.ToString());
    }

    private async Task<bool> PrepareRowAsync(
        DownloadQueueItem item,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        // Ensure (not just read) so a row whose admission facts changed rotates its revision
        // here too, re-keying its flights instead of merging onto a stale identity.
        var revision = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        // Durable answers already recorded for this recording are reused, never searched again:
        // a retry, a restart or a window revisit only prepares what is still unfinished.
        var answeredPlatforms = QueuePreResolutionPayload.ReadMatrixOutcomes(payload)
            .Select(outcome => outcome.Platform)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = DownloadExecutionPlan.Read(payload);
        var targets = plan
            .Select(step => step.Engine)
            .Append(item.Engine)
            .Where(engine => !string.IsNullOrWhiteSpace(engine))
            .Select(engine => engine.Trim())
            .Where(engine => !answeredPlatforms.Contains(engine))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        var request = _requestSource.BuildRequest(item, settings, targets);
        if (request is null)
        {
            return false;
        }

        var flight = GetOrCreateFlight(
            revision,
            OriginalStage,
            request,
            (progress, token) => PersistProgressAsync(item.QueueUuid, revision, progress, token));
        await flight.Completion.WaitAsync(cancellationToken);

        if (flight.Latest is { } latest && !cancellationToken.IsCancellationRequested)
        {
            var applied = await _queueRepository.MergeMatrixPreparationAsync(
                item.QueueUuid,
                revision,
                _requestSource.ToPreparationProgress(latest, QueuePreResolutionPayload.OriginalPassComplete),
                cancellationToken);
            if (applied)
            {
                _audioQueueWakeSignal.Pulse();
            }
        }

        return true;
    }

    private async Task PersistProgressAsync(
        string queueUuid,
        string recordingRevision,
        TrackIdentityResolution progress,
        CancellationToken cancellationToken)
    {
        try
        {
            var applied = await _queueRepository.MergeMatrixPreparationAsync(
                queueUuid,
                recordingRevision,
                _requestSource.ToPreparationProgress(progress, stage: null),
                cancellationToken);
            if (applied)
            {
                // The audio worker re-reads the window on a durable identity result.
                _audioQueueWakeSignal.Pulse();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Persistence failure must not lose an already-computed identity for this consumer;
            // the next snapshot or the final merge retries from the latest row.
            _logger.LogWarning(ex, "Persisting preparation progress for {QueueUuid} failed.", queueUuid);
        }
    }

    private Flight GetOrCreateFlight(
        string recordingRevision,
        string stage,
        TrackIdentityResolutionRequest request,
        Func<TrackIdentityResolution, CancellationToken, Task>? persist)
    {
        var key = new FlightKey(recordingRevision, stage);
        lock (_gate)
        {
            PruneFlights();
            if (_flights.TryGetValue(key, out var existing))
            {
                if (existing.TryAddTargets(request.TargetPlatforms, out _))
                {
                    existing.AttachPersistence(persist);
                    return existing;
                }

                // A completed flight is not a cache: durable queue evidence is the restart
                // authority, and a later permitted retry must be able to search again.
                _flights.Remove(key);
            }

            // One atomic decision: targets the previous flight already validated are never
            // re-asked by the replacement, even when that flight completed between the
            // caller's row snapshot and this flight creation.
            var validated = existing?.ValidatedTargets() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remaining = request.TargetPlatforms?
                .Where(target => !validated.Contains(target.Trim(), StringComparer.OrdinalIgnoreCase))
                .ToArray() ?? [];
            if (remaining.Length != (request.TargetPlatforms?.Count ?? 0))
            {
                request = request with { TargetPlatforms = remaining };
            }

            if (remaining.Length == 0)
            {
                // Everything requested was already validated; nothing to run.
                return existing ?? new Flight(
                    recordingRevision, stage, request with { TargetPlatforms = remaining }, persist);
            }

            var flight = new Flight(recordingRevision, stage, request, persist);
            _flights[key] = flight;
            flight.Start(RunFlightAsync(flight));
            return flight;
        }
    }

    private async Task RunFlightAsync(Flight flight)
    {
        try
        {
            while (true)
            {
                var pending = flight.TakePendingTargets();
                if (pending.Count == 0)
                {
                    // A target can join between the pass and the completion check; only
                    // complete once no unanswered target remains.
                    if (flight.TryComplete())
                    {
                        break;
                    }

                    continue;
                }

                var request = flight.Request with
                {
                    TargetPlatforms = pending,
                    RequiredPlatforms = null
                };
                var resolution = await _identityResolver.ResolveAsync(
                    request,
                    async (snapshot, token) =>
                    {
                        // Durable before release: a consumer woken by this answer must be
                        // able to read it back from the queue row.
                        await flight.PersistAsync(snapshot, token);
                        flight.RecordAnswer(snapshot);
                    },
                    _shutdown.Token);
                await flight.PersistAsync(resolution, CancellationToken.None);
                flight.RecordAnswer(resolution);
                flight.MarkPassComplete();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            flight.Complete();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Identity preparation flight for revision {Revision} failed.", flight.RecordingRevision);
            flight.Fail(ex);
        }
    }

    private void PruneFlights()
    {
        var completed = _flights
            .Where(entry => entry.Value.IsCompleted)
            .OrderBy(entry => entry.Value.CompletedAtUtc)
            .ToList();
        for (var index = 0; index < completed.Count && _flights.Count > MaxRetainedFlights; index++)
        {
            _flights.Remove(completed[index].Key);
        }
    }

    private async Task DrainFlightsAsync(CancellationToken cancellationToken = default)
    {
        List<Task> active;
        lock (_gate)
        {
            active = _flights.Values
                .Where(flight => flight.Run is { IsCompleted: false })
                .Select(flight => flight.Run!)
                .ToList();
        }

        if (active.Count == 0)
        {
            return;
        }

        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(ShutdownDrainTimeout);
        try
        {
            await Task.WhenAll(active).WaitAsync(drain.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("Timed out draining {Count} identity preparation flight(s) on shutdown.", active.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "An identity preparation flight ended with an error during shutdown.");
        }
    }

    private readonly record struct FlightKey(string RecordingRevision, string Stage);

    /// <summary>
    /// One shared resolution of a recording revision at a preparation stage. Targets join
    /// while the flight is live; each resolver pass covers the targets not answered yet.
    /// </summary>
    private sealed class Flight
    {
        private readonly object _sync = new();
        private readonly HashSet<string> _targets = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _answered = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _validated = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inProgress = new(StringComparer.OrdinalIgnoreCase);
        private readonly TaskCompletionSource<TrackIdentityResolution?> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Func<TrackIdentityResolution, CancellationToken, Task>> _persist = new();

        public Flight(
            string recordingRevision,
            string stage,
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? persist)
        {
            RecordingRevision = recordingRevision;
            Stage = stage;
            Request = request;
            if (persist is not null)
            {
                _persist.Add(persist);
            }

            AddTargetsLocked(request.TargetPlatforms);
        }

        public string RecordingRevision { get; }
        public string Stage { get; }
        public TrackIdentityResolutionRequest Request { get; }
        public Task<TrackIdentityResolution?> Completion => _completion.Task;
        public TrackIdentityResolution? Latest { get; private set; }
        public Task? Run { get; private set; }
        public DateTimeOffset? CompletedAtUtc { get; private set; }
        public bool IsCompleted => _completion.Task.IsCompleted;

        public void Start(Task run) => Run = run;

        public void AttachPersistence(Func<TrackIdentityResolution, CancellationToken, Task>? persist)
        {
            if (persist is null)
            {
                return;
            }

            lock (_sync)
            {
                // Every consumer row persists its own copy of the validated answer.
                if (!_persist.Contains(persist))
                {
                    _persist.Add(persist);
                }
            }
        }

        /// <summary>
        /// Persists one snapshot through every attached consumer sink before it is published
        /// to waiters.
        /// </summary>
        public async Task PersistAsync(TrackIdentityResolution snapshot, CancellationToken cancellationToken)
        {
            Func<TrackIdentityResolution, CancellationToken, Task>[] sinks;
            lock (_sync)
            {
                sinks = _persist.ToArray();
            }

            foreach (var sink in sinks)
            {
                await sink(snapshot, cancellationToken);
            }
        }

        /// <summary>
        /// Adds targets while the flight is still open. Returns false when the flight ended
        /// without validating a requested target (a retry must start fresh work); a completed
        /// flight is reused for the targets it did validate.
        /// </summary>
        public bool TryAddTargets(IEnumerable<string>? targets, out bool added)
        {
            lock (_sync)
            {
                added = false;
                var requested = (targets ?? [])
                    .Where(target => !string.IsNullOrWhiteSpace(target))
                    .Select(target => target.Trim())
                    .ToArray();
                if (_completion.Task.IsCompleted)
                {
                    return requested.All(_validated.Contains);
                }

                added = AddTargetsLocked(requested);
                return true;
            }
        }

        private bool AddTargetsLocked(IEnumerable<string>? targets)
        {
            var added = false;
            foreach (var target in targets ?? [])
            {
                if (string.IsNullOrWhiteSpace(target))
                {
                    continue;
                }

                var trimmed = target.Trim();
                if (!_answered.Contains(trimmed) && _targets.Add(trimmed))
                {
                    added = true;
                }
            }

            return added;
        }

        public IReadOnlyList<string> TakePendingTargets()
        {
            lock (_sync)
            {
                var pending = _targets
                    .Where(target => !_answered.Contains(target) && !_inProgress.Contains(target))
                    .ToArray();
                foreach (var target in pending)
                {
                    _inProgress.Add(target);
                }

                return pending;
            }
        }

        /// <summary>
        /// Waits until every requested target has an answer (a validated identity or a
        /// classified failure) and returns the latest validated snapshot.
        /// </summary>
        public async Task<TrackIdentityResolution?> WaitForTargetsAsync(
            IReadOnlyCollection<string>? targets,
            CancellationToken cancellationToken)
        {
            var wanted = (targets ?? []).Where(target => !string.IsNullOrWhiteSpace(target)).ToArray();
            while (true)
            {
                Task changed;
                bool completed;
                lock (_sync)
                {
                    if (wanted.Length == 0 || wanted.All(target => _answered.Contains(target)))
                    {
                        return Latest;
                    }

                    completed = _completion.Task.IsCompleted;
                    changed = _changed.Task;
                }

                if (completed)
                {
                    // The flight ended: propagate its failure, or return its final answer.
                    return await _completion.Task.WaitAsync(cancellationToken);
                }

                await changed.WaitAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Records a validated snapshot, accumulating it over earlier passes so a later
        /// target-limited pass never erases an identity or evidence an earlier one established.
        /// A platform is answered once the resolver reports a candidate for it; a platform with
        /// no entry stays unfinished.
        /// </summary>
        public void RecordAnswer(TrackIdentityResolution resolution)
        {
            lock (_sync)
            {
                Latest = Latest is null ? resolution : Merge(Latest, resolution);
                foreach (var candidate in resolution.Candidates)
                {
                    if (string.IsNullOrWhiteSpace(candidate.Platform) || !_inProgress.Contains(candidate.Platform))
                    {
                        continue;
                    }

                    _inProgress.Remove(candidate.Platform);
                    _answered.Add(candidate.Platform);
                    if (candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id))
                    {
                        _validated.Add(candidate.Platform);
                    }
                }

                PulseChanged();
            }
        }

        private static TrackIdentityResolution Merge(
            TrackIdentityResolution current,
            TrackIdentityResolution incoming)
        {
            static string? Pick(string? existing, string? value)
                => string.IsNullOrWhiteSpace(existing) ? value : existing;
            static int? PickInt(int? existing, int? value) => existing ?? value;
            static IReadOnlyList<T>? PickList<T>(IReadOnlyList<T>? existing, IReadOnlyList<T>? value)
                => existing is { Count: > 0 } ? existing.ToArray() : value?.ToArray();

            var candidates = current.Candidates.ToList();
            foreach (var candidate in incoming.Candidates)
            {
                if (!candidates.Any(existing =>
                        string.Equals(existing.Platform, candidate.Platform, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.Id, candidate.Id, StringComparison.Ordinal)))
                {
                    candidates.Add(candidate);
                }
            }

            return current with
            {
                Title = Pick(current.Title, incoming.Title),
                Artist = Pick(current.Artist, incoming.Artist),
                Album = Pick(current.Album, incoming.Album),
                Isrc = Pick(current.Isrc, incoming.Isrc),
                DurationMs = PickInt(current.DurationMs, incoming.DurationMs),
                SpotifyId = Pick(current.SpotifyId, incoming.SpotifyId),
                SpotifyUrl = Pick(current.SpotifyUrl, incoming.SpotifyUrl),
                DeezerId = Pick(current.DeezerId, incoming.DeezerId),
                DeezerUrl = Pick(current.DeezerUrl, incoming.DeezerUrl),
                AppleId = Pick(current.AppleId, incoming.AppleId),
                AppleUrl = Pick(current.AppleUrl, incoming.AppleUrl),
                AppleAlbumId = Pick(current.AppleAlbumId, incoming.AppleAlbumId),
                AppleAlbumName = Pick(current.AppleAlbumName, incoming.AppleAlbumName),
                AppleArtistName = Pick(current.AppleArtistName, incoming.AppleArtistName),
                AppleIsrc = Pick(current.AppleIsrc, incoming.AppleIsrc),
                AppleDurationMs = PickInt(current.AppleDurationMs, incoming.AppleDurationMs),
                QobuzId = Pick(current.QobuzId, incoming.QobuzId),
                QobuzUrl = Pick(current.QobuzUrl, incoming.QobuzUrl),
                TidalId = Pick(current.TidalId, incoming.TidalId),
                TidalUrl = Pick(current.TidalUrl, incoming.TidalUrl),
                AmazonId = Pick(current.AmazonId, incoming.AmazonId),
                AmazonUrl = Pick(current.AmazonUrl, incoming.AmazonUrl),
                Candidates = candidates.ToArray(),
                YouTubeMusicId = Pick(current.YouTubeMusicId, incoming.YouTubeMusicId),
                YouTubeMusicUrl = Pick(current.YouTubeMusicUrl, incoming.YouTubeMusicUrl),
                ResolvedYouTubeSongId = Pick(current.ResolvedYouTubeSongId, incoming.ResolvedYouTubeSongId),
                ResolvedYouTubeSongUrl = Pick(current.ResolvedYouTubeSongUrl, incoming.ResolvedYouTubeSongUrl),
                ResolvedYouTubeSongDurationMs =
                    PickInt(current.ResolvedYouTubeSongDurationMs, incoming.ResolvedYouTubeSongDurationMs),
                OriginalYouTubeMusicId = Pick(current.OriginalYouTubeMusicId, incoming.OriginalYouTubeMusicId),
                OriginalYouTubeMusicUrl = Pick(current.OriginalYouTubeMusicUrl, incoming.OriginalYouTubeMusicUrl),
                DeezerAlbumId = Pick(current.DeezerAlbumId, incoming.DeezerAlbumId),
                DeezerAlbumTitle = Pick(current.DeezerAlbumTitle, incoming.DeezerAlbumTitle),
                DeezerAlbumCoverUrl = Pick(current.DeezerAlbumCoverUrl, incoming.DeezerAlbumCoverUrl),
                TidalAudioQuality = Pick(current.TidalAudioQuality, incoming.TidalAudioQuality),
                TidalMediaTags = PickList(current.TidalMediaTags, incoming.TidalMediaTags),
                TidalAudioModes = PickList(current.TidalAudioModes, incoming.TidalAudioModes)
            };
        }

        /// <summary>After a pass every pending target has an answer (even a failure).</summary>
        public void MarkPassComplete()
        {
            lock (_sync)
            {
                foreach (var target in _inProgress.ToArray())
                {
                    _inProgress.Remove(target);
                    _answered.Add(target);
                }

                PulseChanged();
            }
        }

        /// <summary>Platforms this flight validated (accepted candidates), for dedupe.</summary>
        public IReadOnlySet<string> ValidatedTargets()
        {
            lock (_sync)
            {
                return _validated.ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Completes the flight only when no target is unanswered; returns false when a target
        /// joined after the last pass so the runner continues instead of stranding it.
        /// </summary>
        public bool TryComplete()
        {
            lock (_sync)
            {
                if (_targets.Any(target => !_answered.Contains(target)))
                {
                    return false;
                }

                CompletedAtUtc = DateTimeOffset.UtcNow;
                PulseChanged();
                _completion.TrySetResult(Latest);
                return true;
            }
        }

        /// <summary>Forces completion (shutdown), even with unanswered targets.</summary>
        public void Complete()
        {
            lock (_sync)
            {
                CompletedAtUtc = DateTimeOffset.UtcNow;
                PulseChanged();
                _completion.TrySetResult(Latest);
            }
        }

        public void Fail(Exception exception)
        {
            lock (_sync)
            {
                CompletedAtUtc = DateTimeOffset.UtcNow;
                PulseChanged();
                _completion.TrySetException(exception);
            }
        }

        /// <summary>Wakes every waiter; the caller holds <see cref="_sync" />.</summary>
        private void PulseChanged()
        {
            var previous = _changed;
            _changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult(true);
        }
    }
}
