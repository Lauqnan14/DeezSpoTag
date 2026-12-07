namespace DeezSpoTag.Services.Download.Queue;

public static class DownloadQueueRecoveryPolicy
{
    public static readonly TimeSpan RunningStallThreshold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan OrphanedRunningThreshold = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan PostDownloadPendingLease = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan AcquisitionStageLease = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Destination arrival is the Watchlist batch success signal. The move service
    /// records "moved" (and persists the final destination paths) as soon as the files
    /// are at their destination; orchestration later upgrades that to "verified" after
    /// library ingestion. Enrichment is deliberately not part of this trigger, because
    /// a user may disable enrichment runs.
    /// </summary>
    public static bool HasDestinationMove(DownloadQueueItem item)
    {
        var moveStatus = Normalize(item.FinalizationStatus);
        if (moveStatus is "moved" or "verified")
        {
            return true;
        }

        return moveStatus == "not_required" && item.DestinationFolderId is null;
    }

    /// <summary>
    /// The one batch-gate settlement rule, shared by every Watchlist admission trigger:
    /// a queued file keeps its batch unsettled until it arrives at its destination
    /// folder, fails terminally without a scheduled short retry, or is parked by the
    /// post-download pipeline ("blocked" move). Active downloads, paused rows, rows
    /// waiting for their short retry, and completed downloads still in staging keep
    /// the gate closed. A terminally failed row with no scheduled retry is parked:
    /// it no longer holds the gate, stays visible with its failure badge, and keeps
    /// blocking a duplicate enqueue of the same file through queue dedupe until the
    /// user clears it or retries it. Unknown statuses fail safe as unsettled.
    /// </summary>
    public static bool IsWatchlistBatchQueueItemUnsettled(DownloadQueueItem item)
    {
        if (HasDestinationMove(item))
        {
            return false;
        }

        if (item.RetryNextAtUtc is not null)
        {
            return true;
        }

        var status = Normalize(item.Status);
        switch (status)
        {
            case "failed" or "unavailable" or "canceled" or "cancelled":
                return false;
            case "completed" or "complete":
                return Normalize(item.FinalizationStatus) != "blocked";
            default:
                return true;
        }
    }

    public static string BuildAcquisitionStallMessage(string engine, string? provider, string? stage)
    {
        var normalizedEngine = Normalize(engine) is { Length: > 0 } value ? value : "download";
        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? normalizedEngine : provider.Trim();
        var normalizedStage = string.IsNullOrWhiteSpace(stage) ? "provider session" : stage.Trim().Replace('_', ' ');
        return $"{normalizedProvider} timed out during {normalizedStage} before any audio transfer started.";
    }

    public static bool IsWatchlistClaimOwnedByQueue(DownloadQueueItem? item, DateTimeOffset nowUtc)
        => item is not null
           && IsWatchlistClaimOwnedByQueue(
               new WatchlistQueueState(
                   item.QueueUuid,
                   item.Status,
                   item.EnrichmentStatus,
                   item.FinalizationStatus,
                   item.UpdatedAt),
               nowUtc);

    public static bool IsWatchlistClaimOwnedByQueue(WatchlistQueueState? state, DateTimeOffset nowUtc)
    {
        if (state == null)
        {
            return false;
        }

        var queueStatus = Normalize(state.Status);
        if (queueStatus is "queued" or "resolving" or "preparing" or "prepared" or "inqueue" or "running" or "downloading" or "paused" or "retrying" or "retry_waiting" or "waiting")
        {
            return true;
        }

        if (queueStatus is not "completed" and not "complete")
        {
            return false;
        }

        var enrichmentStatus = Normalize(state.EnrichmentStatus);
        var finalizationStatus = Normalize(state.FinalizationStatus);
        if (enrichmentStatus == "running" || finalizationStatus == "running")
        {
            return nowUtc - state.UpdatedAt <= PostDownloadPendingLease;
        }

        if (enrichmentStatus != "pending" && finalizationStatus != "pending")
        {
            return false;
        }

        return nowUtc - state.UpdatedAt <= PostDownloadPendingLease;
    }

    private static string Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();

    public static string BuildStallTimeoutMessage(string engine)
    {
        var normalizedEngine = string.IsNullOrWhiteSpace(engine) ? "download" : engine.Trim().ToLowerInvariant();
        return $"{normalizedEngine} download stalled without progress for {RunningStallThreshold.TotalMinutes:0} minutes.";
    }

    public static string BuildRecoveryFailureMessage(string engine)
    {
        var normalizedEngine = string.IsNullOrWhiteSpace(engine) ? "download" : engine.Trim().ToLowerInvariant();
        return $"{normalizedEngine} download was recovered after {RunningStallThreshold.TotalMinutes:0} minutes without progress.";
    }
}
