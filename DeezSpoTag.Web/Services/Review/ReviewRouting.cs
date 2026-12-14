using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services.Review;

/// <summary>
/// The single route into the Review tab, shared by AutoTag flagging and
/// watchlist finalization: persist the review row in routing state, move the
/// audio into the review folder, then mark it pending. If the move fails the
/// row stays in routing state and the Review tab's reconciliation completes
/// or reports it — a crash can never strand the flag. Review is one system:
/// every path that marks a file for review ends here.
/// </summary>
public static class ReviewRouting
{
    public static ReviewStore.ReviewItem? RouteFlaggedFile(
        ReviewStore store,
        ReviewStore.ReviewItem item,
        string reviewRoot,
        string? downloadLocation,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            logger?.LogWarning("Review routing skipped: flagged item {ReviewItemId} has no original path.", item.Id);
            return null;
        }

        var sourcePath = Path.GetFullPath(item.OriginalPath);
        if (!File.Exists(sourcePath))
        {
            logger?.LogWarning(
                "Review routing skipped for {ReviewItemId}: flagged file no longer exists at {Path}.",
                item.Id,
                sourcePath);
            return null;
        }

        var destinationPath = AutoTagService.ResolveReviewDestinationPath(
            sourcePath,
            reviewRoot,
            downloadLocation ?? string.Empty);
        item.ReviewPath = destinationPath;
        item.Status = ReviewStore.StatusRouting;
        if (string.IsNullOrWhiteSpace(item.Id))
        {
            item.Id = Guid.NewGuid().ToString("N");
        }

        var persisted = store.UpsertFlagged(item);
        try
        {
            var directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Move(sourcePath, destinationPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "Review routing for {ReviewItemId} persisted but moving {SourcePath} to {DestinationPath} failed; the row stays in routing state for reconciliation.",
                persisted.Id,
                sourcePath,
                destinationPath);
            return persisted;
        }

        store.MarkPending(persisted.Id);
        return persisted;
    }
}
