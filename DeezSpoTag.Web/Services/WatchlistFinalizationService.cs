using System.Linq;
using System.Text.Json;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services.Review;

namespace DeezSpoTag.Web.Services;

public enum WatchlistFinalizationDisposition
{
    /// <summary>Verification and notification succeeded; durable receipt recorded.</summary>
    Completed,
    /// <summary>Recoverable condition (missing/unindexed audio, uncertain identity) worth retrying under the attempt ceiling.</summary>
    TemporaryFailure,
    /// <summary>No currently watched playlist keeps needing the verified recording; never reported as completion.</summary>
    ObsoleteOwnership,
    /// <summary>Work is still relevant but unresolved; retained with its error for attention and no longer retried automatically.</summary>
    UnresolvedWork
}

public sealed record WatchlistFinalizationOutcome(
    WatchlistFinalizationDisposition Disposition,
    int NotificationCount,
    string? Reason)
{
    /// <summary>Notification counts stay integer zero for every non-completed disposition, so repaired observability distinguishes them instead of reading zero as success.</summary>
    public static WatchlistFinalizationOutcome Completed(int notificationCount, string? reason = null)
        => new(WatchlistFinalizationDisposition.Completed, Math.Max(0, notificationCount), reason);

    public static WatchlistFinalizationOutcome TemporaryFailure(string reason)
        => new(WatchlistFinalizationDisposition.TemporaryFailure, 0, reason);

    public static WatchlistFinalizationOutcome ObsoleteOwnership(string reason)
        => new(WatchlistFinalizationDisposition.ObsoleteOwnership, 0, reason);

    public static WatchlistFinalizationOutcome UnresolvedWork(string reason)
        => new(WatchlistFinalizationDisposition.UnresolvedWork, 0, reason);
}

public sealed class WatchlistFinalizationService
{
    private const string AppleSource = "apple";
    private static readonly string[] WatchlistSourcePropertyNames = ["watchlistSource", "watchlist_source", "WatchlistSource"];
    private static readonly string[] WatchlistPlaylistIdPropertyNames = ["watchlistPlaylistId", "watchlist_playlist", "WatchlistPlaylistId"];
    private static readonly string[] WatchlistTrackIdPropertyNames = ["watchlistTrackId", "watchlist_track", "WatchlistTrackId"];
    private static readonly string[] SourceIdsWatchlistSourcePropertyNames = ["watchlist_source", "watchlistSource", "WatchlistSource"];
    private static readonly string[] SourceIdsWatchlistPlaylistIdPropertyNames = ["watchlist_playlist", "watchlistPlaylistId", "WatchlistPlaylistId"];
    private static readonly string[] SourceIdsWatchlistTrackIdPropertyNames = ["watchlist_track", "watchlistTrackId", "WatchlistTrackId"];

    private readonly DownloadQueueRepository _queueRepository;
    private readonly LibraryRepository _libraryRepository;
    private readonly PlaylistWatchReconciler _playlistWatchReconciler;
    private readonly WatchlistLocalIdentityResolver _localIdentityResolver;
    private readonly ILogger<WatchlistFinalizationService> _logger;
    private readonly ReviewStore? _reviewStore;
    private readonly DeezSpoTagSettingsService? _settingsService;

    public WatchlistFinalizationService(
        DownloadQueueRepository queueRepository,
        LibraryRepository libraryRepository,
        PlaylistWatchReconciler playlistWatchReconciler,
        WatchlistLocalIdentityResolver localIdentityResolver,
        ILogger<WatchlistFinalizationService> logger,
        ReviewStore? reviewStore = null,
        DeezSpoTagSettingsService? settingsService = null)
    {
        _queueRepository = queueRepository;
        _libraryRepository = libraryRepository;
        _playlistWatchReconciler = playlistWatchReconciler;
        _localIdentityResolver = localIdentityResolver;
        _logger = logger;
        _reviewStore = reviewStore;
        _settingsService = settingsService;
    }

    public async Task<WatchlistFinalizationOutcome> NotifyQueueItemFinalizedAsync(
        DownloadQueueItem item,
        string? payloadJson,
        IEnumerable<string>? finalFilePaths,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.QueueUuid) || !_libraryRepository.IsConfigured)
        {
            return WatchlistFinalizationOutcome.TemporaryFailure("Library database is not configured or the queue uuid is empty.");
        }

        var normalizedFinalPaths = NormalizeFinalFilePaths(finalFilePaths);
        if (normalizedFinalPaths.Count == 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Watchlist finalization skipped for queue {QueueUuid} because no final file paths were available.",
                    item.QueueUuid);
            }

            return WatchlistFinalizationOutcome.TemporaryFailure("No final file paths were attached to the finalized download yet.");
        }

        var verifiedAudioPaths = await ResolveVerifiedFinalAudioPathsAsync(
            item.QueueUuid,
            normalizedFinalPaths,
            cancellationToken);
        if (verifiedAudioPaths.Count == 0)
        {
            // Missing/unindexed audio is never obsolete by itself: an unavailable mount or an
            // unfinished import can still recover, so it stays a bounded temporary failure.
            return WatchlistFinalizationOutcome.TemporaryFailure("Finalized audio is missing or not indexed in the library DB yet.");
        }

        var lookup = new FinalizationLookupContext(this);
        await lookup.LoadPlaylistsAsync(cancellationToken);
        var notifications = await ResolveNotificationsAsync(item, payloadJson, lookup, cancellationToken);
        if (notifications.Count == 0)
        {
            // ResolveNotificationsAsync already exhausted payload context, durable claims and
            // cross-playlist candidates; nothing relevant remains.
            return WatchlistFinalizationOutcome.ObsoleteOwnership(
                "No watchlist ownership can be resolved for this finalized download.");
        }

        var localTrackIds = await _libraryRepository.GetTrackIdsByFilePathsAsync(
            verifiedAudioPaths,
            cancellationToken);
        var expectedIdentity = BuildFinalizedTrackIdentity(item, payloadJson);
        var selected = await SelectVerifiedFinalAudioPathsAsync(
            item.QueueUuid,
            verifiedAudioPaths,
            localTrackIds,
            expectedIdentity,
            cancellationToken);
        if (selected.Paths.Count == 0)
        {
            return WatchlistFinalizationOutcome.TemporaryFailure("Finalized audio identity could not be verified against the downloaded payload yet.");
        }

        var localTrackId = selected.LocalTrackId;
        var identity = selected.Identity;
        var watchedNotifications = notifications
            .Where(notification => lookup.WatchedKeys.Contains(
                PlaylistLookupKey(notification.Source, notification.PlaylistId)))
            .ToList();
        if (watchedNotifications.Count == 0)
        {
            // Obsolete ownership requires confirmation that no current watched owner or watched
            // cross-playlist reconciliation still needs the verified recording. Removed original
            // owners, removed queue rows and missing files alone never reach this conclusion.
            return WatchlistFinalizationOutcome.ObsoleteOwnership(
                "No currently monitored playlist still owns this finalized download.");
        }

        var verified = await VerifyNotificationsAsync(
            watchedNotifications,
            identity,
            localTrackId > 0 ? localTrackId : null,
            selected.Paths,
            localTrackIds,
            lookup,
            cancellationToken);

        var sent = 0;
        var claimStatusByKey = (await _libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
                item.QueueUuid,
                status: null,
                cancellationToken))
            .Where(static claim => !string.IsNullOrWhiteSpace(claim.Source)
                && !string.IsNullOrWhiteSpace(claim.SourceId)
                && !string.IsNullOrWhiteSpace(claim.TrackSourceId))
            .GroupBy(ClaimIdentity, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First().Status, StringComparer.OrdinalIgnoreCase);
        foreach (var notification in verified)
        {
            // Claim completion only. Finalization verifies the file against the library
            // (which resolves the missing row through the verification path) and must
            // never request a reconciliation cycle: a finished download is not a reason
            // to re-fetch every monitored playlist. Target sync is recorded by the
            // verified library link / stored server ids, not here.
            var updated = await _libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                item.QueueUuid,
                notification.Source,
                notification.PlaylistId,
                notification.TrackId,
                "completed",
                cancellationToken);
            // Count only what this call settled and keep the snapshot current: an update
            // that matched no row while the matching claim is still unresolved must not be
            // reported as sent, and a claim this call just completed must not keep the
            // outbox incomplete through a stale snapshot.
            var claimKey = NotificationIdentity(notification);
            if (updated > 0)
            {
                claimStatusByKey[claimKey] = "completed";
                sent++;
            }
            else if (!claimStatusByKey.TryGetValue(claimKey, out var claimStatus)
                || !IsUnresolvedClaimStatus(claimStatus))
            {
                sent++;
            }
        }

        if (verified.Count == 0)
        {
            // The payload identity already verified against the downloaded file, so a
            // candidate mismatch here is deterministic: retrying the same candidate
            // cannot change the answer. Terminate immediately (track goes to review)
            // instead of burning ten attempts over ~an hour while holding admission.
            return WatchlistFinalizationOutcome.UnresolvedWork(
                "Finalized audio identity does not match the monitored playlist track(s).");
        }

        // The single claim read above plus each successful update's refresh is the whole
        // picture; re-reading here would only reintroduce a stale second snapshot.
        var unresolvedClaims = claimStatusByKey.Values.Count(IsUnresolvedClaimStatus);
        if (unresolvedClaims > 0)
        {
            // Completing the outbox row while claims remain pending would strand them
            // forever: no later attempt would revisit this queue uuid.
            return WatchlistFinalizationOutcome.UnresolvedWork(
                $"{unresolvedClaims} watchlist download claim(s) for this finalized item remain unresolved.");
        }

        return sent > 0
            ? WatchlistFinalizationOutcome.Completed(sent, "Finalized audio verified and reconciled.")
            : WatchlistFinalizationOutcome.UnresolvedWork(
                "Finalized audio identity does not match the monitored playlist track(s).");
    }

    private static bool IsUnresolvedClaimStatus(string? status)
        => string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "processing", StringComparison.OrdinalIgnoreCase);

    private static string ClaimIdentity(PlaylistWatchDownloadClaimDto claim)
        => $"{NormalizeSource(claim.Source)}|{claim.SourceId.Trim()}|{claim.TrackSourceId.Trim()}";

    private static string NotificationIdentity(WatchlistFinalizedNotification notification)
        => $"{NormalizeSource(notification.Source)}|{notification.PlaylistId.Trim()}|{notification.TrackId.Trim()}";

    private async Task<List<WatchlistFinalizedNotification>> VerifyNotificationsAsync(
        IReadOnlyCollection<WatchlistFinalizedNotification> notifications,
        FinalizedTrackIdentity identity,
        long? localTrackId,
        IReadOnlyList<string> verifiedPaths,
        IReadOnlyDictionary<string, long> localTrackIdsByPath,
        FinalizationLookupContext lookup,
        CancellationToken cancellationToken)
    {
        var verified = new List<WatchlistFinalizedNotification>(notifications.Count);
        foreach (var notification in notifications)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var playlist = lookup.FindPlaylist(notification.Source, notification.PlaylistId);
            var candidate = playlist == null
                ? null
                : await lookup.FindCandidateAsync(playlist, notification.TrackId, cancellationToken);
            if (candidate == null)
            {
                // Artist-watch containers (and other cache misses) still have
                // their monitored snapshot in the missing-track ledger; verify
                // against it instead of flagging a review on a cache miss alone.
                var missing = await lookup.FindMissingTrackAsync(
                    notification.Source,
                    notification.PlaylistId,
                    notification.TrackId,
                    cancellationToken);
                if (missing != null)
                {
                    candidate = new PlaylistTrackCandidate(
                        missing.TrackSourceId,
                        missing.Isrc,
                        missing.Title ?? string.Empty,
                        missing.Artist ?? string.Empty,
                        missing.Album ?? string.Empty,
                        null,
                        missing.DurationMs is int missingMs && missingMs > 0 ? missingMs : null,
                        null,
                        Array.Empty<string>(),
                        missing.CoverUrl,
                        missing.DeezerId);
                }
            }
            var effectiveIdentity = identity;
            var effectiveLocalTrackId = localTrackId;
            if (candidate != null && !IsIdentityMatch(NormalizeSource(notification.Source), candidate, effectiveIdentity))
            {
                var input = new LibraryRepository.LibraryExistenceInput(
                    candidate.Isrc,
                    candidate.Title,
                    candidate.Artist,
                    candidate.DurationMs,
                    NormalizeSource(notification.Source),
                    candidate.TrackSourceId,
                    candidate.Album,
                    candidate.Explicit);
                var initial = await _libraryRepository.ResolveLocalTrackIdentityAsync(
                    input,
                    audioVariant: "stereo_preferred",
                    cancellationToken: cancellationToken);
                var resolved = await _localIdentityResolver.ResolveAsync(input, initial, cancellationToken);
                if (resolved.LocalTrackId.HasValue && !resolved.IsAmbiguous)
                {
                    var resolvedIdentity = await _libraryRepository.GetLocalTrackIdentityAsync(
                        resolved.LocalTrackId.Value,
                        cancellationToken);
                    if (resolvedIdentity != null)
                    {
                        effectiveLocalTrackId = resolved.LocalTrackId.Value;
                        effectiveIdentity = BuildFinalizedTrackIdentity(resolvedIdentity);
                    }
                }
            }

            if (candidate == null || !IsIdentityMatch(NormalizeSource(notification.Source), candidate, effectiveIdentity))
            {
                await _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                    notification.Source,
                    notification.PlaylistId,
                    new PlaylistWatchTrackVerification(
                        notification.TrackId,
                        effectiveLocalTrackId,
                        "review",
                        "Finalized audio identity does not match the monitored playlist track."),
                    cancellationToken);
                // One review system: the same mismatch also routes the file into
                // the Review tab (source = monitored candidate, candidate =
                // finalized identity), exactly like an AutoTag flag.
                await TryRouteWatchlistReviewAsync(
                    notification,
                    candidate,
                    effectiveIdentity,
                    effectiveLocalTrackId,
                    verifiedPaths,
                    localTrackIdsByPath,
                    cancellationToken);
                continue;
            }

            var finalizedSourceTrackId = effectiveIdentity.GetTrackIdForSource(NormalizeSource(notification.Source));
            var redirected = !string.IsNullOrWhiteSpace(finalizedSourceTrackId)
                && !string.Equals(finalizedSourceTrackId, notification.TrackId, StringComparison.OrdinalIgnoreCase);
            await _libraryRepository.UpdatePlaylistWatchTrackVerificationAsync(
                notification.Source,
                notification.PlaylistId,
                new PlaylistWatchTrackVerification(
                    notification.TrackId,
                    effectiveLocalTrackId,
                    redirected ? "redirected" : "identity_verified",
                    redirected ? "Verified replacement identity." : "Finalized audio identity verified.",
                    redirected ? finalizedSourceTrackId : null,
                    redirected ? "The downloaded source track redirected to a verified equivalent." : null),
                cancellationToken);
            verified.Add(notification);
        }

        return verified;
    }

    private static string? ResolveRoutableFinalPath(
        long? localTrackId,
        IReadOnlyList<string> verifiedPaths,
        IReadOnlyDictionary<string, long> localTrackIdsByPath)
    {
        if (localTrackId.HasValue)
        {
            var matched = verifiedPaths.FirstOrDefault(path =>
                localTrackIdsByPath.TryGetValue(path, out var trackId) && trackId == localTrackId.Value);
            if (!string.IsNullOrWhiteSpace(matched))
            {
                return matched;
            }
        }

        // Ambiguous multi-file selections never guess which file to move.
        return verifiedPaths.Count == 1 ? verifiedPaths[0] : null;
    }

    private async Task TryRouteWatchlistReviewAsync(
        WatchlistFinalizedNotification notification,
        PlaylistTrackCandidate? candidate,
        FinalizedTrackIdentity effectiveIdentity,
        long? effectiveLocalTrackId,
        IReadOnlyList<string> verifiedPaths,
        IReadOnlyDictionary<string, long> localTrackIdsByPath,
        CancellationToken cancellationToken)
    {
        if (_reviewStore == null || _settingsService == null)
        {
            return;
        }

        var sourcePath = ResolveRoutableFinalPath(effectiveLocalTrackId, verifiedPaths, localTrackIdsByPath);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            _logger.LogWarning(
                "Watchlist review routing skipped for {Source}/{PlaylistId}/{TrackId}: no existing finalized file could be resolved.",
                notification.Source,
                notification.PlaylistId,
                notification.TrackId);
            return;
        }

        var settings = _settingsService.LoadSettings();
        var reviewFolder = settings.ReviewFolderPath?.Trim();
        if (string.IsNullOrWhiteSpace(reviewFolder))
        {
            _logger.LogWarning(
                "Watchlist review routing skipped for {Source}/{PlaylistId}/{TrackId}: review folder is not configured.",
                notification.Source,
                notification.PlaylistId,
                notification.TrackId);
            return;
        }

        var reviewRoot = AutoTagService.ResolveReviewFolderIoPath(reviewFolder);
        if (!AutoTagService.IsReviewFolderWritable(reviewRoot, out var validationError))
        {
            _logger.LogWarning(
                "Watchlist review routing skipped for {Source}/{PlaylistId}/{TrackId}: review folder is not writable: {Error}",
                notification.Source,
                notification.PlaylistId,
                notification.TrackId,
                validationError);
            return;
        }

        var isDeezerSource = string.Equals(
            NormalizeSource(notification.Source),
            "deezer",
            StringComparison.OrdinalIgnoreCase);
        var item = new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusRouting,
            RunIntent = "watchlist_finalization",
            Reason = "Finalized audio identity does not match the monitored playlist track.",
            OriginalPath = sourcePath,
            DestinationFolderId = notification.DestinationFolderId,
            SourceTitle = candidate?.Title,
            SourceArtist = candidate?.Artist,
            SourceAlbum = candidate?.Album,
            SourceIsrc = candidate?.Isrc,
            SourceDurationSeconds = candidate?.DurationMs is int sourceMs ? sourceMs / 1000.0 : null,
            CandidateTitle = effectiveIdentity.Title,
            CandidateArtist = effectiveIdentity.Artist,
            CandidateIsrc = effectiveIdentity.Isrc,
            CandidateDurationSeconds = effectiveIdentity.DurationMs is int candidateMs ? candidateMs / 1000.0 : null,
            QueuedDeezerTrackId = isDeezerSource
                ? notification.TrackId
                : candidate?.DeezerId ?? effectiveIdentity.DeezerTrackId
        };

        ReviewRouting.RouteFlaggedFile(
            _reviewStore,
            item,
            reviewRoot,
            settings.DownloadLocation,
            _logger,
            await TryResolveReviewSourceRootsAsync(cancellationToken));
    }

    /// <summary>
    /// Best-effort library folder roots for review routing, so a finalized file
    /// keeps its Artist/Album hierarchy (and artwork/sidecar bundle) in Review.
    /// Genuinely asynchronous: the previous guarded synchronous read could deadlock
    /// a caller's context. Any failure falls back to the download root plus
    /// hierarchy inference in the routing service.
    /// </summary>
    private async Task<IReadOnlyList<string>> TryResolveReviewSourceRootsAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_libraryRepository is { IsConfigured: true })
            {
                return (await _libraryRepository.GetFoldersAsync(cancellationToken))
                    .Where(folder => folder.Enabled && !string.IsNullOrWhiteSpace(folder.RootPath))
                    .Select(folder => folder.RootPath)
                    .ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not resolve library folders for watchlist review routing; falling back to the download root and folder hierarchy.");
        }

        return [];
    }

    private static FinalizedTrackIdentity BuildFinalizedTrackIdentity(LocalTrackIdentityDto identity)
    {
        static string? SourceId(LocalTrackIdentityDto value, string source)
            => value.SourceIds.TryGetValue(source, out var sourceId) ? NormalizeId(sourceId) : null;

        return new FinalizedTrackIdentity(
            SourceId(identity, "spotify"),
            SourceId(identity, "deezer"),
            SourceId(identity, AppleSource) ?? SourceId(identity, "itunes"),
            SourceId(identity, "boomplay"),
            SourceId(identity, "qobuz"),
            SourceId(identity, "tidal"),
            NormalizeIsrc(identity.Isrc),
            NormalizeText(identity.Title),
            NormalizeText(identity.Artist),
            identity.DurationMs);
    }

    private async Task<List<string>> ResolveVerifiedFinalAudioPathsAsync(
        string queueUuid,
        IReadOnlyCollection<string> normalizedFinalPaths,
        CancellationToken cancellationToken)
    {
        var audioPaths = normalizedFinalPaths
            .Where(IsExistingAudioFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (audioPaths.Count == 0)
        {
            _logger.LogWarning(
                "Watchlist finalization skipped for queue {QueueUuid} because no existing final audio paths were available.",
                queueUuid);
            return [];
        }

        var trackIds = await _libraryRepository.GetTrackIdsByFilePathsAsync(audioPaths, cancellationToken);
        var missingPaths = audioPaths
            .Where(path => !trackIds.ContainsKey(path))
            .ToList();
        if (missingPaths.Count == 0)
        {
            return audioPaths;
        }

        _logger.LogWarning(
            "Watchlist finalization ignored {MissingCount}/{AudioCount} final audio file(s) for queue {QueueUuid} because they are not in the library DB.",
            missingPaths.Count,
            audioPaths.Count,
            queueUuid);
        foreach (var missingPath in missingPaths.Take(10))
        {
            _logger.LogWarning("Watchlist finalization missing library DB file: {Path}", missingPath);
        }

        return audioPaths
            .Where(path => trackIds.ContainsKey(path))
            .ToList();
    }

    private async Task<VerifiedFinalAudioSelection> SelectVerifiedFinalAudioPathsAsync(
        string queueUuid,
        IReadOnlyList<string> verifiedAudioPaths,
        IReadOnlyDictionary<string, long> localTrackIds,
        FinalizedTrackIdentity expectedIdentity,
        CancellationToken cancellationToken)
    {
        var matches = new List<(string Path, long LocalTrackId, FinalizedTrackIdentity Identity)>();
        foreach (var path in verifiedAudioPaths)
        {
            if (!localTrackIds.TryGetValue(path, out var localTrackId) || localTrackId <= 0)
            {
                continue;
            }

            var persistedIdentity = await _libraryRepository.GetLocalTrackIdentityAsync(localTrackId, cancellationToken);
            if (persistedIdentity == null)
            {
                continue;
            }

            var identity = BuildFinalizedTrackIdentity(persistedIdentity);
            if (IsIdentityMatch(expectedIdentity, identity))
            {
                matches.Add((path, localTrackId, identity));
            }
        }

        if (matches.Count > 0)
        {
            var selectedIdentity = matches[0].Identity;
            return new VerifiedFinalAudioSelection(
                matches.Select(match => match.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                matches[0].LocalTrackId,
                selectedIdentity);
        }

        if (verifiedAudioPaths.Count == 1
            && localTrackIds.TryGetValue(verifiedAudioPaths[0], out var onlyTrackId)
            && onlyTrackId > 0)
        {
            var persistedIdentity = await _libraryRepository.GetLocalTrackIdentityAsync(onlyTrackId, cancellationToken);
            return new VerifiedFinalAudioSelection(
                [verifiedAudioPaths[0]],
                onlyTrackId,
                persistedIdentity == null ? expectedIdentity : BuildFinalizedTrackIdentity(persistedIdentity));
        }

        _logger.LogWarning(
            "Watchlist finalization skipped for queue {QueueUuid} because none of {AudioCount} indexed final audio file(s) matched the queue identity.",
            queueUuid,
            verifiedAudioPaths.Count);
        return new VerifiedFinalAudioSelection([], null, expectedIdentity);
    }

    public async Task<int> RepairPlaylistAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken)
        => await RepairPlaylistsAsync([playlist], cancellationToken);

    public async Task<int> RepairPlaylistsAsync(
        IReadOnlyCollection<PlaylistWatchlistDto> playlists,
        CancellationToken cancellationToken)
    {
        if (!_libraryRepository.IsConfigured || playlists.Count == 0)
        {
            return 0;
        }

        var playlistKeys = playlists
            .Where(static playlist => playlist != null)
            .Select(static playlist => $"{NormalizeSource(playlist.Source)}|{playlist.SourceId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = await _queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        var lookup = new FinalizationLookupContext(this);
        await lookup.LoadPlaylistsAsync(cancellationToken);
        var sent = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCompletedStatus(item.Status))
            {
                continue;
            }

            var notifications = await ResolveNotificationsAsync(item, item.PayloadJson, lookup, cancellationToken);
            if (!notifications.Any(notification => playlistKeys.Contains(
                    $"{NormalizeSource(notification.Source)}|{notification.PlaylistId}")))
            {
                continue;
            }

            var outcome = await NotifyQueueItemFinalizedAsync(
                item,
                item.PayloadJson,
                DownloadQueueRepository.GetExistingMaterializedFilePaths(item),
                cancellationToken);
            sent += outcome.NotificationCount;
        }

        return sent;
    }

    private async Task<List<WatchlistFinalizedNotification>> ResolveNotificationsAsync(
        DownloadQueueItem item,
        string? payloadJson,
        FinalizationLookupContext lookup,
        CancellationToken cancellationToken)
    {
        var notifications = new List<WatchlistFinalizedNotification>();
        if (TryReadWatchlistTrackContext(payloadJson, out var source, out var playlistId, out var trackId))
        {
            notifications.Add(new WatchlistFinalizedNotification(
                source,
                playlistId,
                trackId,
                item.DestinationFolderId));
        }

        var claims = await _libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
            item.QueueUuid,
            status: null,
            cancellationToken);
        foreach (var claim in claims)
        {
            notifications.Add(new WatchlistFinalizedNotification(
                claim.Source,
                claim.SourceId,
                claim.TrackSourceId,
                claim.DestinationFolderId ?? item.DestinationFolderId));
        }

        var inferred = await ResolveCrossPlaylistMatchesAsync(item, payloadJson, lookup, cancellationToken);
        notifications.AddRange(inferred);

        return notifications
            .Where(static notification =>
                !string.IsNullOrWhiteSpace(notification.Source)
                && !string.IsNullOrWhiteSpace(notification.PlaylistId)
                && !string.IsNullOrWhiteSpace(notification.TrackId))
            .GroupBy(
                static notification => $"{notification.Source.Trim().ToLowerInvariant()}|{notification.PlaylistId.Trim()}|{notification.TrackId.Trim()}",
                StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToList();
    }

    private async Task<List<WatchlistFinalizedNotification>> ResolveCrossPlaylistMatchesAsync(
        DownloadQueueItem item,
        string? payloadJson,
        FinalizationLookupContext lookup,
        CancellationToken cancellationToken)
    {
        var identity = BuildFinalizedTrackIdentity(item, payloadJson);
        if (!identity.HasAnyIdentity)
        {
            return new List<WatchlistFinalizedNotification>();
        }

        if (lookup.Playlists.Count == 0)
        {
            return new List<WatchlistFinalizedNotification>();
        }

        var results = new List<WatchlistFinalizedNotification>();
        foreach (var playlist in lookup.Playlists)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.AddRange(await ResolveCrossPlaylistMatchesForPlaylistAsync(
                playlist,
                item.DestinationFolderId,
                identity,
                lookup,
                cancellationToken));
        }

        return results;
    }

    private async Task<List<WatchlistFinalizedNotification>> ResolveCrossPlaylistMatchesForPlaylistAsync(
        PlaylistWatchlistDto playlist,
        long? queueDestinationFolderId,
        FinalizedTrackIdentity identity,
        FinalizationLookupContext lookup,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(playlist.Source) || string.IsNullOrWhiteSpace(playlist.SourceId))
        {
            return [];
        }

        var candidates = await lookup.GetCandidatesAsync(playlist, cancellationToken);
        if (candidates.Count == 0)
        {
            return [];
        }

        var destinationFolderId = await ResolveFinalizedDestinationFolderIdAsync(
            playlist,
            queueDestinationFolderId,
            cancellationToken);
        var normalizedSource = NormalizeSource(playlist.Source);
        return candidates
            .Where(candidate => IsIdentityMatch(normalizedSource, candidate, identity))
            .Select(candidate => new WatchlistFinalizedNotification(
                normalizedSource,
                playlist.SourceId,
                candidate.TrackSourceId,
                destinationFolderId))
            .ToList();
    }

    private async Task<IReadOnlyList<PlaylistTrackCandidate>> TryGetPlaylistTrackCandidatesAsync(
        PlaylistWatchlistDto playlist,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _playlistWatchReconciler.GetCachedPlaylistTrackCandidatesAsync(
                playlist.Source,
                playlist.SourceId,
                cancellationToken);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    ex,
                    "Watchlist finalization candidate cache read failed for {Source}:{PlaylistId}.",
                    playlist.Source,
                    playlist.SourceId);
            }

            return [];
        }
    }

    private async Task<long?> ResolveFinalizedDestinationFolderIdAsync(
        PlaylistWatchlistDto playlist,
        long? queueDestinationFolderId,
        CancellationToken cancellationToken)
    {
        if (queueDestinationFolderId.HasValue)
        {
            return queueDestinationFolderId;
        }

        var preference = await _libraryRepository.GetPlaylistWatchPreferenceAsync(
            playlist.Source,
            playlist.SourceId,
            cancellationToken);
        return preference?.DestinationFolderId;
    }

    private static bool IsCompletedStatus(string? status)
        => string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "complete", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentityMatch(
        string normalizedPlaylistSource,
        PlaylistTrackCandidate candidate,
        FinalizedTrackIdentity identity)
    {
        var sourceTrackId = identity.GetTrackIdForSource(normalizedPlaylistSource);
        if (!string.IsNullOrWhiteSpace(sourceTrackId)
            && string.Equals(candidate.TrackSourceId, sourceTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(identity.Isrc)
            && !string.IsNullOrWhiteSpace(candidate.Isrc)
            && string.Equals(candidate.Isrc.Trim(), identity.Isrc, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(identity.Title)
            || string.IsNullOrWhiteSpace(identity.Artist)
            || string.IsNullOrWhiteSpace(candidate.Title)
            || string.IsNullOrWhiteSpace(candidate.Artist))
        {
            return false;
        }

        if (!TrackTitleMatcher.TitlesMatch(identity.Title, candidate.Title)
            || !TrackTitleMatcher.ArtistsMatch(identity.Artist, candidate.Artist))
        {
            return false;
        }

        if (identity.DurationMs.HasValue
            && candidate.DurationMs.HasValue
            && Math.Abs(identity.DurationMs.Value - candidate.DurationMs.Value) > 3000)
        {
            return false;
        }

        return true;
    }

    private static bool IsIdentityMatch(FinalizedTrackIdentity expected, FinalizedTrackIdentity actual)
    {
        if (!string.IsNullOrWhiteSpace(expected.SpotifyTrackId)
            && string.Equals(expected.SpotifyTrackId, actual.SpotifyTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.DeezerTrackId)
            && string.Equals(expected.DeezerTrackId, actual.DeezerTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.AppleTrackId)
            && string.Equals(expected.AppleTrackId, actual.AppleTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.BoomplayTrackId)
            && string.Equals(expected.BoomplayTrackId, actual.BoomplayTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.QobuzTrackId)
            && string.Equals(expected.QobuzTrackId, actual.QobuzTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.TidalTrackId)
            && string.Equals(expected.TidalTrackId, actual.TidalTrackId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expected.Isrc)
            && string.Equals(expected.Isrc, actual.Isrc, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(expected.Title)
            || string.IsNullOrWhiteSpace(expected.Artist)
            || string.IsNullOrWhiteSpace(actual.Title)
            || string.IsNullOrWhiteSpace(actual.Artist))
        {
            return false;
        }

        if (!TrackTitleMatcher.TitlesMatch(expected.Title, actual.Title)
            || !TrackTitleMatcher.ArtistsMatch(expected.Artist, actual.Artist))
        {
            return false;
        }

        if (expected.DurationMs.HasValue
            && actual.DurationMs.HasValue
            && Math.Abs(expected.DurationMs.Value - actual.DurationMs.Value) > 3000)
        {
            return false;
        }

        return true;
    }

    private static FinalizedTrackIdentity BuildFinalizedTrackIdentity(DownloadQueueItem item, string? payloadJson)
    {
        string? sourceIdsSpotify = null;
        string? sourceIdsDeezer = null;
        string? sourceIdsApple = null;
        string? sourceIdsBoomplay = null;
        string? sourceIdsQobuz = null;
        string? sourceIdsTidal = null;
        string? payloadIsrc = null;
        string? payloadTitle = null;
        string? payloadArtist = null;
        int? payloadDurationMs = null;

        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            try
            {
                using var document = JsonDocument.Parse(payloadJson);
                var root = document.RootElement;
                if (TryReadSourceIdsElement(root, out var sourceIds))
                {
                    sourceIdsSpotify = ReadSourceIdAlias(sourceIds, "spotify", "spotify_id", "spotifyTrackId");
                    sourceIdsDeezer = ReadSourceIdAlias(sourceIds, "deezer", "deezer_id", "deezerTrackId");
                    sourceIdsApple = ReadSourceIdAlias(sourceIds, AppleSource, "apple_id", "appleTrackId", "itunes");
                    sourceIdsBoomplay = ReadSourceIdAlias(sourceIds, "boomplay", "boomplay_id");
                    sourceIdsQobuz = ReadSourceIdAlias(sourceIds, "qobuz", "qobuz_id");
                    sourceIdsTidal = ReadSourceIdAlias(sourceIds, "tidal", "tidal_id");
                }

                payloadIsrc = ReadStringAlias(root, "isrc", "ISRC");
                payloadTitle = ReadStringAlias(root, "title", "Title", "trackTitle");
                payloadArtist = ReadStringAlias(root, "artist", "Artist", "artistName");
                payloadDurationMs = ReadIntAlias(root, "durationMs", "DurationMs", "duration");
            }
            catch (JsonException)
            {
                // Ignore malformed payload and continue with queue row metadata.
            }
        }

        return new FinalizedTrackIdentity(
            NormalizeId(item.SpotifyTrackId) ?? NormalizeId(sourceIdsSpotify),
            NormalizeId(item.DeezerTrackId) ?? NormalizeId(sourceIdsDeezer),
            NormalizeId(item.AppleTrackId) ?? NormalizeId(sourceIdsApple),
            NormalizeId(sourceIdsBoomplay),
            NormalizeId(sourceIdsQobuz),
            NormalizeId(sourceIdsTidal),
            NormalizeIsrc(item.Isrc) ?? NormalizeIsrc(payloadIsrc),
            NormalizeText(item.TrackTitle) ?? NormalizeText(payloadTitle),
            NormalizeText(item.ArtistName) ?? NormalizeText(payloadArtist),
            item.DurationMs ?? payloadDurationMs);
    }

    private static string? ReadSourceIdAlias(JsonElement sourceIds, params string[] aliases)
        => ReadStringAlias(sourceIds, aliases);

    private static string? ReadStringAlias(JsonElement source, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            if (!TryGetPropertyIgnoreCase(source, alias, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }
            else if (value.ValueKind == JsonValueKind.Number)
            {
                return value.GetRawText().Trim();
            }
        }

        return null;
    }

    private static int? ReadIntAlias(JsonElement source, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            if (!TryGetPropertyIgnoreCase(source, alias, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsedNumber))
            {
                return parsedNumber;
            }

            if (value.ValueKind == JsonValueKind.String
                && int.TryParse(value.GetString(), out var parsedString))
            {
                return parsedString;
            }
        }

        return null;
    }

    private static string NormalizeSource(string source)
    {
        var normalized = source.Trim().ToLowerInvariant();
        return normalized switch
        {
            "smarttracks" => "smarttracklist",
            "recommendation" => "recommendations",
            "itunes" => AppleSource,
            "applemusic" => AppleSource,
            _ => normalized
        };
    }

    private static string? NormalizeText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeIsrc(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    private static List<string> NormalizeFinalFilePaths(IEnumerable<string>? finalFilePaths)
    {
        if (finalFilePaths is null)
        {
            return new List<string>();
        }

        return finalFilePaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => DownloadPathResolver.NormalizeDisplayPath(path))
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsExistingAudioFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return extension is ".mp3" or ".flac" or ".m4a" or ".m4b" or ".wav" or ".ogg" or ".opus" or ".aiff" or ".aif" or ".alac" or ".aac";
    }

    internal static bool PayloadHasWatchlistContext(string? payloadJson)
        => TryReadWatchlistTrackContext(payloadJson, out _, out _, out _);

    private static bool TryReadWatchlistTrackContext(
        string? payloadJson,
        out string source,
        out string playlistId,
        out string trackId)
    {
        source = string.Empty;
        playlistId = string.Empty;
        trackId = string.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryReadWatchlistTrackContextFromSourceIds(root, out source, out playlistId, out trackId))
            {
                return true;
            }

            if (!TryReadStringProperty(root, WatchlistSourcePropertyNames, out source)
                || !TryReadStringProperty(root, WatchlistPlaylistIdPropertyNames, out playlistId)
                || !TryReadStringProperty(root, WatchlistTrackIdPropertyNames, out trackId))
            {
                return false;
            }

            return !string.IsNullOrWhiteSpace(source)
                && !string.IsNullOrWhiteSpace(playlistId)
                && !string.IsNullOrWhiteSpace(trackId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadWatchlistTrackContextFromSourceIds(
        JsonElement payloadRoot,
        out string source,
        out string playlistId,
        out string trackId)
    {
        source = string.Empty;
        playlistId = string.Empty;
        trackId = string.Empty;
        if (!TryReadSourceIdsElement(payloadRoot, out var sourceIds))
        {
            return false;
        }

        if (!TryReadStringProperty(sourceIds, SourceIdsWatchlistSourcePropertyNames, out source)
            || !TryReadStringProperty(sourceIds, SourceIdsWatchlistPlaylistIdPropertyNames, out playlistId)
            || !TryReadStringProperty(sourceIds, SourceIdsWatchlistTrackIdPropertyNames, out trackId))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(source)
            && !string.IsNullOrWhiteSpace(playlistId)
            && !string.IsNullOrWhiteSpace(trackId);
    }

    private static bool TryReadSourceIdsElement(JsonElement payloadRoot, out JsonElement sourceIds)
    {
        if (TryGetPropertyIgnoreCase(payloadRoot, "source_ids", out sourceIds)
            || TryGetPropertyIgnoreCase(payloadRoot, "sourceIds", out sourceIds))
        {
            return sourceIds.ValueKind == JsonValueKind.Object;
        }

        sourceIds = default;
        return false;
    }

    private static bool TryReadStringProperty(JsonElement source, IReadOnlyList<string> propertyNames, out string value)
    {
        var property = propertyNames
            .Select(propertyName => TryGetPropertyIgnoreCase(source, propertyName, out var property) ? property : default)
            .FirstOrDefault(property => property.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(property.GetString()));
        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!.Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var property = element.EnumerateObject()
                .FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
            if (property.Value.ValueKind != JsonValueKind.Undefined)
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string PlaylistLookupKey(string source, string playlistId)
        => $"{NormalizeSource(source)}|{playlistId}";

    /// <summary>
    /// Per-finalization lookup index. The watched playlist list is read once and each
    /// playlist's cached candidates / missing-ledger rows are materialized once, indexed by
    /// provider track id. Previously every stage re-read the same caches per notification,
    /// which is O(finalized × playlists × cached tracks) across a pass.
    /// </summary>
    private sealed class FinalizationLookupContext(WatchlistFinalizationService owner)
    {
        private static readonly string[] ArtistWatchContainerSources = ["spotify", "apple", "deezer", "qobuz", "tidal"];
        private readonly Dictionary<string, IReadOnlyList<PlaylistTrackCandidate>> _candidates =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyDictionary<string, PlaylistTrackCandidate>> _candidateIndexes =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<PlaylistWatchMissingTrackDto>> _missing =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyDictionary<string, PlaylistWatchMissingTrackDto>> _missingIndexes =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PlaylistWatchlistDto> _playlistsByKey =
            new(StringComparer.OrdinalIgnoreCase);
        private bool _loaded;

        public IReadOnlyList<PlaylistWatchlistDto> Playlists { get; private set; } = [];
        public HashSet<string> WatchedKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public async Task LoadPlaylistsAsync(CancellationToken cancellationToken)
        {
            if (_loaded)
            {
                return;
            }

            Playlists = await owner._libraryRepository.GetPlaylistWatchlistAsync(cancellationToken);
            foreach (var playlist in Playlists)
            {
                var key = PlaylistLookupKey(playlist.Source, playlist.SourceId);
                WatchedKeys.Add(key);
                _playlistsByKey.TryAdd(key, playlist);
            }

            // Artist discovery writes its tracks to the shared missing ledger under an
            // "artist:{id}" container without creating a playlist_watchlist row. Those
            // containers are still owned while the artist is watched, so they must not be
            // filtered out as obsolete ownership.
            foreach (var artist in await owner._libraryRepository.GetWatchlistAsync(cancellationToken))
            {
                var containerId = WatchlistEngine.BuildArtistWatchContainerId(artist.ArtistId);
                foreach (var source in ArtistWatchContainerSources)
                {
                    WatchedKeys.Add(PlaylistLookupKey(source, containerId));
                }
            }

            _loaded = true;
        }

        public PlaylistWatchlistDto? FindPlaylist(string source, string playlistId)
            => _playlistsByKey.TryGetValue(PlaylistLookupKey(source, playlistId), out var playlist)
                ? playlist
                : null;

        public async Task<IReadOnlyList<PlaylistTrackCandidate>> GetCandidatesAsync(
            PlaylistWatchlistDto playlist,
            CancellationToken cancellationToken)
        {
            var key = PlaylistLookupKey(playlist.Source, playlist.SourceId);
            if (!_candidates.TryGetValue(key, out var candidates))
            {
                candidates = await owner.TryGetPlaylistTrackCandidatesAsync(playlist, cancellationToken);
                _candidates[key] = candidates;
                _candidateIndexes[key] = candidates
                    .Where(static candidate => !string.IsNullOrWhiteSpace(candidate.TrackSourceId))
                    .GroupBy(static candidate => candidate.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
            }

            return candidates;
        }

        public async Task<PlaylistTrackCandidate?> FindCandidateAsync(
            PlaylistWatchlistDto playlist,
            string trackId,
            CancellationToken cancellationToken)
        {
            await GetCandidatesAsync(playlist, cancellationToken);
            if (string.IsNullOrWhiteSpace(trackId))
            {
                return null;
            }

            var index = _candidateIndexes[PlaylistLookupKey(playlist.Source, playlist.SourceId)];
            return index.TryGetValue(trackId, out var candidate) ? candidate : null;
        }

        public async Task<PlaylistWatchMissingTrackDto?> FindMissingTrackAsync(
            string source,
            string playlistId,
            string trackId,
            CancellationToken cancellationToken)
        {
            var key = PlaylistLookupKey(source, playlistId);
            if (!_missing.TryGetValue(key, out var rows))
            {
                rows = await owner._libraryRepository.GetPlaylistWatchMissingTracksAsync(
                    source,
                    playlistId,
                    cancellationToken);
                _missing[key] = rows;
                _missingIndexes[key] = rows
                    .Where(static row => !string.IsNullOrWhiteSpace(row.TrackSourceId))
                    .GroupBy(static row => row.TrackSourceId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
            }

            if (string.IsNullOrWhiteSpace(trackId))
            {
                return null;
            }

            return _missingIndexes[key].TryGetValue(trackId, out var row) ? row : null;
        }
    }

    private sealed record WatchlistFinalizedNotification(
        string Source,
        string PlaylistId,
        string TrackId,
        long? DestinationFolderId);

    private sealed record VerifiedFinalAudioSelection(
        List<string> Paths,
        long? LocalTrackId,
        FinalizedTrackIdentity Identity);

    private sealed record FinalizedTrackIdentity(
        string? SpotifyTrackId,
        string? DeezerTrackId,
        string? AppleTrackId,
        string? BoomplayTrackId,
        string? QobuzTrackId,
        string? TidalTrackId,
        string? Isrc,
        string? Title,
        string? Artist,
        int? DurationMs)
    {
        public bool HasAnyIdentity
            => !string.IsNullOrWhiteSpace(SpotifyTrackId)
               || !string.IsNullOrWhiteSpace(DeezerTrackId)
               || !string.IsNullOrWhiteSpace(AppleTrackId)
               || !string.IsNullOrWhiteSpace(BoomplayTrackId)
               || !string.IsNullOrWhiteSpace(QobuzTrackId)
               || !string.IsNullOrWhiteSpace(TidalTrackId)
               || !string.IsNullOrWhiteSpace(Isrc)
               || (!string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Artist));

        public string? GetTrackIdForSource(string normalizedSource)
            => normalizedSource switch
            {
                "spotify" => SpotifyTrackId,
                "deezer" => DeezerTrackId,
                AppleSource => AppleTrackId,
                "boomplay" => BoomplayTrackId,
                "qobuz" => QobuzTrackId,
                "tidal" => TidalTrackId,
                _ => null
            };
    }
}
