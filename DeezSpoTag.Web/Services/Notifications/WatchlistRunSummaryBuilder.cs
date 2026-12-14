using System.Security.Cryptography;
using System.Text;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Services.Notifications;

public static class WatchlistRunSummaryBuilder
{
    public static GroupedToastSummaryBuilder.Summary? Build(
        string outcome,
        IReadOnlyList<WatchlistPlatformProgress> platforms,
        long queuedTracks,
        long artistsProcessed,
        long artistsSucceeded,
        long artistsFailed,
        IEnumerable<GroupedToastSummaryBuilder.Item>? details = null)
    {
        var items = new List<GroupedToastSummaryBuilder.Item>(details ?? []);
        var changed = 0;
        var newItems = 0;
        var checks = 0;
        var hasDetails = items.Count > 0;
        foreach (var platform in platforms ?? [])
        {
            changed += platform.Changed;
            newItems += platform.New;
            checks += platform.HeadsChecked;
            if (!hasDetails)
            {
                items.Add(new GroupedToastSummaryBuilder.Item(
                    platform.Label, platform.Summary, string.Empty));
            }
        }
        if (artistsProcessed > 0 && !hasDetails)
        {
            items.Add(new GroupedToastSummaryBuilder.Item(
                "Monitored artists",
                $"{artistsProcessed} processed · {artistsSucceeded} succeeded · {artistsFailed} failed",
                string.Empty));
        }
        if (queuedTracks > 0)
        {
            items.Add(new GroupedToastSummaryBuilder.Item("Queued tracks", $"{queuedTracks} queued", "/Activities?tab=downloads-content"));
        }
        if (items.Count == 0)
        {
            items.Add(new GroupedToastSummaryBuilder.Item("Watchlist", "No items checked", string.Empty));
        }

        var parts = new List<string> { $"{platforms?.Count ?? 0} sources" };
        if (checks > 0) parts.Add($"{checks} checked");
        if (changed > 0) parts.Add($"{changed} changed");
        if (newItems > 0) parts.Add($"{newItems} new");
        var status = outcome switch
        {
            "completed" => "finished",
            "cancelled" => "cancelled",
            _ => "failed"
        };
        var message = $"Watchlist run {status} — {string.Join(", ", parts)}";
        return GroupedToastSummaryBuilder.Build(
            ComputeIdentity(outcome, message, items), "watchlist-run", message,
            outcome == "completed" ? "info" : "warning", items);
    }

    /// <summary>
    /// The summary identity is derived from the run's content, never from timestamps:
    /// two runs with identical results produce the same identity, so the coordinator's
    /// last-summary check and the notification dedupe key (both built on this id) can
    /// suppress a repeated identical summary instead of announcing it again. A run
    /// whose results differ in any way gets a different identity and is announced.
    /// </summary>
    private static string ComputeIdentity(
        string outcome,
        string message,
        IReadOnlyList<GroupedToastSummaryBuilder.Item> items)
    {
        var content = new StringBuilder();
        content.Append(outcome).Append('\n').Append(message);
        foreach (var item in items)
        {
            content.Append('\n')
                .Append(item.Label.Trim()).Append('|')
                .Append(item.Detail?.Trim() ?? string.Empty).Append('|')
                .Append(item.Link?.Trim() ?? string.Empty);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString()));
        return $"watchlist:{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }
}
