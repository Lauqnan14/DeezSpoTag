using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services.Review;

/// <summary>
/// The single route into the Review tab, shared by AutoTag flagging and
/// watchlist finalization: persist the review row in routing state, move the
/// flagged audio — together with the files that belong to it — into the review
/// folder, then mark it pending. If the move is interrupted the row stays in
/// routing state carrying the recorded <see cref="ReviewMovePlan"/> and the
/// Review tab's reconciliation completes exactly that plan, so a crash can
/// never strand half a bundle. Review is one system: every path that marks a
/// file for review ends here.
///
/// Bundle rules (decided from the actual folder contents, not from which run
/// flagged the file):
/// <list type="bullet">
/// <item>The flagged audio is the artist's only audio and nothing unrelated
/// sits in the artist folder: the whole artist tree moves, artist artwork
/// included.</item>
/// <item>The flagged audio is the album's only audio: the whole album folder
/// moves; artist artwork stays with the remaining releases and is copied into
/// Review.</item>
/// <item>Otherwise the album structure is recreated in Review, only the
/// flagged audio and its same-stem sidecars move, and shared album/artist
/// artwork is copied (the originals stay with the tracks that remain).</item>
/// </list>
/// Left-behind files always stay where they are. Download enrichment is not
/// involved in sidecars — only files already on disk are ever moved or copied.
/// </summary>
public static class ReviewRouting
{
    private static readonly HashSet<string> ArtworkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    };

    private static readonly HashSet<string> ArtworkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cover", "folder", "front", "album", "albumart", "artwork"
    };

    private static readonly Regex DiscDirectoryPattern = new(
        @"^(disc|cd|disk)[\s\-_.]*\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions PlanJsonOptions = new();

    /// <summary>Temporary path suffix used while a transfer is being staged and verified.</summary>
    private const string PartialTransferSuffix = ".deezspotag-review-partial";

    /// <summary>Clock-skew/filesystem timestamp tolerance when verifying recorded identities.</summary>
    private const double IdentityTimestampEpsilonSeconds = 2.0;

    private static string? ComputeSha256(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Verifies a file against the identity recorded for it. A recorded content
    /// digest is authoritative (plus the recorded length); plans without a digest
    /// fall back to the older length+timestamp check. False without evidence.
    /// </summary>
    private static bool FileMatchesIdentity(string path, ReviewFileOperation operation)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            if (operation.ExpectedLengthBytes.HasValue && info.Length != operation.ExpectedLengthBytes.Value)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(operation.ContentSha256))
            {
                var actual = ComputeSha256(path);
                return actual != null
                    && string.Equals(actual, operation.ContentSha256, StringComparison.OrdinalIgnoreCase);
            }

            if (!operation.ExpectedLengthBytes.HasValue || !operation.ExpectedLastModifiedUtc.HasValue)
            {
                return false;
            }

            return Math.Abs((info.LastWriteTimeUtc - operation.ExpectedLastModifiedUtc.Value).TotalSeconds)
                <= IdentityTimestampEpsilonSeconds;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool HasIdentity(ReviewFileOperation operation)
        => !string.IsNullOrWhiteSpace(operation.ContentSha256)
           || (operation.ExpectedLengthBytes.HasValue && operation.ExpectedLastModifiedUtc.HasValue);

    /// <summary>One recorded file operation of a bundle move.</summary>
    public sealed class ReviewFileOperation
    {
        public string SourcePath { get; set; } = string.Empty;
        public string DestinationPath { get; set; } = string.Empty;

        /// <summary><c>move</c> or <c>copy</c>.</summary>
        public string Operation { get; set; } = "move";

        /// <summary><c>audio</c>, <c>sidecar</c>, <c>album-artwork</c>, <c>artist-artwork</c> or <c>album-file</c>.</summary>
        public string Kind { get; set; } = string.Empty;

        /// <summary>
        /// Identity of the source file recorded when the plan was built. Transfers
        /// preserve it at the destination, so staging and recovery verify content
        /// against this instead of trusting existence. Null on legacy plans.
        /// </summary>
        public long? ExpectedLengthBytes { get; set; }

        public DateTime? ExpectedLastModifiedUtc { get; set; }

        /// <summary>Hex SHA-256 of the source content, recorded when the plan was built.</summary>
        public string ContentSha256 { get; set; } = string.Empty;

        /// <summary>Plan-owned temporary path used to stage and verify a transfer before publication.</summary>
        public string TemporaryPath { get; set; } = string.Empty;

        /// <summary>Plan-owned path a move's source entry is renamed to before verification and deletion.</summary>
        public string RetirementPath { get; set; } = string.Empty;

        /// <summary>
        /// Plan-owned marker created immediately before the staged transfer is
        /// published to <see cref="DestinationPath"/>. A crash after publication
        /// leaves the marker beside the destination, proving this plan (not a
        /// foreign file that happens to share the content digest) published it.
        /// Empty on legacy plans recorded before markers existed.
        /// </summary>
        public string PublicationMarkerPath { get; set; } = string.Empty;
    }

    /// <summary>
    /// The full recorded bundle: every file to move/copy plus the source
    /// directories that may be removed once they are empty. Persisted on the
    /// review row (see <see cref="ReviewStore.ReviewItem.MovePlanJson"/>) before
    /// the first file moves, and replayed verbatim by reconciliation.
    /// </summary>
    public sealed class ReviewMovePlan
    {
        public List<ReviewFileOperation> Operations { get; set; } = [];
        public List<string> CleanupDirectories { get; set; } = [];
    }

    private sealed record PlannedEntry(string SourcePath, string Operation, string Kind, string PreferredPath, string PreferredDirectory);

    public static ReviewStore.ReviewItem? RouteFlaggedFile(
        ReviewStore? store,
        ReviewStore.ReviewItem item,
        string reviewRoot,
        string? downloadLocation,
        ILogger? logger = null,
        IReadOnlyList<string?>? sourceRoots = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            logger?.LogWarning("Review routing skipped: flagged item {ReviewItemId} has no original path.", item.Id);
            return null;
        }

        if (string.IsNullOrWhiteSpace(reviewRoot))
        {
            logger?.LogWarning("Review routing skipped for {ReviewItemId}: no review root is configured.", item.Id);
            return null;
        }

        var sourcePath = Path.GetFullPath(item.OriginalPath);

        // Replay of the same flag: an open row already records the plan for
        // this source, so resume exactly that plan instead of re-planning
        // against files that already moved (or suffixing a pending row).
        if (store != null)
        {
            var replay = store.FindOpenPlanByOriginalPath(sourcePath);
            if (replay != null && DeserializeMovePlan(replay.MovePlanJson) is { } savedPlan)
            {
                item.OriginalPath = sourcePath;
                item.ReviewPath = replay.ReviewPath;
                item.Status = ReviewStore.StatusRouting;
                item.MovePlanJson = replay.MovePlanJson;
                var persistedReplay = store.UpsertFlagged(item);
                return FinishRouting(persistedReplay, savedPlan, store, logger);
            }

            if (!File.Exists(sourcePath))
            {
                // Already routed earlier and completed: the pending row for this
                // source is the flag, there is nothing new to move.
                var alreadyRouted = store.ListPending()
                    .FirstOrDefault(existing => existing.OriginalPath != null
                        && string.Equals(Path.GetFullPath(existing.OriginalPath), sourcePath, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.Status, ReviewStore.StatusPending, StringComparison.OrdinalIgnoreCase));
                if (alreadyRouted != null)
                {
                    return alreadyRouted;
                }
            }
        }

        if (!File.Exists(sourcePath))
        {
            logger?.LogWarning(
                "Review routing skipped for {ReviewItemId}: flagged file no longer exists at {Path}.",
                item.Id,
                sourcePath);
            return null;
        }

        if (store == null)
        {
            var plan = BuildMovePlan(item, sourcePath, reviewRoot, downloadLocation, sourceRoots);
            var audioOp = plan.Operations.FirstOrDefault(entry => entry.Kind == "audio") ?? plan.Operations.FirstOrDefault();
            if (audioOp == null)
            {
                return null;
            }

            item.OriginalPath = sourcePath;
            item.ReviewPath = audioOp.DestinationPath;
            item.Status = ReviewStore.StatusRouting;
            item.MovePlanJson = SerializeMovePlan(plan);
            if (ExecuteMovePlan(plan, logger))
            {
                item.Status = ReviewStore.StatusPending;
            }

            return item;
        }

        // Atomic destination reservation: build the plan, then let the store
        // claim every destination and save the row in one transaction. If
        // another row won a destination in the meantime, re-plan the whole
        // group with that destination reserved so the group gets a new suffix.
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in store.GetRoutingReservedDestinations(sourcePath))
        {
            reserved.Add(existing);
        }

        ReviewStore.ReviewItem? persisted = null;
        ReviewMovePlan? committedPlan = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            // A concurrent flag for the same source may have finished routing
            // it while this caller was re-planning after a conflict: the
            // pending row is the flag, there is nothing new to move.
            if (!File.Exists(sourcePath))
            {
                var alreadyRouted = store.ListPending()
                    .FirstOrDefault(existing => existing.OriginalPath != null
                        && string.Equals(Path.GetFullPath(existing.OriginalPath), sourcePath, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing.Status, ReviewStore.StatusPending, StringComparison.OrdinalIgnoreCase));
                if (alreadyRouted != null)
                {
                    return alreadyRouted;
                }
            }

            var plan = BuildMovePlan(item, sourcePath, reviewRoot, downloadLocation, sourceRoots, reserved);
            var audio = plan.Operations.FirstOrDefault(entry => entry.Kind == "audio") ?? plan.Operations.FirstOrDefault();
            if (audio == null)
            {
                logger?.LogWarning("Review routing skipped for {ReviewItemId}: no audio operation could be planned for {Path}.", item.Id, sourcePath);
                return null;
            }

            item.OriginalPath = sourcePath;
            item.ReviewPath = audio.DestinationPath;
            item.Status = ReviewStore.StatusRouting;
            item.MovePlanJson = SerializeMovePlan(plan);
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                item.Id = Guid.NewGuid().ToString("N");
            }

            var result = store.TrySaveReviewRoute(item, plan);
            if (result.ReplayItem != null)
            {
                // A concurrent flag for the same source owns routing (its plan
                // and reservations were committed in the winner's transaction).
                // Do not execute the same plan twice concurrently and do not
                // reserve a second destination for one physical file: return
                // the owning row; its execution or reconciliation finishes it.
                return result.ReplayItem;
            }

            if (result.Reserved)
            {
                persisted = result.Item;
                committedPlan = plan;
                item = persisted!;
                break;
            }

            foreach (var conflict in result.Conflicts)
            {
                reserved.Add(conflict);
            }
        }

        if (persisted == null || committedPlan == null)
        {
            logger?.LogWarning(
                "Review routing for {SourcePath} could not reserve a destination after repeated conflicts; leaving the source untouched.",
                sourcePath);
            return null;
        }

        return FinishRouting(persisted, committedPlan, store, logger);
    }

    private static ReviewStore.ReviewItem FinishRouting(
        ReviewStore.ReviewItem persisted,
        ReviewMovePlan plan,
        ReviewStore store,
        ILogger? logger)
    {
        // Never execute a recorded plan whose destinations are claimed by
        // another row (for example a migration loser): the row stays in
        // routing state, unresolved, and no file is touched.
        if (!store.HasExclusiveClaimForPlan(persisted.Id, plan))
        {
            logger?.LogWarning(
                "Review routing for {ReviewItemId} is blocked: its planned destinations are claimed by another row; leaving every file untouched.",
                persisted.Id);
            return persisted;
        }

        var moved = ExecuteMovePlan(plan, logger) || PlanCompleted(plan, logger);
        if (moved)
        {
            ClearPublicationMarkers(plan, logger);
            try
            {
                if (string.Equals(persisted.Status, ReviewStore.StatusRouting, StringComparison.OrdinalIgnoreCase))
                {
                    if (store.MarkPending(persisted.Id))
                    {
                        persisted.Status = ReviewStore.StatusPending;
                    }
                }
                else
                {
                    persisted.Status = ReviewStore.StatusPending;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Review routing for {ReviewItemId} moved its bundle but could not be marked pending; reconciliation will finish it.", persisted.Id);
            }
        }
        else
        {
            logger?.LogWarning(
                "Review routing for {ReviewItemId} persisted but its bundle move is incomplete; the row stays in routing state for reconciliation.",
                persisted.Id);
        }

        return persisted;
    }

    /// <summary>
    /// The longest candidate root containing <paramref name="sourcePath"/>, or
    /// null when no root contains it (the caller then falls back to hierarchy
    /// inference). Roots are resolved through the download path resolver first.
    /// </summary>
    public static string? ResolveSourceRoot(string sourcePath, IEnumerable<string?>? candidateRoots)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || candidateRoots == null)
        {
            return null;
        }

        var sourceFull = Path.GetFullPath(sourcePath);
        string? best = null;
        foreach (var candidate in candidateRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string rootFull;
            try
            {
                rootFull = Path.GetFullPath(DownloadPathResolver.ResolveIoPath(candidate.Trim()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }

            if (!ReviewFileOperations.IsPathUnderRoot(sourceFull, rootFull))
            {
                continue;
            }

            if (best == null || rootFull.Length > best.Length)
            {
                best = rootFull;
            }
        }

        return best;
    }

    /// <summary>
    /// Builds the bundle plan for flagging <paramref name="sourcePath"/> into
    /// <paramref name="reviewRoot"/>. Destinations are reserved against both the
    /// review folder's current contents and the plan itself, so planning never
    /// overwrites anything; the flagged audio's sidecars follow the audio's
    /// final (possibly suffixed) stem.
    /// </summary>
    public static ReviewMovePlan BuildMovePlan(
        ReviewStore.ReviewItem item,
        string sourcePath,
        string reviewRoot,
        string? downloadLocation,
        IReadOnlyList<string?>? sourceRoots = null,
        IReadOnlySet<string>? inFlightReserved = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var sourceFull = Path.GetFullPath(sourcePath);
        var reviewRootFull = Path.GetFullPath(reviewRoot);
        var sourceDir = Path.GetDirectoryName(sourceFull) ?? reviewRootFull;
        var audioFileName = Path.GetFileName(sourceFull);

        var candidates = new List<string?>();
        if (sourceRoots != null)
        {
            candidates.AddRange(sourceRoots);
        }

        candidates.Add(downloadLocation);
        var pickedRoot = ResolveSourceRoot(sourceFull, candidates);
        // Whole-artist/whole-album moves require a known library root: an
        // inferred hierarchy is a guess, so those cases fall back to the
        // recreate path (audio + sidecars only, artwork copied).
        var hierarchyKnown = pickedRoot != null;

        string? artistDir;
        string? albumDir;
        string hierarchyRoot;
        bool flatUnderRoot;
        string destAudioDir;

        if (pickedRoot != null)
        {
            hierarchyRoot = pickedRoot;
            var relativeDir = Path.GetDirectoryName(Path.GetRelativePath(pickedRoot, sourceFull)) ?? string.Empty;
            var segments = SplitSegments(relativeDir);
            if (segments.Length == 0)
            {
                flatUnderRoot = true;
                artistDir = pickedRoot;
                albumDir = pickedRoot;
                destAudioDir = MetadataDestinationDirectory(item, reviewRootFull);
            }
            else if (segments.Length == 1)
            {
                flatUnderRoot = false;
                artistDir = albumDir = Path.Join(pickedRoot, segments[0]);
                destAudioDir = DestinationDirectoryFor(reviewRootFull, hierarchyRoot, sourceDir);
            }
            else
            {
                flatUnderRoot = false;
                artistDir = Path.Join(pickedRoot, segments[0]);
                albumDir = Path.Join(pickedRoot, segments[0], segments[1]);
                destAudioDir = DestinationDirectoryFor(reviewRootFull, hierarchyRoot, sourceDir);
            }
        }
        else
        {
            // No known root contains the file. Assume the standard
            // Artist/Album[/Disc]/file layout and rebuild it under Review.
            var parent = Path.GetDirectoryName(sourceDir);
            if (parent == null)
            {
                flatUnderRoot = true;
                artistDir = albumDir = sourceDir;
                hierarchyRoot = sourceDir;
                destAudioDir = MetadataDestinationDirectory(item, reviewRootFull);
            }
            else if (IsDiscDirectoryName(Path.GetFileName(sourceDir)) && Path.GetDirectoryName(parent) != null)
            {
                flatUnderRoot = false;
                albumDir = parent;
                artistDir = Path.GetDirectoryName(parent)!;
                hierarchyRoot = Path.GetDirectoryName(artistDir) ?? artistDir;
                destAudioDir = DestinationDirectoryFor(reviewRootFull, hierarchyRoot, sourceDir);
            }
            else
            {
                flatUnderRoot = false;
                albumDir = sourceDir;
                artistDir = parent;
                hierarchyRoot = Path.GetDirectoryName(artistDir) ?? artistDir;
                destAudioDir = DestinationDirectoryFor(reviewRootFull, hierarchyRoot, sourceDir);
            }
        }

        var entries = new List<PlannedEntry>();
        var cleanupDirectories = new List<string>();

        string DestinationForHierarchyFile(string file)
            => DestinationDirectoryFor(reviewRootFull, hierarchyRoot, Path.GetDirectoryName(file) ?? hierarchyRoot)
               is var dir
               ? Path.Join(dir, Path.GetFileName(file))
               : Path.Join(reviewRootFull, Path.GetFileName(file));

        void AddWholeFolderEntries(string folderDir, string? artworkDir, string artworkKind)
        {
            foreach (var file in EnumerateFilesSafe(folderDir, recursive: true).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var kind = SamePath(file, sourceFull)
                    ? "audio"
                    : ReviewFileOperations.IsTrackSidecar(file, sourceFull)
                        ? "sidecar"
                        : string.Equals(Path.GetDirectoryName(file), artworkDir, StringComparison.OrdinalIgnoreCase)
                            && IsDirectoryArtworkFile(file)
                            ? artworkKind
                            : "album-file";
                entries.Add(new PlannedEntry(file, "move", kind, DestinationForHierarchyFile(file), Path.GetDirectoryName(DestinationForHierarchyFile(file)) ?? reviewRootFull));
            }
        }

        var albumListing = !flatUnderRoot && albumDir != null
            ? ListTree(albumDir, recursive: true)
            : null;
        var artistListing = !flatUnderRoot && artistDir != null
            ? ListTree(artistDir, recursive: true)
            : null;

        // A whole-folder move requires a complete, link-free inventory: an
        // unreadable or linked subtree means unseen content could sit inside,
        // so the ownership of the folder is not established.
        var albumFullyKnown = albumListing is { Complete: true, HasLinks: false };
        var artistFullyKnown = artistListing is { Complete: true, HasLinks: false };
        var albumAudioCount = albumListing?.Files.Count(IsAudioFile) ?? 0;
        var artistAudioCount = artistListing?.Files.Count(IsAudioFile) ?? 0;

        var onlyAudioInAlbum = !flatUnderRoot && albumAudioCount == 1;
        var onlyAudioForArtist = !flatUnderRoot && artistDir != null && artistAudioCount == 1;

        if (!flatUnderRoot
            && hierarchyKnown
            && artistDir != null
            && albumDir != null
            && !string.Equals(artistDir, albumDir, StringComparison.OrdinalIgnoreCase)
            && onlyAudioForArtist
            && artistFullyKnown
            && ArtistTreeHasNoUnrelatedFiles(artistListing!, artistDir, albumDir))
        {
            // The artist's only album is going: move the whole artist tree.
            AddWholeFolderEntries(artistDir, artistDir, "artist-artwork");
            cleanupDirectories.AddRange(EnumerateDirectoriesSafe(artistDir));
            cleanupDirectories.Add(artistDir);
        }
        else if (!flatUnderRoot
               && hierarchyKnown
               && albumDir != null
               && onlyAudioInAlbum
               && albumFullyKnown
               && !SamePath(albumDir, hierarchyRoot))
        {
            // The album's only audio is going: move the whole album folder.
            AddWholeFolderEntries(albumDir, albumDir, "album-artwork");
            cleanupDirectories.AddRange(EnumerateDirectoriesSafe(albumDir));
            cleanupDirectories.Add(albumDir);

            if (artistDir != null && !string.Equals(artistDir, albumDir, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var artwork in EnumerateFilesSafe(artistDir, recursive: false).Where(IsDirectoryArtworkFile))
                {
                    entries.Add(new PlannedEntry(artwork, "copy", "artist-artwork", DestinationForHierarchyFile(artwork), Path.GetDirectoryName(DestinationForHierarchyFile(artwork)) ?? reviewRootFull));
                }

                cleanupDirectories.Add(artistDir);
            }
        }
        else
        {
            // Recreate the structure: audio + own sidecars move, shared artwork copies.
            entries.Add(new PlannedEntry(sourceFull, "move", "audio", Path.Join(destAudioDir, audioFileName), destAudioDir));
            foreach (var sidecar in ReviewFileOperations.EnumerateTrackSidecars(sourceFull))
            {
                entries.Add(new PlannedEntry(sidecar, "move", "sidecar", Path.Join(destAudioDir, Path.GetFileName(sidecar)), destAudioDir));
            }

            if (!flatUnderRoot)
            {
                var movedSources = new HashSet<string>(entries.Select(entry => entry.SourcePath), StringComparer.OrdinalIgnoreCase);
                if (albumDir != null)
                {
                    foreach (var artwork in EnumerateFilesSafe(albumDir, recursive: false).Where(IsDirectoryArtworkFile))
                    {
                        if (movedSources.Contains(artwork))
                        {
                            continue;
                        }

                        var destination = DestinationForHierarchyFile(artwork);
                        entries.Add(new PlannedEntry(artwork, "copy", "album-artwork", destination, Path.GetDirectoryName(destination) ?? reviewRootFull));
                    }
                }

                if (sourceDir != albumDir)
                {
                    foreach (var artwork in EnumerateFilesSafe(sourceDir, recursive: false).Where(IsDirectoryArtworkFile))
                    {
                        if (movedSources.Contains(artwork))
                        {
                            continue;
                        }

                        var destination = DestinationForHierarchyFile(artwork);
                        entries.Add(new PlannedEntry(artwork, "copy", "album-artwork", destination, Path.GetDirectoryName(destination) ?? reviewRootFull));
                    }
                }

                if (artistDir != null && !string.Equals(artistDir, albumDir, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var artwork in EnumerateFilesSafe(artistDir, recursive: false).Where(IsDirectoryArtworkFile))
                    {
                        var destination = DestinationForHierarchyFile(artwork);
                        entries.Add(new PlannedEntry(artwork, "copy", "artist-artwork", destination, Path.GetDirectoryName(destination) ?? reviewRootFull));
                    }
                }
            }

            // Cleanup walks from the audio directory up to (not including) the
            // hierarchy root; directories are removed only when empty.
            for (var dir = sourceDir; dir != null && !string.Equals(dir, hierarchyRoot, StringComparison.OrdinalIgnoreCase); dir = Path.GetDirectoryName(dir))
            {
                cleanupDirectories.Add(dir);
            }
        }

        return new ReviewMovePlan
        {
            Operations = ReserveDestinations(entries, audioFileName, inFlightReserved, Guid.NewGuid().ToString("N")[..12]),
            CleanupDirectories = cleanupDirectories
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(path => path.Length)
                .ToList()
        };
    }

    /// <summary>
    /// Executes a recorded plan. Every transfer is staged as a copy at the
    /// plan's recorded temporary path, verified against the recorded content
    /// digest, published to the destination without overwriting, verified
    /// again there, and only then is a move's source removed. A retry resumes
    /// from the recorded temporary or final path; a source that is gone with
    /// no verified destination (including legacy plans without identity) is
    /// reported as unresolved and left untouched. Returns true only when every
    /// operation is satisfied; empty recorded directories are removed after
    /// the whole plan succeeded.
    /// </summary>
    public static bool ExecuteMovePlan(ReviewMovePlan plan, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var allDone = true;

        // Operations are recorded audio-first on purpose: the bundle stays
        // consistent, so the first failure stops the plan and leaves the
        // remainder untouched for the next reconciliation attempt.
        foreach (var operation in plan.Operations)
        {
            if (!ExecuteSingleOperation(operation, logger))
            {
                allDone = false;
                break;
            }
        }

        if (allDone)
        {
            // The whole plan published successfully: publication markers have
            // served their provenance purpose and are cleared. On a partial
            // failure they are retained so a retry can prove which
            // destinations this plan already published.
            ClearPublicationMarkers(plan, logger);

            foreach (var directory in plan.CleanupDirectories
                         .Where(dir => !string.IsNullOrWhiteSpace(dir))
                         .OrderByDescending(dir => dir.Length))
            {
                try
                {
                    if (Directory.Exists(directory)
                        && !Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        Directory.Delete(directory, recursive: false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogDebug(ex, "Review bundle cleanup could not remove empty directory {Directory}.", directory);
                }
            }
        }

        return allDone;
    }

    /// <summary>
    /// Removes every publication marker of a settled plan. Called when a plan
    /// succeeded (or was verified complete) so no marker files linger beside
    /// the moved files.
    /// </summary>
    public static void ClearPublicationMarkers(ReviewMovePlan plan, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var operation in plan.Operations)
        {
            TryDeleteOwnedArtifact(PublicationMarkerPathFor(operation), logger);
        }
    }

    private static string TemporaryPathFor(ReviewFileOperation operation)
        => !string.IsNullOrWhiteSpace(operation.TemporaryPath)
            ? operation.TemporaryPath
            : operation.DestinationPath + PartialTransferSuffix;

    private static string RetirementPathFor(ReviewFileOperation operation)
        => !string.IsNullOrWhiteSpace(operation.RetirementPath)
            ? operation.RetirementPath
            : operation.SourcePath + ".deezspotag-review-retiring";

    private static string PublicationMarkerPathFor(ReviewFileOperation operation)
        => !string.IsNullOrWhiteSpace(operation.PublicationMarkerPath)
            ? operation.PublicationMarkerPath
            : TemporaryPathFor(operation) + ".publishing";

    /// <summary>
    /// Creates this plan's publication marker exclusively. Existence of the
    /// marker (whose path carries the unguessable per-plan token) is the
    /// provenance record for a later resume; a marker left by an interrupted
    /// attempt is accepted as this plan's own.
    /// </summary>
    private static bool CreatePublicationMarker(ReviewFileOperation operation, ILogger? logger)
    {
        var markerPath = PublicationMarkerPathFor(operation);
        try
        {
            using var stream = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException) when (File.Exists(markerPath))
        {
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Review bundle could not create its publication marker {MarkerPath}; leaving the transfer unpublished.", markerPath);
            return false;
        }
    }

    /// <summary>
    /// True when every operation of the plan is verifiably complete: each
    /// destination matches its recorded identity, every moved source is gone,
    /// and no staged/retirement artifact remains. Used to settle a plan whose
    /// execution already succeeded before a crash (for example before the
    /// review row was marked pending/disregarded), where a retry would
    /// otherwise refuse the destination for lack of a publication marker.
    /// </summary>
    public static bool PlanCompleted(ReviewMovePlan plan, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var operation in plan.Operations)
        {
            if (!FileMatchesIdentity(operation.DestinationPath, operation))
            {
                return false;
            }

            if (!string.Equals(operation.Operation, "copy", StringComparison.OrdinalIgnoreCase)
                && File.Exists(operation.SourcePath))
            {
                return false;
            }

            if (File.Exists(TemporaryPathFor(operation)) || File.Exists(RetirementPathFor(operation)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="prefixPath"/> is a byte-for-byte prefix of
    /// <paramref name="fullPath"/>: exactly what an interrupted staging copy
    /// of that source leaves behind.
    /// </summary>
    private static bool IsPrefixOfFile(string prefixPath, string fullPath)
    {
        try
        {
            var prefixInfo = new FileInfo(prefixPath);
            var fullInfo = new FileInfo(fullPath);
            if (!prefixInfo.Exists || !fullInfo.Exists || prefixInfo.Length > fullInfo.Length)
            {
                return false;
            }

            using var prefix = new FileStream(prefixPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var full = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var prefixBuffer = new byte[81920];
            var fullBuffer = new byte[81920];
            while (true)
            {
                var read = prefix.Read(prefixBuffer, 0, prefixBuffer.Length);
                if (read == 0)
                {
                    return true;
                }

                var offset = 0;
                while (offset < read)
                {
                    var chunk = full.Read(fullBuffer, offset, read - offset);
                    if (chunk == 0)
                    {
                        return false;
                    }

                    offset += chunk;
                }

                if (!prefixBuffer.AsSpan(0, read).SequenceEqual(fullBuffer.AsSpan(0, read)))
                {
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Discards the plan's temporary file when it is provably this plan's own
    /// interrupted staging copy: the source still matches the recorded
    /// identity and the temporary file is a prefix of the source. Anything
    /// else at the temporary path is foreign and is left strictly untouched.
    /// </summary>
    private static bool DiscardPartialTempIfOwned(ReviewFileOperation operation, ILogger? logger)
    {
        var temporaryPath = TemporaryPathFor(operation);
        if (!File.Exists(temporaryPath) || !HasIdentity(operation))
        {
            return false;
        }

        if (FileMatchesIdentity(temporaryPath, operation))
        {
            // A complete staged copy, not a partial one.
            return false;
        }

        if (!File.Exists(operation.SourcePath)
            || !FileMatchesIdentity(operation.SourcePath, operation)
            || !IsPrefixOfFile(temporaryPath, operation.SourcePath))
        {
            return false;
        }

        logger?.LogInformation(
            "Review bundle discarding interrupted staging copy {TemporaryPath} for {SourcePath}; restaging from the verified source.",
            temporaryPath,
            operation.SourcePath);
        TryDeleteOwnedArtifact(temporaryPath, logger);
        return !File.Exists(temporaryPath);
    }

    /// <summary>Removes an artifact this plan created and verified (never called for unknown files).</summary>
    private static void TryDeleteOwnedArtifact(string path, ILogger? logger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "Could not remove review bundle artifact {Path}.", path);
        }
    }

    /// <summary>
    /// Stages a copy at the recorded temporary path with exclusive creation:
    /// an existing file at that path is never overwritten. Returns false when
    /// the path is already occupied (or cannot be created).
    /// </summary>
    private static bool StageCopyExclusive(string source, string temporaryPath)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        FileStream output;
        try
        {
            output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            return false;
        }

        using (output)
        {
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }

        return true;
    }

    private static bool PublishStaged(ReviewFileOperation operation, string temporaryPath, string destination, ILogger? logger)
    {
        if (File.Exists(destination))
        {
            // Only a destination this plan published itself (its marker is
            // present) may be accepted here; identical content alone does not
            // prove provenance.
            if (File.Exists(PublicationMarkerPathFor(operation))
                && HasIdentity(operation)
                && FileMatchesIdentity(destination, operation))
            {
                TryDeleteOwnedArtifact(temporaryPath, logger);
                return true;
            }

            logger?.LogWarning(
                "Review bundle {Operation} for {SourcePath} cannot publish to {DestinationPath}: an unrelated file took the destination; the verified temporary transfer is kept for inspection.",
                operation.Operation,
                operation.SourcePath,
                destination);
            return false;
        }

        // Record provenance before the destination becomes visible: a crash
        // after the move below leaves both the destination and this marker,
        // so a resume can tell this plan's publication from a foreign file.
        if (!CreatePublicationMarker(operation, logger))
        {
            return false;
        }

        try
        {
            File.Move(temporaryPath, destination);
            return true;
        }
        catch (IOException) when (File.Exists(destination))
        {
            if (HasIdentity(operation) && FileMatchesIdentity(destination, operation))
            {
                TryDeleteOwnedArtifact(temporaryPath, logger);
                return true;
            }

            logger?.LogWarning(
                "Review bundle {Operation} for {SourcePath} cannot publish to {DestinationPath}: an unrelated file appeared there; the verified temporary transfer is kept.",
                operation.Operation,
                operation.SourcePath,
                destination);
            return false;
        }
    }

    /// <summary>
    /// Retires a move's source after the destination verified. The exact source
    /// entry is taken with a recorded same-directory rename, verified, and only
    /// then deleted. If the entry turns out to be a replacement (different
    /// content), it is restored to the source path without overwriting anything.
    /// </summary>
    private static bool RetireSource(ReviewFileOperation operation, ILogger? logger)
    {
        var source = operation.SourcePath;
        var retirePath = RetirementPathFor(operation);
        var hasIdentity = HasIdentity(operation);

        bool VerifiedAt(string path)
            => !hasIdentity || FileMatchesIdentity(path, operation);

        if (File.Exists(retirePath))
        {
            // A leftover from an interrupted retirement of this plan.
            if (!VerifiedAt(retirePath))
            {
                logger?.LogWarning(
                    "Review bundle retirement path {RetirementPath} holds unrelated content; leaving it and {SourcePath} untouched.",
                    retirePath,
                    source);
                return false;
            }

            if (!File.Exists(source))
            {
                TryDeleteOwnedArtifact(retirePath, logger);
                return true;
            }

            TryDeleteOwnedArtifact(retirePath, logger);
        }

        if (!File.Exists(source))
        {
            return true;
        }

        try
        {
            File.Move(source, retirePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(source))
            {
                // The source vanished concurrently; the verified destination already exists.
                return true;
            }

            logger?.LogWarning(ex, "Review bundle could not take ownership of source entry {SourcePath}; leaving it untouched.", source);
            return false;
        }

        if (VerifiedAt(retirePath))
        {
            File.Delete(retirePath);
            return true;
        }

        // The entry at the source path was replaced after planning: put the
        // replacement back where it was instead of deleting it.
        try
        {
            if (!File.Exists(source))
            {
                File.Move(retirePath, source);
            }
            else
            {
                logger?.LogWarning(
                    "Review bundle replacement source could not be restored because {SourcePath} is occupied; it is preserved at {RetirementPath}.",
                    source,
                    retirePath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Review bundle replacement source is preserved at {RetirementPath}.", retirePath);
        }

        logger?.LogWarning(
            "Review bundle source {SourcePath} changed after planning; the verified destination was published and the replacement source was left in place.",
            source);
        return false;
    }

    /// <summary>
    /// Executes one recorded operation. False when it failed or is unverifiable;
    /// the plan stops at the first failure. The source of a move stays at the
    /// source path until the destination verifies, is then taken over by a
    /// recorded rename, verified again, and only then deleted; copies keep
    /// their source. A mismatched pre-existing temporary file is foreign and is
    /// never overwritten or removed.
    /// </summary>
    private static bool ExecuteSingleOperation(ReviewFileOperation operation, ILogger? logger)
    {
        try
        {
            var destination = operation.DestinationPath;
            var source = operation.SourcePath;
            var temporaryPath = TemporaryPathFor(operation);
            var isCopy = string.Equals(operation.Operation, "copy", StringComparison.OrdinalIgnoreCase);
            var hasIdentity = HasIdentity(operation);

            bool FinishAfterPublish()
            {
                if (hasIdentity && !FileMatchesIdentity(destination, operation))
                {
                    logger?.LogWarning(
                        "Review bundle {Operation} for {SourcePath} did not verify at {DestinationPath}; leaving the source in place.",
                        operation.Operation,
                        source,
                        destination);
                    return false;
                }

                // The marker is retained until the whole plan succeeds (see
                // ExecuteMovePlan): if a later operation fails, a retry must
                // still be able to prove this plan published this destination.
                return isCopy || RetireSource(operation, logger);
            }

            // Already published?
            if (File.Exists(destination))
            {
                if (!hasIdentity || !FileMatchesIdentity(destination, operation))
                {
                    logger?.LogWarning(
                        "Review bundle {Operation} for {SourcePath} cannot publish to {DestinationPath}: the destination exists with different content and is left untouched.",
                        operation.Operation,
                        source,
                        destination);
                    return false;
                }

                // Content identity proves the bytes, not who published them.
                // Plans recorded with a marker path must show this plan's own
                // marker; legacy plans (no marker path recorded) keep the
                // older digest-only acceptance.
                if (!string.IsNullOrWhiteSpace(operation.PublicationMarkerPath)
                    && !File.Exists(PublicationMarkerPathFor(operation)))
                {
                    logger?.LogWarning(
                        "Review bundle {Operation} for {SourcePath} cannot accept {DestinationPath}: it matches the recorded content but carries no publication marker from this plan; leaving it and the source untouched.",
                        operation.Operation,
                        source,
                        destination);
                    return false;
                }

                return FinishAfterPublish();
            }

            // A staged transfer recorded by this plan can still publish, but only
            // when it verifies against the recorded identity. A partial copy
            // left by an interrupted staging attempt (a prefix of the still
            // verified source) is discarded and restaged; anything else at the
            // recorded temporary path is foreign and left strictly untouched.
            if (File.Exists(temporaryPath) && !DiscardPartialTempIfOwned(operation, logger))
            {
                if (!hasIdentity || !FileMatchesIdentity(temporaryPath, operation))
                {
                    logger?.LogWarning(
                        "Review bundle temporary file {TemporaryPath} for {SourcePath} does not match the recorded identity; leaving it and the source untouched.",
                        temporaryPath,
                        source);
                    return false;
                }

                return PublishStaged(operation, temporaryPath, destination, logger) && FinishAfterPublish();
            }

            if (!File.Exists(source))
            {
                logger?.LogWarning(
                    "Review bundle {Operation} for {SourcePath} is unresolved: the source is gone and {DestinationPath} does not match the recorded identity.",
                    operation.Operation,
                    source,
                    destination);
                return false;
            }

            var destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (!string.IsNullOrWhiteSpace(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            if (!StageCopyExclusive(source, temporaryPath))
            {
                logger?.LogWarning(
                    "Review bundle could not stage {SourcePath} at the recorded temporary path {TemporaryPath} (already occupied); leaving it untouched.",
                    source,
                    temporaryPath);
                return false;
            }

            if (hasIdentity && !FileMatchesIdentity(temporaryPath, operation))
            {
                // Staging was created by this attempt and failed verification:
                // remove our own artifact and leave source/destination untouched.
                logger?.LogWarning(
                    "Review bundle {Operation} for {SourcePath} did not produce the recorded identity at the temporary path; source and destination remain untouched.",
                    operation.Operation,
                    source);
                TryDeleteOwnedArtifact(temporaryPath, logger);
                return false;
            }

            return PublishStaged(operation, temporaryPath, destination, logger) && FinishAfterPublish();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "Review bundle {Operation} failed for {SourcePath} -> {DestinationPath}; the routing row stays in routing state for reconciliation.",
                operation.Operation,
                operation.SourcePath,
                operation.DestinationPath);
            return false;
        }
    }

    /// <summary>
    /// Reverses already-completed move operations of a plan (staged files back
    /// to their sources), used when a group must be rolled back before
    /// admission. Returns true when every operation is back at its source (or
    /// never left it); untouched foreign files are never moved.
    /// </summary>
    public static bool TryRollbackPlan(ReviewMovePlan plan, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var ok = true;
        for (var i = plan.Operations.Count - 1; i >= 0; i--)
        {
            var operation = plan.Operations[i];
            if (string.Equals(operation.Operation, "copy", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var source = operation.SourcePath;
                var destination = operation.DestinationPath;
                var temporaryPath = TemporaryPathFor(operation);
                var retirementPath = RetirementPathFor(operation);
                var hasIdentity = HasIdentity(operation);

                void CleanupVerifiedArtifact(string artifactPath)
                {
                    if (!File.Exists(artifactPath))
                    {
                        return;
                    }

                    if (!hasIdentity || FileMatchesIdentity(artifactPath, operation))
                    {
                        TryDeleteOwnedArtifact(artifactPath, logger);
                    }
                    else
                    {
                        ok = false;
                    }
                }

                if (File.Exists(source))
                {
                    // An interrupted staging copy is this plan's own artifact:
                    // discard it so rollback is not stuck on it forever.
                    DiscardPartialTempIfOwned(operation, logger);
                    CleanupVerifiedArtifact(temporaryPath);

                    if (File.Exists(destination))
                    {
                        if (!hasIdentity || !FileMatchesIdentity(destination, operation))
                        {
                            ok = false;
                        }
                        else if (FileMatchesIdentity(source, operation))
                        {
                            // The original entry is still at the source path (or
                            // an identical copy is): the verified duplicate at
                            // the destination is this plan's artifact.
                            TryDeleteOwnedArtifact(destination, logger);
                        }
                        else
                        {
                            // The source path now holds a replacement. Preserve the
                            // verified original at the recorded retirement path
                            // instead of orphaning it at the destination.
                            if (!File.Exists(retirementPath))
                            {
                                File.Move(destination, retirementPath);
                            }
                            else if (FileMatchesIdentity(retirementPath, operation))
                            {
                                File.Delete(destination);
                            }

                            ok = false;
                        }
                    }

                    if (FileMatchesIdentity(source, operation))
                    {
                        CleanupVerifiedArtifact(retirementPath);
                    }
                    else if (File.Exists(retirementPath) && !FileMatchesIdentity(retirementPath, operation))
                    {
                        ok = false;
                    }

                    continue;
                }

                void EnsureSourceDirectory()
                {
                    var directory = Path.GetDirectoryName(Path.GetFullPath(source));
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                }

                if (File.Exists(destination)
                    && hasIdentity
                    && FileMatchesIdentity(destination, operation))
                {
                    EnsureSourceDirectory();
                    File.Move(destination, source);
                    CleanupVerifiedArtifact(temporaryPath);
                    CleanupVerifiedArtifact(retirementPath);
                    continue;
                }

                if (File.Exists(temporaryPath)
                    && hasIdentity
                    && FileMatchesIdentity(temporaryPath, operation))
                {
                    EnsureSourceDirectory();
                    File.Move(temporaryPath, source);
                    CleanupVerifiedArtifact(retirementPath);
                    continue;
                }

                if (File.Exists(retirementPath)
                    && hasIdentity
                    && FileMatchesIdentity(retirementPath, operation))
                {
                    EnsureSourceDirectory();
                    File.Move(retirementPath, source);
                    CleanupVerifiedArtifact(temporaryPath);
                    continue;
                }

                // The source entry is gone and no verified artifact could be
                // restored to it: leave everything untouched and unresolved.
                ok = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Review bundle rollback failed for {SourcePath}.", operation.SourcePath);
                ok = false;
            }
        }

        // Rolled-back operations no longer sit at their destinations, so their
        // publication markers are settled too.
        foreach (var operation in plan.Operations)
        {
            if (!File.Exists(operation.DestinationPath))
            {
                TryDeleteOwnedArtifact(PublicationMarkerPathFor(operation), logger);
            }
        }

        return ok;
    }

    /// <summary>
    /// Builds a verified relocation plan for one track group (audio + its
    /// unambiguous existing sidecars) into <paramref name="destinationDirectory"/>.
    /// The audio and every sidecar share one suffix decision against existing
    /// destination files, so a collision never splits the pair. Used for
    /// durable Return staging and Disregard plans. With
    /// <paramref name="includeLegacyReport"/>, a sibling <c>.review.txt</c>
    /// legacy report rides along as a recorded operation under the same
    /// suffix decision, so it can never be paired independently of its audio.
    /// </summary>
    public static ReviewMovePlan BuildTrackRelocationPlan(
        string sourceAudioPath,
        string destinationDirectory,
        string? destinationAudioStem = null,
        ILogger? logger = null,
        bool includeLegacyReport = false)
    {
        var plan = new ReviewMovePlan();
        var sourceFull = Path.GetFullPath(sourceAudioPath);
        var audioFileName = Path.GetFileName(sourceFull);
        var stem = string.IsNullOrWhiteSpace(destinationAudioStem)
            ? Path.GetFileNameWithoutExtension(sourceFull)
            : destinationAudioStem;
        var extension = Path.GetExtension(sourceFull);
        var sidecars = ReviewFileOperations.EnumerateTrackSidecars(sourceFull);
        var destDir = Path.GetFullPath(destinationDirectory);
        var planToken = Guid.NewGuid().ToString("N")[..12];
        string? reportSource = null;
        if (includeLegacyReport)
        {
            var candidate = Path.ChangeExtension(sourceFull, ".review.txt");
            if (!string.Equals(candidate, sourceFull, StringComparison.OrdinalIgnoreCase)
                && File.Exists(candidate))
            {
                reportSource = candidate;
            }
        }

        for (var suffixIndex = 0; suffixIndex < 1000; suffixIndex++)
        {
            var suffix = suffixIndex == 0 ? string.Empty : $" ({suffixIndex})";
            var audioDestination = Path.Join(destDir, stem + suffix + extension);
            if (File.Exists(audioDestination))
            {
                continue;
            }

            var sidecarDestinations = new List<(string Source, string Destination)>();
            var fit = true;
            foreach (var sidecar in sidecars)
            {
                var remainder = ReviewFileOperations.GetSidecarRemainder(sidecar, audioFileName);
                var destination = Path.Join(destDir, stem + suffix + remainder);
                if (File.Exists(destination))
                {
                    fit = false;
                    break;
                }

                sidecarDestinations.Add((sidecar, destination));
            }

            string? reportDestination = null;
            if (fit && reportSource != null)
            {
                reportDestination = Path.Join(destDir, stem + suffix + ".review.txt");
                if (File.Exists(reportDestination))
                {
                    fit = false;
                }
            }

            if (!fit)
            {
                continue;
            }

            void AddEntry(string entrySource, string entryDestination, string kind)
            {
                var (length, modified, sha256) = CaptureSourceIdentity(entrySource);
                var destinationFull = Path.GetFullPath(entryDestination);
                var temporaryPath = destinationFull + "." + planToken + PartialTransferSuffix;
                plan.Operations.Add(new ReviewFileOperation
                {
                    SourcePath = Path.GetFullPath(entrySource),
                    DestinationPath = destinationFull,
                    TemporaryPath = temporaryPath,
                    PublicationMarkerPath = temporaryPath + ".publishing",
                    RetirementPath = Path.GetFullPath(entrySource) + "." + planToken + ".retiring",
                    Operation = "move",
                    Kind = kind,
                    ExpectedLengthBytes = length,
                    ExpectedLastModifiedUtc = modified,
                    ContentSha256 = sha256
                });
            }

            AddEntry(sourceFull, audioDestination, "audio");
            foreach (var (sidecarSource, sidecarDestination) in sidecarDestinations)
            {
                AddEntry(sidecarSource, sidecarDestination, "sidecar");
            }

            if (reportSource != null && reportDestination != null)
            {
                AddEntry(reportSource, reportDestination, "report");
            }

            return plan;
        }

        logger?.LogWarning(
            "Could not reserve relocation destinations for {SourcePath} under {DestinationDirectory}.",
            sourceAudioPath,
            destinationDirectory);
        return plan;
    }

    /// <summary>Executes the plan recorded on a review item. False when no (readable) plan exists or the bundle is incomplete.</summary>
    public static bool ExecuteMovePlan(ReviewStore.ReviewItem item, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var plan = DeserializeMovePlan(item.MovePlanJson);
        if (plan == null)
        {
            logger?.LogWarning("Review item {ReviewItemId} has no readable move plan; its bundle cannot be completed from the record.", item.Id);
            return false;
        }

        return ExecuteMovePlan(plan, logger);
    }

    public static string SerializeMovePlan(ReviewMovePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return JsonSerializer.Serialize(plan, PlanJsonOptions);
    }

    public static ReviewMovePlan? DeserializeMovePlan(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ReviewMovePlan>(json, PlanJsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static List<ReviewFileOperation> ReserveDestinations(
        List<PlannedEntry> entries,
        string audioFileName,
        IReadOnlySet<string>? inFlightReserved,
        string planToken)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (inFlightReserved != null)
        {
            foreach (var path in inFlightReserved)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    reserved.Add(path);
                }
            }
        }

        var operations = new List<ReviewFileOperation>();

        bool IsOccupied(string path) => reserved.Contains(path) || File.Exists(path);

        string ReserveIndividual(string preferred, bool skipIfOccupied)
        {
            if (!IsOccupied(preferred))
            {
                reserved.Add(preferred);
                return preferred;
            }

            if (skipIfOccupied)
            {
                return string.Empty;
            }

            var directory = Path.GetDirectoryName(preferred) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(preferred);
            var extension = Path.GetExtension(preferred);
            for (var i = 1; i < 1000; i++)
            {
                var candidate = Path.Join(directory, $"{stem} ({i}){extension}");
                if (!IsOccupied(candidate))
                {
                    reserved.Add(candidate);
                    return candidate;
                }
            }

            var fallback = Path.Join(directory, $"{stem} ({Guid.NewGuid():N}){extension}");
            reserved.Add(fallback);
            return fallback;
        }

        // Track groups are reserved as one unit: the audio and every sidecar
        // that names it share a single suffix decision, so a collision can
        // never leave the pair split across two names.
        var trackEntries = entries.Where(entry => entry.Kind is "audio" or "sidecar").ToList();
        var otherEntries = entries.Where(entry => entry.Kind is not ("audio" or "sidecar")).ToList();
        var groups = new List<List<PlannedEntry>>();
        foreach (var audio in trackEntries.Where(entry => entry.Kind == "audio"))
        {
            var group = new List<PlannedEntry> { audio };
            group.AddRange(trackEntries.Where(entry =>
                entry.Kind == "sidecar"
                && ReviewFileOperations.IsTrackSidecar(entry.SourcePath, audio.SourcePath)));
            groups.Add(group);
        }

        var grouped = groups.SelectMany(group => group).ToHashSet();
        foreach (var orphan in trackEntries.Where(entry => !grouped.Contains(entry)))
        {
            groups.Add([orphan]);
        }

        void AddOperation(PlannedEntry entry, string destination)
        {
            var (length, modified, sha256) = CaptureSourceIdentity(entry.SourcePath);
            var destinationFull = Path.GetFullPath(destination);
            var temporaryPath = destinationFull + "." + planToken + PartialTransferSuffix;
            operations.Add(new ReviewFileOperation
            {
                SourcePath = Path.GetFullPath(entry.SourcePath),
                DestinationPath = destinationFull,
                TemporaryPath = temporaryPath,
                PublicationMarkerPath = temporaryPath + ".publishing",
                RetirementPath = Path.GetFullPath(entry.SourcePath) + "." + planToken + ".retiring",
                Operation = entry.Operation,
                Kind = entry.Kind,
                ExpectedLengthBytes = length,
                ExpectedLastModifiedUtc = modified,
                ContentSha256 = sha256
            });
        }

        foreach (var group in groups)
        {
            var audio = group[0];
            var directory = audio.PreferredDirectory;
            var stem = Path.GetFileNameWithoutExtension(audio.PreferredPath);
            var extension = Path.GetExtension(audio.PreferredPath);
            var sidecars = group.Skip(1).ToList();
            string? audioDestination = null;
            var sidecarDestinations = new List<string>();

            for (var suffixIndex = 0; suffixIndex < 1000 && audioDestination == null; suffixIndex++)
            {
                var suffix = suffixIndex == 0 ? string.Empty : $" ({suffixIndex})";
                var candidateAudio = Path.Join(directory, stem + suffix + extension);
                if (IsOccupied(candidateAudio))
                {
                    continue;
                }

                sidecarDestinations.Clear();
                var sidecarsFit = true;
                foreach (var sidecar in sidecars)
                {
                    var remainder = ReviewFileOperations.GetSidecarRemainder(sidecar.SourcePath, audioFileName);
                    var candidateSidecar = Path.Join(sidecar.PreferredDirectory, stem + suffix + remainder);
                    if (IsOccupied(candidateSidecar))
                    {
                        sidecarsFit = false;
                        break;
                    }

                    sidecarDestinations.Add(candidateSidecar);
                }

                if (!sidecarsFit)
                {
                    continue;
                }

                audioDestination = candidateAudio;
            }

            if (audioDestination == null)
            {
                // Could not reserve the group; the audio entry keeps its
                // preferred destination (already occupied) so execution reports
                // the conflict instead of silently overwriting.
                audioDestination = audio.PreferredPath;
                sidecarDestinations.Clear();
                foreach (var sidecar in sidecars)
                {
                    sidecarDestinations.Add(sidecar.PreferredPath);
                }
            }

            reserved.Add(audioDestination);
            foreach (var sidecarDestination in sidecarDestinations)
            {
                reserved.Add(sidecarDestination);
            }

            AddOperation(audio, audioDestination);
            for (var i = 0; i < sidecars.Count; i++)
            {
                AddOperation(sidecars[i], sidecarDestinations[i]);
            }
        }

        foreach (var entry in otherEntries)
        {
            var destination = ReserveIndividual(
                entry.PreferredPath,
                skipIfOccupied: string.Equals(entry.Operation, "copy", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(destination))
            {
                continue;
            }

            AddOperation(entry, destination);
        }

        return operations;
    }

    private static (long? Length, DateTime? Modified, string Sha256) CaptureSourceIdentity(string sourcePath)
    {
        try
        {
            var full = Path.GetFullPath(sourcePath);
            var info = new FileInfo(full);
            if (info.Exists)
            {
                return (info.Length, info.LastWriteTimeUtc, ComputeSha256(full) ?? string.Empty);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return (null, null, string.Empty);
    }

    private static string DestinationDirectoryFor(string reviewRootFull, string hierarchyRoot, string sourceDirectory)
    {
        try
        {
            var relative = Path.GetRelativePath(hierarchyRoot, sourceDirectory);
            if (relative.StartsWith("..", StringComparison.Ordinal))
            {
                return reviewRootFull;
            }

            var destination = Path.GetFullPath(Path.Join(reviewRootFull, relative));
            return ReviewFileOperations.IsPathUnderRoot(destination, reviewRootFull)
                ? destination
                : reviewRootFull;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return reviewRootFull;
        }
    }

    /// <summary>
    /// Destination directory for a genuinely flat source (directly under its
    /// root): derived from the queued snapshot artist/album, else the review
    /// root itself.
    /// </summary>
    private static string MetadataDestinationDirectory(ReviewStore.ReviewItem item, string reviewRootFull)
    {
        var segments = new List<string>();
        var artist = SanitizeSegment(FirstNonEmpty(item.SourceArtist, item.CandidateArtist));
        if (!string.IsNullOrWhiteSpace(artist))
        {
            segments.Add(artist);
        }

        var album = SanitizeSegment(FirstNonEmpty(item.SourceAlbum, item.CandidateAlbum));
        if (!string.IsNullOrWhiteSpace(album))
        {
            segments.Add(album);
        }

        if (segments.Count == 0)
        {
            return reviewRootFull;
        }

        var destination = Path.GetFullPath(Path.Join(reviewRootFull, Path.Join(segments.ToArray())));
        return ReviewFileOperations.IsPathUnderRoot(destination, reviewRootFull)
            ? destination
            : reviewRootFull;
    }

    private static string? FirstNonEmpty(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first) ? first : second;

    private static string SanitizeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(ch => ch == '\\' || invalid.Contains(ch) ? '-' : ch).ToArray();
        var cleaned = new string(chars).Trim(' ', '.');
        return string.Equals(cleaned, "..", StringComparison.Ordinal) ? string.Empty : cleaned;
    }

    private static bool ArtistTreeHasNoUnrelatedFiles(TreeListing artistListing, string artistDir, string albumDir)
    {
        foreach (var file in artistListing.Files)
        {
            if (ReviewFileOperations.IsPathUnderRoot(file, albumDir))
            {
                continue;
            }

            // Artist-level artwork is allowed to travel with the tree; anything
            // else outside the album folder is unrelated and blocks the move.
            if (string.Equals(Path.GetDirectoryName(file), artistDir, StringComparison.OrdinalIgnoreCase)
                && IsDirectoryArtworkFile(file))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsDirectoryArtworkFile(string path)
    {
        var extension = Path.GetExtension(path);
        return ArtworkExtensions.Contains(extension)
            && ArtworkNames.Contains(Path.GetFileNameWithoutExtension(path));
    }

    private static bool IsAudioFile(string path)
        => ReviewStore.AudioExtensions.Contains(Path.GetExtension(path));

    private static bool SamePath(string left, string right)
        => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsDiscDirectoryName(string? name)
        => !string.IsNullOrWhiteSpace(name) && DiscDirectoryPattern.IsMatch(name);

    private static string[] SplitSegments(string relativePath)
        => relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

    private sealed record TreeListing(List<string> Files, bool Complete, bool HasLinks);

    /// <summary>
    /// Lists files under a directory, tracking completeness and links: a
    /// reparse point (symlink/junction) is never followed, never moved and
    /// never copied, and an unreadable subdirectory marks the listing
    /// incomplete — either way a whole-folder move is not safely decidable.
    /// </summary>
    private static TreeListing ListTree(string? directory, bool recursive)
    {
        var files = new List<string>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return new TreeListing(files, Complete: false, HasLinks: false);
        }

        var complete = true;
        var hasLinks = false;
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos("*", enumerationOptions).ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An unreadable subdirectory must not abort listing the rest,
                // but the tree's contents are no longer fully known.
                complete = false;
                continue;
            }

            foreach (var entry in entries)
            {
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        hasLinks = true;
                        continue;
                    }

                    if (entry is FileInfo file)
                    {
                        files.Add(Path.GetFullPath(file.FullName));
                    }
                    else if (recursive && entry is DirectoryInfo subdirectory)
                    {
                        pending.Push(subdirectory.FullName);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    complete = false;
                }
            }
        }

        return new TreeListing(files, complete, hasLinks);
    }

    private static readonly EnumerationOptions enumerationOptions = new()
    {
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    private static List<string> EnumerateFilesSafe(string? directory, bool recursive)
        => ListTree(directory, recursive).Files;

    private static List<string> EnumerateDirectoriesSafe(string directory)
    {
        var directories = new List<string>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return directories;
        }

        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var subdir in Directory.EnumerateDirectories(current))
                {
                    var full = Path.GetFullPath(subdir);
                    directories.Add(full);
                    pending.Push(full);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        return directories;
    }
}
