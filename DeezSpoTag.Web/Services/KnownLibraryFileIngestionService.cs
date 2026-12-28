using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services;

public enum KnownLibraryFileIngestionOrigin
{
    Other,
    CompletedDownload,
    AutoTagMove
}

public sealed class KnownLibraryFileIngestionService
{
    private readonly LibraryRepository _repository;
    private readonly LibraryConfigStore _configStore;
    private readonly LocalLibraryScanner _scanner;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<KnownLibraryFileIngestionService> _logger;

    public KnownLibraryFileIngestionService(
        LibraryRepository repository,
        LibraryConfigStore configStore,
        LocalLibraryScanner scanner,
        IServiceProvider serviceProvider,
        ILogger<KnownLibraryFileIngestionService> logger)
    {
        _repository = repository;
        _configStore = configStore;
        _scanner = scanner;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public sealed record KnownFileIngestionSummary(
        int RequestedFileCount,
        int ExistingAudioFileCount,
        IReadOnlyList<string> IngestedFilePaths,
        IReadOnlyList<string> MissingFilePaths)
    {
        /// <summary>
        /// True when post-verification housekeeping (library-update publish or the
        /// durable media-server identity-refresh enqueue, including its direct
        /// fallback) could not be completed. The tracks are verified in the library
        /// either way, but the summary is not complete: callers that own durable
        /// pending work (download orchestration finalization) must retain the item
        /// for a later pass instead of treating the refresh work as done.
        /// </summary>
        public bool HousekeepingIncomplete { get; init; }

        public bool IsComplete => MissingFilePaths.Count == 0 && !HousekeepingIncomplete;
    }

    public async Task<KnownFileIngestionSummary> IngestAndVerifyAsync(
        IReadOnlyDictionary<long, List<string>> filesByFolder,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? suppressPlexRefreshPaths = null,
        KnownLibraryFileIngestionOrigin origin = KnownLibraryFileIngestionOrigin.Other)
    {
        var suppressPlexSet = suppressPlexRefreshPaths is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(suppressPlexRefreshPaths, StringComparer.OrdinalIgnoreCase);
        var pending = KnownLibraryFilePathSet.NormalizeByFolder(filesByFolder);
        if (pending.Count == 0)
        {
            AddInfoLog("Known-file library ingestion skipped (no changed files).");
            return new KnownFileIngestionSummary(0, 0, [], []);
        }

        if (!_repository.IsConfigured)
        {
            AddInfoLog("Known-file library ingestion skipped (library repository is not configured).");
            return new KnownFileIngestionSummary(
                pending.Sum(pair => pair.Value.Count),
                pending.SelectMany(pair => pair.Value).Count(KnownLibraryFilePathSet.IsExistingAudioFile),
                [],
                []);
        }

        var folders = await _repository.GetFoldersAsync(cancellationToken);
        var foldersById = folders
            .Where(folder => folder.Enabled)
            .ToDictionary(static folder => folder.Id);

        var requestedFiles = pending
            .SelectMany(pair => pair.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var existingAudioFiles = requestedFiles
            .Where(KnownLibraryFilePathSet.IsExistingAudioFile)
            .ToList();

        var ingestedFolderIds = new HashSet<long>();
        foreach (var (folderId, filePaths) in pending.OrderBy(pair => pair.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!foldersById.TryGetValue(folderId, out var folder))
            {
                AddWarnLog($"Known-file library ingestion skipped unknown or disabled folder id={folderId}.");
                continue;
            }

            var folderAudioFiles = filePaths
                .Where(KnownLibraryFilePathSet.IsExistingAudioFile)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (folderAudioFiles.Count == 0)
            {
                continue;
            }

            var existingFiles = await _repository.GetLocalScanFileStatesAsync(folder.Id, cancellationToken);
            var snapshot = _scanner.ScanFiles(
                folder,
                folderAudioFiles,
                progress: null,
                cancellationToken,
                existingFiles);
            var payload = LocalLibrarySnapshotMapper.BuildIngestPayload(snapshot);
            if (payload.Tracks.Count == 0)
            {
                AddWarnLog($"Known-file library ingestion produced no tracks for folder id={folderId}.");
                continue;
            }

            var newlyIndexed = await _repository.IngestLocalScanAsync(
                [folder],
                payload.Artists,
                payload.Albums,
                payload.Tracks,
                pruneMissingArtists: false,
                cancellationToken);
            // Automatic artist metadata starts only from completed downloads, for the
            // artists that ingestion actually affected (newly indexed here). AutoTag
            // moves and repeated ingestion of unchanged files enqueue nothing; the
            // scheduled updater scan owns periodic refresh.
            if (origin == KnownLibraryFileIngestionOrigin.CompletedDownload)
            {
                _serviceProvider.GetService<LibraryArtistMetadataQueueService>()?.EnqueueArtists(newlyIndexed);
            }
            ingestedFolderIds.Add(folder.Id);
            AddInfoLog($"Known-file library ingestion completed for folder {folder.DisplayName} ({payload.Tracks.Count} track(s)).");
        }

        var verified = await VerifyIngestedAsync(requestedFiles, existingAudioFiles, cancellationToken);
        if (ingestedFolderIds.Count > 0)
        {
            // Housekeeping after a verified ingestion must never turn that verified
            // result into a failure for the caller: the tracks are in the library
            // either way. The two steps are guarded separately so a publish failure
            // cannot skip the identity-refresh enqueue, and a failed enqueue falls
            // back to direct durable outbox rows instead of losing the refresh work.
            var housekeepingIncomplete = false;
            try
            {
                await PublishLibraryUpdatedAsync(
                    ingestedFolderIds.Count == 1 ? ingestedFolderIds.Single() : null,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                housekeepingIncomplete = true;
                _logger.LogWarning(ex, "Known-file library ingestion publish failed after verification; the verified result is retained as incomplete housekeeping for the caller to retry.");
            }

            try
            {
                await EnqueueTargetIdentityRefreshAsync(pending, ingestedFolderIds, verified.IngestedFilePaths, suppressPlexSet, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Known-file library ingestion identity enqueue failed after verification; falling back to direct outbox enqueue so the refresh work is retained.");
                try
                {
                    await EnqueueTargetIdentityRefreshDirectAsync(
                        pending, ingestedFolderIds, verified.IngestedFilePaths, suppressPlexSet, CancellationToken.None);
                }
                catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
                {
                    housekeepingIncomplete = true;
                    _logger.LogError(fallbackEx, "Known-file library ingestion identity refresh could not be retained in the outbox after verification; reported as incomplete housekeeping for the caller to retry.");
                }
            }

            if (housekeepingIncomplete)
            {
                return verified with { HousekeepingIncomplete = true };
            }
        }

        return verified;
    }

    public async Task<KnownFileIngestionSummary> VerifyAsync(
        IReadOnlyDictionary<long, List<string>> filesByFolder,
        CancellationToken cancellationToken)
    {
        var pending = KnownLibraryFilePathSet.NormalizeByFolder(filesByFolder);
        var requestedFiles = pending
            .SelectMany(pair => pair.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var existingAudioFiles = requestedFiles
            .Where(KnownLibraryFilePathSet.IsExistingAudioFile)
            .ToList();
        return await VerifyIngestedAsync(requestedFiles, existingAudioFiles, cancellationToken);
    }

    private async Task<KnownFileIngestionSummary> VerifyIngestedAsync(
        List<string> requestedFiles,
        List<string> existingAudioFiles,
        CancellationToken cancellationToken)
    {
        // The verification obligation is every requested audio file, not only the
        // ones that happen to exist right now: a required output that is missing
        // on disk must stay missing in the result instead of being filtered into
        // a successful verification of the surviving subset.
        var requiredAudioFiles = requestedFiles
            .Where(KnownLibraryFilePathSet.IsAudioFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requiredAudioFiles.Count == 0)
        {
            return new KnownFileIngestionSummary(requestedFiles.Count, 0, [], []);
        }

        if (existingAudioFiles.Count == 0)
        {
            AddWarnLog($"Known-file library ingestion incomplete ({requiredAudioFiles.Count}/{requiredAudioFiles.Count} audio file(s) missing from DB).");
            return new KnownFileIngestionSummary(requestedFiles.Count, 0, [], requiredAudioFiles);
        }

        var ingested = await _repository.GetTrackIdsByFilePathsAsync(existingAudioFiles, cancellationToken);
        var comparison = KnownLibraryFilePathSet.CompareIngestedPaths(existingAudioFiles, ingested);
        var ingestedPaths = comparison.IngestedPaths;
        var existingSet = existingAudioFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingPaths = requiredAudioFiles
            .Where(path => !existingSet.Contains(path) || !ingested.ContainsKey(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (missingPaths.Count > 0)
        {
            AddWarnLog($"Known-file library ingestion incomplete ({missingPaths.Count}/{requiredAudioFiles.Count} audio file(s) missing from DB).");
        }
        else
        {
            AddInfoLog($"Known-file library ingestion verified ({ingestedPaths.Count} audio file(s) present in DB).");
        }

        return new KnownFileIngestionSummary(
            requestedFiles.Count,
            existingAudioFiles.Count,
            ingestedPaths,
            missingPaths);
    }

    private async Task EnqueueTargetIdentityRefreshAsync(
        IReadOnlyDictionary<long, List<string>> pendingByFolder,
        IReadOnlySet<long> ingestedFolderIds,
        IReadOnlyList<string> ingestedFilePaths,
        IReadOnlySet<string> suppressPlexPaths,
        CancellationToken cancellationToken)
    {
        var outbox = _serviceProvider.GetService<MediaServerRefreshOutboxService>();
        foreach (var (folderId, folderPaths) in pendingByFolder)
        {
            if (!ingestedFolderIds.Contains(folderId))
            {
                continue;
            }

            var queuedPaths = folderPaths
                .Where(path => ingestedFilePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (queuedPaths.Count == 0)
            {
                continue;
            }

            // Watchlist-owned paths (registered before ingestion) defer only their Plex
            // scan to the durable finalization handoff; every other service and every
            // ordinary path in the same batch keeps its existing refresh enqueue.
            var ordinaryPaths = queuedPaths.Where(path => !suppressPlexPaths.Contains(path)).ToList();
            var suppressedPaths = queuedPaths.Where(path => suppressPlexPaths.Contains(path)).ToList();

            if (outbox is null)
            {
                // No outbox service in this host: retain the refresh work directly
                // in the durable outbox table instead of dropping it.
                if (ordinaryPaths.Count > 0)
                {
                    await EnqueueIdentityRefreshDirectAsync(folderId, ordinaryPaths, cancellationToken);
                }

                if (suppressedPaths.Count > 0)
                {
                    await EnqueueIdentityRefreshDirectAsync(
                        folderId, suppressedPaths, cancellationToken, excludePlex: true);
                }

                continue;
            }

            if (ordinaryPaths.Count > 0)
            {
                await outbox.EnqueueAsync(folderId, ordinaryPaths, cancellationToken);
            }

            if (suppressedPaths.Count > 0)
            {
                await outbox.EnqueueExcludingServiceAsync(
                    folderId, suppressedPaths, MediaServerTargetServices.Plex, cancellationToken);
            }
        }
    }

    private async Task EnqueueTargetIdentityRefreshDirectAsync(
        IReadOnlyDictionary<long, List<string>> pendingByFolder,
        IReadOnlySet<long> ingestedFolderIds,
        IReadOnlyList<string> ingestedFilePaths,
        IReadOnlySet<string> suppressPlexPaths,
        CancellationToken cancellationToken)
    {
        foreach (var (folderId, folderPaths) in pendingByFolder)
        {
            if (!ingestedFolderIds.Contains(folderId))
            {
                continue;
            }

            var queuedPaths = folderPaths
                .Where(path => ingestedFilePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (queuedPaths.Count == 0)
            {
                continue;
            }

            var ordinaryPaths = queuedPaths.Where(path => !suppressPlexPaths.Contains(path)).ToList();
            var suppressedPaths = queuedPaths.Where(path => suppressPlexPaths.Contains(path)).ToList();
            if (ordinaryPaths.Count > 0)
            {
                await EnqueueIdentityRefreshDirectAsync(folderId, ordinaryPaths, cancellationToken);
            }

            if (suppressedPaths.Count > 0)
            {
                await EnqueueIdentityRefreshDirectAsync(
                    folderId, suppressedPaths, cancellationToken, excludePlex: true);
            }
        }
    }

    /// <summary>
    /// Writes identity-refresh work straight to the durable outbox table for every
    /// known media-server target. The outbox processor abandons jobs for servers
    /// that are not configured, so enqueueing a superset is safe.
    /// </summary>
    private async Task EnqueueIdentityRefreshDirectAsync(
        long folderId,
        IReadOnlyList<string> queuedPaths,
        CancellationToken cancellationToken,
        bool excludePlex = false)
    {
        var trackIds = new HashSet<long>();
        foreach (var path in queuedPaths)
        {
            var trackId = await _repository.GetTrackIdForFilePathAsync(path, cancellationToken);
            if (trackId is > 0)
            {
                trackIds.Add(trackId.Value);
            }
        }

        foreach (var service in new[]
                 {
                     MediaServerTargetServices.Plex,
                     MediaServerTargetServices.Jellyfin,
                     MediaServerTargetServices.Navidrome
                 })
        {
            if (excludePlex && string.Equals(service, MediaServerTargetServices.Plex, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await _repository.EnqueueMediaServerRefreshAsync(
                folderId, service, queuedPaths, trackIds, cancellationToken: cancellationToken);
        }
    }

    private async Task PublishLibraryUpdatedAsync(long? folderId, CancellationToken cancellationToken)
    {
        var stats = await _repository.GetLibraryStatsAsync(cancellationToken);
        await _configStore.SaveLastScanInfoAsync(new LibraryConfigStore.LastScanInfo(
            DateTimeOffset.UtcNow,
            stats.TotalArtists,
            stats.TotalAlbums,
            stats.TotalTracks));

        var syncService = _serviceProvider.GetService<CrossDeviceSyncService>();
        if (syncService is not null)
        {
            await syncService.PublishLibraryUpdatedAsync(
                stats.TotalArtists,
                stats.TotalAlbums,
                stats.TotalTracks,
                folderId,
                cancellationToken);
        }

        // No Watchlist run request: ingestion already reconciled the missing table
        // against the library inside the repository, and identity refresh below records
        // any target-sync work. Neither may launch a full snapshot cycle.
    }

    private void AddInfoLog(string message)
    {
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(DateTimeOffset.UtcNow, "info", message));
    }

    private void AddWarnLog(string message)
    {
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(DateTimeOffset.UtcNow, "warn", message));
    }

}
