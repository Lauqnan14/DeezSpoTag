namespace DeezSpoTag.Services.Download.Queue;

public static class QueuePreResolutionPlanner
{
    private static readonly HashSet<string> EligibleStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "queued",
        "resolving"
    };

    public static DownloadQueueItem? SelectNext(
        IReadOnlyList<DownloadQueueItem> tasks,
        string? queueOrder,
        int windowSize,
        TimeSpan retryDelay,
        DateTimeOffset now)
    {
        var clampedWindow = Math.Clamp(windowSize, 1, 25);
        return OrderQueue(tasks, queueOrder)
            .Where(static item => EligibleStatuses.Contains(item.Status))
            .Take(clampedWindow)
            .FirstOrDefault(item => ShouldAttemptResolution(item, retryDelay, now));
    }

    /// <summary>
    /// The preparation window: the first eligible queued rows in queue order, excluding the row
    /// that is currently acquiring, bounded to <paramref name="windowSize" />. Within that fixed
    /// window, rows waiting out a retry deadline, rows already resolved and rows on a
    /// failed-resolution cooldown are not attempted. The window itself only moves when the queue
    /// advances, so preparation never slides arbitrarily far ahead of acquisition. A short
    /// result (fewer than the window) is normal at the tail of the queue.
    /// </summary>
    public static IReadOnlyList<DownloadQueueItem> SelectWindow(
        IReadOnlyList<DownloadQueueItem> tasks,
        string? queueOrder,
        int windowSize,
        TimeSpan retryDelay,
        DateTimeOffset now,
        string? currentQueueUuid = null)
    {
        var clampedWindow = Math.Clamp(windowSize, 1, 25);
        return OrderQueue(tasks, queueOrder)
            .Where(static item => EligibleStatuses.Contains(item.Status))
            .Where(item => currentQueueUuid is null
                           || !string.Equals(item.QueueUuid, currentQueueUuid, StringComparison.OrdinalIgnoreCase))
            .Take(clampedWindow)
            .Where(item => item.RetryNextAtUtc is null || item.RetryNextAtUtc <= now)
            .Where(item => ShouldAttemptResolution(item, retryDelay, now))
            .ToList();
    }

    public static IEnumerable<DownloadQueueItem> OrderQueue(
        IReadOnlyList<DownloadQueueItem> tasks,
        string? queueOrder)
    {
        var newestFirst = string.Equals(queueOrder, "recent", StringComparison.OrdinalIgnoreCase);
        if (newestFirst)
        {
            return tasks
                .OrderBy(static item => item.QueueOrder is null)
                .ThenByDescending(static item => item.QueueOrder)
                .ThenByDescending(static item => item.CreatedAt)
                .ThenByDescending(static item => item.Id);
        }

        return tasks
            .OrderBy(static item => item.QueueOrder is null)
            .ThenBy(static item => item.QueueOrder)
            .ThenBy(static item => item.CreatedAt)
            .ThenBy(static item => item.Id);
    }

    private static bool ShouldAttemptResolution(
        DownloadQueueItem item,
        TimeSpan retryDelay,
        DateTimeOffset now)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
        return !QueuePreResolutionPayload.IsResolved(payload)
               && !QueuePreResolutionPayload.IsResolving(payload)
               && !QueuePreResolutionPayload.IsFailedOnCooldown(payload, retryDelay, now);
    }
}
