using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Core.Security;

namespace DeezSpoTag.Web.Services.Notifications;

public static class DownloadFailureSummaryBuilder
{
    public static GroupedToastSummaryBuilder.Summary? Build(
        string workloadId,
        IEnumerable<DownloadQueueItem> failures)
    {
        var items = new Dictionary<string, GroupedToastSummaryBuilder.Item>(StringComparer.OrdinalIgnoreCase);
        foreach (var failure in failures ?? [])
        {
            if (string.IsNullOrWhiteSpace(failure.QueueUuid)) continue;
            if (!string.Equals(failure.Status, "failed", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(failure.Status, "error", StringComparison.OrdinalIgnoreCase)) continue;
            var label = $"{failure.ArtistName} — {failure.TrackTitle}".Trim(' ', '—');
            if (string.IsNullOrWhiteSpace(label)) label = "Unknown track";
            var reason = LogSanitizer.OneLine(failure.Error ?? string.Empty);
            if (reason.Length > 120) reason = reason[..117] + "...";
            items[failure.QueueUuid] = new GroupedToastSummaryBuilder.Item(
                label, reason, "/Activities?tab=downloads-content");
        }

        if (items.Count == 0) return null;
        var count = items.Count;
        return GroupedToastSummaryBuilder.Build(
            $"downloads:{workloadId}",
            "download-failures",
            $"{count} download{(count == 1 ? string.Empty : "s")} failed",
            "warning",
            items.Values);
    }
}
