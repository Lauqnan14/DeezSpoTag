using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistAuthoritativeSyncGuardrailTest
{
    private static string Root => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    [Fact]
    public void TargetBindings_AreValidatedAndMissingTargetsUseTheExistingFullSyncPath()
    {
        var source = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistSyncService.cs"));

        Assert.Contains("ResolveAuthoritativePlexPlaylistIdAsync", source, StringComparison.Ordinal);
        Assert.Contains("ResolveAuthoritativeJellyfinPlaylistIdAsync", source, StringComparison.Ordinal);
        Assert.Contains("ResolveAuthoritativeNavidromePlaylistIdAsync", source, StringComparison.Ordinal);
        Assert.Contains("PersistTargetPlaylistBindingAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PersistResolvedTargetBindingAsync", source, StringComparison.Ordinal);
        Assert.Contains("RecreateMissingTargetPlaylistAsync", source, StringComparison.Ordinal);
        Assert.Contains("TargetLookupStatus.NotFound", source, StringComparison.Ordinal);
        Assert.Contains("TargetLookupStatus.Transient", source, StringComparison.Ordinal);
        Assert.Contains("return await SyncAvailablePlaylistTracksAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Target Plex playlist was not found.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Target Jellyfin playlist was not found.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Target Navidrome playlist was not found.", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SyncPlatformTargets_UsesStoredIdsOnlyWithoutCatalogReResolution()
    {
        // Simple sync model: track in library + server ID stored -> recreate the
        // playlist on the target from those stored IDs. Sync never re-resolves
        // identities through catalog searches; tracks without a stored ID are
        // excluded (partial) and sync when their ID is later stored.
        var source = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistSyncService.cs"));

        var start = source.IndexOf("private async Task<IReadOnlyList<PlaylistMergeTargetResult>> SyncPlatformTargetsAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = source[start..(start + 5200)];
        Assert.DoesNotContain("_platformIdentityResolver.ResolveAsync", body, StringComparison.Ordinal);
        Assert.Contains("ResolveTargetItemIdsAsync", body, StringComparison.Ordinal);
    }

    [Fact]
    public void AdmissionDispatch_IsOneGlobalOrderedPassOverSelectedRows()
    {
        // One batch = one pass over the globally ordered selected rows (UI
        // playlist order). Dispatch must not re-group per playlist with its own
        // quota break between groups.
        var source = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));

        var start = source.IndexOf("private async Task<List<PlaylistReconciliationResult>> DispatchAdmissionRowsAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private async Task<Dictionary<long, WatchlistArtistDto>> LoadArtistWatchByIdAsync(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = source[start..end];
        Assert.Contains("DispatchSelectedRowsGloballyAsync", body, StringComparison.Ordinal);
        Assert.Contains("QueueWatchIntentTracksAsync", body, StringComparison.Ordinal);
        // Dispatch walks the eligible rows in their original UI order; preselected
        // rows must never be concatenated ahead of the remaining eligible rows.
        Assert.Contains("DispatchSelectedRowsGloballyAsync(\n            eligibleRows,", body, StringComparison.Ordinal);
        Assert.DoesNotContain(".Concat(eligibleRows", body, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateQueueLinkage_NeverCreatesClaimWithoutMissingRow()
    {
        // A queue duplicate (same file already queued/downloading) must never
        // create a watch claim when the track has no missing-table row: claims
        // come only from rows the missing table holds.
        var source = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));

        var start = source.IndexOf("private async Task<PreQueueDedupeHandledResult> TryHandleQueueDuplicateForWatchlistAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = source[start..(start + 2600)];
        Assert.Contains("GetPlaylistWatchMissingTracksAsync", body, StringComparison.Ordinal);
        Assert.Contains("TryRecordWatchDownloadClaimsAsync", body, StringComparison.Ordinal);
    }

    [Fact]
    public void RecreateMissingTargetPlaylistAsync_IsCalledOnlyOnNotFound()
    {
        var source = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistSyncService.cs"));

        Assert.Equal(3, CountOccurrences(source, "return await RecreateMissingTargetPlaylistAsync("));
        foreach (var methodName in new[]
                 {
                     "private async Task<PlaylistSyncResult> SyncPlexPlaylistArtworkOnlyAsync(",
                     "private async Task<PlaylistSyncResult> SyncJellyfinPlaylistArtworkOnlyAsync(",
                     "private async Task<PlaylistSyncResult> SyncNavidromePlaylistArtworkOnlyAsync("
                 })
        {
            var start = source.IndexOf(methodName, StringComparison.Ordinal);
            Assert.True(start >= 0, methodName);
            var body = source[start..(start + 1800)];
            var transient = body.IndexOf("TargetLookupStatus.Transient", StringComparison.Ordinal);
            var notFound = body.IndexOf("TargetLookupStatus.NotFound", StringComparison.Ordinal);
            var recreate = body.IndexOf("RecreateMissingTargetPlaylistAsync", StringComparison.Ordinal);
            Assert.True(transient >= 0 && notFound >= 0 && recreate > notFound);
            Assert.True(transient < recreate);
            Assert.Contains("PlaylistSyncResultKind.Retry", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TargetJobs_AreFairIndependentBoundedAndRepairable()
    {
        var worker = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistPostDownloadSyncService.cs"));
        var repository = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Services",
            "Library",
            "LibraryRepository.cs"));
        var coordinator = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistRunCoordinator.cs"));

        Assert.DoesNotContain("Task.WhenAll(jobs", worker, StringComparison.Ordinal);
        // A target that stalls mid-request must not be able to hold the cycle open forever, so
        // every attempt runs under a per-operation deadline and is reported as a retryable
        // transport failure (which also feeds the target circuit breaker).
        Assert.Contains("TargetSyncAttemptDeadline", worker, StringComparison.Ordinal);
        Assert.Contains("RunBoundedAttemptAsync", worker, StringComparison.Ordinal);
        Assert.Contains("CancelAfter(deadline)", worker, StringComparison.Ordinal);
        Assert.Contains("SyncFailureClass.Transport", worker, StringComparison.Ordinal);
        Assert.Contains("TargetSyncBudget", worker, StringComparison.Ordinal);
        // Deliberately a job count rather than a wall-clock budget, so the amount of cycle-end
        // work is deterministic regardless of machine speed, provider latency, or load.
        Assert.DoesNotContain("TimeBudget", worker, StringComparison.Ordinal);
        Assert.Contains("MaxJobs", worker, StringComparison.Ordinal);
        Assert.Contains("hitJobCap", worker, StringComparison.Ordinal);
        Assert.Contains("while (true)", ExtractMethodBody(worker, "public async Task<int> ProcessTargetSyncWorkAsync("), StringComparison.Ordinal);
        Assert.Contains("RenewWatchlistSyncJobLeaseAsync", worker, StringComparison.Ordinal);
        Assert.Contains("GetNextWatchlistSyncJobDueUtcAsync", repository, StringComparison.Ordinal);
        Assert.Contains("RepairWatchlistSyncBacklogAsync", coordinator, StringComparison.Ordinal);
        Assert.Contains("ranked.playlist_priority ASC", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("PARTITION BY lower(job.target_service),", repository, StringComparison.Ordinal);
        Assert.Contains("Recovered expired target synchronization lease.", repository, StringComparison.Ordinal);
    }

    [Fact]
    public void ArtworkSync_UsesUploadResultAndAppliesCachedArtworkToNewTargets()
    {
        var service = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistSyncService.cs"));
        var client = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Integrations",
            "Navidrome",
            "NavidromeApiClient.cs"));

        Assert.DoesNotContain("HasPlaylistImageAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("HasPlaylistImageAsync", client, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyArtworkToNewTargetAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("TryApplyOrScheduleMembershipArtworkAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("ScheduleArtworkForActiveRevisionAsync", service, StringComparison.Ordinal);
        // Membership path binds target ids immediately (Plex/JF/Navidrome) plus art-only paths.
        Assert.True(CountOccurrences(service, "await PersistTargetPlaylistBindingAsync(") >= 6);
        Assert.Contains("RecreateMissingTargetPlaylistAsync", service, StringComparison.Ordinal);
        Assert.Contains("IsResolvedMembershipVerified", service, StringComparison.Ordinal);
        Assert.DoesNotContain("IsIntendedMembershipVerified", service, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    private static string ExtractMethodBody(string source, string methodMarker)
    {
        var methodIndex = source.IndexOf(methodMarker, StringComparison.Ordinal);
        Assert.True(methodIndex >= 0, $"Missing method marker: {methodMarker}");
        var bodyStart = source.IndexOf('{', methodIndex);
        Assert.True(bodyStart >= 0, $"Missing method body start for: {methodMarker}");
        var depth = 0;
        for (var i = bodyStart; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                depth++;
            }
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source.Substring(bodyStart, i - bodyStart + 1);
                }
            }
        }

        throw new InvalidOperationException($"Missing method body end for: {methodMarker}");
    }

    [Fact]
    public void AdmissionBlock_DoesNotStopSnapshotOrTargetSynchronization()
    {
        var coordinator = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistRunCoordinator.cs"));
        var engine = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));

        Assert.Contains("AdmitDueMissingTracksFromLedgerAsync", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaylistReconciliationMode", coordinator, StringComparison.Ordinal);
        Assert.Contains("AdmitDueMissingTracksFromLedgerAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("AdmitCached" + "MissingTracksAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("AdmitMissing" + "TrackRowsAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildSystemicFingerprint", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("new WatchFailureClassification(true", engine, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletedClaimsWithoutLocalIdentity_DoNotRemainPending()
    {
        var engine = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));
        var localIdBranch = engine.IndexOf(
            "if (!libraryDecision.LocalTrackId.HasValue)",
            StringComparison.Ordinal);
        var nextBranch = engine.IndexOf(
            "_libraryRepository.UpdatePlaylistWatchDownloadClaimStatusAsync(",
            localIdBranch,
            StringComparison.Ordinal);

        Assert.True(localIdBranch >= 0);
        Assert.True(nextBranch > localIdBranch);
    }

    [Fact]
    public void CompleteSnapshots_CanRetainUnresolvedSourceTracks()
    {
        var contract = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistCandidateContract.cs"));
        var engine = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistEngine.cs"));

        Assert.DoesNotContain(
            "&& candidates.All(candidate => IsResolvable(source, candidate))",
            contract,
            StringComparison.Ordinal);
        Assert.Contains(
            "var candidateCacheComplete = liveSnapshot.IsComplete;",
            engine,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MissingTrackLedger_PersistsSnapshotMetadataAndDrivesAdmissionOrder()
    {
        var schema = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Services", "Library", "Schema", "library.sql"));
        var database = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Services", "Library", "LibraryDbService.cs"));
        var repository = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var engine = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

        Assert.Contains("source_position INTEGER", schema, StringComparison.Ordinal);
        Assert.Contains("candidate_revision TEXT", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("idx_playlist_watch_track_admission", schema, StringComparison.Ordinal);
        Assert.Contains("EnsureColumnAsync(connection, PlaylistWatchTrackTable, \"source_position\"", database, StringComparison.Ordinal);
        Assert.Contains("EnsureIndexAsync(connection, \"idx_playlist_watch_track_admission\"", database, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT(source, source_id, track_source_id) DO UPDATE SET", repository, StringComparison.Ordinal);
        Assert.Contains("GetDuePlaylistWatchMissingTracksInPriorityOrderAsync", repository, StringComparison.Ordinal);
        Assert.Contains("playlist.sync_priority", repository, StringComparison.Ordinal);
        Assert.Contains("missing.source_position", repository, StringComparison.Ordinal);
        Assert.Contains("Position = statusByTrackId.TryGetValue", engine, StringComparison.Ordinal);
        Assert.Contains("foreach (var candidate in orderedCandidates)", engine, StringComparison.Ordinal);
    }

    [Fact]
    public void TargetMembership_AppliesResolvedIdentitiesWithoutDestructivePartialMirror()
    {
        var sync = File.ReadAllText(Path.Combine(
            Root,
            "DeezSpoTag.Web",
            "Services",
            "PlaylistSyncService.cs"));

        // Every mirror writer must detect the gap...
        Assert.Equal(3, CountOccurrences(sync, "var partialIdentityGap = HasUnresolvedTargetIdentities"));
        // ...and must not do a destructive partial mirror. A writer can express that either inline
        // (the writers that have not moved behind the engine yet) or by handing the gap to the
        // engine as a force-append reason, which the engine turns into add-only. Between them the
        // two forms must cover all three writers, or one of them could mirror destructively.
        Assert.Equal(3, CountOccurrences(sync, "var appendMissingOnly = partialIdentityGap")
            + CountOccurrences(sync, "forceAppendReason: partialIdentityGap"));
        Assert.DoesNotContain(
            "membership was preserved while locally available tracks wait for stored",
            sync,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TargetVerification_IsIndependentAndPlexPlaylistOmissionsDoNotDeleteLibraryIdentities()
    {
        var service = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var repository = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));

        Assert.Contains("ResolvePersistedAvailableTrackRowsAsync", service, StringComparison.Ordinal);
        Assert.Contains("matchSummary.SourceTracks", service, StringComparison.Ordinal);
        Assert.Contains("IsResolvedMembershipVerified(", service, StringComparison.Ordinal);
        Assert.Contains("PlaylistSyncResultKind.IdentityGap", service, StringComparison.Ordinal);
        Assert.DoesNotContain("TryApplyOrScheduleMembershipArtworkAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("GetMediaServerIdentityRefreshFilesAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueTargetAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("RequestLibraryRefreshAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("await _mediaServerRefreshService.RefreshAsync(targetService, cancellationToken)", service, StringComparison.Ordinal);
        Assert.DoesNotContain("HasNoTargetCoverage", service, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildFailedResult", service, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildPartialResult", service, StringComparison.Ordinal);
        Assert.DoesNotContain("public static PlaylistSyncResult Failed(string message)", service, StringComparison.Ordinal);
        Assert.Contains("Failed(string message, PlaylistSyncResultKind kind)", service, StringComparison.Ordinal);
        Assert.DoesNotContain("ShouldAcceptMembershipWithExceptions", service, StringComparison.Ordinal);
        Assert.DoesNotContain("AppendDeferredTargetIdentityMessage", service, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(service, "DeleteMediaServerTrackMetadataAsync("));
        Assert.DoesNotContain("DeleteConfirmedMissingPlexTrackMetadataAsync(", service, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlexRatingKeysByTrackIdsAsync(", service, StringComparison.Ordinal);
        Assert.DoesNotContain("UpsertPlexTrackMetadataAsync(", service, StringComparison.Ordinal);
        Assert.Contains("CheckTrackAvailabilityAsync(", service, StringComparison.Ordinal);
        Assert.Contains("availability == PlexItemAvailability.Missing", service, StringComparison.Ordinal);
        Assert.Contains("DELETE FROM media_server_track_metadata", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("plex_track_metadata", repository, StringComparison.Ordinal);
        Assert.Contains("ORDER BY ranked.missing_priority", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("PARTITION BY lower(job.target_service),", repository, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Success = services.Contains(PlexService, StringComparer.OrdinalIgnoreCase)",
            service,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistVisit_RecordsSyncOnlyAfterLibraryDeterminationAndStoredIds()
    {
        var engine = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var coordinator = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        var repository = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var sync = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));

        // Membership is no longer blocked waiting for art cache.
        Assert.DoesNotContain("playlist_artwork_cache_unavailable", engine, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Playlist artwork must be cached before initial target synchronization.",
            engine,
            StringComparison.Ordinal);
        // The per-playlist visit never schedules target sync (neither membership nor
        // artwork): trigger 1 is recorded by the coordinator after the run reconciles
        // the library, trigger 2 by stored ids in the repository transaction.
        Assert.DoesNotContain("SchedulePlaylistTargetSyncAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobsAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("ScheduleArtworkForTargetAsync", engine, StringComparison.Ordinal);
        Assert.Contains("RequestTargetSyncAfterLibraryReconciliationAsync", coordinator, StringComparison.Ordinal);
        Assert.Contains("RequestWatchlistTargetSyncAsync", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("await WatchlistPerformanceMeasurement.TimeAsync(\"target_membership\", () => ApplyKnownTargetMembershipInlineAsync(", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueMembershipJobsForNewlyResolvedIdentityAsync", File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "MediaServerRefreshOutboxService.cs")), StringComparison.Ordinal);
        Assert.Contains("EnqueueMembershipJobsForNewlyResolvedIdentityAsync", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncPlaylistArtworkToTargetAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueMembershipJobsForResolvedUnsyncedIdentitiesAsync", engine, StringComparison.Ordinal);
        // Partial completions do not enqueue follow-up work from the execution service.
        Assert.DoesNotContain("EnqueueMembershipJobsForResolvedUnsyncedIdentitiesAsync", File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "WatchlistPostDownloadSyncService.cs")), StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistSyncJobAsync", engine, StringComparison.Ordinal);
        Assert.DoesNotContain("EnqueueWatchlistPlaylistArtworkSyncJobAsync", engine, StringComparison.Ordinal);
        // Artwork is NOT applied by the membership sync pass for library targets
        // (it only writes tracks + name/description). The coordinator therefore
        // enqueues one artwork job per target whose applied revision differs from
        // the current stored visual; the worker executes them unchanged.
        Assert.DoesNotContain("ScheduleArtworkForTargetAsync", sync, StringComparison.Ordinal);
        Assert.Contains("SyncPlaylistArtworkToTargetAsync", sync, StringComparison.Ordinal);
        Assert.DoesNotContain("PlaylistArtworkTargetSyncScheduler", sync, StringComparison.Ordinal);
        Assert.Contains("EnqueueWatchlistPlaylistArtworkSyncJobAsync", repository, StringComparison.Ordinal);
        Assert.Contains("EnqueueMissingArtworkJobsAsync", coordinator, StringComparison.Ordinal);
        var consumeStart = coordinator.IndexOf("async Task<PlaylistRunResult> ConsumeAsync()", StringComparison.Ordinal);
        var consumeEnd = coordinator.IndexOf("private async Task ProducePreparedPlaylistsAsync(", consumeStart, StringComparison.Ordinal);
        Assert.True(consumeStart >= 0 && consumeEnd > consumeStart);
        var consumeBody = coordinator[consumeStart..consumeEnd];
        var processIndex = consumeBody.IndexOf("var execution = await TryProcessItemAsync(", StringComparison.Ordinal);
        var artworkIndex = consumeBody.IndexOf("EnqueueMissingArtworkJobsAsync(repository, checkedPlaylist", StringComparison.Ordinal);
        var queueIndex = consumeBody.IndexOf("QueueQuotaReadyAdmission(stoppingToken);", StringComparison.Ordinal);
        Assert.True(processIndex >= 0 && artworkIndex > processIndex && queueIndex > artworkIndex);
        Assert.Contains("EnqueueWatchlistPlaylistArtworkSyncJobAsync", coordinator, StringComparison.Ordinal);
        Assert.Contains("IsPlaylistWatchArtworkRevisionAppliedAsync", coordinator, StringComparison.Ordinal);
        Assert.DoesNotContain("WHEN lower(job.track_id) LIKE 'artwork:%' THEN 0", repository, StringComparison.Ordinal);
        Assert.Contains("ranked.playlist_priority ASC", repository, StringComparison.Ordinal);
    }

    [Fact]
    public void LedgerAdmission_CannotOverwritePlaylistWideCompletionState()
    {
        var engine = File.ReadAllText(Path.Combine(Root, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var body = ExtractMethodBody(engine, "public async Task<IReadOnlyList<PlaylistReconciliationResult>> AdmitDueMissingTracksFromLedgerAsync(");

        Assert.DoesNotContain("UpdatePlaylistStateAsync(", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolvePlaylistRunStatus(", body, StringComparison.Ordinal);
    }
}
