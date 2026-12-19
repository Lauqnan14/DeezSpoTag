using DeezSpoTag.Core.Models.Deezer;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistQueueAdmissionServiceTest
{
    [Fact]
    public async Task Transition_ReadsStateInsideThePerPlaylistGate()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-state-gate-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={Path.Join(tempRoot, "library.db")}"
                })
                .Build();
            await new LibraryDbService(config, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(config, NullLogger<LibraryRepository>.Instance);
            var state = new WatchlistStateService(repository);
            await repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
                Source: "spotify",
                SourceId: "pl-state-gate",
                SnapshotId: "snapshot-before-reset",
                TrackCount: 2,
                BatchNextOffset: null,
                BatchProcessingSnapshotId: null,
                LastCheckedUtc: DateTimeOffset.UtcNow));

            var gate = await PlaylistWatchStateGate.AcquireAsync("spotify", "pl-state-gate", CancellationToken.None);
            Task? transition = null;
            try
            {
                transition = state.TransitionPlaylistAsync(
                    new WatchlistPlaylistStateTransition(
                        "spotify", "pl-state-gate", WatchlistPlaylistState.Backoff, "retry", null, null, null, 1),
                    CancellationToken.None);
                // Bounded observation window: the gate exposes no ordering signal to await,
                // and a global hook on the process-wide gate would itself race parallel
                // tests. The final assertion is the deterministic proof; this wait only
                // makes the pre-fix (read-before-gate) failure reproduce reliably.
                await Task.Delay(100);
                Assert.False(transition.IsCompleted);
                // A reset lands while the writer is waiting for the gate. If the writer had read
                // the row before waiting, it would now write the pre-reset snapshot back.
                await repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
                    Source: "spotify",
                    SourceId: "pl-state-gate",
                    SnapshotId: "snapshot-after-reset",
                    TrackCount: null,
                    BatchNextOffset: null,
                    BatchProcessingSnapshotId: null,
                    LastCheckedUtc: DateTimeOffset.UtcNow));
            }
            finally
            {
                gate.Dispose();
                if (transition is not null)
                {
                    await transition;
                }
            }

            var final = await repository.GetPlaylistWatchStateAsync("spotify", "pl-state-gate");
            Assert.Equal("snapshot-after-reset", final?.SnapshotId);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void DownloadAdmission_IgnoresPlaylistWithoutPrimaryDestinationEvenWhenRoutingRulesExist()
    {
        var preference = new PlaylistWatchPreferenceDto(
            "spotify",
            "playlist-with-routes-only",
            DestinationFolderId: null,
            Service: null,
            SyncTargets: null,
            PreferredEngine: null,
            DownloadEngineOrder: null,
            DownloadVariantMode: "standard",
            SyncMode: null,
            UpdateArtwork: true,
            ReuseSavedArtwork: false,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            RoutingRules: [new PlaylistTrackRoutingRule("genre", "contains", "Gospel", 3, 0)]);

        Assert.False(WatchlistEngine.HasDownloadDestination(preference));
    }

    [Fact]
    public void SelectAdmissionBatch_WaitsUntilQuotaIsFilled()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "a-1", 1, "One"),
            ("playlist-a", "a-2", 2, "Two"),
            ("playlist-a", "a-3", 3, "Three"));

        Assert.Empty(WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 5, allowBelowQuota: false));
        Assert.Equal(
            ["a-1", "a-2", "a-3"],
            WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 5, allowBelowQuota: true)
                .Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void BelowQuotaException_UsesEligibleRows_NotUnmappedOutstandingRows()
    {
        var queueable = CreateMissingRows(
            ("playlist-a", "one", 1, "One"),
            ("playlist-a", "two", 2, "Two"));

        Assert.False(WatchlistEngine.ShouldAllowBelowQuotaFromEligibleRows(50, 50));
        Assert.False(WatchlistEngine.ShouldAllowBelowQuotaFromEligibleRows(64, 50));
        Assert.True(WatchlistEngine.ShouldAllowBelowQuotaFromEligibleRows(41, 50));
        Assert.True(WatchlistEngine.ShouldAllowBelowQuotaFromEligibleRows(2, 50));

        Assert.Equal(
            ["one", "two"],
            WatchlistEngine.SelectAdmissionBatch(
                    queueable, 50, WatchlistEngine.ShouldAllowBelowQuotaFromEligibleRows(2, 50))
                .Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void SelectAdmissionBatch_CompletesArtistAlbumPastQuota()
    {
        var rows = CreateMissingRows(
            ("artist:7", "r1-t1", ArtistWatchQueueOptions.ReleasePositionStride + 1, "Release One"),
            ("artist:7", "r1-t2", ArtistWatchQueueOptions.ReleasePositionStride + 2, "Release One"),
            ("artist:7", "r1-t3", ArtistWatchQueueOptions.ReleasePositionStride + 3, "Release One"),
            ("artist:7", "r2-t1", (2 * ArtistWatchQueueOptions.ReleasePositionStride) + 1, "Release Two"));
        // Artist continuation comes from the verified provider release identity,
        // never from the stride-encoded ledger position.
        rows[0] = rows[0] with { ReleaseIdentity = "deezer:album:artist-release-one" };
        rows[1] = rows[1] with { ReleaseIdentity = "deezer:album:artist-release-one" };
        rows[2] = rows[2] with { ReleaseIdentity = "deezer:album:artist-release-one" };
        rows[3] = rows[3] with { ReleaseIdentity = "deezer:album:artist-release-two" };

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["r1-t1", "r1-t2", "r1-t3"], selected.Select(static row => row.TrackSourceId));
        Assert.DoesNotContain(selected, static row => row.TrackSourceId == "r2-t1");
    }

    [Fact]
    public void ArtistRowsWithoutVerifiedRelease_OnlyBoundaryRecordingSidecarContinues()
    {
        // Same stride positions and album text as the verified case, but no
        // trustworthy release identity: the rows are individual recordings.
        var rows = CreateMissingRows(
            ("artist:7", "r1-t1", ArtistWatchQueueOptions.ReleasePositionStride + 1, "Release One"),
            ("artist:7", "r1-t2", ArtistWatchQueueOptions.ReleasePositionStride + 2, "Release One"),
            ("artist:7", "r1-t3", ArtistWatchQueueOptions.ReleasePositionStride + 3, "Release One"),
            ("artist:7", "r2-t1", (2 * ArtistWatchQueueOptions.ReleasePositionStride) + 1, "Release Two"))
            .Select(static row => row with { ReleaseIdentity = null })
            .ToList();

        Assert.All(rows, static row => Assert.Null(WatchlistEngine.BuildAdmissionReleaseKey(row)));
        Assert.Equal(
            ["r1-t1", "r1-t2"],
            WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false)
                .Select(static row => row.TrackSourceId));

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);
        string? boundaryReleaseKey = null;
        var queued = 0;
        var dispatched = new List<string>();
        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            var releaseKey = WatchlistEngine.BuildAdmissionReleaseKey(row);
            var recordingKey = WatchlistEngine.BuildAdmissionRecordingKey(row);
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queued, 2, boundaryReleaseKey, releaseKey))
            {
                continue;
            }

            Assert.True(service.TryAdmitTrack(1, releaseKey, recordingKey, out var continuation).Allowed);
            Assert.False(continuation);
            service.ConfirmQueuedFile(releaseKey, recordingKey, continuation);
            dispatched.Add(row.TrackSourceId);
            var queuedBeforeRow = queued;
            queued++;
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey, queuedBeforeRow, queued, 2, releaseKey);
        }

        Assert.Equal(["r1-t1", "r1-t2"], dispatched);
        Assert.Equal(2, queued);
        Assert.Null(boundaryReleaseKey);

        // The boundary recording's paired sidecar still continues; its neighbours do not.
        Assert.True(service.TryAdmitTrack(1, null, WatchlistEngine.BuildAdmissionRecordingKey(rows[1]), out var sidecarContinuation).Allowed);
        Assert.True(sidecarContinuation);
        Assert.False(service.TryAdmitTrack(1, null, WatchlistEngine.BuildAdmissionRecordingKey(rows[2]), out _).Allowed);
    }

    [Fact]
    public void AudiomackCandidate_AppliesDeezerAlbumIsrcAndDuration()
    {
        // Audiomack left the album blank and one ISRC missing; the matched Deezer
        // recording supplies both, so grouping uses the real album, never the playlist title.
        var candidate = new PlaylistTrackCandidate(
            "4204125432", null, "Top4", string.Empty, string.Empty, null, 147000, null,
            Array.Empty<string>(), "https://i.audiomack.com/cover.webp", "4204125432");
        var deezerTrack = new GwTrack
        {
            SngId = 4204125432,
            SngTitle = "Top4",
            ArtName = "Scar Mkadinali",
            AlbId = "777001",
            AlbTitle = "Top4",
            Isrc = "QT6G32639473",
            Duration = 147,
            ExplicitLyrics = true,
            PhysicalReleaseDate = "2026-01-15"
        };

        var mapped = WatchlistEngine.ApplyDeezerMetadata(candidate, deezerTrack);

        Assert.Equal("QT6G32639473", mapped.Isrc);
        Assert.Equal("Top4", mapped.Album);
        Assert.Equal("Scar Mkadinali", mapped.Artist);
        Assert.Equal(147000, mapped.DurationMs);
        Assert.True(mapped.Explicit);
        Assert.Equal(2026, mapped.ReleaseYear);
        // Audiomack membership identity is preserved.
        Assert.Equal("4204125432", mapped.TrackSourceId);
        Assert.Equal("4204125432", mapped.DeezerId);
        Assert.Equal("deezer:777001", mapped.ReleaseIdentity);
    }

    [Fact]
    public void CandidateCacheContract_IdentityRevisionIncludesReleaseIdentity()
    {
        var withoutRelease = new PlaylistTrackCandidate(
            "1", "USAAA2600001", "One", "Artist", "Album", null, 180000, null, Array.Empty<string>());
        var withRelease = withoutRelease with { ReleaseIdentity = "deezer:777001" };

        Assert.Equal(5, PlaylistCandidateContract.CurrentCacheSchemaVersion);
        Assert.NotEqual(
            PlaylistCandidateContract.BuildIdentityRevision("deezer", [withoutRelease]),
            PlaylistCandidateContract.BuildIdentityRevision("deezer", [withRelease]));
    }

    [Fact]
    public void CountRemainingQueueableTracks_AudiomackWithoutDeezerIdIsNotQueueable()
    {
        var candidates = new[]
        {
            new PlaylistTrackCandidate("1", "USAAA2600001", "One", "Artist", "Album", null, 180000, null, Array.Empty<string>(), DeezerId: "9001"),
            new PlaylistTrackCandidate("2", "USAAA2600002", "Two", "Artist", "Album", null, 180000, null, Array.Empty<string>(), DeezerId: null)
        };

        Assert.Equal(1, WatchlistEngine.CountRemainingQueueableTracks(
            "audiomack", candidates, Array.Empty<PlaylistWatchTrackStatusDto>(), Array.Empty<string>()));
    }

    [Fact]
    public void AudiomackCandidate_PlaceholderDeezerTrackLeavesCandidateUntouched()
    {
        var candidate = new PlaylistTrackCandidate(
            "101", "USAAA2600001", "One", "Artist", string.Empty, null, 180000, null,
            Array.Empty<string>(), null, "900101");

        var mapped = WatchlistEngine.ApplyDeezerMetadata(candidate, new GwTrack { SngId = 0 });

        Assert.Same(candidate, mapped);
    }

    [Fact]
    public void PlatformLabel_AudiomackIsCapitalized()
    {
        Assert.Equal("Audiomack", WatchlistRunCoordinator.PlatformLabel("audiomack"));
        Assert.Equal("Audiomack", WatchlistRunCoordinator.PlatformLabel("Audiomack"));
    }

    [Fact]
    public void SelectAdmissionBatch_CompletesPlaylistAlbumPastQuota()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "t1", 1, "Same Album"),
            ("playlist-a", "t2", 2, "Same Album"),
            ("playlist-a", "t3", 3, "Same Album"),
            ("playlist-a", "other", 4, "Other Album"));

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["t1", "t2", "t3"], selected.Select(static row => row.TrackSourceId));
        Assert.DoesNotContain(selected, static row => row.TrackSourceId == "other");
    }

    [Fact]
    public void SelectAdmissionBatch_SameAlbumTitleWithDifferentReleaseIdsDoesNotGroup()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "release-one-1", 1, "Same Title"),
            ("playlist-a", "release-two-1", 2, "Same Title"),
            ("playlist-a", "release-one-2", 3, "Same Title"));
        rows[0] = rows[0] with { ReleaseIdentity = "spotify:album:release-one" };
        rows[1] = rows[1] with { ReleaseIdentity = "spotify:album:release-two" };
        rows[2] = rows[2] with { ReleaseIdentity = "spotify:album:release-one" };

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["release-one-1", "release-one-2"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void SelectAdmissionBatch_PlaylistTitleWithoutReleaseIdentityDoesNotGroup()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "one", 1, "Rap 254"),
            ("playlist-a", "two", 2, "Rap 254"),
            ("playlist-a", "three", 3, "Rap 254"))
            .Select(static row => row with { ReleaseIdentity = null })
            .ToList();

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["one", "two"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void AudiomackTracksWithoutAlbums_DoNotInheritPlaylistTitleOrOverflowQuota()
    {
        // Reproduces 30 queued from Rap 254 followed by 35 from Gengetone Gold.
        // The playlist names are not album identities; blank albums must remain
        // distinct track groups when the batch reaches 50.
        var rows = Enumerable.Range(1, 65).Select(index => new PlaylistWatchMissingTrackDto(
            Id: index,
            Source: "audiomack",
            SourceId: index <= 30 ? "34188038" : "30682744",
            TrackSourceId: $"track-{index}",
            Isrc: null,
            SourcePosition: index <= 30 ? index : index - 30,
            Title: $"Track {index}",
            Artist: "Artist",
            Album: string.Empty,
            DurationMs: 180000,
            CoverUrl: null,
            DeezerId: $"90{index}",
            MappingStatus: null,
            Status: "missing",
            SnapshotId: null,
            CandidateRevision: null,
            ProviderReadinessRevision: null,
            QueueUuid: null,
            UpdatedAt: DateTimeOffset.UtcNow)).ToList();

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, 50, allowBelowQuota: false);
        Assert.Equal(50, selected.Count);
        Assert.Equal(20, selected.Count(row => row.SourceId == "30682744"));

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(50);
        string? boundaryReleaseKey = null;
        var queued = 0;
        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            var releaseKey = WatchlistEngine.BuildAdmissionReleaseKey(row);
            var recordingKey = WatchlistEngine.BuildAdmissionRecordingKey(row);
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queued, 50, boundaryReleaseKey, releaseKey))
                continue;
            Assert.True(service.TryAdmitTrack(1, releaseKey, recordingKey, out var continuation).Allowed);
            Assert.False(continuation);
            service.ConfirmQueuedFile(releaseKey, recordingKey, continuation);
            var queuedBeforeRow = queued;
            queued++;
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey, queuedBeforeRow, queued, 50, releaseKey);
        }
        Assert.Equal(50, queued);
        Assert.Null(boundaryReleaseKey);
    }

    [Fact]
    public void SelectAdmissionBatch_DoesNotStartNextAlbumAfterQuotaIsFilled()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "first-1", 1, "First"),
            ("playlist-a", "first-2", 2, "First"),
            ("playlist-a", "second-1", 3, "Second"));

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["first-1", "first-2"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void SelectAdmissionBatch_CompletesInterleavedAlbumWithoutSplittingIt()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "album-1", 1, "Same Album"),
            ("playlist-a", "other-1", 2, "Other Album"),
            ("playlist-a", "album-2", 3, "Same Album"),
            ("playlist-a", "album-3", 4, "Same Album"));

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["album-1", "album-2", "album-3"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void AdmissionDispatchPlanner_ZeroQueuedAttemptsDoNotStopTheBatchFilling()
    {
        // The first two prepared rows queue nothing. Dispatch must keep walking the
        // globally ordered eligible rows until two files have actually queued, then
        // finish only the album that crossed the quota.
        var rows = CreateMissingRows(
            ("playlist-a", "failed-1", 1, "First"),
            ("playlist-a", "failed-2", 2, "First"),
            ("playlist-a", "album-1", 3, "Crossing Album"),
            ("playlist-a", "album-2", 4, "Crossing Album"),
            ("playlist-a", "album-3", 5, "Crossing Album"),
            ("playlist-a", "next-album-1", 6, "Next Album"));
        var queuedByTrackId = new Dictionary<string, int>
        {
            ["failed-1"] = 0,
            ["failed-2"] = 0,
            ["album-1"] = 1,
            ["album-2"] = 1,
            ["album-3"] = 1,
            ["next-album-1"] = 1
        };
        var queuedFiles = 0;
        string? boundaryReleaseKey = null;
        var dispatched = new List<string>();

        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queuedFiles, 2, boundaryReleaseKey, WatchlistEngine.BuildAdmissionReleaseKey(row)))
            {
                continue;
            }

            dispatched.Add(row.TrackSourceId);
            var queuedFilesBeforeRow = queuedFiles;
            queuedFiles += queuedByTrackId[row.TrackSourceId];
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey,
                queuedFilesBeforeRow,
                queuedFiles,
                2,
                WatchlistEngine.BuildAdmissionReleaseKey(row));
        }

        Assert.Equal(["failed-1", "failed-2", "album-1", "album-2", "album-3"], dispatched);
        Assert.Equal(3, queuedFiles);
    }

    [Fact]
    public void SelectAdmissionBatch_GroupsInterleavedVerifiedAlbumsAtFirstAppearance()
    {
        // Verified releases are made contiguous at their first appearance. With a
        // quota of three, Album A occupies the first two files and Album B is the
        // boundary release, so both Album B files are taken whole.
        var rows = CreateMissingRows(
            ("playlist-a", "album-a-1", 1, "Album A"),
            ("playlist-a", "album-b-1", 2, "Album B"),
            ("playlist-a", "album-a-2", 3, "Album A"),
            ("playlist-a", "album-b-2", 4, "Album B"));

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 3, allowBelowQuota: false);

        Assert.Equal(
            ["album-a-1", "album-a-2", "album-b-1", "album-b-2"],
            selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void AdmissionDispatchPlanner_OnlyBoundaryAlbumFinishesAfterQuota()
    {
        // Grouped dispatch order is A, B, C. Album A ends before the quota, Album B
        // contains file three (the configurable quota boundary), and Album C must
        // not start after it. The former "any started album" rule would also have
        // finished A or C; only B may continue.
        var rows = CreateMissingRows(
            ("playlist-a", "album-a-1", 1, "Album A"),
            ("playlist-a", "album-b-1", 2, "Album B"),
            ("playlist-a", "album-c-1", 3, "Album C"),
            ("playlist-a", "album-b-2", 4, "Album B"),
            ("playlist-a", "album-b-3", 5, "Album B"),
            ("playlist-a", "album-a-2", 6, "Album A"));
        var queuedFiles = 0;
        string? boundaryReleaseKey = null;
        var dispatched = new List<string>();

        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queuedFiles, 3, boundaryReleaseKey, WatchlistEngine.BuildAdmissionReleaseKey(row)))
            {
                continue;
            }

            dispatched.Add(row.TrackSourceId);
            var queuedFilesBeforeRow = queuedFiles;
            queuedFiles++;
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey,
                queuedFilesBeforeRow,
                queuedFiles,
                3,
                WatchlistEngine.BuildAdmissionReleaseKey(row));
        }

        Assert.Equal(["album-a-1", "album-a-2", "album-b-1", "album-b-2", "album-b-3"], dispatched);
        Assert.Equal(5, queuedFiles);
    }

    [Fact]
    public void OrderAdmissionRowsByVerifiedRelease_GroupsWithinPlaylistAndPreservesPlaylistPriority()
    {
        // Repository order is playlist-a rows first, then playlist-b rows. Grouping
        // makes each verified release contiguous only inside its own playlist; the
        // shared provider release in playlist-b is not pulled ahead of playlist-a.
        var rows = CreateMissingRows(
            ("playlist-a", "a-x1", 1, "Album X"),
            ("playlist-a", "a-y1", 2, "Album Y"),
            ("playlist-a", "a-x2", 3, "Album X"),
            ("playlist-b", "b-y1", 1, "Album Y"),
            ("playlist-b", "b-x1", 2, "Album X"),
            ("playlist-b", "b-z1", 3, "Album Z"));
        rows[0] = rows[0] with { ReleaseIdentity = "deezer:album:x" };
        rows[1] = rows[1] with { ReleaseIdentity = "deezer:album:y" };
        rows[2] = rows[2] with { ReleaseIdentity = "deezer:album:x" };
        rows[3] = rows[3] with { ReleaseIdentity = "deezer:album:y" };
        rows[4] = rows[4] with { ReleaseIdentity = "deezer:album:x" };
        rows[5] = rows[5] with { ReleaseIdentity = "deezer:album:z" };

        Assert.Equal(
            ["a-x1", "a-x2", "a-y1", "b-y1", "b-x1", "b-z1"],
            WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows).Select(static row => row.TrackSourceId));

        // The continuation key itself is provider-scoped and playlist-free.
        Assert.Equal("deezer:album:x", WatchlistEngine.BuildAdmissionReleaseKey(rows[0]));
        Assert.Equal("deezer:album:x", WatchlistEngine.BuildAdmissionReleaseKey(rows[4]));
        Assert.NotEqual(
            WatchlistEngine.BuildAdmissionAlbumGroupKey(rows[0]),
            WatchlistEngine.BuildAdmissionAlbumGroupKey(rows[4]));
    }

    [Fact]
    public void AdmissionDispatchPlanner_VerifiedBoundaryReleaseContinuesAcrossPlaylists()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "a-x1", 1, "Album X"),
            ("playlist-a", "a-x2", 2, "Album X"),
            ("playlist-b", "b-x1", 1, "Album X"),
            ("playlist-b", "b-y1", 2, "Album Y"),
            ("playlist-b", "b-x2", 3, "Album X"),
            ("playlist-b", "b-z1", 4, "Album Z"));
        rows[0] = rows[0] with { ReleaseIdentity = "deezer:album:x" };
        rows[1] = rows[1] with { ReleaseIdentity = "deezer:album:x" };
        rows[2] = rows[2] with { ReleaseIdentity = "deezer:album:x" };
        rows[3] = rows[3] with { ReleaseIdentity = "deezer:album:y" };
        rows[4] = rows[4] with { ReleaseIdentity = "deezer:album:x" };
        rows[5] = rows[5] with { ReleaseIdentity = "deezer:album:z" };

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(3);
        string? boundaryReleaseKey = null;
        var queued = 0;
        var dispatched = new List<string>();
        var continuations = new List<bool>();
        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            var releaseKey = WatchlistEngine.BuildAdmissionReleaseKey(row);
            var recordingKey = WatchlistEngine.BuildAdmissionRecordingKey(row);
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queued, 3, boundaryReleaseKey, releaseKey))
            {
                continue;
            }

            Assert.True(service.TryAdmitTrack(1, releaseKey, recordingKey, out var continuation).Allowed);
            service.ConfirmQueuedFile(releaseKey, recordingKey, continuation);
            dispatched.Add(row.TrackSourceId);
            continuations.Add(continuation);
            var queuedBeforeRow = queued;
            queued++;
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey, queuedBeforeRow, queued, 3, releaseKey);
        }

        // File three (b-x1) crosses the quota in playlist-b; only that verified
        // release finishes, ahead of the interleaved Y/Z rows from the same playlist.
        Assert.Equal(["a-x1", "a-x2", "b-x1", "b-x2"], dispatched);
        Assert.Equal([false, false, false, true], continuations);
        Assert.Equal(4, queued);
        Assert.Equal("deezer:album:x", boundaryReleaseKey);
    }

    [Fact]
    public void AdmissionDispatchPlanner_SameTitleDifferentReleaseAcrossPlaylistsDoesNotContinue()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "a-one-1", 1, "Same Title"),
            ("playlist-a", "a-one-2", 2, "Same Title"),
            ("playlist-b", "b-two-1", 1, "Same Title"));
        rows[0] = rows[0] with { ReleaseIdentity = "spotify:album:release-one" };
        rows[1] = rows[1] with { ReleaseIdentity = "spotify:album:release-one" };
        rows[2] = rows[2] with { ReleaseIdentity = "spotify:album:release-two" };

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);
        string? boundaryReleaseKey = null;
        var queued = 0;
        var dispatched = new List<string>();
        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            var releaseKey = WatchlistEngine.BuildAdmissionReleaseKey(row);
            var recordingKey = WatchlistEngine.BuildAdmissionRecordingKey(row);
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queued, 2, boundaryReleaseKey, releaseKey))
            {
                continue;
            }

            Assert.True(service.TryAdmitTrack(1, releaseKey, recordingKey, out var continuation).Allowed);
            service.ConfirmQueuedFile(releaseKey, recordingKey, continuation);
            dispatched.Add(row.TrackSourceId);
            var queuedBeforeRow = queued;
            queued++;
            boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                boundaryReleaseKey, queuedBeforeRow, queued, 2, releaseKey);
        }

        Assert.Equal(["a-one-1", "a-one-2"], dispatched);
        Assert.Equal(2, queued);
        Assert.Equal("spotify:album:release-one", boundaryReleaseKey);
        Assert.False(service.TryAdmitTrack(1, "spotify:album:release-two", "spotify:playlist-b:track:b-two-1", out _).Allowed);
    }

    [Fact]
    public void SelectAdmissionBatch_DistinctPlaylistAlbumsDoNotExceedLimit()
    {
        var rows = CreateMissingRows(
            ("playlist-a", "one", 1, "Album One"),
            ("playlist-a", "two", 2, "Album Two"),
            ("playlist-a", "three", 3, "Album Three"));

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 2, allowBelowQuota: false);

        Assert.Equal(["one", "two"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void BoundaryAlbumContinuation_OnlyContinuesAlbumThatCrossedQuota()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);

        Assert.True(service.TryAdmitTrack(1, "release:a", "recording:a1", out var firstContinuation).Allowed);
        Assert.False(firstContinuation);
        service.ConfirmQueuedFile("release:a", "recording:a1", firstContinuation);

        Assert.True(service.TryAdmitTrack(1, "release:b", "recording:b1", out var boundaryContinuation).Allowed);
        Assert.False(boundaryContinuation);
        service.ConfirmQueuedFile("release:b", "recording:b1", boundaryContinuation);
        Assert.Equal(0, service.GetRemaining());

        // Only the album containing the confirmed boundary file may continue.
        Assert.True(service.TryAdmitTrack(1, "release:b", "recording:b2", out var continuation).Allowed);
        Assert.True(continuation);
        Assert.Equal(0, service.GetRemaining());
        Assert.Equal(3, service.GetBatchActiveCount());

        Assert.False(service.TryAdmitTrack(1, "release:a", "recording:a2", out var earlierContinuation).Allowed);
        Assert.False(earlierContinuation);
        Assert.False(service.TryAdmitTrack(1, "release:c", "recording:c1", out var otherContinuation).Allowed);
        Assert.False(otherContinuation);
        Assert.False(service.TryAdmitTrack().Allowed);

        // Releasing a failed continuation does not refund normal quota or move the boundary.
        service.Release(1, continuation);
        Assert.Equal(0, service.GetRemaining());
        Assert.Equal(2, service.GetBatchActiveCount());
        Assert.True(service.TryAdmitTrack(1, "release:b", "recording:b3", out var resumedContinuation).Allowed);
        Assert.True(resumedContinuation);
    }

    [Fact]
    public void FailedBoundaryAttempt_DoesNotEstablishBoundaryRelease()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(1);

        Assert.True(service.TryAdmitTrack(1, "release:x", "recording:x1", out var failedContinuation).Allowed);
        service.Release(1, failedContinuation);
        Assert.Equal(1, service.GetRemaining());

        Assert.True(service.TryAdmitTrack(1, "release:y", "recording:y1", out var boundaryContinuation).Allowed);
        service.ConfirmQueuedFile("release:y", "recording:y1", boundaryContinuation);

        Assert.False(service.TryAdmitTrack(1, "release:x", "recording:x2", out _).Allowed);
        Assert.True(service.TryAdmitTrack(1, "release:y", "recording:y2", out var continuation).Allowed);
        Assert.True(continuation);
    }

    [Fact]
    public void BoundarySidecar_UsesRecordingIdentityWhenNoVerifiedReleaseExists()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(1);

        Assert.True(service.TryAdmitTrack(1, null, "recording:1", out var primaryContinuation).Allowed);
        service.ConfirmQueuedFile(null, "recording:1", primaryContinuation);

        // The paired Atmos sidecar of the boundary recording is allowed...
        Assert.True(service.TryAdmitTrack(1, null, "recording:1", out var sidecarContinuation).Allowed);
        Assert.True(sidecarContinuation);
        service.ConfirmQueuedFile(null, "recording:1", sidecarContinuation);

        // ...but no other recording gains an exception from it.
        Assert.False(service.TryAdmitTrack(1, null, "recording:2", out _).Allowed);
        Assert.False(service.TryAdmitTrack(1, "release:other", "recording:2", out _).Allowed);
    }

    [Fact]
    public void SidecarCrossingQuota_EstablishesItsRecordingAlbumAsBoundary()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);

        Assert.True(service.TryAdmitTrack(1, "release:a", "recording:a1", out var primaryContinuation).Allowed);
        service.ConfirmQueuedFile("release:a", "recording:a1", primaryContinuation);
        Assert.True(service.TryAdmitTrack(1, "release:a", "recording:a1", out var sidecarContinuation).Allowed);
        Assert.False(sidecarContinuation);
        service.ConfirmQueuedFile("release:a", "recording:a1", sidecarContinuation);
        Assert.Equal(0, service.GetRemaining());

        Assert.True(service.TryAdmitTrack(1, "release:a", "recording:a2", out var continuation).Allowed);
        Assert.True(continuation);
        Assert.False(service.TryAdmitTrack(1, "release:b", "recording:b1", out _).Allowed);
    }

    [Fact]
    public void AdmissionDispatchPlanner_DualSidecarCountsTowardQuotaAndBoundaryReleaseFinishes()
    {
        // Dual-quality rows queue two files each (primary + Atmos sidecar). Every
        // file counts: A1's sidecar is file two and crosses the quota, making
        // release X the boundary, so A2's pair finishes as continuations while
        // the unrelated release never starts. This mirrors the dispatch loop's
        // per-file confirmations against the real admission service.
        var rows = CreateMissingRows(
            ("playlist-a", "a1", 1, "Album X"),
            ("playlist-a", "a2", 2, "Album X"),
            ("playlist-a", "other", 3, "Album Y"));
        rows[0] = rows[0] with { ReleaseIdentity = "deezer:album:dual-x" };
        rows[1] = rows[1] with { ReleaseIdentity = "deezer:album:dual-x" };
        rows[2] = rows[2] with { ReleaseIdentity = "deezer:album:dual-y" };

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);
        string? boundaryReleaseKey = null;
        var queued = 0;
        var files = new List<string>();
        var continuations = new List<bool>();
        foreach (var row in WatchlistEngine.OrderAdmissionRowsByVerifiedRelease(rows))
        {
            var releaseKey = WatchlistEngine.BuildAdmissionReleaseKey(row);
            var recordingKey = WatchlistEngine.BuildAdmissionRecordingKey(row);
            if (!WatchlistEngine.ShouldDispatchNextAdmissionRow(queued, 2, boundaryReleaseKey, releaseKey))
            {
                continue;
            }

            for (var fileIndex = 0; fileIndex < 2; fileIndex++)
            {
                Assert.True(service.TryAdmitTrack(1, releaseKey, recordingKey, out var continuation).Allowed);
                service.ConfirmQueuedFile(releaseKey, recordingKey, continuation);
                files.Add($"{row.TrackSourceId}:{(fileIndex == 0 ? "primary" : "sidecar")}");
                continuations.Add(continuation);
                var queuedBeforeFile = queued;
                queued++;
                boundaryReleaseKey = WatchlistEngine.RecordSuccessfulAdmissionBoundary(
                    boundaryReleaseKey, queuedBeforeFile, queued, 2, releaseKey);
            }
        }

        Assert.Equal(["a1:primary", "a1:sidecar", "a2:primary", "a2:sidecar"], files);
        Assert.Equal([false, false, true, true], continuations);
        Assert.Equal(4, queued);
        Assert.Equal("deezer:album:dual-x", boundaryReleaseKey);
    }

    [Fact]
    public void BeginRun_GrantsTheFullHardQuotaWithNoTopUpCapacity()
    {
        var service = new WatchlistQueueAdmissionService();

        _ = service.BeginRun(50);

        Assert.Equal(50, service.GetBatchLimit());
        Assert.Equal(50, service.GetRemaining());
        Assert.Equal(0, service.GetBatchActiveCount());
        Assert.True(service.TryReserve(50));
        Assert.Equal(50, service.GetBatchActiveCount());
        Assert.Equal(0, service.GetRemaining());
        Assert.False(service.TryReserve(1));
        Assert.False(service.TryAdmitTrack().Allowed);
    }

    [Fact]
    public void BuildBatchUnsettledBlockReason_DescribesDestinationWait()
    {
        Assert.Equal(
            "Waiting for 50 watchlist download claim(s) owned by live queue rows to finish downloading or move to their destination folder.",
            WatchlistQueueAdmissionService.BuildBatchUnsettledBlockReason(50));
    }

    [Fact]
    public void Release_ReturnsOnlyReservedCapacityUpToTheLimit()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(3);

        Assert.True(service.TryReserve(2));
        service.Release(1);
        service.Release(5);

        Assert.Equal(3, service.GetRemaining());
        Assert.Equal(0, service.GetBatchActiveCount());
    }

    private static List<PlaylistWatchMissingTrackDto> CreateMissingRows(
        params (string SourceId, string TrackId, int Position, string Album)[] rows)
    {
        var result = new List<PlaylistWatchMissingTrackDto>(rows.Length);
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            result.Add(new PlaylistWatchMissingTrackDto(
                Id: index + 1,
                Source: "spotify",
                SourceId: row.SourceId,
                TrackSourceId: row.TrackId,
                Isrc: null,
                SourcePosition: row.Position,
                Title: row.TrackId,
                Artist: "Artist",
                Album: row.Album,
                DurationMs: 180000,
                CoverUrl: null,
                DeezerId: null,
                MappingStatus: null,
                Status: "missing",
                SnapshotId: null,
                CandidateRevision: null,
                ProviderReadinessRevision: null,
                QueueUuid: null,
                UpdatedAt: DateTimeOffset.UtcNow,
                ReleaseIdentity: $"spotify:album:{row.Album.Trim().ToLowerInvariant()}"));
        }

        return result;
    }

    [Fact]
    public void IncompletePlaylistState_RoundTripsThroughPersistedStatus()
    {
        var state = WatchlistStateService.Parse("incomplete");

        Assert.Equal("Incomplete", state.ToString());
        Assert.Equal("incomplete", WatchlistStateService.ToPersistedStatus(state));
    }

    [Fact]
    public void GetRemaining_WhenNoRunActive_DeniesWatchlistQueueing()
    {
        var service = new WatchlistQueueAdmissionService();

        Assert.Equal(0, service.GetRemaining());
        Assert.False(service.TryReserve(1));
    }

    [Fact]
    public void BeginRun_TracksRemainingBudget()
    {
        var service = new WatchlistQueueAdmissionService();
        var token = service.BeginRun(5);

        Assert.Equal(5, service.GetRemaining());
        Assert.True(service.TryReserve(2));
        Assert.Equal(3, service.GetRemaining());

        service.EndRun(token);
        Assert.Equal(0, service.GetRemaining());
    }

    [Fact]
    public void OrderedLedgerAdmission_FillsExactlyTheConfiguredQuotaWithoutSkippingAhead()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(3);
        var orderedRows = new[] { "priority-1-track-1", "priority-1-track-2", "priority-2-track-1", "priority-2-track-2" };
        var admitted = new List<string>();

        foreach (var row in orderedRows)
        {
            if (!service.TryAdmitTrack().Allowed)
            {
                break;
            }
            admitted.Add(row);
        }

        Assert.Equal(orderedRows[..3], admitted);
        Assert.Equal(0, service.GetRemaining());
    }

    [Fact]
    public void Release_ReturnsUnusedReservationWithoutExceedingRunLimit()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(3);

        Assert.True(service.TryReserve(2));
        service.Release(1);
        service.Release(5);

        Assert.Equal(3, service.GetRemaining());
    }

    [Fact]
    public void TryReserve_DoesNotPartiallyReserveBeyondRemainingBudget()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(2);

        Assert.False(service.TryReserve(3));
        Assert.Equal(2, service.GetRemaining());
    }

    [Fact]
    public void TryReserve_ConcurrentCallersCannotExceedRunLimit()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(10);
        var reserved = 0;

        Parallel.For(
            0,
            50,
            _ =>
            {
                if (service.TryReserve(1))
                {
                    Interlocked.Increment(ref reserved);
                }
            });

        Assert.Equal(10, reserved);
        Assert.Equal(0, service.GetRemaining());
    }

    [Fact]
    public void EndRun_IgnoresStaleToken()
    {
        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(4);
        var activeToken = service.BeginRun(6);

        service.EndRun(activeToken - 1);

        Assert.Equal(6, service.GetRemaining());
    }

    [Fact]
    public void EmptyBudget_ReturnsRunBudgetDecision()
    {
        var service = new WatchlistQueueAdmissionService();
        var token = service.BeginRun(0);

        var decision = service.TryAdmitTrack();
        Assert.False(decision.Allowed);
        Assert.Equal(WatchQueueStopReason.RunBudget, decision.Reason);

        service.EndRun(token);
    }

    [Fact]
    public void AttemptedIdentities_SkipDuplicatesForTheWholeRun()
    {
        var service = new WatchlistQueueAdmissionService();
        var token = service.BeginRun(2);
        var firstKeys = new[] { "isrc:usrc17600001", "deezer:111" };
        var sameFileDifferentPlaylist = new[] { "isrc:usrc17600001", "spotify:abc" };
        var uniqueFile = new[] { "isrc:usrc17600002" };

        Assert.False(service.HasAnyAttemptedIdentity(firstKeys));
        Assert.True(service.TryReserve(1));
        service.RememberAttemptedIdentities(firstKeys);

        Assert.True(service.HasAnyAttemptedIdentity(sameFileDifferentPlaylist));
        Assert.Equal(1, service.GetRemaining());
        Assert.False(service.HasAnyAttemptedIdentity(uniqueFile));

        Assert.True(service.TryReserve(1));
        service.RememberAttemptedIdentities(uniqueFile);
        Assert.Equal(0, service.GetRemaining());
        Assert.False(service.TryReserve(1));

        service.EndRun(token);
        Assert.False(service.HasAnyAttemptedIdentity(firstKeys));
        Assert.Equal(0, service.GetRemaining());

        var nextRun = service.BeginRun(2);
        Assert.False(service.HasAnyAttemptedIdentity(firstKeys));
        service.EndRun(nextRun);
    }

    [Fact]
    public void BuildWatchIdentityKeys_MatchTheSameFileAcrossPlaylists()
    {
        var deezerIntent = new DownloadIntent
        {
            Isrc = "USRC17600001",
            DeezerId = "111",
            Title = "Same Song",
            Artist = "Same Artist",
            DurationMs = 180000
        };
        var spotifyIntent = new DownloadIntent
        {
            Isrc = "usrc17600001",
            SpotifyId = "spotify-track",
            Title = "Same Song",
            Artist = "Same Artist",
            DurationMs = 180000
        };

        var deezerKeys = WatchlistEngine.BuildWatchIdentityKeys("dz-1", "USRC17600001", deezerIntent);
        var spotifyKeys = WatchlistEngine.BuildWatchIdentityKeys("sp-1", "USRC17600001", spotifyIntent);

        var service = new WatchlistQueueAdmissionService();
        _ = service.BeginRun(50);
        service.RememberAttemptedIdentities(deezerKeys);

        Assert.Contains("isrc:USRC17600001", deezerKeys, StringComparer.OrdinalIgnoreCase);
        Assert.True(service.HasAnyAttemptedIdentity(spotifyKeys));
        Assert.Contains(deezerKeys, key => key.StartsWith("meta:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvaluateQueueGate_AllowsAdmitWhenDownloadPipelineIsBusy()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-admit-pipeline-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(tempRoot, "queue.db")}"
                })
                .Build();
            var queueRepository = new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);
            await queueRepository.EnqueueAsync(
                new DownloadQueueItem(
                    Id: 0,
                    QueueUuid: "pipeline-busy",
                    Engine: "qobuz",
                    ArtistName: "Artist",
                    TrackTitle: "Busy",
                    Isrc: null,
                    DeezerTrackId: null,
                    DeezerAlbumId: null,
                    DeezerArtistId: null,
                    SpotifyTrackId: null,
                    SpotifyAlbumId: null,
                    SpotifyArtistId: null,
                    AppleTrackId: null,
                    AppleAlbumId: null,
                    AppleArtistId: null,
                    DurationMs: null,
                    DestinationFolderId: 1,
                    QualityRank: null,
                    QueueOrder: null,
                    ContentType: "stereo",
                    Status: "queued",
                    PayloadJson: "{}",
                    Progress: 0,
                    Downloaded: 0,
                    Failed: 0,
                    Error: null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.True(await queueRepository.HasActiveDownloadPipelineAsync(CancellationToken.None));

            var service = new WatchlistQueueAdmissionService();
            var decision = await service.EvaluateQueueGateAsync(CancellationToken.None);

            Assert.True(decision.Allowed);
            Assert.Equal(WatchQueueStopReason.None, decision.Reason);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void EvaluateQueueGate_StillDeniesWhenOrchestrationIsPaused()
    {
        var admission = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistQueueAdmissionService.cs"));
        var threeArgStart = admission.IndexOf(
            "public async Task<WatchlistQueueAdmissionDecision> EvaluateQueueGateAsync(\n        DownloadOrchestrationService orchestrationService,",
            StringComparison.Ordinal);
        Assert.True(threeArgStart >= 0);
        var threeArgEnd = admission.IndexOf(
            "public async Task<WatchlistQueueAdmissionDecision> EvaluateQueueGateAsync(\n        CancellationToken cancellationToken)",
            threeArgStart + 1,
            StringComparison.Ordinal);
        var threeArgBody = admission[threeArgStart..threeArgEnd];
        Assert.Contains("EvaluateDownloadGateAsync(orchestrationService, cancellationToken)", threeArgBody, StringComparison.Ordinal);
        Assert.Contains("WatchQueueStopReason.DownloadGate", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("HasActiveDownloadPipelineAsync", admission, StringComparison.Ordinal);
        // The admission service no longer depends on the download queue at all.
        Assert.DoesNotContain("DownloadQueueRepository", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("DeezSpoTag.Services.Download.Queue", admission, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "online", false, false, true)]
    [InlineData(true, "online", true, true, true)]
    [InlineData(true, "online", true, false, false)]
    [InlineData(true, "offline", false, true, true)]
    [InlineData(true, "degraded", false, true, true)]
    [InlineData(true, "rate_limited", false, true, true)]
    [InlineData(false, "online", false, true, false)]
    public void PublicApiReadiness_UsesSessionValidityNotDiagnosticHealth(
        bool enabled,
        string status,
        bool requiresVerification,
        bool verificationValid,
        bool expected)
    {
        Assert.Equal(
            expected,
            WatchlistPublicApiReadinessService.IsProviderUsable(
                enabled,
                status,
                requiresVerification,
                verificationValid));
    }

}
