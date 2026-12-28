using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using System.IO;
using System.Text.Json;

namespace DeezSpoTag.Web.Services;

public sealed class WatchlistPostDownloadSyncService
{
    // Slightly above the 2-minute attempt deadline: a live attempt renews well before expiry,
    // and a crashed worker's row stops reading as "processing" within minutes, not a quarter
    // of an hour. Claim logic reclaims the row as soon as the lease lapses.
    private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(3);
    private const int TargetSyncClaimBatchSize = 1;
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(10);
    // Backoff is 15 * 2^(attempt-1) capped at MaximumRetryDelay (10 min from attempt 7 on), so 10
    // attempts is roughly 1-1.5h of accumulated retrying -- long enough to ride out a transient
    // blip (target server restart, brief network issue) but short enough that a structurally
    // unfixable failure (one track that will never verify, an oversized batch call) stops
    // consuming a retry slot forever and instead surfaces as "blocked" for manual attention.
    internal const int MaxSyncAttempts = 10;
    // Finalization is bounded exactly like the coordinator's target-sync drain: one job claim at
    // a time, at most MaxFinalizationJobsPerPass jobs per pass, and each job at most once per
    // pass (via the claim's exclusion set). Remaining rows stay durably queued for the next pass.
    internal const int MaxFinalizationJobsPerPass = 25;
    // A single finalization row gets MaxFinalizationAttempts probes through the existing
    // backoff shape (15s x 2^(attempt-1), capped at MaximumRetryDelay). Past the ceiling the row
    // is terminally classified instead of retried: verified completion, obsolete ownership,
    // or blocked-with-reason for attention. The row and its last error are preserved.
    internal const int MaxFinalizationAttempts = 10;
    // Mirrors WatchlistRunCoordinator's per-source circuit breaker (SourceCircuitFailureThreshold
    // / SourceCircuitCooldownSeconds), but keyed by target media server instead of playlist
    // source: with up to 45 playlists x 3 targets, a single down/flaky target server would
    // otherwise mean dozens of independent jobs all discovering that and retrying on their own
    // schedules. A shared circuit lets them all back off together as one unit.
    private const int TargetCircuitFailureThreshold = 5;
    private const int TargetCircuitCooldownSeconds = 300;
    // A single target-sync attempt must never be able to run unbounded. Without this the cycle
    // teardown awaits this work and the whole coordinator stops scheduling forever, so a target
    // that accepts the connection and then stalls (rather than refusing it) can wedge every
    // future watch run. The deadline is per attempt, not per cycle: it bounds one media-server
    // conversation while still leaving a healthy playlist with several targets room to finish.
    internal static readonly TimeSpan TargetSyncAttemptDeadline = TimeSpan.FromMinutes(2);
    private const string PlaylistJobTrackId = "playlist";
    private const string ArtworkJobTrackIdPrefix = "artwork:";
    private readonly WatchlistRunSignal _coordinatorSignal;
    private readonly IServiceProvider _serviceProvider;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly ILogger<WatchlistPostDownloadSyncService> _logger;
    private readonly string _leaseOwner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private DateTimeOffset _lastOutboxRepairUtc = DateTimeOffset.MinValue;
    private int _finalizationLeaseRenewalCount;
    private static readonly TimeSpan OutboxRepairInterval = TimeSpan.FromMinutes(5);

    /// <summary>How often a claimed finalization row's lease is extended while work runs.</summary>
    internal TimeSpan FinalizationLeaseRenewalInterval { get; set; } = TimeSpan.FromTicks(ProcessingLease.Ticks / 3);

    /// <summary>Lease written by renewal; overridable so tests can observe it without a long wait.</summary>
    internal TimeSpan FinalizationLeaseDuration { get; set; } = ProcessingLease;

    /// <summary>Throttle stamp of the last successful outbox repair sweep (diagnostics/tests).</summary>
    internal DateTimeOffset LastOutboxRepairUtc => _lastOutboxRepairUtc;

    /// <summary>The lease owner this instance writes on claimed jobs (diagnostics/tests).</summary>
    internal string LeaseOwner => _leaseOwner;

    /// <summary>Successful lease renewals by this instance (diagnostics/tests).</summary>
    internal int FinalizationLeaseRenewalCount => Volatile.Read(ref _finalizationLeaseRenewalCount);

    public WatchlistPostDownloadSyncService(
        IServiceProvider serviceProvider,
        DeezSpoTagSettingsService settingsService,
        WatchlistRunSignal coordinatorSignal,
        ILogger<WatchlistPostDownloadSyncService> logger)
    {
        _serviceProvider = serviceProvider;
        _settingsService = settingsService;
        _coordinatorSignal = coordinatorSignal;
        _logger = logger;
    }

    public async Task ProcessFinalizationWorkAsync(
        CancellationToken cancellationToken,
        Func<bool>? shouldStop = null)
    {
        try
        {
            await RepairMissingFinalizationOutboxAsync(cancellationToken);
            await ProcessFinalizationOutboxAsync(cancellationToken, shouldStop);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Watchlist coordinator finalization phase failed; the next coordinator cycle will retry.");
        }
    }

    public async Task<int> ProcessTargetSyncWorkAsync(
        TargetSyncBudget budget,
        CancellationToken cancellationToken)
    {
        var processed = 0;
        var hitJobCap = false;
        try
        {
            if (!IsWatchlistEnabled())
            {
                return processed;
            }

            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (!repository.IsConfigured)
            {
                return processed;
            }

            var excludedJobIds = new List<long>();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (budget.ShouldStop?.Invoke() == true)
                {
                    break;
                }

                // Checked BEFORE claiming. Claiming first and stopping afterwards would leave the
                // job that crossed the cap in 'processing' with a live lease, so it would sit
                // invisible until the lease expired. Leaving it unclaimed keeps it durably queued.
                if (budget.MaxJobs is { } maxJobs && processed >= maxJobs)
                {
                    hitJobCap = true;
                    break;
                }

                var jobs = await repository.ClaimDueWatchlistSyncJobsAsync(
                    TargetSyncClaimBatchSize,
                    ProcessingLease,
                    _leaseOwner,
                    budget.PlaylistFilter?.Source,
                    budget.PlaylistFilter?.PlaylistId,
                    budget.Kind,
                    excludedJobIds,
                    cancellationToken);
                if (jobs.Count == 0)
                {
                    break;
                }

                foreach (var job in jobs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    excludedJobIds.Add(job.Id);
                    await ProcessClaimedJobAsync(
                        repository,
                        job,
                        cancellationToken);
                    processed++;
                    if (budget.OnProgress != null)
                    {
                        await budget.OnProgress(cancellationToken);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Watchlist coordinator target sync phase failed; the next coordinator cycle will retry.");
        }

        if (hitJobCap)
        {
            // Informational, not a failure: the remaining jobs are untouched and still durably
            // queued. Surfaced so an operator can tell a healthy capped pass apart from a stall.
            _logger.LogInformation(
                "Watchlist target sync drain reached its per-cycle cap of {MaxJobs} job(s) after processing {Processed}; remaining jobs stay queued for the next cycle.",
                budget.MaxJobs,
                processed);
        }

        return processed;
    }

    private async Task ProcessFinalizationOutboxAsync(
        CancellationToken cancellationToken,
        Func<bool>? shouldStop)
    {
        // Pass-local exclusion plus the per-pass cap: a row already attempted in this pass can
        // never be reclaimed before the pass ends, and the pass always terminates.
        var attemptedIds = new HashSet<long>();
        var attemptsUsed = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (shouldStop?.Invoke() == true || attemptsUsed >= MaxFinalizationJobsPerPass)
            {
                break;
            }

            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            var outbox = await repository.ClaimDueWatchlistFinalizationOutboxAsync(
                1,
                ProcessingLease,
                _leaseOwner,
                attemptedIds,
                cancellationToken);
            var work = outbox.FirstOrDefault();
            if (work == null)
            {
                return;
            }

            attemptedIds.Add(work.Id);
            attemptsUsed++;

            try
            {
                if (work.AttemptCount >= MaxFinalizationAttempts)
                {
                    // Do not run audio/identity/provider work again for an exhausted row.
                    // New material evidence is the existing, explicit way to reopen it.
                    await ApplyFinalizationOutcomeAsync(repository, work,
                        WatchlistFinalizationOutcome.UnresolvedWork(
                            work.LastError ?? "Finalization attempt limit already reached."), cancellationToken);
                    continue;
                }

                var queueRepository = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>();
                var item = await queueRepository.GetByUuidAsync(work.QueueUuid, cancellationToken)
                    ?? BuildOutboxQueueItem(work.QueueUuid, work.PayloadJson);

                // Verification can run for minutes (audio scans, identity resolution,
                // provider calls). Keep extending the claimed row's lease meanwhile, so a
                // second worker cannot reclaim it at the original expiry and duplicate the
                // notification work.
                using var leaseRenewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var leaseRenewal = RenewFinalizationLeaseAsync(repository, work, leaseRenewalCancellation.Token);
                WatchlistFinalizationOutcome outcome;
                try
                {
                    outcome = await scope.ServiceProvider.GetRequiredService<WatchlistFinalizationService>()
                        .NotifyQueueItemFinalizedAsync(
                            item,
                            work.PayloadJson ?? item.PayloadJson,
                            work.FinalFilePaths,
                            cancellationToken);
                }
                finally
                {
                    leaseRenewalCancellation.Cancel();
                    try
                    {
                        await leaseRenewal;
                    }
                    catch (OperationCanceledException) when (leaseRenewalCancellation.IsCancellationRequested)
                    {
                        // Expected: the renewal loop was cancelled once the attempt finished.
                    }
                }
                await ApplyFinalizationOutcomeAsync(
                    repository,
                    work,
                    outcome,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Return the claimed row without spending an attempt. The caller's token
                // is already cancelled, so use a short independent cleanup budget.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await repository.RetryWatchlistFinalizationOutboxAsync(
                        work.Id, _leaseOwner, work.AttemptCount, DateTimeOffset.UtcNow,
                        work.LastError, cleanup.Token);
                }
                catch (Exception cleanupError) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(cleanupError))
                {
                    _logger.LogWarning(cleanupError,
                        "Watchlist cancellation could not release finalization lease for queue {QueueUuid}; it will recover at lease expiry.", work.QueueUuid);
                }
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An unexpected failure must never strand a claimed row under our own lease until
                // expiry; classify it like any other recoverable temporary failure.
                _logger.LogWarning(
                    ex,
                    "Watchlist finalization attempt for queue {QueueUuid} failed unexpectedly; recording a durable retry from the outbox row.",
                    work.QueueUuid);
                try
                {
                    await ApplyFinalizationOutcomeAsync(
                        repository,
                        work,
                        WatchlistFinalizationOutcome.TemporaryFailure(ex.Message),
                        cancellationToken);
                }
                catch (Exception writeEx) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(writeEx))
                {
                    _logger.LogWarning(
                        writeEx,
                        "Watchlist finalization retry write failed for queue {QueueUuid}; the row stays leased and is reclaimed when the lease expires.",
                        work.QueueUuid);
                }
            }
        }

        if (attemptsUsed >= MaxFinalizationJobsPerPass)
        {
            // Informational, matching the target-sync drain: remaining rows are untouched and
            // durably queued for the next pass.
            _logger.LogInformation(
                "Watchlist finalization pass reached its per-pass cap of {MaxJobs} job(s); remaining rows stay queued for the next pass.",
                MaxFinalizationJobsPerPass);
        }
    }

    private async Task ApplyFinalizationOutcomeAsync(
        LibraryRepository repository,
        WatchlistFinalizationOutboxDto work,
        WatchlistFinalizationOutcome outcome,
        CancellationToken cancellationToken)
    {
        switch (outcome.Disposition)
        {
            case WatchlistFinalizationDisposition.Completed:
                if (work.PlexHandoffRequired)
                {
                    // Finalization verified the destination files: atomically merge the
                    // deferred Plex scan into the refresh outbox now (coalesced there by
                    // folder/service). A failure here throws into the caller's retry
                    // classification; the row stays promotable and nothing is lost.
                    var promoted = await repository.PromoteVerifiedWatchlistPlexBatchAsync(
                        [work.QueueUuid], cancellationToken);
                    _logger.LogInformation(
                        "Watchlist Plex handoff promotion for queue {QueueUuid} promoted {PromotedCount} row(s).",
                        work.QueueUuid, promoted);
                    try
                    {
                        var outbox = _serviceProvider.GetService<MediaServerRefreshOutboxService>();
                        if (outbox is not null)
                        {
                            await outbox.ReconcileMissingPlexIdentitiesAsync(
                                includeUntrackedTracks: true, cancellationToken);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException
                        && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                    {
                        _logger.LogWarning(ex, "Post-finalization Plex identity probe failed for queue {QueueUuid}; due probes resume from persisted state.", work.QueueUuid);
                    }
                }

                if (await repository.CompleteWatchlistFinalizationOutboxAsync(work.Id, _leaseOwner, cancellationToken))
                {
                    _logger.LogInformation(
                        "Watchlist finalization completed for queue {QueueUuid} after {AttemptCount} attempts; {NotificationCount} reconciliation notification(s) sent.",
                        work.QueueUuid,
                        work.AttemptCount,
                        outcome.NotificationCount);
                }

                return;
            case WatchlistFinalizationDisposition.ObsoleteOwnership:
                if (await repository.ObsoleteWatchlistFinalizationOutboxAsync(work.Id, _leaseOwner, outcome.Reason, cancellationToken))
                {
                    _logger.LogInformation(
                        "Watchlist finalization marked obsolete for queue {QueueUuid}; reason: {Reason}",
                        work.QueueUuid,
                        outcome.Reason);
                }

                return;
        }

        // Temporary and unresolved outcomes share the bounded retry path: past the ceiling the
        // row is terminally blocked with its last error preserved, never deleted and never
        // marked completed, and existing rows above the ceiling are classified instead of
        // expensively retried again.
        var attempt = Math.Max(work.AttemptCount, 0)
            + (outcome.Disposition == WatchlistFinalizationDisposition.UnresolvedWork ? 0 : 1);
        if (outcome.Disposition == WatchlistFinalizationDisposition.UnresolvedWork || attempt >= MaxFinalizationAttempts)
        {
            if (await repository.BlockWatchlistFinalizationOutboxAsync(
                    work.Id,
                    _leaseOwner,
                    attempt,
                    attempt > 0 ? $"Gave up after {attempt} attempts: {outcome.Reason}" : outcome.Reason,
                    cancellationToken))
            {
                _logger.LogWarning(
                    "Watchlist finalization job for queue {QueueUuid} blocked after {Attempt} attempts and needs attention. Last error: {LastError}",
                    work.QueueUuid,
                    attempt,
                    outcome.Reason);
                _coordinatorSignal.Request(WatchlistWakeReason.Finalization);
            }

            return;
        }

        var retryDelay = TimeSpan.FromSeconds(Math.Min(
            MaximumRetryDelay.TotalSeconds,
            15 * Math.Pow(2, Math.Max(attempt, 1) - 1)));
        var retried = await repository.RetryWatchlistFinalizationOutboxAsync(
            work.Id,
            _leaseOwner,
            attempt,
            DateTimeOffset.UtcNow + retryDelay,
            outcome.Reason,
            cancellationToken);
        if (!retried)
        {
            _logger.LogDebug(
                "Watchlist finalization row for queue {QueueUuid} changed lease ownership mid-pass; leaving it to the current lease holder.",
                work.QueueUuid);
        }
    }

    private static DeezSpoTag.Services.Download.Queue.DownloadQueueItem BuildOutboxQueueItem(
        string queueUuid,
        string? payloadJson)
    {
        string ReadString(JsonElement root, params string[] names)
        {
            foreach (var name in names
                         .Where(candidate => root.TryGetProperty(candidate, out var value)
                             && value.ValueKind == JsonValueKind.String))
            {
                return root.GetProperty(name).GetString() ?? string.Empty;
            }
            return string.Empty;
        }

        long? destinationFolderId = null;
        var artist = string.Empty;
        var title = string.Empty;
        var isrc = string.Empty;
        var spotifyId = string.Empty;
        var durationMs = (int?)null;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try
            {
                using var document = JsonDocument.Parse(payloadJson);
                var root = document.RootElement;
                artist = ReadString(root, "Artist", "artist");
                title = ReadString(root, "Title", "title", "trackTitle");
                isrc = ReadString(root, "Isrc", "isrc", "ISRC");
                spotifyId = ReadString(root, "SpotifyId", "spotifyId", "spotifyTrackId");
                if (root.TryGetProperty("DestinationFolderId", out var folder)
                    || root.TryGetProperty("destinationFolderId", out folder))
                {
                    destinationFolderId = folder.ValueKind == JsonValueKind.Number && folder.TryGetInt64(out var parsed)
                        ? parsed
                        : null;
                }
                if (root.TryGetProperty("DurationMs", out var duration)
                    || root.TryGetProperty("durationMs", out duration))
                {
                    durationMs = duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var parsed)
                        ? parsed
                        : null;
                }
            }
            catch (JsonException)
            {
                // Claims and finalized paths remain sufficient for durable replay.
            }
        }

        return new DeezSpoTag.Services.Download.Queue.DownloadQueueItem(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: string.Empty,
            ArtistName: artist,
            TrackTitle: title,
            Isrc: isrc,
            DeezerTrackId: null,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: spotifyId,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: durationMs,
            DestinationFolderId: destinationFolderId,
            QualityRank: null,
            QueueOrder: null,
            ContentType: null,
            Status: "completed",
            PayloadJson: payloadJson,
            Progress: 100,
            Downloaded: 1,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Extends the claimed finalization row's lease on an interval until cancelled. A refused
    /// renewal means the row is no longer ours (completed elsewhere or reclaimed): stop renewing
    /// and let the attempt's own lease-checked outcome write decide.
    /// </summary>
    internal async Task RenewFinalizationLeaseAsync(
        LibraryRepository repository,
        WatchlistFinalizationOutboxDto work,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(FinalizationLeaseRenewalInterval, cancellationToken);
                if (!await repository.RenewWatchlistFinalizationOutboxLeaseAsync(
                        work.Id, _leaseOwner, FinalizationLeaseDuration, cancellationToken))
                {
                    _logger.LogWarning(
                        "Watchlist finalization lease renewal for queue {QueueUuid} was refused; the row may have been completed or reclaimed.",
                        work.QueueUuid);
                    return;
                }

                Interlocked.Increment(ref _finalizationLeaseRenewalCount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Watchlist finalization lease renewal for queue {QueueUuid} failed; retrying on the next interval.",
                    work.QueueUuid);
            }
        }
    }

    private async Task RepairMissingFinalizationOutboxAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _lastOutboxRepairUtc < OutboxRepairInterval)
        {
            return;
        }

        try
        {
            await RepairMissingFinalizationOutboxCoreAsync(cancellationToken);
            // Stamp only after the sweep succeeded: a failed sweep must retry on the next
            // pass instead of being suppressed for the whole interval.
            _lastOutboxRepairUtc = DateTimeOffset.UtcNow;
        }
        catch
        {
            _lastOutboxRepairUtc = DateTimeOffset.MinValue;
            throw;
        }
    }

    private async Task RepairMissingFinalizationOutboxCoreAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
        var queueRepository = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>();
        // Only completed rows tied to a watchlist claim or carrying watchlist payload context
        // can produce finalization evidence. Loading the whole download history every sweep
        // scales with every download ever made, so the candidate set is scoped in SQL.
        var claimsByQueueUuid = (await repository.GetAllPlaylistWatchDownloadClaimsAsync(status: null, cancellationToken))
            .GroupBy(static claim => claim.QueueUuid, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<PlaylistWatchDownloadClaimDto>)group.ToList(), StringComparer.OrdinalIgnoreCase);
        var completedItems = await queueRepository.GetCompletedWatchlistCandidatesAsync(
            claimsByQueueUuid.Keys.ToList(),
            cancellationToken);
        foreach (var item in completedItems)
        {
            var claims = claimsByQueueUuid.TryGetValue(item.QueueUuid, out var itemClaims)
                ? itemClaims
                : Array.Empty<PlaylistWatchDownloadClaimDto>();
            if (claims.Count == 0 && !WatchlistFinalizationService.PayloadHasWatchlistContext(item.PayloadJson))
            {
                continue;
            }
            var paths = DeezSpoTag.Services.Download.Queue.DownloadQueueRepository.GetExistingMaterializedFilePaths(item);
            if (paths.Count == 0)
            {
                // The recorded destination is gone, but the same recording may already exist in the
                // library (moved, renamed, or downloaded by another playlist). Recover from that
                // verified match instead of blocking; only block when no usable file exists anywhere.
                var identityInputs = new List<LibraryRepository.LibraryExistenceInput>
                {
                    new(item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs)
                };
                if (!string.IsNullOrWhiteSpace(item.SpotifyTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "spotify", item.SpotifyTrackId));
                }

                if (!string.IsNullOrWhiteSpace(item.DeezerTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "deezer", item.DeezerTrackId));
                }

                if (!string.IsNullOrWhiteSpace(item.AppleTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "apple", item.AppleTrackId));
                }

                if (!string.IsNullOrWhiteSpace(item.QobuzTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "qobuz", item.QobuzTrackId));
                }

                if (!string.IsNullOrWhiteSpace(item.TidalTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "tidal", item.TidalTrackId));
                }

                if (!string.IsNullOrWhiteSpace(item.AmazonTrackId))
                {
                    identityInputs.Add(new LibraryRepository.LibraryExistenceInput(
                        item.Isrc, item.TrackTitle, item.ArtistName, item.DurationMs, "amazon", item.AmazonTrackId));
                }

                var identities = await repository.ResolveLocalTrackIdentitiesAsync(identityInputs, cancellationToken);
                var identity = identities.FirstOrDefault(candidate => candidate.LocalTrackId.HasValue && !candidate.IsAmbiguous);
                if (identity?.LocalTrackId is > 0)
                {
                    var libraryPath = await repository.GetTrackPrimaryFilePathAsync(identity.LocalTrackId.Value, cancellationToken);
                    var ioPath = string.IsNullOrWhiteSpace(libraryPath)
                        ? null
                        : DeezSpoTag.Services.Download.Utils.DownloadPathResolver.ResolveIoPath(libraryPath);
                    if (!string.IsNullOrWhiteSpace(ioPath) && File.Exists(ioPath))
                    {
                        await repository.UpsertWatchlistFinalizationOutboxAsync(
                            item.QueueUuid,
                            item.PayloadJson,
                            [ioPath],
                            cancellationToken);
                        continue;
                    }
                }

                // No usable file exists at the recorded destination or in the library. Record it on
                // the existing outbox/status surface with the evidence we do have; never silently
                // skip it and never enqueue a replacement download.
                var libraryNote = identity is not null
                    ? $"library match found (local track {identity.LocalTrackId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "ambiguous"})"
                    : identities.Any(candidate => candidate.IsAmbiguous)
                        ? "library match is ambiguous"
                        : identities.Count == 0
                            ? "no library lookup was available"
                            : "no library match found";
                var reason = string.Concat(
                    "Completed download has no materialized audio at its recorded destination. ",
                    "Recorded destinations: ",
                    string.IsNullOrWhiteSpace(item.FinalDestinationsJson) ? "none" : item.FinalDestinationsJson,
                    ". ",
                    libraryNote,
                    ". No replacement download was enqueued.");
                await repository.BlockMissingWatchlistFinalizationEvidenceAsync(
                    item.QueueUuid, item.PayloadJson, reason, cancellationToken);
                continue;
            }
            await repository.UpsertWatchlistFinalizationOutboxAsync(
                item.QueueUuid,
                item.PayloadJson,
                paths,
                cancellationToken);
        }
        await repository.DeleteCompletedWatchlistFinalizationOutboxOlderThanAsync(
            DateTimeOffset.UtcNow.AddDays(-30),
            cancellationToken);
    }

    private bool IsWatchlistEnabled()
    {
        var settings = _settingsService.LoadSettings();
        return settings.WatchEnabled;
    }

    private async Task ProcessClaimedJobAsync(
        LibraryRepository repository,
        WatchlistSyncJobDto job,
        CancellationToken cancellationToken)
    {
        using var leaseRenewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var leaseRenewal = RenewLeaseAsync(repository, job, leaseRenewalCancellation.Token);
        try
        {
            var targetCircuit = await repository.GetWatchlistTargetCircuitStateAsync(job.TargetService, cancellationToken);
            if (IsTargetCircuitOpen(targetCircuit))
            {
                // Defer without counting it as an attempt against this job -- the target itself
                // is the problem, not this specific track/playlist, so it shouldn't burn down
                // this job's own MaxSyncAttempts budget while the whole target is unavailable.
                await repository.RetryWatchlistSyncJobAsync(
                    job.Id,
                    _leaseOwner,
                    job.AttemptCount,
                    targetCircuit!.OpenUntilUtc ?? DateTimeOffset.UtcNow.AddSeconds(TargetCircuitCooldownSeconds),
                    $"{FormatTargetServiceLabel(job.TargetService)} sync is temporarily paused after repeated {FormatCircuitFailureClass(targetCircuit.Reason)} failures.",
                    cancellationToken);
                return;
            }

            var request = new SyncRequest(
                job.Id,
                job.Source,
                job.PlaylistId,
                job.TrackId,
                job.TargetService,
                job.AttemptCount);
            var outcome = await TrySyncOnceAsync(
                request,
                job.AttemptCount + 1,
                cancellationToken);
            switch (outcome.Kind)
            {
                case SyncAttemptOutcomeKind.Completed:
                    await ResetTargetCircuitAsync(repository, job.TargetService, targetCircuit, cancellationToken);
                    // A partial completion records its applied state and finishes this request.
                    // It does not enqueue a follow-up: only the two automatic triggers (the
                    // next Watchlist run, or the next stored target id) may request sync again.
                    _ = IsPlaylistJob(job.TrackId)
                        ? await repository.CompleteWatchlistPlaylistSyncJobAsync(
                            job,
                            _leaseOwner,
                            outcome.AppliedKind ?? WatchlistAppliedKind.Full,
                            outcome.MembershipHash,
                            outcome.SourcePlaylistId,
                            cancellationToken)
                        : await repository.CompleteWatchlistSyncJobAsync(job.Id, _leaseOwner, cancellationToken);
                    return;
                case SyncAttemptOutcomeKind.Obsolete:
                    await repository.DeleteObsoleteWatchlistSyncJobAsync(job, _leaseOwner, cancellationToken);
                    return;
                case SyncAttemptOutcomeKind.Blocked:
                    await repository.BlockWatchlistSyncJobAsync(job.Id, _leaseOwner, outcome.Message, cancellationToken);
                    return;
                case SyncAttemptOutcomeKind.WaitingForSnapshot:
                    // Parked, not retried: no usable candidate cache exists, and only
                    // an authorized snapshot rebuilds it. The job reactivates when a
                    // complete cache is written for this playlist.
                    await repository.WaitWatchlistSyncJobForSnapshotAsync(job.Id, _leaseOwner, outcome.Message, cancellationToken);
                    return;
            }
            if (!IsArtworkJob(job.TrackId)
                && ShouldIncrementTargetCircuit(outcome.FailureClass))
            {
                await RecordTargetCircuitFailureAsync(
                    repository,
                    job.TargetService,
                    targetCircuit,
                    outcome.FailureClass,
                    outcome.Message,
                    cancellationToken);
            }

            var deferWithoutBurningAttempts = outcome.FailureClass is SyncFailureClass.IdentityMiss
                or SyncFailureClass.None;
            var attempt = deferWithoutBurningAttempts
                ? job.AttemptCount
                : job.AttemptCount + 1;
            if (attempt >= MaxSyncAttempts)
            {
                await repository.BlockWatchlistSyncJobAsync(
                    job.Id,
                    _leaseOwner,
                    $"Gave up after {attempt} attempts: {outcome.Message}",
                    cancellationToken);
                _logger.LogWarning(
                    "Watchlist target sync job {JobId} ({Source}:{PlaylistId} track={TrackId} target={TargetService}) blocked after {Attempt} attempts. Last error: {LastError}",
                    job.Id,
                    job.Source,
                    job.PlaylistId,
                    job.TrackId,
                    job.TargetService,
                    attempt,
                    outcome.Message);
                return;
            }

            // Identity-miss defers do not burn attempts, so without a floor they would poll at a
            // fixed cadence forever. 15 minutes keeps the wait patient while identities resolve
            // through library ingestion or target index refreshes. An outcome may carry an
            // explicit due time, which wins.
            var retryDelay = deferWithoutBurningAttempts
                ? TimeSpan.FromMinutes(15)
                : TimeSpan.FromSeconds(Math.Min(MaximumRetryDelay.TotalSeconds, 15 * Math.Pow(2, Math.Min(Math.Max(attempt, 1) - 1, 6))));
            var nextAttemptUtc = outcome.NextAttemptUtc ?? DateTimeOffset.UtcNow + retryDelay;
            await repository.RetryWatchlistSyncJobAsync(
                job.Id,
                _leaseOwner,
                attempt,
                nextAttemptUtc,
                outcome.Message,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var unexpectedAttempt = job.AttemptCount + 1;
            if (unexpectedAttempt >= MaxSyncAttempts)
            {
                _logger.LogWarning(
                    ex,
                    "Watchlist target sync job {JobId} blocked after {Attempt} unexpected failures.",
                    job.Id,
                    unexpectedAttempt);
                await repository.BlockWatchlistSyncJobAsync(
                    job.Id,
                    _leaseOwner,
                    $"Gave up after {unexpectedAttempt} attempts: {ex.Message}",
                    cancellationToken);
                return;
            }

            _logger.LogWarning(
                ex,
                "Watchlist target sync job {JobId} failed unexpectedly; returning it to durable retry.",
                job.Id);
            await repository.RetryWatchlistSyncJobAsync(
                job.Id,
                _leaseOwner,
                unexpectedAttempt,
                DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1),
                ex.Message,
                cancellationToken);
        }
        finally
        {
            leaseRenewalCancellation.Cancel();
            try
            {
                await leaseRenewal;
            }
            catch (OperationCanceledException) when (leaseRenewalCancellation.IsCancellationRequested)
            {
                // Expected once the claimed job leaves processing.
            }
        }
    }

    private async Task RenewLeaseAsync(LibraryRepository repository, WatchlistSyncJobDto job, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromTicks(ProcessingLease.Ticks / 3);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken);
                if (!await repository.RenewWatchlistSyncJobLeaseAsync(job.Id, _leaseOwner, ProcessingLease, cancellationToken))
                {
                    _logger.LogWarning(
                        "Watchlist sync job {JobId} lease renewal was refused; the job may be reclaimed at lease expiry.",
                        job.Id);
                    return;
                }

                if (IsPlaylistJob(job.TrackId))
                {
                    await repository.TouchPlaylistWatchHeartbeatAsync(
                        job.Source,
                        job.PlaylistId,
                        TimeSpan.FromMinutes(45),
                        cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Never die silently: a faulted renewal task leaves the job
                // processing until lease expiry with no visible reason.
                _logger.LogWarning(
                    ex,
                    "Watchlist sync job {JobId} lease renewal failed; retrying on the next interval.",
                    job.Id);
            }
        }
    }

    /// <summary>
    /// Runs one bounded target-sync attempt. The deadline is enforced here rather than inside the
    /// attempt body so that every remote call the attempt makes -- playlist lookup, artwork apply,
    /// membership sync -- inherits it, and so that a stalled target is reported as a retryable
    /// transport failure instead of silently never returning.
    /// </summary>
    /// <summary>
    /// Runs one sync attempt under a hard deadline: if the attempt ignores its
    /// cancellation token and overruns, the deadline wins the race and the attempt
    /// is abandoned as a timeout instead of holding the job lease indefinitely.
    /// The abandoned attempt observes the cancelled token and unwinds; its writes
    /// are membership-idempotent (same desired playlist), so a retry converges.
    /// </summary>
    internal static async Task<T> RunBoundedAttemptAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCancellation.CancelAfter(deadline);
        // Run the attempt on a thread-pool thread: an attempt that blocks its
        // caller synchronously (sync-over-async, thread-pool starvation) must not
        // be able to suppress the deadline race below.
        var attemptTask = Task.Run(() => attempt(attemptCancellation.Token), CancellationToken.None);
        var deadlineTask = Task.Delay(deadline, cancellationToken);
        if (await Task.WhenAny(attemptTask, deadlineTask).ConfigureAwait(false) == deadlineTask
            && !attemptTask.IsCompleted)
        {
            // Cancel explicitly and only dispose once the abandoned attempt has observed
            // the cancellation and unwound. Disposing here would also dispose the
            // CancelAfter timer, leaving the attempt running forever with a token that
            // never fires.
            try
            {
                attemptCancellation.Cancel();
            }
            catch (AggregateException)
            {
                // A cancellation callback faulted. The attempt's own fault is observed by
                // the continuation below, and the deadline outcome is still a timeout.
            }
            _ = attemptTask.ContinueWith(
                _ => attemptCancellation.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            _ = attemptTask.ContinueWith(
                static completed => { _ = completed.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            throw new TimeoutException("Sync attempt exceeded its deadline.");
        }

        try
        {
            return await attemptTask.ConfigureAwait(false);
        }
        finally
        {
            attemptCancellation.Dispose();
        }
    }

    private async Task<SyncAttemptOutcome> TrySyncOnceAsync(
        SyncRequest request,
        int attempt,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunBoundedAttemptAsync(
                token => TrySyncOnceCoreAsync(request, attempt, token),
                TargetSyncAttemptDeadline,
                cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Watchlist playlist sync attempt {Attempt} for {Source}:{PlaylistId} exceeded the {DeadlineSeconds}s attempt deadline and was abandoned.",
                attempt,
                request.Source,
                request.PlaylistId,
                (int)TargetSyncAttemptDeadline.TotalSeconds);
            return SyncAttemptOutcome.Retry(
                $"{FormatTargetServiceLabel(request.TargetService)} sync exceeded the {(int)TargetSyncAttemptDeadline.TotalSeconds}s attempt deadline.",
                SyncFailureClass.Transport);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Watchlist playlist sync attempt {Attempt} for {Source}:{PlaylistId} exceeded the {DeadlineSeconds}s attempt deadline and was abandoned.",
                attempt,
                request.Source,
                request.PlaylistId,
                (int)TargetSyncAttemptDeadline.TotalSeconds);
            return SyncAttemptOutcome.Retry(
                $"{FormatTargetServiceLabel(request.TargetService)} sync exceeded the {(int)TargetSyncAttemptDeadline.TotalSeconds}s attempt deadline.",
                SyncFailureClass.Transport);
        }
    }

    private async Task<SyncAttemptOutcome> TrySyncOnceCoreAsync(
        SyncRequest request,
        int attempt,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            if (!repository.IsConfigured)
            {
                return SyncAttemptOutcome.Retry("Library database is not configured.");
            }

            var playlist = await FindPlaylistAsync(repository, request, cancellationToken);
            if (playlist == null)
            {
                LogPlaylistMissing(request);
                return SyncAttemptOutcome.Obsolete("The monitored playlist no longer exists.");
            }

            var preference = await repository.GetPlaylistWatchPreferenceAsync(
                playlist.Source,
                playlist.SourceId,
                cancellationToken);
            if (preference == null || !IsConfiguredTarget(preference, request.TargetService))
            {
                _logger.LogInformation(
                    "Completing obsolete Watchlist sync job {JobId}; target {Target} is not configured for {Source}:{PlaylistId}.",
                    request.JobId,
                    request.TargetService,
                    request.Source,
                    request.PlaylistId);
                return SyncAttemptOutcome.Obsolete("Target server is no longer selected.");
            }

            if (preference.DestinationFolderId is not > 0)
            {
                // No destination folder selected: the playlist is disabled for
                // download and sync. Clear legacy jobs instead of retrying them.
                return SyncAttemptOutcome.Obsolete("Destination folder is not selected; sync is disabled.");
            }

            var playlistSync = scope.ServiceProvider.GetRequiredService<PlaylistSyncService>();
            var connectedTargets = await playlistSync.GetConfiguredTargetServicesAsync(cancellationToken);
            if (!connectedTargets.Contains(request.TargetService, StringComparer.OrdinalIgnoreCase))
            {
                return SyncAttemptOutcome.Obsolete("Target server is not logged in; sync is disabled.");
            }

            // Target calls wait for the existing server-id fetch to store an id. An empty track
            // list, or a library track that is not yet indexed, must not create or update a playlist.
            if (!await repository.PlaylistHasStoredTargetIdentityAsync(
                    playlist.Source,
                    playlist.SourceId,
                    request.TargetService,
                    cancellationToken))
            {
                return SyncAttemptOutcome.Retry(
                    "Waiting for a stored server id before target sync.",
                    SyncFailureClass.IdentityMiss);
            }

            if (IsArtworkJob(request.TrackId))
            {
                var revision = request.TrackId[ArtworkJobTrackIdPrefix.Length..].Trim();
                var playlistVisualService = scope.ServiceProvider.GetRequiredService<PlaylistVisualService>();
                var activeRevision = playlistVisualService.GetTargetArtworkRevision(
                    playlist.Source,
                    playlist.SourceId,
                    request.TargetService);
                if (string.IsNullOrWhiteSpace(activeRevision))
                {
                    var refreshedPlaylist = await scope.ServiceProvider.GetRequiredService<PlaylistWatchReconciler>()
                        .RefreshPlaylistMetadataOnlyAsync(playlist, cancellationToken, forceArtworkRefresh: true);
                    playlist = refreshedPlaylist;
                    activeRevision = playlistVisualService.GetTargetArtworkRevision(
                        playlist.Source,
                        playlist.SourceId,
                        request.TargetService);
                }

                if (string.IsNullOrWhiteSpace(activeRevision)
                    || !string.Equals(activeRevision, revision, StringComparison.OrdinalIgnoreCase))
                {
                    return SyncAttemptOutcome.Obsolete("A newer playlist artwork revision is active.");
                }

                if (await repository.IsPlaylistWatchArtworkRevisionAppliedAsync(
                        playlist.Source,
                        playlist.SourceId,
                        request.TargetService,
                        revision,
                        cancellationToken))
                {
                    return SyncAttemptOutcome.Completed("Playlist artwork revision is already applied.");
                }

                var artworkResult = await scope.ServiceProvider.GetRequiredService<PlaylistSyncService>()
                    .SyncPlaylistArtworkToTargetAsync(
                        playlist,
                        preference,
                        request.TargetService,
                        cancellationToken);
                await repository.SetPlaylistWatchArtworkTargetStateAsync(
                    playlist.Source,
                    playlist.SourceId,
                    request.TargetService,
                    revision,
                    artworkResult.Success,
                    artworkResult.Success ? null : artworkResult.Message,
                    cancellationToken);
                return artworkResult.Success
                    ? SyncAttemptOutcome.Completed(artworkResult.Message)
                    : SyncAttemptOutcome.Retry(artworkResult.Message);
            }

            var watcher = scope.ServiceProvider.GetRequiredService<PlaylistWatchReconciler>();
            var candidates = await watcher.GetCachedPlaylistTrackCandidatesAsync(
                playlist.Source,
                playlist.SourceId,
                cancellationToken);
            if (candidates.Count == 0)
            {
                // No reconciliation request: a missing candidate cache is rebuilt by the
                // next authorized full run, not by launching one from a sync attempt.
                // Park the job in 'waiting_snapshot' instead of retrying it on a timer:
                // it reactivates when a complete candidate cache is written.
                return SyncAttemptOutcome.WaitingForSnapshot("Playlist candidate cache is unavailable; waiting for the next authorized snapshot.");
            }

            var syncResult = await scope.ServiceProvider.GetRequiredService<PlaylistSyncService>()
                .SyncAvailablePlaylistTracksAsync(
                playlist,
                preference,
                candidates,
                request.TargetService,
                force: false,
                cancellationToken);

            if (syncResult.Success)
            {
                LogSyncCompleted(request, attempt, syncResult.SyncedTracks);
                return SyncAttemptOutcome.Completed(
                    syncResult.Message,
                    MapAppliedKind(syncResult, request.TargetService),
                    BuildMembershipHash(syncResult),
                    playlist.SourceId);
            }

            var terminalFailure = IsTerminalSyncFailure(syncResult);
            LogSyncNotReady(request, attempt, syncResult.Message);
            var failureClass = ClassifySyncFailureClass(syncResult);
            return terminalFailure
                ? SyncAttemptOutcome.Blocked(syncResult.Message, failureClass)
                : SyncAttemptOutcome.Retry(syncResult.Message, failureClass);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(
                ex,
                "Watchlist playlist sync attempt {Attempt} failed for {Source}:{PlaylistId}.",
                attempt,
                request.Source,
                request.PlaylistId);
            return SyncAttemptOutcome.Retry(ex.Message);
        }
    }

    private static bool IsTerminalSyncFailure(PlaylistSyncResult syncResult)
    {
        if (syncResult.Success)
        {
            return false;
        }

        return syncResult.Kind == PlaylistSyncResultKind.Blocked
            || PlaylistSyncResult.IsBlockedConfigMessage(syncResult.Message);
    }

    internal static SyncFailureClass ClassifySyncFailureClass(PlaylistSyncResult syncResult)
    {
        if (syncResult.Success)
        {
            return SyncFailureClass.None;
        }

        if (syncResult.Kind == PlaylistSyncResultKind.Blocked)
        {
            return SyncFailureClass.Config;
        }

        if (syncResult.Kind == PlaylistSyncResultKind.WriteLag)
        {
            return SyncFailureClass.Verification;
        }

        return ClassifyRetryFailureClass(syncResult.Message);
    }

    internal static SyncFailureClass ClassifyRetryFailureClass(string? message)
    {
        var text = message ?? string.Empty;
        var lower = text.ToLowerInvariant();
        if (lower.Contains("region_blocked", StringComparison.Ordinal)
            || lower.Contains("geo_restricted", StringComparison.Ordinal)
            || lower.Contains("not available in your country", StringComparison.Ordinal))
        {
            return SyncFailureClass.IdentityMiss;
        }

        if (lower.Contains("is not configured.", StringComparison.Ordinal)
            || lower.Contains("unauthorized", StringComparison.Ordinal)
            || (lower.Contains("forbidden", StringComparison.Ordinal) && !lower.Contains("region_blocked", StringComparison.Ordinal))
            || lower.Contains("401", StringComparison.Ordinal)
            || lower.Contains("403", StringComparison.Ordinal))
        {
            return SyncFailureClass.Auth;
        }

        if (PlaylistSyncResult.IsNoTargetMatchesMessage(text)
            || PlaylistSyncResult.IsLibraryEmptyMessage(text)
            || lower.Contains("verification is incomplete", StringComparison.Ordinal)
            || lower.Contains("source tracks:", StringComparison.Ordinal)
            || lower.Contains("waiting for", StringComparison.Ordinal) && lower.Contains("index finalized", StringComparison.Ordinal))
        {
            return SyncFailureClass.IdentityMiss;
        }

        if (lower.Contains("waiting for the durable playlist reconciliation", StringComparison.Ordinal)
            || PlaylistSyncResult.IsSourceLoadMessage(text))
        {
            return SyncFailureClass.None;
        }

        if (lower.Contains("reorder", StringComparison.Ordinal)
            && (lower.Contains("not supported", StringComparison.Ordinal)
                || lower.Contains("unsupported", StringComparison.Ordinal)))
        {
            return SyncFailureClass.ReorderUnsupported;
        }

        return SyncFailureClass.Transport;
    }

    private static bool ShouldIncrementTargetCircuit(SyncFailureClass failureClass)
        => failureClass is SyncFailureClass.Transport or SyncFailureClass.Auth;

    private static WatchlistAppliedKind MapAppliedKind(PlaylistSyncResult result, string targetService)
    {
        if (result.Kind == PlaylistSyncResultKind.IdentityGap)
        {
            if (string.Equals(targetService, "plex", StringComparison.OrdinalIgnoreCase)
                && result.TargetMatches == 0)
            {
                return WatchlistAppliedKind.WaitingForSeed;
            }

            return WatchlistAppliedKind.Partial;
        }

        return WatchlistAppliedKind.Full;
    }

    private static string? BuildMembershipHash(PlaylistSyncResult result)
    {
        var payload = string.Join(
            "\u001F",
            result.PlaylistId ?? string.Empty,
            result.TargetMatches.ToString(System.Globalization.CultureInfo.InvariantCulture),
            result.SyncedTracks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            result.Kind.ToString());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    private static bool IsConfiguredTarget(PlaylistWatchPreferenceDto preference, string targetService)
    {
        var normalizedTarget = NormalizeTargetService(targetService);
        if (normalizedTarget is not ("plex" or "jellyfin" or "navidrome"))
        {
            return false;
        }

        // An explicitly saved target list is authoritative, including an empty list
        // (sync off) — a job queued before the user deselected the target must not run.
        var targets = preference.SyncTargets is not null
            ? preference.SyncTargets
            : [preference.Service ?? string.Empty];
        return targets.Any(target => string.Equals(
            NormalizeTargetService(target),
            normalizedTarget,
            StringComparison.OrdinalIgnoreCase));
    }

    private void LogPlaylistMissing(SyncRequest request)
    {
        _logger.LogWarning(
            "Watchlist playlist sync skipped because playlist no longer exists: {Source}:{PlaylistId}.",
            request.Source,
            request.PlaylistId);
    }

    private void LogSyncCompleted(SyncRequest request, int attempt, int syncedTracks)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "Watchlist playlist sync completed for {Source}:{PlaylistId} (attempt {Attempt}, syncedTracks={SyncedTracks}).",
            request.Source,
            request.PlaylistId,
            attempt,
            syncedTracks);
    }

    private void LogSyncNotReady(SyncRequest request, int attempt, string message)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "Watchlist playlist sync not ready for {Source}:{PlaylistId} (attempt {Attempt}): {Message}",
            request.Source,
            request.PlaylistId,
            attempt,
            message);
    }

    private static async Task<PlaylistWatchlistDto?> FindPlaylistAsync(
        LibraryRepository repository,
        SyncRequest request,
        CancellationToken cancellationToken)
    {
        var items = await repository.GetPlaylistWatchlistAsync(cancellationToken);
        return items.FirstOrDefault(item =>
            string.Equals(item.Source, request.Source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.SourceId, request.PlaylistId, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeTargetService(string? target)
        => (target ?? string.Empty).Trim().ToLowerInvariant();

    private static string FormatTargetServiceLabel(string target)
        => NormalizeTargetService(target) switch
        {
            "plex" => "Plex",
            "jellyfin" => "Jellyfin",
            "navidrome" => "Navidrome",
            _ => target
        };

    private static bool IsTargetCircuitOpen(WatchlistTargetCircuitStateDto? circuitState)
    {
        if (circuitState is not { IsOpen: true })
        {
            return false;
        }

        if (!circuitState.OpenUntilUtc.HasValue)
        {
            return true;
        }

        return DateTimeOffset.UtcNow < circuitState.OpenUntilUtc.Value;
    }

    private static bool IsArtworkJob(string? trackId)
        => trackId?.StartsWith(ArtworkJobTrackIdPrefix, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsPlaylistJob(string? trackId)
        => string.Equals(trackId, PlaylistJobTrackId, StringComparison.OrdinalIgnoreCase);

    private static string FormatCircuitFailureClass(string? reason)
    {
        var text = reason ?? string.Empty;
        if (text.Contains("Source tracks:", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Target matches:", StringComparison.OrdinalIgnoreCase)
            || text.Contains("verification is incomplete", StringComparison.OrdinalIgnoreCase))
        {
            return "transport";
        }

        var parts = text.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2
            && Enum.TryParse<SyncFailureClass>(parts[1], ignoreCase: true, out var parsed)
            && parsed is SyncFailureClass.Transport or SyncFailureClass.Auth)
        {
            return parsed.ToString().ToLowerInvariant();
        }

        return "transport";
    }

    private async Task RecordTargetCircuitFailureAsync(
        LibraryRepository repository,
        string targetService,
        WatchlistTargetCircuitStateDto? existing,
        SyncFailureClass failureClass,
        string? reason,
        CancellationToken cancellationToken)
    {
        var failureCount = Math.Max(0, existing?.FailureCount ?? 0) + 1;
        var isOpen = failureCount >= TargetCircuitFailureThreshold;
        var openUntilUtc = isOpen
            ? DateTimeOffset.UtcNow.AddSeconds(TargetCircuitCooldownSeconds)
            : existing?.OpenUntilUtc;
        var fingerprint = $"{NormalizeTargetService(targetService)}:{failureClass}:0";

        await repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                targetService,
                isOpen,
                openUntilUtc,
                fingerprint,
                failureCount),
            cancellationToken);

        if (isOpen && existing?.IsOpen != true && _logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "Watchlist target sync circuit opened for {TargetService} after {FailureCount} failures; pausing sync jobs against it for {CooldownSeconds}s. Last error: {LastError}",
                FormatTargetServiceLabel(targetService),
                failureCount,
                TargetCircuitCooldownSeconds,
                reason);
        }
    }

    private static async Task ResetTargetCircuitAsync(
        LibraryRepository repository,
        string targetService,
        WatchlistTargetCircuitStateDto? existing,
        CancellationToken cancellationToken)
    {
        if (existing == null || (existing.FailureCount <= 0 && !existing.IsOpen))
        {
            // Already clean -- avoid a write on every single successful sync.
            return;
        }

        await repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                targetService,
                IsOpen: false,
                OpenUntilUtc: null,
                Reason: null,
                FailureCount: 0),
            cancellationToken);
    }

    private sealed record SyncRequest(
        long JobId,
        string Source,
        string PlaylistId,
        string TrackId,
        string TargetService,
        int AttemptCount);

    private enum SyncAttemptOutcomeKind
    {
        Completed,
        Retry,
        Obsolete,
        Blocked,
        WaitingForSnapshot
    }

    private sealed record SyncAttemptOutcome(
        SyncAttemptOutcomeKind Kind,
        string Message,
        WatchlistAppliedKind? AppliedKind = null,
        string? MembershipHash = null,
        string? SourcePlaylistId = null,
        SyncFailureClass FailureClass = SyncFailureClass.None,
        DateTimeOffset? NextAttemptUtc = null)
    {
        public static SyncAttemptOutcome Completed(string message)
            => Completed(message, WatchlistAppliedKind.Full, null, null);

        public static SyncAttemptOutcome Completed(
            string message,
            WatchlistAppliedKind appliedKind,
            string? membershipHash,
            string? sourcePlaylistId)
            => new(
                SyncAttemptOutcomeKind.Completed,
                message,
                appliedKind,
                membershipHash,
                sourcePlaylistId);

        public static SyncAttemptOutcome Retry(
            string message,
            SyncFailureClass failureClass = SyncFailureClass.None,
            DateTimeOffset? nextAttemptUtc = null)
            => new(SyncAttemptOutcomeKind.Retry, message, FailureClass: failureClass, NextAttemptUtc: nextAttemptUtc);

        public static SyncAttemptOutcome Obsolete(string message) => new(SyncAttemptOutcomeKind.Obsolete, message);

        public static SyncAttemptOutcome Blocked(string message, SyncFailureClass failureClass = SyncFailureClass.Config)
            => new(SyncAttemptOutcomeKind.Blocked, message, FailureClass: failureClass);

        public static SyncAttemptOutcome WaitingForSnapshot(string message)
            => new(SyncAttemptOutcomeKind.WaitingForSnapshot, message);
    }
}

/// <summary>
/// Bounds a single drain pass. <paramref name="MaxJobs"/> caps how many jobs this pass may claim
/// and process. Jobs beyond the cap are never claimed, so they stay in their durable queued state
/// and are picked up by a later cycle -- reaching the cap is a normal outcome, not a failure.
/// The cap is intentionally a job count rather than a wall-clock budget: the amount of work a
/// cycle-end pass performs is then a fixed, predictable number regardless of machine speed,
/// provider latency, or load.
/// </summary>
public sealed record TargetSyncBudget(
    (string Source, string PlaylistId)? PlaylistFilter,
    WatchlistSyncJobKind Kind,
    Func<CancellationToken, Task>? OnProgress = null,
    Func<bool>? ShouldStop = null,
    int? MaxJobs = null)
{
    public static TargetSyncBudget DrainAll(
        WatchlistSyncJobKind kind,
        (string Source, string PlaylistId)? playlistFilter = null,
        Func<CancellationToken, Task>? onProgress = null,
        Func<bool>? shouldStop = null)
        => new(
            PlaylistFilter: playlistFilter,
            Kind: kind,
            OnProgress: onProgress,
            ShouldStop: shouldStop,
            MaxJobs: null);

    public static TargetSyncBudget DrainBounded(
        WatchlistSyncJobKind kind,
        int maxJobs,
        (string Source, string PlaylistId)? playlistFilter = null,
        Func<CancellationToken, Task>? onProgress = null,
        Func<bool>? shouldStop = null)
        => new(
            PlaylistFilter: playlistFilter,
            Kind: kind,
            OnProgress: onProgress,
            ShouldStop: shouldStop,
            MaxJobs: Math.Max(1, maxJobs));
}

public enum SyncFailureClass
{
    None,
    Config,
    Auth,
    Transport,
    IdentityMiss,
    ReorderUnsupported,
    Verification
}

public enum WatchlistHistoryStatus
{
    Queued,
    Completed,
    Failed,
    Unavailable,
    Deferred,
    MetadataRefreshed,
    SourceUpdated,
    MediaSyncSkippedSyncServiceUnavailable,
    MissingTracksQueued,
    DuplicateSharedTrackLinked,
    WatchlistDisabled,
    QueueBudgetReached,
    TrackQueueDeferred,
    SourceFailure,
    SkippedAlreadyAvailable,
    SkippedAlreadyQueued,
    StaleClaimRecovered,
    SkippedBlocked,
    SkippedUnavailableRecheckWindow
}

public sealed record WatchlistHistoryWrite(
    string Source,
    string WatchType,
    string SourceId,
    string ItemKey,
    string Name,
    string CollectionType,
    int TrackCount,
    WatchlistHistoryStatus Status,
    string? ArtistName,
    long? RunId = null);

public sealed class WatchlistHistoryService
{
    private readonly LibraryRepository _repository;
    private readonly ActivitiesRealtimeService? _activitiesRealtime;
    private DateTimeOffset _lastPrunedUtc = DateTimeOffset.MinValue;

    public WatchlistHistoryService(
        LibraryRepository repository,
        ActivitiesRealtimeService? activitiesRealtime)
    {
        _repository = repository;
        _activitiesRealtime = activitiesRealtime;
    }

    public async Task<WatchlistHistoryDto?> RecordAsync(
        WatchlistHistoryWrite write,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(write.ItemKey))
        {
            throw new ArgumentException("A stable Watchlist item key is required.", nameof(write));
        }

        var effectiveWrite = await ResolvePlaylistDisplayNameAsync(write, cancellationToken);
        WatchlistHistoryDto? entry;
        try
        {
            entry = await _repository.AddWatchlistHistoryAsync(
                new WatchlistHistoryInsert(
                    effectiveWrite.Source,
                    effectiveWrite.WatchType,
                    effectiveWrite.SourceId,
                    effectiveWrite.Name,
                    effectiveWrite.CollectionType,
                    Math.Max(0, effectiveWrite.TrackCount),
                    ToPersistedStatus(effectiveWrite.Status),
                    effectiveWrite.ArtistName,
                    effectiveWrite.ItemKey,
                    effectiveWrite.RunId),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // History is an audit projection. It must never become a transaction boundary for
            // source reconciliation, queue ownership, or post-download synchronization.
            return null;
        }
        try
        {
            if (entry != null)
            {
                _activitiesRealtime?.PublishWatchlistHistoryChanged(entry);
            }

            await TryPruneHistoryAndRunsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // The history row was already persisted; projection notification and retention are
            // also best-effort and cannot make the calling Watchlist transaction fail.
        }

        return entry;
    }

    private async Task TryPruneHistoryAndRunsAsync(CancellationToken cancellationToken)
    {
        // Best-effort retention shared by legacy writes and check-run writes. Swallowing
        // failures here keeps an audit projection from ever failing the reconciliation,
        // queue, or sync work that triggered it; the next entry point retries.
        try
        {
            if (DateTimeOffset.UtcNow - _lastPrunedUtc < TimeSpan.FromHours(24))
            {
                return;
            }

            await _repository.PruneWatchlistHistoryAsync(
                DateTimeOffset.UtcNow.AddDays(-90),
                maximumRows: 50_000,
                cancellationToken);
            await _repository.PrunePlaylistWatchCheckRunsAsync(
                DateTimeOffset.UtcNow.AddDays(-90),
                maximumRows: 50_000,
                cancellationToken);
            _lastPrunedUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is OperationCanceledException
            || DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
        }
    }

    public async Task<PlaylistWatchCheckRunDto?> StartPlaylistCheckAsync(
        string source,
        string sourceId,
        string? playlistName,
        string? snapshotId = null,
        string? candidateRevision = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var run = await _repository.CreatePlaylistWatchCheckRunAsync(
                new PlaylistWatchCheckRunInsert(
                    source,
                    sourceId,
                    playlistName ?? string.Empty,
                    "playlist",
                    snapshotId,
                    candidateRevision),
                cancellationToken);
            // Retention must not depend on legacy history writes happening alongside runs.
            await TryPruneHistoryAndRunsAsync(cancellationToken);
            return run;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    public async Task<bool> CompletePlaylistCheckAsync(
        long runId,
        PlaylistWatchCheckRunCompletion completion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var completed = await _repository.CompletePlaylistWatchCheckRunAsync(runId, completion, cancellationToken);
            await TryPruneHistoryAndRunsAsync(cancellationToken);
            return completed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return false;
        }
    }

    public async Task<int> RecordPlaylistCheckTrackEventsAsync(
        long runId,
        IReadOnlyCollection<PlaylistWatchCheckTrackEventInsert> events,
        CancellationToken cancellationToken = default)
    {
        if (runId <= 0 || events.Count == 0)
        {
            return 0;
        }

        try
        {
            return await _repository.AddPlaylistWatchCheckTrackEventsAsync(runId, events, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return 0;
        }
    }

    public async Task<long?> ResolveLatestPlaylistCheckRunIdAsync(
        string source,
        string sourceId,
        string? candidateRevision = null,
        string? snapshotId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _repository.GetLatestPlaylistWatchCheckRunIdAsync(
                source, sourceId, candidateRevision, snapshotId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    private async Task<WatchlistHistoryWrite> ResolvePlaylistDisplayNameAsync(
        WatchlistHistoryWrite write,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(write.WatchType, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            return write;
        }

        var suppliedName = write.Name?.Trim() ?? string.Empty;
        var sourceId = write.SourceId?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(suppliedName)
            && !string.Equals(suppliedName, sourceId, StringComparison.Ordinal))
        {
            return write;
        }

        try
        {
            var playlist = await _repository.GetPlaylistWatchlistEntryAsync(write.Source, sourceId, cancellationToken);
            var savedName = playlist?.Name?.Trim();
            return write with
            {
                Name = !string.IsNullOrWhiteSpace(savedName)
                    && !string.Equals(savedName, sourceId, StringComparison.Ordinal)
                    ? savedName
                    : "Unknown playlist"
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return write with { Name = "Unknown playlist" };
        }
    }

    public static string PlaylistItemKey(string source, string sourceId)
        => $"playlist:{source.Trim().ToLowerInvariant()}:{sourceId.Trim()}";

    public static string ArtistItemKey(long artistId)
        => $"artist:{artistId}";

    public static string ToPersistedStatus(WatchlistHistoryStatus status)
    {
        var value = status.ToString();
        var builder = new System.Text.StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsUpper(character) && index > 0)
            {
                builder.Append('_');
            }
            builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }
}
