using DeezSpoTag.Services.Library;

namespace DeezSpoTag.Web.Services;

public sealed class MediaServerRefreshOutboxService : BackgroundService
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".wav", ".aiff", ".aif", ".alac", ".m4a", ".m4b", ".mp4",
        ".aac", ".mp3", ".wma", ".ogg", ".opus", ".oga", ".ape", ".wv", ".dsf", ".dff"
    };
    private static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan IdentityImportDeadline = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan IdentityImportPollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(5);
    private readonly LibraryRepository _repository;
    private readonly MediaServerLibraryRefreshService _refreshService;
    private readonly ILogger<MediaServerRefreshOutboxService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly string _leaseOwner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public MediaServerRefreshOutboxService(
        LibraryRepository repository,
        MediaServerLibraryRefreshService refreshService,
        ILogger<MediaServerRefreshOutboxService> logger)
    {
        _repository = repository;
        _refreshService = refreshService;
        _logger = logger;
    }

    private DateTimeOffset _nextIdentityReconciliationUtc;

    public async Task EnqueueAsync(
        long destinationFolderId,
        IReadOnlyCollection<string> changedFilePaths,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured || destinationFolderId <= 0 || changedFilePaths.Count == 0)
        {
            return;
        }

        var services = await _refreshService.GetConfiguredServicesAsync();
        foreach (var service in services)
        {
            await EnqueueTargetAsync(destinationFolderId, service, changedFilePaths, cancellationToken);
        }

        if (services.Count > 0 && _wakeSignal.CurrentCount == 0)
        {
            _wakeSignal.Release();
        }
    }

    public async Task EnqueueTargetAsync(
        long destinationFolderId,
        string targetService,
        IReadOnlyCollection<string> changedFilePaths,
        CancellationToken cancellationToken,
        string origin = "download")
    {
        if (!_repository.IsConfigured
            || destinationFolderId <= 0
            || string.IsNullOrWhiteSpace(targetService)
            || changedFilePaths.Count == 0)
        {
            return;
        }

        var audioPaths = changedFilePaths
            .Where(path => !string.IsNullOrWhiteSpace(path) && AudioExtensions.Contains(Path.GetExtension(path)))
            .Select(static path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (audioPaths.Count == 0)
        {
            return;
        }

        var trackIds = new HashSet<long>();
        foreach (var path in audioPaths)
        {
            var trackId = await _repository.GetTrackIdForFilePathAsync(path, cancellationToken);
            if (trackId is > 0)
            {
                trackIds.Add(trackId.Value);
            }
        }

        await _repository.EnqueueMediaServerRefreshAsync(
            destinationFolderId,
            targetService,
            audioPaths,
            trackIds,
            origin: origin,
            cancellationToken: cancellationToken);
        if (_wakeSignal.CurrentCount == 0)
        {
            _wakeSignal.Release();
        }
    }

    public async Task<(int Pending, int Processing, int Retry, int Failed, IReadOnlyList<string> Services)> GetStatusAsync(
        CancellationToken cancellationToken = default)
        => await _repository.GetMediaServerRefreshOutboxCountsAsync(cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueJobsAsync(stoppingToken);
                await _wakeSignal.WaitAsync(IdlePollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Media-server refresh outbox cycle failed; pending jobs will be retried.");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private async Task ProcessDueJobsAsync(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return;
        }

        if (DateTimeOffset.UtcNow >= _nextIdentityReconciliationUtc)
        {
            try
            {
                await _refreshService.IngestConfiguredTargetIdentitiesAsync(cancellationToken);
            }
            finally
            {
                _nextIdentityReconciliationUtc = DateTimeOffset.UtcNow.Add(IdentityImportDeadline);
            }
        }
        await QueueMissingFolderIdentitiesAsync(cancellationToken);
        var configuredServices = await _refreshService.GetConfiguredServicesAsync();
        await QueueMissingPlaylistIdentitiesAsync(configuredServices, cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            var jobs = await _repository.ClaimDueMediaServerRefreshesAsync(
                6,
                ProcessingLease,
                _leaseOwner,
                cancellationToken);
            if (jobs.Count == 0)
            {
                return;
            }

            await Task.WhenAll(jobs.Select(job => ProcessJobAsync(job, cancellationToken)));
        }
    }

    private async Task QueueMissingFolderIdentitiesAsync(CancellationToken cancellationToken)
    {
        // Missing Plex IDs are not evidence that files were moved or changed. Creating scan
        // jobs here reopens completed/failed work on idle polls and repeatedly scans the same
        // folders. Delivered/enriched files enqueue their own jobs after local ingestion;
        // the separate identity reconciliation above still imports IDs without scanning.
        var services = (await _refreshService.GetConfiguredServicesAsync())
            .Where(service => !string.Equals(service, MediaServerTargetServices.Plex, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (services.Count == 0)
        {
            return;
        }

        var folders = await _repository.GetFoldersAsync(cancellationToken);
        var existing = await _repository.GetMediaServerRefreshOutboxSummariesAsync(cancellationToken);
        var busy = existing
            .Where(static row => row.Status is "pending" or "retry" or "processing")
            .Select(static row => $"{row.FolderId}:{row.Service}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = existing
            .Where(row => row.Status == "failed" && DateTimeOffset.UtcNow < row.UpdatedAt.Add(IdentityImportDeadline))
            .Select(static row => $"{row.FolderId}:{row.Service}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in folders.Where(static folder => folder.Enabled && folder.Id > 0))
        {
            foreach (var service in services)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = $"{folder.Id}:{service}";
                if (busy.Contains(key) || failed.Contains(key))
                {
                    continue;
                }

                var coverage = (await _repository.GetTargetServerIdentityCoverageAsync(
                    [service],
                    folder.Id,
                    cancellationToken)).FirstOrDefault();
                if (coverage is null || coverage.MissingTracks <= 0)
                {
                    continue;
                }

                var tracks = await _repository.GetTargetServerIdentityLocalTracksAsync(
                    service,
                    folder.Id,
                    cancellationToken);
                var missingIds = tracks
                    .Where(static track => string.IsNullOrWhiteSpace(track.TargetItemId))
                    .Select(static track => track.TrackId)
                    .ToList();
                if (missingIds.Count == 0)
                {
                    continue;
                }

                var refreshFiles = await _repository.GetMediaServerIdentityRefreshFilesAsync(
                    missingIds,
                    service,
                    cancellationToken);
                var paths = refreshFiles
                    .Select(static item => item.FilePath)
                    .Where(static path => !string.IsNullOrWhiteSpace(path))
                    .ToList();
                if (paths.Count == 0)
                {
                    continue;
                }

                await EnqueueTargetAsync(folder.Id, service, paths, cancellationToken, origin: "reconciliation");
            }
        }
    }

    internal async Task QueueMissingPlaylistIdentitiesAsync(
        IReadOnlyCollection<string> targetServices,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured || targetServices.Count == 0)
        {
            return;
        }

        var existing = await _repository.GetMediaServerRefreshOutboxSummariesAsync(cancellationToken);
        var busy = existing
            .Where(static row => row.Status is "pending" or "retry" or "processing")
            .Select(static row => $"{row.FolderId}:{row.Service}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recentlyFailed = existing
            .Where(row => row.Status == "failed" && DateTimeOffset.UtcNow < row.UpdatedAt.Add(IdentityImportDeadline))
            .Select(static row => $"{row.FolderId}:{row.Service}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var targetService in targetServices
                     .Where(static service => !string.IsNullOrWhiteSpace(service))
                     .Select(static service => service.Trim().ToLowerInvariant())
                     .Distinct(StringComparer.Ordinal)
                     .Where(static service => service is "plex" or "jellyfin" or "navidrome"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trackIds = await _repository.GetPlaylistWatchTrackIdsMissingTargetIdentityAsync(
                targetService, cancellationToken);
            if (trackIds.Count == 0)
            {
                continue;
            }

            var refreshFiles = await _repository.GetMediaServerIdentityRefreshFilesAsync(
                trackIds, targetService, cancellationToken);
            foreach (var folder in refreshFiles.GroupBy(static file => file.FolderId))
            {
                var key = $"{folder.Key}:{targetService}";
                if (busy.Contains(key) || recentlyFailed.Contains(key))
                {
                    continue;
                }

                await EnqueueTargetAsync(
                    folder.Key,
                    targetService,
                    folder.Select(static file => file.FilePath).ToList(),
                    cancellationToken,
                    origin: "reconciliation");
            }
        }
    }

    private async Task ProcessJobAsync(
        MediaServerRefreshOutboxDto job,
        CancellationToken cancellationToken)
    {
        try
        {
            // A job for a server that is no longer configured can never complete:
            // fail it terminally instead of retrying forever.
            var configuredServices = await _refreshService.GetConfiguredServicesAsync();
            if (!configuredServices.Contains(job.TargetService, StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Media-server refresh job {JobId} for {Service} failed: the server is not configured.",
                    job.Id,
                    job.TargetService);
                await _repository.FailMediaServerRefreshAsync(
                    job.Id,
                    _leaseOwner,
                    $"{job.TargetService} is not configured; job abandoned.",
                    cancellationToken);
                return;
            }

            job = await _repository.GetMediaServerRefreshOutboxAsync(job.Id, cancellationToken) ?? job;
            var now = DateTimeOffset.UtcNow;
            if (job.ScanSubmittedUtc is null && !_refreshService.IsAutomaticScanEnabled(job.TargetService))
            {
                await _repository.ClearMediaServerRefreshDeadlineAsync(job.Id, cancellationToken);
                await RetryAsync(
                    job with { DeadlineUtc = null },
                    $"{job.TargetService} automatic library scans are disabled; destination scope retained.",
                    job.ChangedFilePaths,
                    job.RequestedTrackIds,
                    cancellationToken: cancellationToken);
                return;
            }

            var mustSubmitScan = job.ScanSubmittedUtc is null
                || (DeezSpoTag.Web.Services.MediaServerLibraryRefreshService.IsScopeTrackedService(job.TargetService)
                    && await HasPathsNeedingScanSubmissionAsync(job, cancellationToken));
            if (mustSubmitScan)
            {
                DeezSpoTag.Web.Services.MediaServerLibraryRefreshService.DestinationRefreshSubmission submission;
                _logger.LogInformation(
                    "Media-server refresh job {JobId} submitting scoped {Service} scan for folder {FolderId} with {PathCount} changed path(s).",
                    job.Id, job.TargetService, job.DestinationFolderId, job.ChangedFilePaths.Count);
                try
                {
                    submission = await _refreshService.RequestDestinationLibraryRefreshAsync(
                        job.TargetService,
                        job.DestinationFolderId,
                        job.ChangedFilePaths,
                        cancellationToken,
                        job.SubmittedScopePaths);
                }
                catch (InvalidOperationException ex)
                {
                    // Submission itself is unavailable right now (folder/sections not
                    // resolvable). Poll again without burning attempts: a mapping or
                    // section can become available later.
                    await RetryScanSubmissionAsync(job, ex.Message, cancellationToken);
                    return;
                }
                if (submission.SubmittedScopes.Count == 0 && !submission.AllSucceeded)
                {
                    await RetryScanSubmissionAsync(
                        job,
                        $"{job.TargetService} scan could not be submitted: no library section or root mapping covers {submission.FailedPaths.Count} changed file(s).",
                        cancellationToken);
                    return;
                }
                if (submission.FailedPaths.Count > 0)
                {
                    // A submitted scope was rejected: retry submission for the rejected
                    // scopes (keeping uncovered files pending too), exactly as before.
                    // No scan is marked submitted until every submittable scope accepts.
                    var remainingPaths = submission.FailedPaths
                        .Concat(submission.UncoveredPaths ?? [])
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    await RetryAsync(
                        job,
                        $"{job.TargetService} accepted only part of the destination scope; rejected directories remain pending.",
                        remainingPaths,
                        job.RequestedTrackIds,
                        submittedScanScopes: submission.SubmittedScopes,
                        submittedScopePaths: submission.SubmittedPaths,
                        cancellationToken: cancellationToken);
                    return;
                }

                await _repository.MarkMediaServerRefreshScanSubmittedAsync(
                    job.Id,
                    _leaseOwner,
                    now,
                    now.Add(IdentityImportDeadline),
                    cancellationToken);
                if (submission.UncoveredPaths is { Count: > 0 })
                {
                    // Every submittable scope is submitted; files no section/mapping
                    // covers stay in the job (full path list retained below) and fail
                    // it at the deadline if their ids never arrive. They must not
                    // block verification of the covered files.
                    _logger.LogWarning(
                        "Media-server refresh job {JobId} for {Service} submitted {ScopeCount} scan scope(s); {FailedCount} changed file(s) have no covering scope and remain pending until the deadline.",
                        job.Id,
                        job.TargetService,
                        submission.SubmittedScopes.Count,
                        submission.UncoveredPaths.Count);
                }

                await RetryAsync(
                    job,
                    $"{job.TargetService} scan submitted; waiting for the server to finish indexing.",
                    job.ChangedFilePaths,
                    job.RequestedTrackIds,
                    submittedScanScopes: submission.SubmittedScopes,
                    submittedScopePaths: submission.SubmittedPaths,
                    cancellationToken: cancellationToken);
                return;
            }

            // A scan that is still running is waited out, however long indexing takes.
            // The deadline below only fails the job after a fetch attempt made once the
            // scan has finished still does not expose the requested ids.
            if (await _refreshService.IsLibraryScanRunningAsync(job.TargetService, cancellationToken))
            {
                // Large scoped scans expose directories progressively: bind whatever
                // is already indexed now instead of leaving usable IDs unclaimed
                // until the slowest directory finishes.
                var progress = await RefreshAndVerifyRequestedIdentitiesAsync(job, cancellationToken);
                // Storing fetched ids records the sync request transactionally and the
                // ingest path wakes the independent sync worker; nothing to signal here.
                if (progress.IsComplete)
                {
                    await _repository.CompleteMediaServerRefreshAsync(job.Id, _leaseOwner, cancellationToken, job.ChangedFilePaths, job.RequestedTrackIds);
                    return;
                }

                await RetryAsync(
                    job,
                    $"Waiting for the {job.TargetService} scan to finish indexing.",
                    progress.RemainingPaths,
                    progress.RemainingTrackIds,
                    cancellationToken: cancellationToken);
                return;
            }

            var verification = await RefreshAndVerifyRequestedIdentitiesAsync(job, cancellationToken);
            // As above: stored ids already recorded their sync request transactionally,
            // due immediately and drained by the independent worker.

            if (verification.IsComplete)
            {
                await _repository.CompleteMediaServerRefreshAsync(job.Id, _leaseOwner, cancellationToken, job.ChangedFilePaths, job.RequestedTrackIds);
                return;
            }

            var deadlineUtc = job.DeadlineUtc ?? now.Add(IdentityImportDeadline);
            if (now >= deadlineUtc)
            {
                // The stored deadline is measured from scan submission. A large scan
                // can index for far longer than the import window, so the first
                // verification after the scan finished extends the window once from
                // the finish; only the extended deadline fails the job.
                var submissionDeadline = job.ScanSubmittedUtc?.Add(IdentityImportDeadline);
                if (submissionDeadline is not null && deadlineUtc == submissionDeadline.Value)
                {
                    var extendedDeadline = now.Add(IdentityImportDeadline);
                    await _repository.ExtendMediaServerRefreshDeadlineAsync(
                        job.Id, _leaseOwner, extendedDeadline, cancellationToken);
                    await RetryAsync(
                        job with { DeadlineUtc = extendedDeadline },
                        verification.Error,
                        verification.RemainingPaths,
                        verification.RemainingTrackIds,
                        cancellationToken: cancellationToken);
                    return;
                }

                await _repository.FailMediaServerRefreshAsync(
                    job.Id,
                    _leaseOwner,
                    $"{job.TargetService} did not expose the requested track IDs within {IdentityImportDeadline.TotalMinutes:0} minutes of the scan finishing.",
                    cancellationToken);
                return;
            }

            await RetryAsync(
                job,
                verification.Error,
                verification.RemainingPaths,
                verification.RemainingTrackIds,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Media-server refresh job {JobId} for {Service} was interrupted; it will resume.",
                job.Id,
                job.TargetService);
            try
            {
                await RetryAsync(
                    job,
                    "Interrupted; will resume waiting for the server index.",
                    job.ChangedFilePaths,
                    job.RequestedTrackIds,
                    cancellationToken: CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to persist interruption for media-server refresh job {JobId}.", job.Id);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Media-server refresh failed independently for {Service}, destination folder {DestinationFolderId}.",
                job.TargetService,
                job.DestinationFolderId);
            if (job.ScanSubmittedUtc is null)
            {
                await RetryScanSubmissionAsync(job, ex.Message, cancellationToken);
            }
            else
            {
                await RetryAsync(
                    job,
                    ex.Message,
                    job.ChangedFilePaths,
                    job.RequestedTrackIds,
                    cancellationToken: cancellationToken);
            }
        }
    }

    /// <summary>
    /// True when a scan must be submitted again after one was already accepted: a covered
    /// file's current version is stale (in-place enrichment rewrote it, or a partially
    /// rejected rescan left it behind), or a new file arrived in a directory an accepted
    /// scope already covers. Files no accepted scope covers do not force resubmission —
    /// they stay pending in the job and fail it at the deadline if still missing, instead
    /// of blocking verification of the covered files forever.
    /// </summary>
    private async Task<bool> HasPathsNeedingScanSubmissionAsync(
        MediaServerRefreshOutboxDto job,
        CancellationToken cancellationToken)
    {
        if (job.ChangedFilePaths.Count == 0 || job.SubmittedScopePaths.Count == 0)
        {
            return false;
        }

        var currentVersions = await _repository.GetAudioFileVersionsByPathsAsync(
            job.ChangedFilePaths, cancellationToken);
        var coveredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var coverage in job.SubmittedScopePaths.Values)
        {
            foreach (var coveredPath in coverage.Keys)
            {
                var directory = Path.GetDirectoryName(coveredPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    coveredDirectories.Add(directory);
                }
            }
        }

        foreach (var path in job.ChangedFilePaths)
        {
            var currentVersion = currentVersions.TryGetValue(path, out var version) ? version : string.Empty;
            var isCovered = false;
            foreach (var coverage in job.SubmittedScopePaths.Values)
            {
                if (!coverage.TryGetValue(path, out var coveredVersion))
                {
                    continue;
                }

                isCovered = true;
                if (!string.Equals(coveredVersion, currentVersion, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (!isCovered)
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory) && coveredDirectories.Contains(directory))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task<IdentityVerificationResult> RefreshAndVerifyRequestedIdentitiesAsync(
        MediaServerRefreshOutboxDto job,
        CancellationToken cancellationToken)
    {
        var trackIds = job.RequestedTrackIds.Where(static id => id > 0).ToHashSet();
        var unresolvedPaths = new List<string>();
        var trackIdByPath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var filePath in job.ChangedFilePaths)
        {
            var trackId = await _repository.GetTrackIdForFilePathAsync(filePath, cancellationToken);
            if (trackId.HasValue && trackId.Value > 0)
            {
                trackIds.Add(trackId.Value);
                trackIdByPath[filePath] = trackId.Value;
            }
            else
            {
                unresolvedPaths.Add(filePath);
            }
        }

        if (trackIds.Count == 0)
        {
            _logger.LogWarning(
                "Media-server refresh job {JobId} for {Service} has no locally resolvable track IDs; {UnresolvedPathCount} paths were skipped independently.",
                job.Id,
                job.TargetService,
                unresolvedPaths.Count);
            return new IdentityVerificationResult(
                IsComplete: false,
                NewMappings: 0,
                RemainingPaths: job.ChangedFilePaths,
                RemainingTrackIds: [],
                Error: $"{job.TargetService} could not resolve local track IDs for the queued library paths.",
                ChangedTrackIds: []);
        }

        var before = await _repository.GetMediaServerItemIdsByTrackIdsAsync(
            job.TargetService,
            trackIds.ToList(),
            cancellationToken);
        var fetch = await _refreshService.FetchTargetIdentitiesAsync(
            job.TargetService,
            job.DestinationFolderId,
            resetFirst: false,
            cancellationToken,
            requestedTrackIds: trackIds.ToList());
        if (!fetch.Success)
        {
            return new IdentityVerificationResult(
                IsComplete: false,
                NewMappings: 0,
                RemainingPaths: job.ChangedFilePaths,
                RemainingTrackIds: trackIds.Order().ToList(),
                Error: fetch.Error ?? $"{job.TargetService} target identity fetch failed.",
                ChangedTrackIds: []);
        }

        var mapped = await _repository.GetMediaServerItemIdsByTrackIdsAsync(
            job.TargetService,
            trackIds.ToList(),
            cancellationToken);
        var verifiedTrackIds = (fetch.VerifiedTrackIds ?? []).ToHashSet();
        var remainingTrackIds = trackIds
            .Where(trackId => !mapped.ContainsKey(trackId) || !verifiedTrackIds.Contains(trackId))
            .Order()
            .ToList();
        var remainingSet = remainingTrackIds.ToHashSet();
        var remainingPaths = unresolvedPaths
            .Concat(trackIdByPath
                .Where(entry => remainingSet.Contains(entry.Value))
                .Select(static entry => entry.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (remainingTrackIds.Count == 0 && unresolvedPaths.Count > 0)
        {
            _logger.LogWarning(
                "Media-server refresh job {JobId} for {Service} completed valid track identities while skipping {UnresolvedPathCount} independently unresolved paths.",
                job.Id,
                job.TargetService,
                unresolvedPaths.Count);
        }

        var changedTrackIds = mapped
            .Where(entry => !before.TryGetValue(entry.Key, out var previousId)
                || !string.Equals(previousId, entry.Value, StringComparison.Ordinal))
            .Select(static entry => entry.Key)
            .ToList();
        return new IdentityVerificationResult(
            IsComplete: remainingTrackIds.Count == 0 && unresolvedPaths.Count == 0,
            NewMappings: changedTrackIds.Count,
            RemainingPaths: remainingPaths,
            RemainingTrackIds: remainingTrackIds,
            Error: $"{job.TargetService} is still missing {remainingTrackIds.Count} requested track IDs.",
            ChangedTrackIds: changedTrackIds);
    }

    internal static int CountChangedMappings(
        IReadOnlyDictionary<long, string> before,
        IReadOnlyDictionary<long, string> after)
        => after.Count(entry => !before.TryGetValue(entry.Key, out var previousId)
            || !string.Equals(previousId, entry.Value, StringComparison.Ordinal));

    private async Task RetryAsync(
        MediaServerRefreshOutboxDto job,
        string error,
        IReadOnlyCollection<string> remainingPaths,
        IReadOnlyCollection<long> remainingTrackIds,
        IReadOnlyCollection<string>? submittedScanScopes = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? submittedScopePaths = null,
        CancellationToken cancellationToken = default)
    {
        var attempt = job.AttemptCount + 1;
        var nextAttemptUtc = DateTimeOffset.UtcNow.Add(ResolveIdentityImportRetryDelay(attempt));
        // Never schedule in the past for an already-expired window: that would hot-loop
        // the outbox while the scan is disabled or its scope cannot be resolved.
        if (job.DeadlineUtc is { } deadline && deadline > DateTimeOffset.UtcNow && nextAttemptUtc > deadline)
        {
            nextAttemptUtc = deadline;
        }

        await _repository.RetryMediaServerRefreshAsync(
            job.Id,
            _leaseOwner,
            attempt,
            nextAttemptUtc,
            error,
            remainingPaths,
            remainingTrackIds,
            cancellationToken,
            job.ChangedFilePaths,
            job.RequestedTrackIds,
            submittedScanScopes,
            submittedScopePaths);
    }

    private async Task RetryScanSubmissionAsync(
        MediaServerRefreshOutboxDto job,
        string error,
        CancellationToken cancellationToken)
    {
        await _repository.RetryMediaServerRefreshAsync(
            job.Id,
            _leaseOwner,
            attemptCount: 0,
            DateTimeOffset.UtcNow.Add(IdentityImportPollInterval),
            error,
            job.ChangedFilePaths,
            job.RequestedTrackIds,
            cancellationToken,
            job.ChangedFilePaths,
            job.RequestedTrackIds);
    }

    internal static TimeSpan ResolveIdentityImportRetryDelay(int attempt)
        => IdentityImportPollInterval;

    private sealed record IdentityVerificationResult(
        bool IsComplete,
        int NewMappings,
        IReadOnlyList<string> RemainingPaths,
        IReadOnlyList<long> RemainingTrackIds,
        string Error,
        IReadOnlyList<long> ChangedTrackIds);
}
