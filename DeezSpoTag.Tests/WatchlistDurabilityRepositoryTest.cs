using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistDurabilityRepositoryTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private IConfiguration _configuration = default!;
    private LibraryRepository _repository = default!;
    private DownloadQueueRepository _queueRepository = default!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watch-durability-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Join(_tempRoot, "library.db");
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={_dbPath}",
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_tempRoot, "queue.db")}"
            })
            .Build();
        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _repository = NewRepository();
        _queueRepository = new DownloadQueueRepository(_configuration, NullLogger<DownloadQueueRepository>.Instance);
    }

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup.
        }

        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("provider_io")]
    public async Task NonThrottleCircuitStillClearsNormally(string? fingerprint)
    {
        await _repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            "playlist", "tidal", true, DateTimeOffset.UtcNow.AddMinutes(5), "Unavailable", fingerprint, 3));
        await _repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            "playlist", "tidal", false, null, null, null, 0));
        Assert.False((await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "tidal"))!.IsOpen);
    }

    [Fact]
    public async Task SnapshotCompletion_IsIndependentOfOperationalAndSyncStatusUntilSnapshotChanges()
    {
        const string id = "snapshot-completion";
        await _repository.AddPlaylistWatchlistAsync("boomplay", id, new PlaylistWatchlistMetadataInput("Snapshot", null, null, 2));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "boomplay", id, "v1", 2, null, null, DateTimeOffset.UtcNow, "completed"));
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("boomplay", id, "v1", "[]", 4, "identity", "provider", true);
        foreach (var status in new[] { "completed", "incomplete", "waiting_for_target_sync", "media_sync_blocked", "source_failure" })
        {
            await ExecuteSqlAsync("UPDATE playlist_watch_state SET last_run_status=@status WHERE source_id=@id;", ("status", status), ("id", id));
            var row = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
            Assert.Equal("complete", JsonSerializer.SerializeToElement(row).GetProperty("SnapshotStatus").GetString());
            Assert.Equal(0, row.SyncedTrackCount);
            Assert.Equal(2, row.IncompleteTrackCount);
        }
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("boomplay", id, "v2", "[]", 4, "identity", "provider", true);
        Assert.Equal("changed", JsonSerializer.SerializeToElement(Assert.Single(await _repository.GetPlaylistWatchlistAsync())).GetProperty("SnapshotStatus").GetString());
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "boomplay", id, "v2", 2, null, null, DateTimeOffset.UtcNow, "incomplete"));
        Assert.Equal("complete", JsonSerializer.SerializeToElement(Assert.Single(await _repository.GetPlaylistWatchlistAsync())).GetProperty("SnapshotStatus").GetString());
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("boomplay", id, "v3", "[]", 4, "identity", "provider", false);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "boomplay", id, "v3", 2, null, null, DateTimeOffset.UtcNow, "incomplete"));
        Assert.Equal("incomplete", JsonSerializer.SerializeToElement(Assert.Single(await _repository.GetPlaylistWatchlistAsync())).GetProperty("SnapshotStatus").GetString());
    }

    [Fact]
    public async Task ConfirmedThrottleCannotBeShortenedOrClearedByAnOlderSuccess()
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        await _repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            "playlist", "tidal", true, deadline, "Throttle", "http_429", 1));
        await _repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            "playlist", "tidal", true, deadline.AddMinutes(-10), "Throttle", "http_429", 1));
        Assert.Equal(deadline, (await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "tidal"))!.OpenUntilUtc);
        await _repository.UpsertWatchlistSourceCircuitStateAsync(new LibraryRepository.WatchlistSourceCircuitStateUpsertInput(
            "playlist", "tidal", false, null, null, null, 0));
        var current = await _repository.GetWatchlistSourceCircuitStateAsync("playlist", "tidal");
        Assert.True(current!.IsOpen);
        Assert.Equal(deadline, current.OpenUntilUtc);
    }

    [Fact]
    public async Task MetadataOnlyRequestReadsOmitPayloadAndKeepDefaultCompatibility()
    {
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "lean");
        var fetch = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.True(await _repository.PublishPreparedWatchlistPlaylistAsync("spotify", "lean", fetch.Generation, "large-payload"));
        var published = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.Equal("large-payload", published.PreparedSnapshotJson);
        var method = typeof(LibraryRepository).GetMethod("GetWatchlistReconciliationRequestsAsync")!;
        Assert.Equal(3, method.GetParameters().Length);
        var rows = await (Task<IReadOnlyList<WatchlistReconciliationRequestDto>>)method.Invoke(_repository, new object?[] { CancellationToken.None, null, false })!;
        var lean = Assert.Single(rows);
        Assert.Null(lean.PreparedSnapshotJson);
        Assert.Equal(published.Generation, lean.Generation);
        Assert.Equal("reconcile", lean.Stage);
    }

    [Fact]
    public async Task OwnedPayloadRejectsWrongGenerationOwnerOrExpiredLease()
    {
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "owned");
        var fetch = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.True(await _repository.PublishPreparedWatchlistPlaylistAsync("spotify", "owned", fetch.Generation, "owned-payload"));
        var method = typeof(LibraryRepository).GetMethod("GetOwnedPreparedWatchlistSnapshotAsync");
        Assert.NotNull(method);
        Task<string?> Load(string generation, string owner) => (Task<string?>)method!.Invoke(_repository,
            new object[] { "spotify", "owned", generation, owner, CancellationToken.None })!;
        Assert.Null(await Load(fetch.Generation, "worker"));
        var claimMethod = typeof(LibraryRepository).GetMethod("ClaimDueWatchlistReconciliationRequestsAsync")!;
        Assert.Equal(7, claimMethod.GetParameters().Length);
        var rows = await (Task<IReadOnlyList<WatchlistReconciliationRequestDto>>)claimMethod.Invoke(_repository,
            new object?[] { 1, TimeSpan.FromMinutes(1), "worker", CancellationToken.None, "reconcile", "spotify:owned", false })!;
        var owned = Assert.Single(rows);
        Assert.Null(owned.PreparedSnapshotJson);
        Assert.Equal(Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync()).Generation, owned.Generation);
        Assert.Equal("processing", owned.Status);
        Assert.Equal("worker", owned.LeaseOwner);
        Assert.NotNull(owned.LeaseUntilUtc);
        Assert.Equal("owned-payload", await Load(owned.Generation, "worker"));
        Assert.Null(await Load("obsolete", "worker"));
        Assert.Null(await Load(owned.Generation, "other-worker"));
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE watchlist_reconciliation_request SET lease_until_utc='2000-01-01T00:00:00Z';";
        await command.ExecuteNonQueryAsync();
        Assert.Null(await Load(owned.Generation, "worker"));
        Assert.Equal("owned-payload", Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync()).PreparedSnapshotJson);
    }

    [Fact]
    public async Task PreparedRequests_ExpiredLeaseIsReclaimedWithoutChangingTheSnapshot()
    {
        await _repository.AddPlaylistWatchlistAsync("spotify", "recovery", new PlaylistWatchlistMetadataInput("Recovery", null, null, 2));
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "recovery");
        var fetch = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        Assert.True(await _repository.PublishPreparedWatchlistPlaylistAsync("spotify", "recovery", fetch.Generation, "payload"));
        Assert.Null(await _repository.GetPlaylistTrackCandidateCacheAsync("spotify", "recovery"));
        var old = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "dead-worker", stage: "reconcile"));
        Assert.Empty(await NewRepository().ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "live-worker", stage: "reconcile"));
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE watchlist_reconciliation_request SET lease_until_utc='2000-01-01T00:00:00Z';";
            await command.ExecuteNonQueryAsync();
        }
        var recovered = Assert.Single(await NewRepository().ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "live-worker", stage: "reconcile"));
        Assert.Equal(old.Generation, recovered.Generation);
        Assert.Equal("payload", recovered.PreparedSnapshotJson);
        Assert.Equal(0, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([old], "dead-worker"));
        Assert.Equal(0, await _repository.RenewClaimedWatchlistReconciliationRequestsAsync("dead-worker", TimeSpan.FromMinutes(1), requests: [old]));
        Assert.Equal(1, await _repository.RenewClaimedWatchlistReconciliationRequestsAsync("live-worker", TimeSpan.FromMinutes(1), requests: [recovered]));
        Assert.True(await _repository.RemovePlaylistWatchlistAsync("spotify", "recovery"));
        Assert.Empty(await _repository.GetWatchlistReconciliationRequestsAsync());
    }

    [Fact]
    public async Task PreparedRequests_SurviveReopenAndCannotLoseANewerGeneration()
    {
        await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "prepared");
        var initial = Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
        var generationProperty = initial.GetType().GetProperty("Generation");
        Assert.NotNull(generationProperty);
        var publish = typeof(LibraryRepository).GetMethod("PublishPreparedWatchlistPlaylistAsync");
        Assert.NotNull(publish);
        var generation = (string)generationProperty.GetValue(initial)!;
        Assert.True(await (Task<bool>)publish.Invoke(_repository, ["spotify", "prepared", generation, "{\"version\":1}", CancellationToken.None])!);
        var reopened = NewRepository();
        var prepared = Assert.Single(await reopened.GetWatchlistReconciliationRequestsAsync());
        Assert.Equal("reconcile", prepared.GetType().GetProperty("Stage")!.GetValue(prepared));
        Assert.Equal("{\"version\":1}", prepared.GetType().GetProperty("PreparedSnapshotJson")!.GetValue(prepared));
        Assert.Empty(await reopened.ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "fetcher"));
        var claimMethod = typeof(LibraryRepository).GetMethod("ClaimDueWatchlistReconciliationRequestsAsync")!;
        var claimed = Assert.Single(await (Task<IReadOnlyList<WatchlistReconciliationRequestDto>>)claimMethod.Invoke(
            reopened, [1, TimeSpan.FromMinutes(1), "consumer", CancellationToken.None, "reconcile", null, true])!);
        await reopened.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "prepared");
        Assert.Equal(0, await reopened.RenewClaimedWatchlistReconciliationRequestsAsync("consumer", TimeSpan.FromMinutes(1), requests: [claimed]));
        Assert.Equal(0, await reopened.CompleteClaimedWatchlistReconciliationRequestsAsync([claimed], "consumer"));
        var refreshed = Assert.Single(await reopened.GetWatchlistReconciliationRequestsAsync());
        Assert.Equal("fetch", refreshed.GetType().GetProperty("Stage")!.GetValue(refreshed));
        Assert.NotEqual(generationProperty.GetValue(claimed), generationProperty.GetValue(refreshed));
        Assert.Equal(0, await reopened.RetryClaimedWatchlistReconciliationRequestsAsync([claimed], "consumer", "old failure"));
        Assert.False(await (Task<bool>)publish.Invoke(reopened, ["spotify", "prepared", generation, "old", CancellationToken.None])!);
    }

    [Fact]
    public async Task ReconciliationRequests_AreDurableCoalescedAndCannotLoseAConcurrentRefresh()
    {
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", " Spotify ", " list-a "));
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "deezer", "list-b"));

        var persistedRepository = NewRepository();
        var original = await persistedRepository.GetWatchlistReconciliationRequestsAsync();
        Assert.Equal(2, original.Count);
        Assert.Contains(original, request => request.Kind == "playlist" && request.Source == "spotify" && request.Identifier == "list-a");
        Assert.Contains(original, request => request.Kind == "playlist" && request.Source == "deezer" && request.Identifier == "list-b");

        var initiallyClaimed = await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            2, TimeSpan.FromMinutes(1), "worker-a");
        var originalListA = Assert.Single(initiallyClaimed, request => request.Identifier == "list-a");
        await Task.Delay(5);
        Assert.False(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "list-a"));
        Assert.Equal(0, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([originalListA], "worker-a"));
        Assert.Equal(2, await _repository.GetWatchlistReconciliationRequestCountAsync());

        var refreshedListA = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMinutes(1), "worker-b"));
        Assert.Equal(1, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([refreshedListA], "worker-b"));

        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("all", null, null));
        var global = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMinutes(1), "worker-c"));
        Assert.Equal("all", global.Kind);
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "tidal", "list-c"));
        Assert.Equal(1, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([global], "worker-c"));

        var originalListB = Assert.Single(initiallyClaimed, request => request.Identifier == "list-b");
        Assert.Equal(1, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([originalListB], "worker-a"));
        var targeted = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMinutes(1), "worker-d"));
        Assert.Equal("list-c", targeted.Identifier);
        Assert.Equal(1, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([targeted], "worker-d"));
        Assert.Equal(0, await _repository.GetWatchlistReconciliationRequestCountAsync());
    }

    [Fact]
    public async Task DueReconciliationCount_IgnoresActiveLeasesAndFutureRetries_AndReportsNextDue()
    {
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "due-a"));
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "due-b"));

        // Both freshly enqueued requests are claimable right away.
        Assert.Equal(2, await _repository.CountDueWatchlistReconciliationRequestsAsync());

        var beforeClaim = DateTimeOffset.UtcNow;
        var claimed = await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            2, TimeSpan.FromMinutes(1), "due-worker");
        Assert.Equal(2, claimed.Count);

        // Both rows are now processing under an active lease: in-flight work, not due
        // work. The scheduler must not start cycles for them (each such cycle would
        // claim nothing and renew the lease it was waiting on); the next due time is
        // the lease expiry.
        Assert.Equal(0, await _repository.CountDueWatchlistReconciliationRequestsAsync());
        var leaseDue = await _repository.GetNextWatchlistReconciliationDueUtcAsync();
        Assert.NotNull(leaseDue);
        Assert.InRange(leaseDue.Value, beforeClaim.AddSeconds(30), DateTimeOffset.UtcNow.AddSeconds(90));

        // A processing row whose lease has expired is due/actionable again.
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "due-c"));
        var expiring = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMilliseconds(50), "expiring-worker", playlistKey: "spotify:due-c"));
        Assert.Equal("due-c", expiring.Identifier);
        await Task.Delay(200);
        Assert.Equal(1, await _repository.CountDueWatchlistReconciliationRequestsAsync());

        // Retrying a leased row parks it until its backoff elapses: the expired-lease
        // row stays the only due one, and the next due time is the retry (sooner than
        // the other row's lease expiry).
        Assert.Equal(1, await _repository.RetryClaimedWatchlistReconciliationRequestsAsync(
            [claimed[0]], "due-worker", "test retry"));
        Assert.Equal(1, await _repository.CountDueWatchlistReconciliationRequestsAsync());
        var retryDue = await _repository.GetNextWatchlistReconciliationDueUtcAsync();
        Assert.NotNull(retryDue);
        Assert.True(retryDue.Value < leaseDue.Value,
            $"Expected retry due {retryDue.Value:O} before lease due {leaseDue.Value:O}.");
        Assert.InRange(retryDue.Value, DateTimeOffset.UtcNow.AddSeconds(-5), DateTimeOffset.UtcNow.AddSeconds(30));

        // The total row count (diagnostics) still includes every request.
        Assert.Equal(3, await _repository.GetWatchlistReconciliationRequestCountAsync());
    }

    [Fact]
    public async Task NextReconciliationDue_ParsesSqliteSpaceFormatLeaseTimesAsUtc()
    {
        var leaseUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            "Data Source=" + Path.Join(_tempRoot, "library.db"));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO watchlist_reconciliation_request
                (kind, source, identifier, status, stage, generation, attempt_count,
                 next_attempt_utc, lease_owner, lease_until_utc, created_at, updated_at)
            VALUES ('playlist', 'spotify', 'due-space', 'processing', 'fetch', 'space-generation', 0,
                    @now, 'space-worker', @lease, @now, @now);
            """;
        command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("lease", leaseUntil.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1, await command.ExecuteNonQueryAsync());

        // The offset-less SQLite timestamp is UTC. Parsed as local time it would land
        // hours in the past and be filtered out, leaving no next due time at all.
        Assert.Equal(0, await _repository.CountDueWatchlistReconciliationRequestsAsync());
        var nextDue = await _repository.GetNextWatchlistReconciliationDueUtcAsync();
        Assert.NotNull(nextDue);
        Assert.InRange(nextDue.Value, leaseUntil.AddMinutes(-1), leaseUntil.AddMinutes(1));
    }

    [Fact]
    public async Task PendingDueCount_OnlyCountsNewRequests_NotRetriesOrExpiredLeases()
    {
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "pending-a"));
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "pending-b"));
        Assert.Equal(2, await _repository.CountPendingDueWatchlistReconciliationRequestsAsync());

        // Claim both with a short lease: processing rows are not pending work, whether
        // their lease is live (immediately) or expired (after the wait below).
        var claimed = await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            2, TimeSpan.FromMilliseconds(50), "pending-worker");
        Assert.Equal(2, claimed.Count);
        Assert.Equal(0, await _repository.CountPendingDueWatchlistReconciliationRequestsAsync());
        await Task.Delay(200);
        Assert.Equal(0, await _repository.CountPendingDueWatchlistReconciliationRequestsAsync());

        // Retry pending-a: a retry row waiting out its backoff is recovery state, not a
        // new request, and must not count (it must never start a full snapshot cycle).
        var retryRow = claimed.Single(static row => row.Identifier == "pending-a");
        Assert.Equal(1, await _repository.RetryClaimedWatchlistReconciliationRequestsAsync(
            [retryRow], "pending-worker", "test retry"));
        Assert.Equal(0, await _repository.CountPendingDueWatchlistReconciliationRequestsAsync());

        // A fresh explicit request for the same playlist converts the retry back to
        // pending and due — that is the only state that may authorize an early cycle.
        Assert.False(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "pending-a"));
        Assert.Equal(1, await _repository.CountPendingDueWatchlistReconciliationRequestsAsync());

        // pending-b's expired lease is likewise recovery, not pending work, even though
        // the general due count sees both rows as claimable again.
        Assert.Equal(2, await _repository.CountDueWatchlistReconciliationRequestsAsync());
    }

    [Fact]
    public async Task WaitingSnapshotSyncJob_StaysParkedUntilCompleteCacheArrives_ThenReactivates()
    {
        await AddPlaylistWithTargetsAsync("parked-list", ["plex"]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", "parked-list", new PlaylistWatchTrackVerification("70", 70, "verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(70, "plex", "rating-70", "/music/70.flac", DateTimeOffset.UtcNow, "stereo")
        ]);
        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "parked-list"));

        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "park-worker"));
        Assert.Equal(job.Id, claimed.Id);

        Assert.True(await _repository.WaitWatchlistSyncJobForSnapshotAsync(
            job.Id, "park-worker", "Playlist candidate cache is unavailable; waiting for the next authorized snapshot."));

        var parked = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "parked-list"));
        Assert.Equal("waiting_snapshot", parked.Status);
        Assert.Equal(0, parked.AttemptCount);
        Assert.Equal(1, (await _repository.GetWatchlistSyncJobStatusCountsAsync()).WaitingForSnapshot);

        // Parked jobs are never claimed and never surface a due time: the worker
        // must not poll them on a retry timer.
        Assert.Empty(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "other-worker"));
        Assert.Null(await _repository.GetNextWatchlistSyncJobDueUtcAsync());

        // An incomplete cache write does not reactivate anything.
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify", "parked-list", "snap-1", "[]", 4, "identity", "provider", false);
        Assert.Equal("waiting_snapshot",
            Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "parked-list")).Status);

        // A complete cache (written by an authorized snapshot) reactivates only
        // this playlist's parked membership job, due immediately, attempts intact.
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify", "parked-list", "snap-2", "[]", 4, "identity", "provider", true);
        var reactivated = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "parked-list"));
        Assert.Equal("pending", reactivated.Status);
        Assert.Equal(0, reactivated.AttemptCount);
        Assert.Equal(0, (await _repository.GetWatchlistSyncJobStatusCountsAsync()).WaitingForSnapshot);
        var reclaimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "other-worker"));
        Assert.Equal(job.Id, reclaimed.Id);
    }

    [Fact]
    public async Task DueMissingTracks_AreReturnedInPlaylistPriorityThenSourceOrder()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "priority-a",
            new PlaylistWatchlistMetadataInput("Priority A", null, null, 2));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "priority-b",
            new PlaylistWatchlistMetadataInput("Priority B", null, null, 2));
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync([
            ("spotify", "priority-a", 1),
            ("spotify", "priority-b", 2)
        ]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-a",
            [
                MissingTrack("a-2", 2),
                MissingTrack("a-1", 1)
            ]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-b",
            [
                MissingTrack("b-2", 2),
                MissingTrack("b-1", 1),
                MissingTrack("b-review", 3)
            ]);
        await _repository.MarkPlaylistWatchMissingTrackStatusAsync(
            "spotify",
            "priority-b",
            "b-review",
            "review",
            null,
            null);

        var rows = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();

        Assert.Equal(["a-1", "a-2", "b-1", "b-2"], rows.Select(static row => row.TrackSourceId));
        Assert.DoesNotContain(rows, static row => row.TrackSourceId == "b-review");
    }

    [Fact]
    public async Task EarlyAdmissionEligibility_DoesNotCountOrderedLedgerRowsWithoutADownloadDestination()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "priority-without-destination",
            new PlaylistWatchlistMetadataInput("Without destination", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "priority-with-destination",
            new PlaylistWatchlistMetadataInput("With destination", null, null, 2));
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync([
            ("spotify", "priority-without-destination", 1),
            ("spotify", "priority-with-destination", 2)
        ]);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "priority-with-destination",
                DestinationFolderId: 42,
                Service: null,
                SyncTargets: [],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-without-destination",
            [MissingTrack("not-eligible", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-with-destination",
            [MissingTrack("eligible", 1)]);

        var dueRows = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
        var destinationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "spotify:priority-with-destination"
        };

        var eligibleRows = WatchlistEngine.SelectEarlyAdmissionEligibleRows(
            dueRows,
            destinationKeys,
            static _ => false);

        Assert.Equal(["not-eligible", "eligible"], dueRows.Select(static row => row.TrackSourceId));
        Assert.Equal(["eligible"], eligibleRows.Select(static row => row.TrackSourceId));
        Assert.Empty(WatchlistEngine.SelectAdmissionBatch(eligibleRows, remainingQuota: 2, allowBelowQuota: false));
        Assert.Equal(
            ["eligible"],
            WatchlistEngine.SelectAdmissionBatch(eligibleRows, remainingQuota: 2, allowBelowQuota: true)
                .Select(static row => row.TrackSourceId));
    }

    [Fact]
    public async Task ReopenOrphanedQueuedMissingTracks_ReturnsRowsWithoutPendingClaimsToAdmission()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "orphaned-queue",
            new PlaylistWatchlistMetadataInput("Orphaned queue", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "orphaned-queue",
            [MissingTrack("track-1", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify",
            "orphaned-queue",
            "track-1",
            "missing-queue-item");

        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());

        Assert.Equal(1, await _repository.ReopenOrphanedQueuedPlaylistWatchMissingTracksAsync());
        var reopened = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("track-1", reopened.TrackSourceId);
        Assert.Equal("missing", reopened.Status);
        Assert.Null(reopened.QueueUuid);
    }

    [Fact]
    public async Task ClearRemovedQueueOwnership_ReopensSharedTrackAcrossPlaylistsAndPreservesOtherClaim()
    {
        // Shared missing record: the same song in two playlists is ONE missing entry with
        // ONE queue ownership. Clearing that ownership reopens the song for every member
        // playlist; an unrelated track's claim in the second playlist is preserved.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "clear-first",
            new PlaylistWatchlistMetadataInput("Clear first", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "clear-second",
            new PlaylistWatchlistMetadataInput("Clear second", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "clear-first",
            [new PlaylistWatchTrackInsert("shared-track", "ISRC-CLEAR-1")]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "clear-second",
            [
                new PlaylistWatchTrackInsert("shared-track", "ISRC-CLEAR-1"),
                new PlaylistWatchTrackInsert("other-track", "ISRC-CLEAR-2")
            ]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "clear-first", [MissingTrack("shared-track", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "clear-second", [MissingTrack("shared-track", 1), MissingTrack("other-track", 2)]);

        var firstRows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "clear-first");
        var secondRowsBefore = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "clear-second");
        Assert.Equal(Assert.Single(firstRows).Id, Assert.Single(secondRowsBefore, row => row.TrackSourceId == "shared-track").Id);
        Assert.Equal(2, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "clear-first", "shared-track", "queue-cleared");
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "clear-second", "other-track", "queue-retained");
        await _repository.MarkPlaylistWatchMissingTracksByQueueStatusAsync(
            "queue-cleared", "failed", "canceled", retryAfterUtc: null);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "clear-first", "shared-track", ["queue-cleared"], 42);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "clear-second", "shared-track", ["queue-cleared"], 42);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "clear-second", "other-track", ["queue-retained"], 42);

        var before = await _repository.GetPlaylistWatchlistAsync();
        Assert.Equal(1, Assert.Single(before, row => row.SourceId == "clear-first").FailedTrackCount);

        var cleared = await _repository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
            ["queue-cleared"],
            abandonPendingClaims: true);

        Assert.Equal(1, cleared);
        var after = await _repository.GetPlaylistWatchlistAsync();
        var first = Assert.Single(after, row => row.SourceId == "clear-first");
        Assert.Equal(0, first.FailedTrackCount);
        Assert.Equal(1, first.MissingTrackCount);
        var second = Assert.Single(after, row => row.SourceId == "clear-second");
        Assert.Equal(0, second.FailedTrackCount);
        Assert.Equal(1, second.MissingTrackCount);
        Assert.Empty(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-cleared"));
        Assert.Single(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-retained"));

        var secondRows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "clear-second");
        Assert.Equal("missing", Assert.Single(secondRows, row => row.TrackSourceId == "shared-track").Status);
        Assert.Equal("queued", Assert.Single(secondRows, row => row.TrackSourceId == "other-track").Status);
    }

    [Fact]
    public async Task SharedMissingRecord_IdentityResolutionMergesCrossSourceDuplicates()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "merge-a", new PlaylistWatchlistMetadataInput("Merge A", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "deezer", "merge-b", new PlaylistWatchlistMetadataInput("Merge B", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "merge-a", [MissingTrack("song-a", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "deezer", "merge-b", [MissingTrack("song-b", 1)]);

        // Different source track ids stay separate until identity resolution proves they
        // are the same recording; then they must collapse into one shared record.
        Assert.Equal(2, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        const string identityJson = """{"Title":"Song","Artist":"Artist","Isrc":"ISRC-MERGE-1","DeezerId":"424242"}""";
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "merge-a", "song-a", identityJson, DateTimeOffset.UtcNow, "resolved"));
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "deezer", "merge-b", "song-b", identityJson, DateTimeOffset.UtcNow, "resolved"));

        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        var aRows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "merge-a");
        var bRows = await _repository.GetPlaylistWatchMissingTracksAsync("deezer", "merge-b");
        var aRow = Assert.Single(aRows);
        var bRow = Assert.Single(bRows);
        Assert.Equal(aRow.Id, bRow.Id);
        Assert.Equal("song-a", aRow.TrackSourceId);
        Assert.Equal("song-b", bRow.TrackSourceId);

        var memberships = await _repository.GetPlaylistWatchMissingMembershipsAsync(aRow.Id);
        Assert.Equal(2, memberships.Count);
        Assert.Contains(memberships, item => item.SourceId == "merge-a" && item.TrackSourceId == "song-a");
        Assert.Contains(memberships, item => item.SourceId == "merge-b" && item.TrackSourceId == "song-b");
    }

    [Fact]
    public async Task SharedMissingRecord_IdentityResolutionKeepsExistingIsrcWhenNewResolutionHasOnlyDeezerId()
    {
        // Regression: re-keying from the new identity JSON alone downgraded an
        // ISRC-keyed shared record to a Deezer-only key, so the same recording could
        // be inserted again under its ISRC from another playlist. Both IDs are kept:
        // the ISRC stays the canonical key and the Deezer ID is stored alongside it.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "isrc-keep-list", new PlaylistWatchlistMetadataInput("Isrc keep", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "isrc-keep-list", [MissingTrack("track-1", 1, isrc: "ISRC-KEEP-1")]);
        Assert.Equal("isrc:ISRCKEEP1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-keep-list';"));

        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "isrc-keep-list", "track-1",
            """{"DeezerId":"777"}""", DateTimeOffset.UtcNow, "resolved"));
        Assert.Equal("isrc:ISRCKEEP1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-keep-list';"));

        // Re-selection carrying only the Deezer ID must not downgrade the key either.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "isrc-keep-list", [MissingTrack("track-1", 1, deezerId: "777")]);
        Assert.Equal("isrc:ISRCKEEP1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-keep-list';"));
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        var row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "isrc-keep-list"));
        Assert.Equal("ISRC-KEEP-1", row.Isrc);
        Assert.Equal("777", row.DeezerId);
    }

    [Fact]
    public async Task SharedMissingRecord_NewIsrcUpgradesExistingDeezerKey()
    {
        // Keeping both IDs must not freeze the key: a later ISRC still upgrades a
        // Deezer-only key, and the Deezer ID remains stored next to it.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "isrc-upgrade-list", new PlaylistWatchlistMetadataInput("Isrc upgrade", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "isrc-upgrade-list", [MissingTrack("track-1", 1, deezerId: "555")]);
        Assert.Equal("deezer:555", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-upgrade-list';"));

        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "isrc-upgrade-list", [MissingTrack("track-1", 1, isrc: "ISRC-UP-1", deezerId: "555")]);
        Assert.Equal("isrc:ISRCUP1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-upgrade-list';"));
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        var row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "isrc-upgrade-list"));
        Assert.Equal("ISRC-UP-1", row.Isrc);
        Assert.Equal("555", row.DeezerId);
    }

    [Fact]
    public async Task SharedMissingRecord_IdentityJsonIsrcSurvivesLaterDeezerOnlyResolution()
    {
        // The ISRC may live only in the stored identity JSON (no ISRC column). A later
        // resolution carrying only a Deezer ID replaces that JSON but must keep the
        // ISRC canonical key derived from the previous resolution.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "isrc-json-keep-list", new PlaylistWatchlistMetadataInput("Isrc json keep", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "isrc-json-keep-list", [MissingTrack("track-1", 1)]);
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "isrc-json-keep-list", "track-1",
            """{"Isrc":"ISRC-JSON-1","DeezerId":"111"}""", DateTimeOffset.UtcNow, "resolved"));
        Assert.Equal("isrc:ISRCJSON1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-json-keep-list';"));

        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "isrc-json-keep-list", "track-1",
            """{"DeezerId":"222"}""", DateTimeOffset.UtcNow, "resolved"));
        Assert.Equal("isrc:ISRCJSON1", await QueryScalarAsync(
            "SELECT canonical_key FROM playlist_watch_missing_track WHERE source_id='isrc-json-keep-list';"));
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());
    }

    [Fact]
    public async Task SharedMissingRecord_VerificationInOnePlaylistResolvesAllMembers()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "local-first", new PlaylistWatchlistMetadataInput("Local first", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "local-second", new PlaylistWatchlistMetadataInput("Local second", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "local-first", [new PlaylistWatchTrackInsert("local-song", "ISRC-LOCAL-1")]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "local-second", [new PlaylistWatchTrackInsert("local-song", "ISRC-LOCAL-1")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "local-first", [MissingTrack("local-song", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "local-second", [MissingTrack("local-song", 1)]);
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "local-first",
            new PlaylistWatchTrackVerification("local-song", 777, "identity_verified", "already in library"));

        Assert.Equal(0, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        var playlists = await _repository.GetPlaylistWatchlistAsync();
        Assert.Equal(0, Assert.Single(playlists, row => row.SourceId == "local-first").MissingTrackCount);
        Assert.Equal(0, Assert.Single(playlists, row => row.SourceId == "local-second").MissingTrackCount);
        Assert.Equal("resolved", Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "local-first")).Status);
        Assert.Equal("resolved", Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "local-second")).Status);
    }

    [Fact]
    public async Task SharedMissingRecord_RemovalFromOnePlaylistKeepsRecordUntilLastMemberRemoved()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "remove-first", new PlaylistWatchlistMetadataInput("Remove first", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "remove-second", new PlaylistWatchlistMetadataInput("Remove second", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "remove-first", [MissingTrack("departing-song", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "remove-second", [MissingTrack("departing-song", 1)]);
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        await _repository.RemovePlaylistWatchTracksNotInAsync("spotify", "remove-first", []);

        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Empty(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "remove-first"));
        Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "remove-second"));

        await _repository.RemovePlaylistWatchTracksNotInAsync("spotify", "remove-second", []);

        Assert.Equal(0, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Empty(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "remove-second"));
    }

    [Fact]
    public async Task SharedMissingRecord_UnmappedIsSharedAndResolvesFromEitherPlaylist()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "unmapped-first", new PlaylistWatchlistMetadataInput("Unmapped first", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "unmapped-second", new PlaylistWatchlistMetadataInput("Unmapped second", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "unmapped-first", [MissingTrack("stranded-song", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "unmapped-second", [MissingTrack("stranded-song", 1)]);

        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackUnmappedAsync(
            "spotify", "unmapped-first", "stranded-song", null, null,
            "no downloadable identity", DateTimeOffset.UtcNow.AddDays(1)));

        Assert.Equal(0, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Equal(1, await _repository.CountOutstandingPlaylistWatchMissingTrackRowsAsync());
        Assert.Equal("unmapped", Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "unmapped-second")).Status);

        const string identityJson = """{"Title":"Stranded","Artist":"Artist","DeezerId":"5150"}""";
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "unmapped-second", "stranded-song", identityJson, DateTimeOffset.UtcNow, "resolved"));

        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Equal("missing", Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "unmapped-first")).Status);
    }

    [Fact]
    public async Task StaleOwnershipCandidates_IncludeGenericFailedRowsAndActiveFinalizationUuids()
    {
        // A queue-derived failure whose recorded error is the generic "failed"
        // (not "canceled") must still be a recovery candidate once its queue row
        // is gone; otherwise the playlist keeps a failed badge forever.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "recovery-generic",
            new PlaylistWatchlistMetadataInput("Recovery generic", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "recovery-generic",
            [new PlaylistWatchTrackInsert("generic-track", "ISRC-RECOVERY-1")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "recovery-generic", [MissingTrack("generic-track", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "recovery-generic", "generic-track", "queue-generic-failed");
        await _repository.MarkPlaylistWatchMissingTracksByQueueStatusAsync(
            "queue-generic-failed", "failed", "failed", retryAfterUtc: null);
        await _repository.UpdatePlaylistWatchTrackStatusAsync(
            "spotify", "recovery-generic", "generic-track", "failed");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "recovery-generic", "generic-track", ["queue-generic-failed"], 42);
        await _repository.UpdatePlaylistWatchDownloadClaimStatusAsync(
            "queue-generic-failed", "spotify", "recovery-generic", "generic-track", "failed");

        // A completed download cleared while finalization is still pending: the
        // outbox row is live, so recovery must not abandon its pending claim.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "recovery-finalizing",
            new PlaylistWatchlistMetadataInput("Recovery finalizing", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "recovery-finalizing",
            [new PlaylistWatchTrackInsert("finalizing-track", "ISRC-RECOVERY-2")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "recovery-finalizing", [MissingTrack("finalizing-track", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "recovery-finalizing", "finalizing-track", "queue-finalizing");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "recovery-finalizing", "finalizing-track", ["queue-finalizing"], 42);
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-finalizing", "{}", ["/music/final.flac"]);

        var before = await _repository.GetPlaylistWatchlistAsync();
        Assert.Equal(1, Assert.Single(before, row => row.SourceId == "recovery-generic").FailedTrackCount);

        var candidates = await _repository.GetStaleOwnershipPlaylistWatchMissingTrackQueueUuidsAsync();
        Assert.Contains("queue-generic-failed", candidates);
        Assert.Contains("queue-finalizing", candidates);

        var activeFinalization = await _repository.GetActiveFinalizationQueueUuidsAsync(
            ["queue-generic-failed", "queue-finalizing"]);
        Assert.Equal(["queue-finalizing"], activeFinalization);

        var cleared = await _repository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
            ["queue-generic-failed"],
            abandonPendingClaims: true);
        Assert.Equal(1, cleared);

        var after = await _repository.GetPlaylistWatchlistAsync();
        var generic = Assert.Single(after, row => row.SourceId == "recovery-generic");
        Assert.Equal(0, generic.FailedTrackCount);
        Assert.Equal(1, generic.MissingTrackCount);
        Assert.Empty(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-generic-failed"));

        // The still-finalizing claim survives untouched.
        var finalizingClaim = Assert.Single(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-finalizing"));
        Assert.Equal("pending", finalizingClaim.Status);
    }

    [Fact]
    public async Task OutstandingOperationalWork_IncludesClaimsMissingRowsAndTargetJobs()
    {
        await AddPlaylistWithTargetsAsync("operational-missing", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "operational-missing",
            [MissingTrack("track-missing", 1)]);
        Assert.True(await _repository.HasOutstandingPlaylistWatchOperationalWorkAsync(
            "spotify", "operational-missing"));

        await AddPlaylistWithTargetsAsync("operational-claim", ["plex"]);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "operational-claim", "track-claim", ["queue-claim"], 42);
        Assert.True(await _repository.HasOutstandingPlaylistWatchOperationalWorkAsync(
            "spotify", "operational-claim"));

        await AddPlaylistWithTargetsAsync("operational-target", ["plex"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "operational-target", "snapshot");
        Assert.True(await _repository.HasOutstandingPlaylistWatchOperationalWorkAsync(
            "spotify", "operational-target"));

        await AddPlaylistWithTargetsAsync("operational-clear", ["plex"]);
        Assert.False(await _repository.HasOutstandingPlaylistWatchOperationalWorkAsync(
            "spotify", "operational-clear"));
    }

    [Fact]
    public async Task ThreeVerifiedTracks_CountAsSyncedOnlyAfterMembershipOnAllThreeTargets()
    {
        const string playlistId = "three-target-completion";
        await AddPlaylistWithTargetsAsync(playlistId, ["plex", "jellyfin", "navidrome"]);
        await _repository.UpdatePlaylistWatchlistMetadataAsync(
            "spotify",
            playlistId,
            new PlaylistWatchlistMetadataInput(playlistId, null, null, 3));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            playlistId,
            [
                new PlaylistWatchTrackInsert("track-1", "ISRC00000001"),
                new PlaylistWatchTrackInsert("track-2", "ISRC00000002"),
                new PlaylistWatchTrackInsert("track-3", "ISRC00000003")
            ]);
        for (var index = 1; index <= 3; index++)
        {
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify",
                playlistId,
                new PlaylistWatchTrackVerification($"track-{index}", 100 + index, "identity_verified"));
        }

        foreach (var target in new[] { "plex", "jellyfin", "navidrome" })
        {
            var membershipTrackCount = target == "plex" ? 2 : 3;
            await _repository.ReplacePlaylistWatchTargetMembershipAsync(
                "spotify",
                playlistId,
                target,
                $"{target}-playlist",
                Enumerable.Range(1, membershipTrackCount)
                    .Select(index => new PlaylistWatchTargetMembershipWrite(
                        $"track-{index}", 100 + index, $"{target}-track-{index}", "playlist_synced"))
                    .ToList());
        }

        var partialStatuses = await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", playlistId);
        Assert.Equal("playlist_synced", partialStatuses.Single(status => status.TrackSourceId == "track-1").SyncStatus);
        Assert.Equal("playlist_synced", partialStatuses.Single(status => status.TrackSourceId == "track-2").SyncStatus);
        var unresolvedPlexTrack = partialStatuses.Single(status => status.TrackSourceId == "track-3");
        Assert.Equal("library", unresolvedPlexTrack.SyncStatus);
        Assert.Equal("plex", unresolvedPlexTrack.MissingTargetServices);
        var partialSummary = Assert.Single(
            await _repository.GetPlaylistWatchlistAsync(),
            playlist => playlist.SourceId == playlistId);
        Assert.Equal(2, partialSummary.SyncedTrackCount);

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            playlistId,
            "plex",
            "plex-playlist",
            Enumerable.Range(1, 3)
                .Select(index => new PlaylistWatchTargetMembershipWrite(
                    $"track-{index}", 100 + index, $"plex-track-{index}", "playlist_synced"))
                .ToList());

        var statuses = await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", playlistId);
        Assert.Equal(3, statuses.Count);
        Assert.All(statuses, status =>
        {
            Assert.Equal("playlist_synced", status.SyncStatus);
            Assert.Null(status.MissingTargetServices);
        });
        var summary = Assert.Single(
            await _repository.GetPlaylistWatchlistAsync(),
            playlist => playlist.SourceId == playlistId);
        Assert.Equal(3, summary.SyncedTrackCount);
        Assert.Equal(0, summary.IncompleteTrackCount);
    }

    [Fact]
    public async Task WatchlistDedupe_IsGlobalAcrossDestinationFoldersAndPreservesAudioVariants()
    {
        var firstRoot = Path.Join(_tempRoot, "library-a");
        var secondRoot = Path.Join(_tempRoot, "library-b");
        Directory.CreateDirectory(firstRoot);
        Directory.CreateDirectory(secondRoot);
        var existingPath = Path.Join(firstRoot, "Existing Track.flac");
        await File.WriteAllBytesAsync(existingPath, [1, 2, 3, 4]);

        var firstFolder = await _repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            firstRoot, "Library A", true, "Library A", "27", false, null, null, "profile-a"));
        var secondFolder = await _repository.AddFolderAsync(new LibraryRepository.FolderUpsertInput(
            secondRoot, "Library B", true, "Library B", "27", false, null, null, "profile-b"));
        await ExecuteSqlAsync(@"
INSERT INTO artist (id, name) VALUES (9001, 'Existing Artist');
INSERT INTO album (id, artist_id, title) VALUES (9001, 9001, 'Existing Album');
INSERT INTO track (id, album_id, title, duration_ms) VALUES (9001, 9001, 'Existing Track', 180000);
INSERT INTO audio_file (id, path, relative_path, folder_id, duration_ms, extension, audio_variant, quality_rank)
VALUES (9001, @path, 'Existing Track.flac', @folderId, 180000, '.flac', 'stereo', 3);
INSERT INTO track_local (track_id, audio_file_id) VALUES (9001, 9001);",
            ("path", existingPath),
            ("folderId", firstFolder.Id));

        var dedupe = new DownloadDedupeService(
            null!,
            _repository,
            NullLogger<DownloadDedupeService>.Instance,
            new PassthroughLocalTrackAmbiguityResolver());
        var stereoDecision = await dedupe.CheckLibraryPresenceAsync(new DownloadDedupeRequest
        {
            TrackTitle = "Existing Track",
            TrackArtist = "Existing Artist",
            DurationMs = 180000,
            DestinationFolderId = secondFolder.Id,
            RequestedAudioVariant = "stereo"
        });
        var atmosDecision = await dedupe.CheckLibraryPresenceAsync(new DownloadDedupeRequest
        {
            TrackTitle = "Existing Track",
            TrackArtist = "Existing Artist",
            DurationMs = 180000,
            DestinationFolderId = secondFolder.Id,
            RequestedAudioVariant = "atmos"
        });

        Assert.False(stereoDecision.Allowed);
        Assert.Equal("library_duplicate", stereoDecision.ReasonCode);
        Assert.Equal(9001, stereoDecision.LocalTrackId);
        Assert.True(atmosDecision.Allowed);
        var stereoIdentity = await _repository.ResolveLocalTrackIdentityAsync(
            new LibraryRepository.LibraryExistenceInput(
                null,
                "Existing Track",
                "Existing Artist",
                180000,
                AlbumTitle: "Existing Album"),
            audioVariant: "stereo");
        var atmosIdentity = await _repository.ResolveLocalTrackIdentityAsync(
            new LibraryRepository.LibraryExistenceInput(
                null,
                "Existing Track",
                "Existing Artist",
                180000,
                AlbumTitle: "Existing Album"),
            audioVariant: "atmos");

        Assert.Equal(9001, stereoIdentity.LocalTrackId);
        Assert.Equal(3, await _repository.GetBestLocalQualityRankForTrackAsync(
            stereoIdentity.LocalTrackId!.Value,
            audioVariant: "stereo"));
        Assert.False(atmosIdentity.Exists);
    }

    [Fact]
    public async Task SyncJobs_AreCreatedPerPlaylistTargetAndEnforceLeaseOwnership()
    {
        await AddPlaylistWithTargetsAsync("lease-list", ["plex"]);
        var jobs = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "lease-list",
            "snapshot-1");

        Assert.Equal(new[] { "plex" }, jobs.Select(static job => job.TargetService).Order(StringComparer.Ordinal).ToArray());
        Assert.All(jobs, static job => Assert.Equal("playlist", job.TrackId));
        var first = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "worker-a"));
        Assert.Equal("worker-a", first.LeaseOwner);
        Assert.Equal("processing", first.Status);
        Assert.False(await _repository.CompleteWatchlistSyncJobAsync(first.Id, "worker-b"));
        Assert.False(await _repository.RetryWatchlistSyncJobAsync(first.Id, "worker-b", 1, DateTimeOffset.UtcNow, "wrong owner"));
        Assert.False(await _repository.RenewWatchlistSyncJobLeaseAsync(first.Id, "worker-b", TimeSpan.FromMinutes(1)));
        Assert.True(await _repository.RenewWatchlistSyncJobLeaseAsync(first.Id, "worker-a", TimeSpan.FromMinutes(1)));
        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(first.Id, "worker-a"));

        _ = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "lease-list", "snapshot-2");
        var second = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "worker-b"));
        await SetExpiredProcessingLeaseAsync(second.Id);
        var counts = await _repository.GetWatchlistSyncJobStatusCountsAsync();
        Assert.Equal(1, counts.Due);
        Assert.Equal(1, counts.ExpiredProcessing);
        Assert.Equal(0, counts.Processing);

        var reclaimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "worker-c"));
        Assert.Equal(second.Id, reclaimed.Id);
        Assert.Equal("worker-c", reclaimed.LeaseOwner);
        Assert.True(await _repository.BlockWatchlistSyncJobAsync(reclaimed.Id, "worker-c", "configuration invalid"));
        Assert.Equal(1, (await _repository.GetWatchlistSyncJobStatusCountsAsync()).Blocked);

        await AddPlaylistWithTargetsAsync("lease-list", ["plex"]);
        var resumed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "worker-d"));
        Assert.Equal(reclaimed.Id, resumed.Id);
        Assert.Equal(0, resumed.AttemptCount);
        Assert.Null(resumed.LastError);
        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(resumed.Id, "worker-d"));
    }

    [Fact]
    public async Task SyncJobCounts_OldestPendingUtcIsParsedAsUtcNotLocalTime()
    {
        await AddPlaylistWithTargetsAsync("oldest-utc", ["plex"]);
        var beforeUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "oldest-utc", "snapshot-oldest");
        var afterUtc = DateTimeOffset.UtcNow.AddMinutes(1);

        var counts = await _repository.GetWatchlistSyncJobStatusCountsAsync();

        // created_at is SQLite CURRENT_TIMESTAMP (UTC, no offset). Parsing it as
        // local time shifts the instant by the machine offset (the "oldest 3h
        // ago" label on a UTC+3 machine), so the count must parse it as UTC.
        Assert.NotNull(counts.OldestPendingUtc);
        Assert.Equal(TimeSpan.Zero, counts.OldestPendingUtc!.Value.Offset);
        Assert.InRange(counts.OldestPendingUtc.Value, beforeUtc, afterUtc);
    }

    [Fact]
    public async Task ClaimDueWatchlistSyncJobs_FiltersByPlaylistAndKind()
    {
        await AddPlaylistWithTargetsAsync("claim-list-a", ["plex"]);
        await AddPlaylistWithTargetsAsync("claim-list-b", ["jellyfin"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "claim-list-a", "snapshot-a");
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "claim-list-b", "snapshot-b");
        Assert.NotNull(await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
            "spotify", "claim-list-a", "plex", "art-a"));
        Assert.NotNull(await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
            "spotify", "claim-list-b", "jellyfin", "art-b"));

        var membershipA = await _repository.ClaimDueWatchlistSyncJobsAsync(
            10,
            TimeSpan.FromMinutes(1),
            "kind-worker-a",
            "spotify",
            "claim-list-a",
            WatchlistSyncJobKind.Membership);
        Assert.All(membershipA, job =>
        {
            Assert.Equal("claim-list-a", job.PlaylistId);
            Assert.Equal("playlist", job.TrackId);
        });
        Assert.NotEmpty(membershipA);

        var artworkOnly = await _repository.ClaimDueWatchlistSyncJobsAsync(
            10,
            TimeSpan.FromMinutes(1),
            "kind-worker-art",
            source: null,
            playlistId: null,
            WatchlistSyncJobKind.Artwork);
        Assert.NotEmpty(artworkOnly);
        Assert.All(artworkOnly, job => Assert.StartsWith("artwork:", job.TrackId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(artworkOnly, job => string.Equals(job.TrackId, "playlist", StringComparison.OrdinalIgnoreCase));

        var remainingMembership = await _repository.ClaimDueWatchlistSyncJobsAsync(
            10,
            TimeSpan.FromMinutes(1),
            "kind-worker-mem",
            source: null,
            playlistId: null,
            WatchlistSyncJobKind.Membership);
        Assert.All(remainingMembership, job => Assert.Equal("playlist", job.TrackId));
        Assert.DoesNotContain(remainingMembership, job => job.TrackId.StartsWith("artwork:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SyncJobs_ExposeTheNextRetryDueTimeToTheCoordinator()
    {
        await AddPlaylistWithTargetsAsync("scheduled-retry-list", ["plex"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "scheduled-retry-list",
            "snapshot-1");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "retry-scheduler"));
        var expectedDue = DateTimeOffset.UtcNow.AddMinutes(3);
        Assert.True(await _repository.RetryWatchlistSyncJobAsync(
            claimed.Id,
            "retry-scheduler",
            1,
            expectedDue,
            "transient target failure"));

        var actualDue = await _repository.GetNextWatchlistSyncJobDueUtcAsync();

        Assert.NotNull(actualDue);
        Assert.InRange(actualDue.Value, expectedDue.AddSeconds(-1), expectedDue.AddSeconds(1));
    }

    [Fact]
    public async Task TrackVerification_CompletedRequiresAnIndexedLocalTrack()
    {
        await AddPlaylistWithTargetsAsync("identity-state-list", ["plex"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "identity-state-list",
            [new PlaylistWatchTrackInsert("track-1", "TESTISRC0001")]);
        await _repository.UpdatePlaylistWatchTrackStatusAsync(
            "spotify",
            "identity-state-list",
            "track-1",
            "completed");

        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "identity-state-list",
            new PlaylistWatchTrackVerification("track-1", null, "missing", "Not indexed."));
        var missing = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync(
            "spotify",
            "identity-state-list"));
        Assert.Equal("missing", missing.Status);
        Assert.Null(missing.LocalTrackId);

        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "identity-state-list",
            new PlaylistWatchTrackVerification("track-1", 9001, "identity_verified", "Indexed."));
        var available = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync(
            "spotify",
            "identity-state-list"));
        Assert.Equal("completed", available.Status);
        Assert.Equal(9001, available.LocalTrackId);
    }

    [Fact]
    public async Task TrackVerification_RepeatingUnchangedEvidenceDoesNotRewriteTheLedger()
    {
        await AddPlaylistWithTargetsAsync("verification-noop", ["plex"]);
        var verification = new PlaylistWatchTrackVerification("track-1", 9001, "identity_verified", "Indexed.");
        await _repository.UpsertPlaylistWatchMissingTracksAsync("spotify", "verification-noop", [MissingTrack("track-1", 1)]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync("spotify", "verification-noop", verification);
        await ExecuteSqlAsync(@"
CREATE TABLE verification_update_audit (track_id TEXT);
CREATE TRIGGER count_verification_updates AFTER UPDATE ON playlist_watch_track
BEGIN INSERT INTO verification_update_audit VALUES (NEW.track_source_id); END;
CREATE TRIGGER count_missing_verification_updates AFTER UPDATE ON playlist_watch_missing_track
BEGIN INSERT INTO verification_update_audit VALUES (NEW.track_source_id); END;");

        await _repository.UpdatePlaylistWatchTrackVerificationAsync("spotify", "verification-noop", verification);

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var count = new SqliteCommand("SELECT COUNT(*) FROM verification_update_audit;", connection);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
        Assert.Equal(9001, Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "verification-noop")).LocalTrackId);
    }

    [Fact]
    public async Task TrackVerificationBatch_RollsBackEveryTrackWhenOneWriteFails()
    {
        await AddPlaylistWithTargetsAsync("verification-atomic", ["plex"]);
        await _repository.AddPlaylistWatchTracksAsync("spotify", "verification-atomic",
            [new PlaylistWatchTrackInsert("first", null), new PlaylistWatchTrackInsert("second", null)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync("spotify", "verification-atomic", [MissingTrack("first", 1)]);
        await ExecuteSqlAsync(@"
CREATE TRIGGER fail_second_verification BEFORE UPDATE ON playlist_watch_track
WHEN NEW.track_source_id='second' AND NEW.local_track_id IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'synthetic verification failure'); END;");
        var method = typeof(LibraryRepository).GetMethod("UpdatePlaylistWatchTrackVerificationsAsync");
        Assert.NotNull(method);

        await Assert.ThrowsAsync<SqliteException>(async () => await (Task)method.Invoke(_repository,
            new object[] { "spotify", "verification-atomic", new PlaylistWatchTrackVerification[] {
                new("first", 100, "identity_verified"), new("second", 200, "identity_verified") }, CancellationToken.None })!);

        var rows = await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "verification-atomic");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Null(row.LocalTrackId));
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var missing = new SqliteCommand("SELECT status FROM playlist_watch_missing_track WHERE source_id='verification-atomic';", connection);
        Assert.NotEqual("resolved", (string)(await missing.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(129)]
    [InlineData(3000)]
    public async Task TrackVerificationBatch_PreservesReviewAndMissingDecisionsAcrossWriteBatches(int count)
    {
        await AddPlaylistWithTargetsAsync("verification-large", ["plex"]);
        var entries = Enumerable.Range(0, count).Select(i => (i % 3) switch {
            0 => new PlaylistWatchTrackVerification("id-" + i, 100 + i, "identity_verified", "Indexed."),
            1 => new PlaylistWatchTrackVerification("id-" + i, null, "review", "Ambiguous."),
            _ => new PlaylistWatchTrackVerification("id-" + i, null, "missing", "Not indexed.") }).ToArray();
        var method = typeof(LibraryRepository).GetMethod("UpdatePlaylistWatchTrackVerificationsAsync")!;
        await (Task)method.Invoke(_repository, new object[] { "spotify", "verification-large", entries, CancellationToken.None })!;

        var rows = new Dictionary<string, (long? LocalTrackId, string IdentityStatus, string Status)>();
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using (var read = new SqliteCommand(@"
SELECT track_source_id, local_track_id, identity_status, status FROM playlist_watch_track
WHERE source='spotify' AND source_id='verification-large';", connection))
        await using (var reader = await read.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0), (reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
        Assert.Equal(count, rows.Count);
        foreach (var entry in entries)
        {
            Assert.True(rows.TryGetValue(entry.TrackSourceId, out var saved));
            Assert.Equal(entry.LocalTrackId, saved.LocalTrackId);
            Assert.Equal(entry.IdentityStatus, saved.IdentityStatus);
            Assert.Equal(entry.LocalTrackId.HasValue ? "completed" : entry.IdentityStatus, saved.Status);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await (Task)method.Invoke(_repository,
            new object[] { "spotify", "verification-large", entries, cancelled.Token })!);
        await using var verifyCount = new SqliteCommand("SELECT COUNT(*) FROM playlist_watch_track WHERE source_id='verification-large';", connection);
        Assert.Equal((long)count, (long)(await verifyCount.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("spotify", 2, 2, true)]
    [InlineData("boomplay", 2, 2, true)]
    [InlineData("apple", 2, 2, true)]
    [InlineData("spotify", 2, 1, false)]
    [InlineData("spotify", 2, 3, false)]
    [InlineData("spotify", 2, 0, false)]
    public void CandidateCache_RequiresObservedEntryCountToMatchTheSourceCount(string source, int expected, int observed, bool reusable)
    {
        Assert.Equal(reusable, PlaylistCandidateContract.IsReusableCache(source,
            PlaylistCandidateContract.CurrentCacheSchemaVersion, [Candidate("one", "Song", "Artist")], expected,
            isComplete: true, sourceItemsObserved: observed));
        Assert.False(PlaylistCandidateContract.IsReusableCache(source,
            PlaylistCandidateContract.CurrentCacheSchemaVersion, [Candidate("one", "Song", "Artist")], expected,
            isComplete: false, sourceItemsObserved: observed));
    }

    [Fact]
    public async Task CandidateCache_SchemaUpgradePreservesLegacyRowsWithoutInventingObservedCounts()
    {
        await _repository.UpsertPlaylistTrackCandidateCacheAsync("spotify", "legacy-observed-cache", "snapshot", "[]", 4, "identity", "provider", true);
        await ExecuteSqlAsync("ALTER TABLE playlist_track_candidate_cache DROP COLUMN source_items_observed;");

        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();

        var saved = await _repository.GetPlaylistTrackCandidateCacheAsync("spotify", "legacy-observed-cache");
        Assert.NotNull(saved);
        Assert.Null(saved.SourceItemsObserved);
        Assert.True(saved.IsComplete);
        Assert.Equal("snapshot", saved.SnapshotId);
        Assert.Equal("[]", saved.CandidatesJson);
    }

    [Fact]
    public async Task CandidateCache_RoundTripsObservedSourceCountIndependentlyOfUniqueCandidates()
    {
        var method = typeof(LibraryRepository).GetMethod("UpsertPlaylistTrackCandidateCacheAsync");
        Assert.NotNull(method);
        Assert.Contains(method.GetParameters(), parameter => parameter.Name == "sourceItemsObserved");
        await (Task)method.Invoke(_repository, new object?[] { "spotify", "observed-cache", "same-snapshot", "[]",
            PlaylistCandidateContract.CurrentCacheSchemaVersion, "identity", "provider", true, CancellationToken.None, 53 })!;

        var saved = await NewRepository().GetPlaylistTrackCandidateCacheAsync("spotify", "observed-cache");
        Assert.NotNull(saved);
        Assert.Equal(53, saved.GetType().GetProperty("SourceItemsObserved")!.GetValue(saved));
        Assert.Equal("[]", saved.CandidatesJson);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("boomplay")]
    public void CandidateCache_ShortLegacySnapshotRequiresRefreshInsteadOfBeingReusedAndRejected(string source)
    {
        Assert.False(PlaylistCandidateContract.IsReusableCache(source,
            PlaylistCandidateContract.CurrentCacheSchemaVersion, [Candidate("one", "Song", "Artist")], 2, isComplete: true));
    }

    [Fact]
    public async Task BatchIdentityMatching_RemovesFinalDecisionsFromLaterSqlPassesAndPreservesAmbiguity()
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using (var seed = new SqliteCommand(@"
CREATE TEMP TABLE temp_local_track_identity_input (input_index INTEGER PRIMARY KEY);
INSERT INTO temp_local_track_identity_input VALUES (0),(1),(2);", connection))
            await seed.ExecuteNonQueryAsync();
        var results = new LibraryRepository.LocalTrackIdentityResult[] {
            new(71, "isrc", "Exact identity", [71]),
            new(null, "ambiguous", "Keep in review", [29, 30]),
            new(null, "none", "Still unresolved", []) };
        var prune = typeof(LibraryRepository).GetMethod("PruneResolvedLocalTrackBatchInputsAsync",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(prune);

        await (Task)prune.Invoke(null, new object[] { connection, results, CancellationToken.None })!;

        await using var remaining = new SqliteCommand("SELECT input_index FROM temp_local_track_identity_input ORDER BY input_index;", connection);
        await using var reader = await remaining.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync());
        Assert.Equal(71, results[0].LocalTrackId);
        Assert.True(results[1].IsAmbiguous);
        Assert.Equal(new long[] { 29, 30 }, results[1].CandidateTrackIds);
    }

    [Fact]
    public async Task ArtworkSyncJobs_AreRevisionedPerTargetAndDoNotRequeueAppliedTargets()
    {
        await AddPlaylistWithTargetsAsync("artwork-list", ["plex", "jellyfin", "navidrome"]);
        await _repository.UpsertPlaylistWatchArtworkStateAsync(new PlaylistWatchArtworkStateDto(
            "spotify",
            "artwork-list",
            "https://images.example/cover-a.jpg",
            "still-a",
            "/cache/cover-a.jpg",
            null,
            null,
            "available",
            null,
            DateTimeOffset.UtcNow,
            "revision-a"));

        var firstRevision = new[]
        {
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "plex", "revision-a"),
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "jellyfin", "revision-a"),
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "navidrome", "revision-a")
        }.OfType<WatchlistSyncJobDto>().ToList();

        Assert.Equal(
            new[] { "jellyfin", "navidrome", "plex" },
            firstRevision.Select(static job => job.TargetService).Order(StringComparer.Ordinal).ToArray());
        Assert.All(firstRevision, static job => Assert.Equal("artwork:revision-a", job.TrackId));

        await _repository.SetPlaylistWatchArtworkTargetStateAsync(
            "spotify",
            "artwork-list",
            "plex",
            "revision-a",
            success: true,
            error: null);
        Assert.True(await _repository.IsPlaylistWatchArtworkRevisionAppliedAsync(
            "spotify",
            "artwork-list",
            "plex",
            "revision-a"));
        var plexArtworkState = Assert.Single(
            await _repository.GetPlaylistWatchArtworkTargetStatesAsync("spotify", "artwork-list"),
            state => state.TargetService == "plex");
        Assert.Equal("applied", plexArtworkState.Status);
        Assert.Equal("revision-a", plexArtworkState.AppliedRevision);
        Assert.False(await _repository.IsPlaylistWatchArtworkRevisionAppliedAsync(
            "spotify",
            "artwork-list",
            "jellyfin",
            "revision-a"));
        await ExecuteSqlAsync(@"
UPDATE watchlist_sync_job
SET status='completed'
WHERE source='spotify' AND playlist_id='artwork-list' AND target_service='plex';");

        var sameRevision = await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
            "spotify",
            "artwork-list",
            "plex",
            "revision-a");
        Assert.Null(sameRevision);

        var nextRevision = new[]
        {
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "plex", "revision-b"),
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "jellyfin", "revision-b"),
            await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync("spotify", "artwork-list", "navidrome", "revision-b")
        }.OfType<WatchlistSyncJobDto>().ToList();
        Assert.Equal(3, nextRevision.Count);
        Assert.All(nextRevision, static job => Assert.Equal("artwork:revision-b", job.TrackId));
        Assert.Equal(0, await CountArtworkJobsAsync("artwork-list", "revision-a"));
    }

    [Fact]
    public async Task ArtworkState_ChangedUtcPersistsAcrossUnchangedUpserts()
    {
        var changedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        PlaylistWatchArtworkStateDto State(DateTimeOffset? artworkChangedUtc) => new(
            "deezer",
            "artwork-changed-list",
            "https://api.deezer.com/playlist/artwork-changed-list/image",
            "still-a",
            "/cache/cover-a.jpg",
            null,
            null,
            "available",
            null,
            DateTimeOffset.UtcNow,
            "revision-a",
            ArtworkChangedUtc: artworkChangedUtc);

        await _repository.UpsertPlaylistWatchArtworkStateAsync(State(artworkChangedUtc: null));
        var initial = await _repository.GetPlaylistWatchArtworkStateAsync("deezer", "artwork-changed-list");
        Assert.NotNull(initial);
        Assert.Null(initial!.ArtworkChangedUtc);

        await _repository.UpsertPlaylistWatchArtworkStateAsync(State(artworkChangedUtc: changedAt));
        var changed = await _repository.GetPlaylistWatchArtworkStateAsync("deezer", "artwork-changed-list");
        Assert.NotNull(changed);
        Assert.Equal(changedAt, changed!.ArtworkChangedUtc);

        // A later unchanged inspection passes no timestamp and must not clear the event.
        await _repository.UpsertPlaylistWatchArtworkStateAsync(State(artworkChangedUtc: null));
        var preserved = await _repository.GetPlaylistWatchArtworkStateAsync("deezer", "artwork-changed-list");
        Assert.NotNull(preserved);
        Assert.Equal(changedAt, preserved!.ArtworkChangedUtc);
    }

    [Fact]
    public async Task TargetAndSourceChanges_DeleteObsoleteMembershipClaimsAndJobs()
    {
        await AddPlaylistWithTargetsAsync("prune-list", ["plex", "jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "prune-list",
            [new PlaylistWatchTrackInsert("keep", null), new PlaylistWatchTrackInsert("remove", null)]);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "prune-list",
            "remove",
            ["queue-remove"],
            destinationFolderId: 42);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "prune-list",
            "jellyfin",
            "jellyfin-list",
            [new PlaylistWatchTargetMembership("remove", 99, "remote-remove")]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "prune-list",
            "snapshot-1");

        Assert.Equal(1, await _repository.RemovePlaylistWatchTracksNotInAsync("spotify", "prune-list", ["keep"]));
        Assert.Empty(await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-remove"));
        Assert.False(await _repository.IsPlaylistWatchTrackSyncedToTargetAsync("spotify", "prune-list", "remove", "jellyfin"));
        Assert.Equal(
            new[] { "jellyfin", "plex" },
            (await _repository.GetWatchlistSyncJobsAsync("spotify", "prune-list"))
                .Where(static job => job.TrackId == "playlist")
                .Select(static job => job.TargetService)
                .Order(StringComparer.Ordinal)
                .ToArray());

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "prune-list",
            "jellyfin",
            "jellyfin-list",
            [new PlaylistWatchTargetMembership("keep", 100, "remote-keep")]);
        await AddPlaylistWithTargetsAsync("prune-list", ["plex"]);
        Assert.False(await _repository.IsPlaylistWatchTrackSyncedToTargetAsync("spotify", "prune-list", "keep", "jellyfin"));
        var recreated = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "prune-list",
            "snapshot-2");
        var job = Assert.Single(recreated);
        Assert.Equal("plex", job.TargetService);
        Assert.Equal("playlist", job.TrackId);
    }

    [Fact]
    public void CandidateContract_RejectsLegacyAndOpaqueBoomplayCandidates()
    {
        var opaque = Candidate("boomplay-id", title: string.Empty, artist: string.Empty);
        var hydrated = opaque with
        {
            DeezerId = "12345",
            MappingStatus = BoomplayWatchlistMappingService.MatchedStatus,
            Title = "Hydrated title",
            Artist = "Hydrated artist"
        };

        Assert.False(PlaylistCandidateContract.IsResolvable("boomplay", opaque));
        Assert.True(PlaylistCandidateContract.IsResolvable("boomplay", hydrated));
        Assert.False(PlaylistCandidateContract.IsReusableCache(
            "boomplay", 0, [hydrated], 1, isComplete: true));
        Assert.True(PlaylistCandidateContract.IsReusableCache(
            "boomplay", PlaylistCandidateContract.CurrentCacheSchemaVersion, [opaque], 1, isComplete: true));
        Assert.Empty(PlaylistCandidateContract.ResolvableCandidates("boomplay", [opaque]));
        Assert.True(PlaylistCandidateContract.IsReusableCache(
            "boomplay", PlaylistCandidateContract.CurrentCacheSchemaVersion, [hydrated], 1, isComplete: true));
        Assert.True(PlaylistCandidateContract.IsReusableCache(
            "boomplay", PlaylistCandidateContract.CurrentCacheSchemaVersion, [hydrated], 2, isComplete: true, sourceItemsObserved: 2));
    }

    [Fact]
    public void TypedHistoryStatuses_PersistEverySelectionOutcome()
    {
        var statuses = new Dictionary<WatchlistHistoryStatus, string>
        {
            [WatchlistHistoryStatus.SkippedAlreadyAvailable] = "skipped_already_available",
            [WatchlistHistoryStatus.SkippedAlreadyQueued] = "skipped_already_queued",
            [WatchlistHistoryStatus.StaleClaimRecovered] = "stale_claim_recovered",
            [WatchlistHistoryStatus.SkippedBlocked] = "skipped_blocked",
            [WatchlistHistoryStatus.SkippedUnavailableRecheckWindow] = "skipped_unavailable_recheck_window"
        };

        Assert.All(statuses, pair => Assert.Equal(
            pair.Value,
            WatchlistHistoryService.ToPersistedStatus(pair.Key)));
    }

    [Fact]
    public void SpotifyEmptyPage_IsAcceptedOnlyWithExplicitAuthoritativeZeroCount()
    {
        Assert.True(WatchlistEngine.IsAuthoritativeEmptySpotifyPage(0, 0, 0, 0));
        Assert.False(WatchlistEngine.IsAuthoritativeEmptySpotifyPage(0, 0, null, null));
        Assert.False(WatchlistEngine.IsAuthoritativeEmptySpotifyPage(50, 0, 0, 0));
        Assert.False(WatchlistEngine.IsAuthoritativeEmptySpotifyPage(0, 1, 1, 1));
    }

    [Fact]
    public void ArtistWatchOutcome_SettlesMixedHandledTracksWithoutRequiringEveryTrackToBeNewlyQueued()
    {
        var settled = new ArtistWatchQueueOutcome(
            Requested: 5,
            Queued: 1,
            AlreadyHandled: 3,
            Unavailable: 1,
            Deferred: 0,
            Failed: 0);
        var deferred = settled with { Deferred = 1, Unavailable = 0 };

        Assert.True(settled.IsSettled);
        Assert.False(deferred.IsSettled);
    }

    [Fact]
    public async Task HistoryPersistenceFailure_DoesNotEscapeIntoQueuePlanning()
    {
        var unavailableConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=/proc/deezspotag-unwritable/library.db"
            })
            .Build();
        var unavailableRepository = new LibraryRepository(
            unavailableConfiguration,
            NullLogger<LibraryRepository>.Instance);
        var history = new WatchlistHistoryService(unavailableRepository, activitiesRealtime: null);

        var result = await history.RecordAsync(
            new WatchlistHistoryWrite(
                "spotify", "playlist", "list", "playlist:spotify:list", "List", "playlist", 1,
                WatchlistHistoryStatus.MissingTracksQueued, null),
            default);

        Assert.Null(result);
    }

    [Fact]
    public async Task CandidateAndProviderRevisionChanges_ClearOnlyStaleUnavailableDecisions()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "revision-list", new PlaylistWatchlistMetadataInput("Revision", null, null, 2));
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "revision-list", [new PlaylistWatchTrackInsert("track-a", null), new PlaylistWatchTrackInsert("track-b", null)]);
        await _repository.MarkPlaylistWatchTrackUnavailableAsync(
            "spotify", "revision-list", "track-a", null, "not found", "old-revision", DateTimeOffset.UtcNow.AddDays(7));
        await _repository.MarkPlaylistWatchTrackUnavailableAsync(
            "spotify", "revision-list", "track-b", null, "not found", "current-revision", DateTimeOffset.UtcNow.AddDays(7));

        Assert.Equal(1, await _repository.ClearPlaylistWatchUnavailableStatusesWithDifferentFingerprintAsync(
            "spotify", "revision-list", "current-revision"));
        var tracks = await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "revision-list");
        Assert.Equal("pending", Assert.Single(tracks, track => track.TrackSourceId == "track-a").Status);
        Assert.Equal("unavailable", Assert.Single(tracks, track => track.TrackSourceId == "track-b").Status);
    }

    [Fact]
    public async Task FailedAndRefreshedReconciliationClaims_RemainDurableAcrossWorkers()
    {
        Assert.True(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "leased-list"));
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMinutes(1), "worker-a"));
        Assert.Equal(0, await _repository.RenewClaimedWatchlistReconciliationRequestsAsync("worker-b", TimeSpan.FromMinutes(1)));
        Assert.Equal(1, await _repository.RenewClaimedWatchlistReconciliationRequestsAsync("worker-a", TimeSpan.FromMinutes(1)));
        Assert.Equal(0, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([claimed], "worker-b"));
        Assert.Equal(1, await _repository.RetryClaimedWatchlistReconciliationRequestsAsync(
            [claimed], "worker-a", "injected failure"));

        var retry = Assert.Single(await NewRepository().GetWatchlistReconciliationRequestsAsync());
        Assert.Equal("retry", retry.Status);
        Assert.Equal(1, retry.AttemptCount);
        Assert.Equal("injected failure", retry.LastError);

        await SetReconciliationDueAsync();
        var refreshedClaim = Assert.Single(await NewRepository().ClaimDueWatchlistReconciliationRequestsAsync(
            1, TimeSpan.FromMinutes(1), "worker-b"));
        Assert.False(await _repository.EnqueueWatchlistReconciliationRequestAsync("playlist", "spotify", "leased-list"));
        Assert.Equal(0, await _repository.CompleteClaimedWatchlistReconciliationRequestsAsync([refreshedClaim], "worker-b"));
        Assert.Single(await _repository.GetWatchlistReconciliationRequestsAsync());
    }

    [Fact]
    public async Task FinalizationOutbox_IsReclaimedAfterAnInterruptedWorkerLease()
    {
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-finalize", "{\"WatchlistOrigin\":\"playlist\"}", ["/music/final.flac"]);
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistFinalizationOutboxAsync(
            1, TimeSpan.FromMinutes(1), "worker-a"));
        Assert.Equal("processing", claimed.Status);
        await ExecuteSqlAsync(@"
UPDATE watchlist_finalization_outbox
SET lease_until_utc=@expired
WHERE id=@id;",
            ("expired", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")),
            ("id", claimed.Id));

        var reclaimed = Assert.Single(await NewRepository().ClaimDueWatchlistFinalizationOutboxAsync(
            1, TimeSpan.FromMinutes(1), "worker-b"));
        Assert.Equal(claimed.Id, reclaimed.Id);
        Assert.Equal("worker-b", reclaimed.LeaseOwner);
        Assert.Equal("/music/final.flac", Assert.Single(reclaimed.FinalFilePaths));
        Assert.True(await _repository.CompleteWatchlistFinalizationOutboxAsync(reclaimed.Id, "worker-b"));
        Assert.Empty(await _repository.ClaimDueWatchlistFinalizationOutboxAsync(
            1, TimeSpan.FromMinutes(1), "worker-c"));
    }

    [Fact]
    public async Task FinalizationOutbox_TerminalDispositionsRequireTheClaimantLeaseOwner()
    {
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-block", null, ["/music/block.flac"]);
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistFinalizationOutboxAsync(
            1, TimeSpan.FromMinutes(5), "blocker"));

        Assert.False(await _repository.BlockWatchlistFinalizationOutboxAsync(claimed.Id, "impostor", 20, "wrong owner"));
        Assert.False(await _repository.ObsoleteWatchlistFinalizationOutboxAsync(claimed.Id, "impostor", "wrong owner"));
        var leasedRow = await _repository.GetWatchlistFinalizationOutboxByUuidAsync("queue-block");
        Assert.NotNull(leasedRow);
        Assert.Equal("processing", leasedRow!.Status);
        Assert.Equal("blocker", leasedRow.LeaseOwner);

        Assert.True(await _repository.ObsoleteWatchlistFinalizationOutboxAsync(claimed.Id, "blocker", "No monitored playlist still owns this finalized download."));
        var row = await _repository.GetWatchlistFinalizationOutboxByUuidAsync("queue-block");
        Assert.NotNull(row);
        Assert.Equal("obsolete", row!.Status);
        Assert.Equal(0, row.AttemptCount);
        Assert.Null(row.LeaseOwner);
    }

    [Fact]
    public async Task FinalizationOutbox_UntouchedSweepUpsertsPreserveStateAcrossRestarts()
    {
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-frozen", "{\"Artist\":\"Keep\"}", ["/music/final.flac"]);
        await ExecuteSqlAsync(@"
UPDATE watchlist_finalization_outbox
SET status='blocked', attempt_count=20000, last_error='needs attention', updated_at='2000-01-01 00:00:00';");

        foreach (var repo in new[] { _repository, NewRepository() })
        {
            // Repeated repair sweeps re-submit the same evidence with different JSON member order
            // and an incidental timestamp: none of it may reopen or churn the terminal row.
            await repo.UpsertWatchlistFinalizationOutboxAsync(
                "queue-frozen", "{\"UpdatedUtc\":\"2026-11-10T00:00:00Z\",\"Artist\":\"Keep\"}", ["/music/FINAL.flac"]);
        }

        var row = await _repository.GetWatchlistFinalizationOutboxByUuidAsync("queue-frozen");
        Assert.NotNull(row);
        Assert.Equal("blocked", row!.Status);
        Assert.Equal(20000, row.AttemptCount);
        Assert.Equal("needs attention", row.LastError);
        Assert.Equal("2000-01-01 00:00:00", await QueryScalarAsync(
            "SELECT updated_at FROM watchlist_finalization_outbox WHERE queue_uuid='queue-frozen';"));
    }

    [Fact]
    public async Task MissingTrackIdentityMarker_PersistsAndSurvivesReUpsert()
    {
        await AddPlaylistWithTargetsAsync("identity-marker-list", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "identity-marker-list", [MissingTrack("track-1", 1)]);
        var resolvedAt = DateTimeOffset.UtcNow;
        await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "identity-marker-list", "track-1",
            "{\"SpotifyId\":\"sp-1\"}", resolvedAt, "resolved");

        var row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "identity-marker-list"));
        Assert.Equal("{\"SpotifyId\":\"sp-1\"}", row.IdentityResolutionJson);
        Assert.Equal("resolved", row.MappingStatus);
        Assert.NotNull(row.IdentityResolvedAtUtc);
        Assert.True(Math.Abs((row.IdentityResolvedAtUtc!.Value - resolvedAt).TotalSeconds) < 5);

        // Re-selection upserts the same track every cycle; the stored matrix
        // resolution must survive (it is only replaced by a fresh resolution).
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "identity-marker-list", [MissingTrack("track-1", 1)]);
        row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "identity-marker-list"));
        Assert.Equal("{\"SpotifyId\":\"sp-1\"}", row.IdentityResolutionJson);
        Assert.Equal("resolved", row.MappingStatus);
        Assert.NotNull(row.IdentityResolvedAtUtc);
    }

    [Fact]
    public async Task MissingTrackReleaseIdentity_PersistsSurvivesNullReUpsertAndUpdatesFromIdentityMarker()
    {
        await AddPlaylistWithTargetsAsync("release-identity-list", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "release-identity-list",
            [MissingTrack("track-1", 1, "deezer:album:111")]);

        var row = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("deezer:album:111", row.ReleaseIdentity);

        // A later selection without release evidence must not erase the verified
        // identity already stored for the row.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "release-identity-list", [MissingTrack("track-1", 1)]);
        row = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("deezer:album:111", row.ReleaseIdentity);

        await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "release-identity-list", "track-1",
            "{\"AppleId\":\"apple-track\"}", DateTimeOffset.UtcNow, "resolved",
            releaseIdentity: "apple:album:222");
        row = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("apple:album:222", row.ReleaseIdentity);
    }

    [Fact]
    public async Task YouTubeMissingTrack_MarkedUnmapped_StaysUnmappedNotDueAndCountsAsUnmapped()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "ytmusic", "yt-unmapped-list", new PlaylistWatchlistMetadataInput("YT Unmapped", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "ytmusic",
                SourceId: "yt-unmapped-list",
                DestinationFolderId: 42,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.AddPlaylistWatchTracksAsync(
            "ytmusic", "yt-unmapped-list",
            [new PlaylistWatchTrackInsert("yt-video-1", null, 1, "Some Video Title", "Some Artist", "Album", 200000, null, "candidate", "snapshot")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "ytmusic", "yt-unmapped-list", [MissingTrack("yt-video-1", 1)]);

        var retryAfter = DateTimeOffset.UtcNow.AddHours(24);
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackUnmappedAsync(
            "ytmusic", "yt-unmapped-list", "yt-video-1",
            "{\"ResolvedYouTubeSongId\":\"song-1\"}",
            DateTimeOffset.UtcNow,
            "YouTube Music song entry could not be resolved (no_validated_song_entry:title_mismatch).",
            retryAfter));

        var row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("ytmusic", "yt-unmapped-list"));
        Assert.Equal("unmapped", row.Status);
        Assert.Equal("unmapped", row.MappingStatus);
        Assert.NotNull(row.RetryAfterUtc);
        Assert.True(Math.Abs((row.RetryAfterUtc!.Value - retryAfter).TotalSeconds) < 5);

        // Never due for admission, and not outstanding operational work.
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.False(await _repository.HasOutstandingPlaylistWatchOperationalWorkAsync("ytmusic", "yt-unmapped-list"));

        // Counts in the existing unmapped bucket (like Boomplay mapping_retry), not as missing.
        var summary = Assert.Single(await _repository.GetPlaylistWatchlistAsync(),
            item => item.Source == "ytmusic" && item.SourceId == "yt-unmapped-list");
        Assert.Equal(1, summary.MappingRetryCount);
        Assert.Equal(0, summary.MissingTrackCount);

        // Re-selection upserts every cycle; unmapped state and its recheck time survive.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "ytmusic", "yt-unmapped-list", [MissingTrack("yt-video-1", 1)]);
        row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("ytmusic", "yt-unmapped-list"));
        Assert.Equal("unmapped", row.Status);
        Assert.NotNull(row.RetryAfterUtc);
        Assert.True(Math.Abs((row.RetryAfterUtc!.Value - retryAfter).TotalSeconds) < 5);

        // A later successful resolution (song now available elsewhere) returns the
        // row to ordinary missing admission with its recheck time cleared.
        await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "ytmusic", "yt-unmapped-list", "yt-video-1",
            "{\"DeezerId\":\"dz-1\"}", DateTimeOffset.UtcNow, "resolved");
        row = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("ytmusic", "yt-unmapped-list"));
        Assert.Equal("missing", row.Status);
        Assert.Null(row.RetryAfterUtc);
        Assert.Contains("yt-video-1",
            (await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync()).Select(static item => item.TrackSourceId));
    }

    [Fact]
    public async Task MissingTracksNeedingIdentityResolution_SelectsUnresolvedAndDueUnmappedOnly()
    {
        await AddPlaylistWithTargetsAsync("needs-resolution-list", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "needs-resolution-list",
            [
                MissingTrack("missing-unresolved", 1),
                MissingTrack("missing-marked", 2),
                MissingTrack("unmapped-due", 3),
                MissingTrack("unmapped-waiting", 4),
                MissingTrack("queued-row", 5)
            ]);
        await _repository.MarkPlaylistWatchMissingTrackIdentityAsync(
            "spotify", "needs-resolution-list", "missing-marked",
            "{\"SpotifyId\":\"sp-1\"}", DateTimeOffset.UtcNow, "resolved");
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackUnmappedAsync(
            "spotify", "needs-resolution-list", "unmapped-due",
            null, null, "no match", now.AddHours(-1)));
        Assert.Equal(1, await _repository.MarkPlaylistWatchMissingTrackUnmappedAsync(
            "spotify", "needs-resolution-list", "unmapped-waiting",
            null, null, "no match", now.AddHours(1)));
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "needs-resolution-list", "queued-row", "queue-1");

        var rows = await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync();
        Assert.Equal(
            ["missing-unresolved", "unmapped-due"],
            rows.Select(static row => row.TrackSourceId).OrderBy(static id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DisabledPlaylistMissingRows_ArePreservedButNeverDueWork()
    {
        // Disabled = preference exists but selects no destination folder. Its rows
        // stay in the missing table (they leave only via a complete snapshot or a
        // verified library file), but they are frozen out of every due-work query:
        // admission, identity resolution, and the scheduler's due count.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "frozen-disabled", new PlaylistWatchlistMetadataInput("Disabled", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify", SourceId: "frozen-disabled", DestinationFolderId: null,
                Service: "plex", SyncTargets: ["plex"], PreferredEngine: null,
                DownloadEngineOrder: null, DownloadVariantMode: null, SyncMode: "mirror",
                UpdateArtwork: false, ReuseSavedArtwork: false));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "frozen-enabled", new PlaylistWatchlistMetadataInput("Enabled", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify", SourceId: "frozen-enabled", DestinationFolderId: 42,
                Service: "plex", SyncTargets: ["plex"], PreferredEngine: null,
                DownloadEngineOrder: null, DownloadVariantMode: null, SyncMode: "mirror",
                UpdateArtwork: false, ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "frozen-disabled",
            [MissingTrack("shared-track", 1), MissingTrack("disabled-only", 2)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "frozen-enabled",
            [MissingTrack("shared-track", 1)]);

        // Preserved verbatim for display/history...
        Assert.Equal(2, (await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "frozen-disabled")).Count);

        // ...but only the enabled playlist's row is due work anywhere.
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Equal(1, await _repository.CountOutstandingPlaylistWatchMissingTrackRowsAsync());
        var due = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("frozen-enabled", due.SourceId);
        Assert.Equal("shared-track", due.TrackSourceId);
        var needingIdentity = await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync();
        Assert.DoesNotContain(needingIdentity, row => row.SourceId == "frozen-disabled");
        Assert.Contains(needingIdentity, row => row.SourceId == "frozen-enabled" && row.TrackSourceId == "shared-track");
    }

    [Fact]
    public async Task OutstandingMissingTableCount_IncludesUnmappedButExcludesResolvedRows()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "admission-backlog", new PlaylistWatchlistMetadataInput("Backlog", null, null, 3));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "admission-backlog",
            [MissingTrack("ready", 1), MissingTrack("unmapped", 2), MissingTrack("resolved", 3)]);
        await ExecuteSqlAsync(@"
UPDATE playlist_watch_missing_track SET status='unmapped', retry_after_utc='2099-01-01T00:00:00+00:00'
WHERE source_id='admission-backlog' AND track_source_id='unmapped';
UPDATE playlist_watch_missing_track SET status='resolved'
WHERE source_id='admission-backlog' AND track_source_id='resolved';");

        Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal(2, await _repository.CountOutstandingPlaylistWatchMissingTrackRowsAsync());
    }

    [Fact]
    public async Task EnablingPlaylist_ClearsStaleMissingRowsBeforeFreshSnapshot()
    {
        // Disabled playlist: no destination folder, stale missing rows present.
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "enable-clear-list", new PlaylistWatchlistMetadataInput("Enable Clear", null, null, 2));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify", SourceId: "enable-clear-list", DestinationFolderId: null,
                Service: "plex", SyncTargets: ["plex"], PreferredEngine: null,
                DownloadEngineOrder: null, DownloadVariantMode: null, SyncMode: "mirror",
                UpdateArtwork: false, ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "enable-clear-list",
            [MissingTrack("stale-track", 1), MissingTrack("shared-track", 2)]);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "enable-clear-other", new PlaylistWatchlistMetadataInput("Other", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "enable-clear-other", [MissingTrack("shared-track", 1)]);
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify", "enable-clear-list", "stale-snapshot", "[]", 4, "identity", "provider", true);

        // Enabling (destination folder set) clears this playlist's stale rows so
        // the next batch can only come from a fresh snapshot's rows. The other
        // playlist's same-track row wins and stays.
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify", SourceId: "enable-clear-list", DestinationFolderId: 7,
                Service: "plex", SyncTargets: ["plex"], PreferredEngine: null,
                DownloadEngineOrder: null, DownloadVariantMode: null, SyncMode: "mirror",
                UpdateArtwork: false, ReuseSavedArtwork: false));

        Assert.Empty(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "enable-clear-list"));
        var otherRow = Assert.Single(await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "enable-clear-other"));
        Assert.Equal("shared-track", otherRow.TrackSourceId);

        // The stale candidate cache is invalidated too, so the next reconcile
        // fetches a fresh snapshot instead of re-selecting from the old list.
        Assert.Null(await _repository.GetPlaylistTrackCandidateCacheAsync("spotify", "enable-clear-list"));
    }

    [Fact]
    public async Task MissingTracksNeedingResolution_FollowUiPlaylistOrder()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "ui-order-a", new PlaylistWatchlistMetadataInput("A", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "ui-order-b", new PlaylistWatchlistMetadataInput("B", null, null, 1));
        await ExecuteSqlAsync("UPDATE playlist_watchlist SET sync_priority=2 WHERE source_id='ui-order-a';");
        await ExecuteSqlAsync("UPDATE playlist_watchlist SET sync_priority=1 WHERE source_id='ui-order-b';");
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ui-order-a", [MissingTrack("a-track", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ui-order-b", [MissingTrack("b-track", 1)]);

        var rows = await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync();
        Assert.Equal(
            ["b-track", "a-track"],
            rows.Where(static row => row.TrackSourceId.EndsWith("-track", StringComparison.Ordinal))
                .Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void ResolutionRows_FilterToEnabledMonitorsOnly()
    {
        PlaylistWatchMissingTrackDto Row(string source, string sourceId, string trackId) => new(
            1, source, sourceId, trackId, null, 1, "Title", "Artist", "Album", 180000,
            null, null, null, "missing", null, null, null, null, DateTimeOffset.UtcNow);
        var rows = new[]
        {
            Row("ytmusic", "enabled-list", "yt-1"),
            Row("spotify", "disabled-list", "sp-1"),
            Row("deezer", "artist:42", "dz-1")
        };
        var destinationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ytmusic:enabled-list", "deezer:artist:42"
        };

        var selected = WatchlistEngine.SelectEnabledResolutionRows(rows, destinationKeys);
        Assert.Equal(["yt-1", "dz-1"], selected.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public void AdmissionBatch_AlbumExemptFromQuotaBoundary()
    {
        PlaylistWatchMissingTrackDto Row(string trackId, string album, int position) => new(
            1, "spotify", "list", trackId, null, position, "Title", "Artist", album, 180000,
            null, null, null, "missing", null, null, null, null, DateTimeOffset.UtcNow,
            ReleaseIdentity: album == "Big Album" ? "spotify:album:big" : $"spotify:album:{trackId}");
        // 40 singles, then a 24-track verified album crossing the quota line at 50:
        // only the boundary album is taken whole.
        var rows = Enumerable.Range(1, 40)
            .Select(i => Row($"single-{i}", $"Single {i}", i))
            .Concat(Enumerable.Range(1, 24).Select(i => Row($"album-{i}", "Big Album", 40 + i)))
            .ToList();

        var selected = WatchlistEngine.SelectAdmissionBatch(rows, remainingQuota: 50, allowBelowQuota: true);
        Assert.Equal(64, selected.Count);
    }

    [Fact]
    public void YouTubeAdmission_StoredResolutionWithoutCatalogIdentity_IsNeverEligible()
    {
        var resolvedSongOnly = JsonSerializer.Serialize(new TrackIdentityResolution(
            Title: "Song Title", Artist: "Song Artist", Album: "Song Album", Isrc: null, DurationMs: 180000,
            SpotifyId: null, SpotifyUrl: null, DeezerId: null, DeezerUrl: null,
            AppleId: null, AppleUrl: null, AppleAlbumId: null, AppleAlbumName: null,
            AppleArtistName: null, AppleIsrc: null, AppleDurationMs: null,
            QobuzId: null, QobuzUrl: null, TidalId: null, TidalUrl: null, AmazonId: null, AmazonUrl: null,
            Candidates: [], ResolvedYouTubeSongId: "song-only"));
        var mapped = JsonSerializer.Serialize(new TrackIdentityResolution(
            Title: "Song Title", Artist: "Song Artist", Album: "Song Album", Isrc: null, DurationMs: 180000,
            SpotifyId: null, SpotifyUrl: null, DeezerId: "dz-1", DeezerUrl: null,
            AppleId: null, AppleUrl: null, AppleAlbumId: null, AppleAlbumName: null,
            AppleArtistName: null, AppleIsrc: null, AppleDurationMs: null,
            QobuzId: null, QobuzUrl: null, TidalId: null, TidalUrl: null, AmazonId: null, AmazonUrl: null,
            Candidates: [], ResolvedYouTubeSongId: "song-mapped"));

        PlaylistWatchMissingTrackDto YtRow(string trackId, string json) => new(
            1, "ytmusic", "yt-list", trackId, null, 1, "Video Title", "Video Artist", "Album", 200000,
            null, null, "unresolved", "missing", null, "candidate", null, null, DateTimeOffset.UtcNow,
            IdentityResolutionJson: json, IdentityResolvedAtUtc: DateTimeOffset.UtcNow);
        var rows = new[]
        {
            YtRow("yt-unmapped", resolvedSongOnly),
            YtRow("yt-mapped", mapped),
            new PlaylistWatchMissingTrackDto(
                2, "spotify", "sp-list", "sp-1", null, 1, "Title", "Artist", "Album", 180000,
                null, null, null, "missing", null, "candidate", null, null, DateTimeOffset.UtcNow)
        };
        var eligible = WatchlistEngine.SelectEarlyAdmissionEligibleRows(
            rows,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ytmusic:yt-list", "spotify:sp-list" },
            static _ => false);

        Assert.Equal(["yt-mapped", "sp-1"], eligible.Select(static row => row.TrackSourceId));
    }

    [Theory]
    [InlineData("YouTube Music song entry for the selected video could not be resolved (no_validated_song_entry:title_mismatch). Download blocked.", true)]
    [InlineData("YouTube Music song entry for the selected video could not be resolved (song_search_empty). Download blocked.", true)]
    [InlineData("YouTube Music song entry for the selected video could not be resolved (ambiguous_song_candidates). Download blocked.", true)]
    [InlineData("YouTube recording artist/duration could not be verified. Download blocked.", true)]
    [InlineData("Conflicting recording identities across catalogs. Download blocked.", true)]
    [InlineData("YouTube metadata client unavailable.", false)]
    [InlineData("Could not find a verified match for this YouTube Music song. Download blocked.", false)]
    public void YouTubeUnmappedFailureClassification_IsDeterministicOnly(string message, bool expected)
        => Assert.Equal(expected,
            WatchlistEngine.IsDeterministicYouTubeMusicUnmappedFailure(new InvalidOperationException(message)));

    [Fact]
    public void YouTubeUnmappedFailureClassification_TransientFailuresStayRetryable()
    {
        Assert.False(WatchlistEngine.IsDeterministicYouTubeMusicUnmappedFailure(
            new System.Net.Http.HttpRequestException("connection reset")));
        Assert.False(WatchlistEngine.IsDeterministicYouTubeMusicUnmappedFailure(
            new TaskCanceledException("internal metadata deadline")));
    }

    [Fact]
    public void CatalogIdentity_YouTubeSongIdAloneIsNotMapped()
    {
        TrackIdentityResolution Resolution(string? deezerId, string? songId) => new(
            Title: "Song", Artist: "Artist", Album: "Album", Isrc: null, DurationMs: 180000,
            SpotifyId: null, SpotifyUrl: null, DeezerId: deezerId, DeezerUrl: null,
            AppleId: null, AppleUrl: null, AppleAlbumId: null, AppleAlbumName: null,
            AppleArtistName: null, AppleIsrc: null, AppleDurationMs: null,
            QobuzId: null, QobuzUrl: null, TidalId: null, TidalUrl: null, AmazonId: null, AmazonUrl: null,
            Candidates: [], ResolvedYouTubeSongId: songId);

        Assert.False(WatchlistEngine.HasCatalogPlatformIdentity(Resolution(null, "song-1")));
        Assert.False(WatchlistEngine.HasCatalogPlatformIdentity(Resolution(null, null)));
        Assert.True(WatchlistEngine.HasCatalogPlatformIdentity(Resolution("dz-1", "song-1")));
    }

    [Fact]
    public void MissingIdentitySweep_SelectsUnresolvedAndDueUnmappedRowsOnly()
    {
        var now = DateTimeOffset.UtcNow;
        PlaylistWatchMissingTrackDto Row(string trackId, string status, bool marked, DateTimeOffset? retryAfter = null) => new(
            1, "ytmusic", "yt-list", trackId, null, 1, "Title", "Artist", "Album", 180000,
            null, null, null, status, null, "candidate", null, null, now,
            IdentityResolutionJson: marked ? "{}" : null,
            IdentityResolvedAtUtc: marked ? now : null,
            RetryAfterUtc: retryAfter);

        var rows = new[]
        {
            Row("missing-unresolved", "missing", marked: false),
            Row("missing-resolved", "missing", marked: true),
            Row("failed-unresolved", "failed", marked: false),
            Row("unmapped-due", "unmapped", marked: true, retryAfter: now.AddHours(-1)),
            Row("unmapped-waiting", "unmapped", marked: true, retryAfter: now.AddHours(1)),
            Row("unmapped-no-retry", "unmapped", marked: false),
            Row("queued-row", "queued", marked: false),
            Row("review-row", "review", marked: false),
            Row("resolved-row", "resolved", marked: true)
        };

        var sweep = WatchlistEngine.SelectMissingTrackIdentitySweepRows(rows, now);
        Assert.Equal(
            ["missing-unresolved", "failed-unresolved", "unmapped-due", "unmapped-no-retry"],
            sweep.Select(static row => row.TrackSourceId));
    }

    [Fact]
    public async Task SyncJobCounts_ExposeLastAppliedSyncTimeForLastSyncRow()
    {
        await ExecuteSqlAsync(@"
INSERT INTO playlist_watch_target_sync_state(source,source_id,target_service,applied_snapshot_id,status,updated_at)
VALUES('spotify','list-1','plex','snap-1','applied','2026-12-09 23:13:55');");

        var counts = await _repository.GetWatchlistSyncJobStatusCountsAsync();
        Assert.NotNull(counts.LastSuccessUtc);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 9, 23, 13, 55, TimeSpan.Zero),
            counts.LastSuccessUtc!.Value.ToUniversalTime());
    }

    [Fact]
    public async Task FinalizationBacklog_CountsRowsByDispositionRegardlessOfClaims()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "scoped-list", new PlaylistWatchlistMetadataInput("Scoped", null, null, 1));
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "queue-scoped", "{\"WatchlistOrigin\":\"playlist\"}", ["/music/scoped.flac"]);
        var backlog = await _repository.GetWatchlistFinalizationBacklogCountsAsync();

        // Backlog counts are disposition diagnostics only; claim ownership no longer
        // changes them (finalization state does not gate admission anymore).
        Assert.Equal(1, backlog.PendingRetry);
        Assert.Equal(1, backlog.Unresolved);

        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "scoped-list", "sp-track-1", ["queue-scoped"], null);
        Assert.Equal(1, (await _repository.GetWatchlistFinalizationBacklogCountsAsync()).Unresolved);
    }

    [Fact]
    public async Task StalePersistedPlaylistAndArtistWork_IsRecoveredForImmediateRetry()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "stale-list", new PlaylistWatchlistMetadataInput("Stale", null, null, 1));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "stale-list", null, 1, null, null, null,
            "processing", null, null, 5, "selecting_tracks", 1, 1,
            DateTimeOffset.UtcNow.AddMinutes(-21), DateTimeOffset.UtcNow.AddMinutes(-5)));
        var staleHeartbeat = DateTimeOffset.UtcNow.AddMinutes(-21).ToString("O");
        await ExecuteSqlAsync(
            "INSERT INTO artist_watch_state(artist_id,current_phase,deadline_utc,heartbeat_utc,updated_at,consecutive_failures) VALUES(99,'reconciling',@expired,@stale,@stale,5);",
            ("expired", DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O")),
            ("stale", staleHeartbeat));

        Assert.Equal(2, await _repository.RecoverStaleWatchlistWorkAsync());
        var playlist = await _repository.GetPlaylistWatchStateAsync("spotify", "stale-list");
        var artist = await _repository.GetArtistWatchStateAsync(99);
        Assert.NotNull(playlist);
        Assert.NotNull(artist);
        Assert.Equal("stale_recovered", playlist!.CurrentPhase);
        Assert.Equal("stale_recovered", artist!.CurrentPhase);
        Assert.Equal(1, playlist.ConsecutiveFailures);
        Assert.Equal(1, artist.ConsecutiveFailures);
        Assert.Null(playlist.DeadlineUtc);
        Assert.Null(artist.DeadlineUtc);
        Assert.NotNull(playlist.NextAttemptUtc);
        Assert.NotNull(artist.NextAttemptUtc);
    }

    [Fact]
    public async Task RecoverStaleWatchlistWork_RecoversWaitingPhaseWhenHeartbeatAndLeaseHaveFailed()
    {
        await AddPlaylistWithTargetsAsync("waiting-stale-list", ["plex"]);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "waiting-stale-list", null, 1, null, null, null,
            "waiting_for_target_sync", "mirroring available tracks", null, 0,
            "waiting_for_target_sync", 1, 1,
            DateTimeOffset.UtcNow.AddMinutes(-21), DateTimeOffset.UtcNow.AddMinutes(-5)));

        Assert.Equal(1, await _repository.RecoverStaleWatchlistWorkAsync());
        var playlist = await _repository.GetPlaylistWatchStateAsync("spotify", "waiting-stale-list");
        Assert.Equal("stale_recovered", playlist!.CurrentPhase);
        Assert.Equal(1, playlist.ConsecutiveFailures);
    }

    [Fact]
    public async Task RecoverStaleWatchlistWork_DoesNotRecoverHealthyHeartbeatOrLiveLease()
    {
        await AddPlaylistWithTargetsAsync("healthy-heartbeat-list", ["plex"]);
        await AddPlaylistWithTargetsAsync("live-lease-list", ["plex"]);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "healthy-heartbeat-list", null, 1, null, null, null,
            "waiting_for_target_sync", null, null, 0, "waiting_for_target_sync", 1, 1,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(-5)));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "live-lease-list", null, 1, null, null, null,
            "waiting_for_target_sync", null, null, 0, "waiting_for_target_sync", 1, 1,
            DateTimeOffset.UtcNow.AddMinutes(-21), DateTimeOffset.UtcNow.AddMinutes(-5)));
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "live-lease-list", "snapshot-1");
        Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(15), "live-worker"));

        Assert.Equal(0, await _repository.RecoverStaleWatchlistWorkAsync());
        Assert.Equal("waiting_for_target_sync", (await _repository.GetPlaylistWatchStateAsync("spotify", "healthy-heartbeat-list"))!.CurrentPhase);
        Assert.Equal("waiting_for_target_sync", (await _repository.GetPlaylistWatchStateAsync("spotify", "live-lease-list"))!.CurrentPhase);
    }

    [Fact]
    public async Task ApplyWatchlistSmoothSyncRecovery_ClearsBackoffAndIdentityBacklogWithoutWipingBindings()
    {
        await AddPlaylistWithTargetsAsync("nas-backoff-list", ["plex", "jellyfin"]);
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync("spotify", "nas-backoff-list", "plex", "plex-keep-me");
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync("spotify", "nas-backoff-list", "jellyfin", "jellyfin-keep-me");
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "nas-backoff-list",
            [new PlaylistWatchTrackInsert("track-1", "ISRC00000001")]);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "nas-backoff-list",
            "plex",
            "plex-keep-me",
            [new PlaylistWatchTargetMembership("track-1", 101, "plex-track-1")]);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "nas-backoff-list", "snap", 1, null, null, DateTimeOffset.UtcNow.AddHours(-1),
            "backoff", "Recovered stale Watchlist work after its persisted deadline expired.",
            DateTimeOffset.UtcNow.AddHours(-3), 4, "stale_recovered", 1, 1,
            DateTimeOffset.UtcNow.AddHours(-1), null));

        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "nas-backoff-list", "snap");
        var blocked = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(1), "recovery-worker"));
        Assert.True(await _repository.BlockWatchlistSyncJobAsync(
            blocked.Id,
            "recovery-worker",
            "Jellyfin verification is incomplete. Source tracks: 267"));
        await ExecuteSqlAsync("UPDATE watchlist_sync_job SET attempt_count=10 WHERE id=@id;", ("id", blocked.Id));

        var retry = Assert.Single((await _repository.GetWatchlistSyncJobsAsync("spotify", "nas-backoff-list"))
            .Where(job => job.Id != blocked.Id));
        await ExecuteSqlAsync(
            "UPDATE watchlist_sync_job SET status='retry', last_error=@error, next_attempt_utc=@future WHERE id=@id;",
            ("error", "Waiting for the durable playlist reconciliation request to complete."),
            ("future", DateTimeOffset.UtcNow.AddHours(2).ToString("O")),
            ("id", retry.Id));

        await _repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                "jellyfin",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(5),
                Reason: "Source tracks: 267 Target matches: 50 verification is incomplete",
                FailureCount: 4));

        Assert.True(await _repository.ApplyWatchlistSmoothSyncRecoveryAsync());
        Assert.False(await _repository.ApplyWatchlistSmoothSyncRecoveryAsync());

        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "nas-backoff-list");
        Assert.NotNull(state);
        Assert.Equal("pending", state!.LastRunStatus);
        Assert.Equal("pending", state.CurrentPhase);
        Assert.Equal(0, state.ConsecutiveFailures);
        Assert.Null(state.DeadlineUtc);
        Assert.NotNull(state.NextAttemptUtc);
        Assert.Equal(1L, await QueryScalarAsync("SELECT recovery_generation FROM playlist_watch_state WHERE source_id='nas-backoff-list';"));

        var preference = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "nas-backoff-list");
        Assert.Equal("plex-keep-me", preference!.PlexPlaylistId);
        Assert.Equal("jellyfin-keep-me", preference.JellyfinPlaylistId);
        Assert.True(await _repository.IsPlaylistWatchTrackSyncedToTargetAsync("spotify", "nas-backoff-list", "track-1", "plex"));

        var jobs = await _repository.GetWatchlistSyncJobsAsync("spotify", "nas-backoff-list");
        var resetBlocked = Assert.Single(jobs, job => job.Id == blocked.Id);
        Assert.Equal("pending", resetBlocked.Status);
        Assert.Equal(0, resetBlocked.AttemptCount);
        Assert.True(resetBlocked.NextAttemptUtc <= DateTimeOffset.UtcNow.AddSeconds(2));
        var resetRetry = Assert.Single(jobs, job => job.Id == retry.Id);
        Assert.Equal("retry", resetRetry.Status);
        Assert.True(resetRetry.NextAttemptUtc <= DateTimeOffset.UtcNow.AddSeconds(2));

        var circuit = await _repository.GetWatchlistTargetCircuitStateAsync("jellyfin");
        Assert.NotNull(circuit);
        Assert.False(circuit!.IsOpen);
        Assert.Equal(0, circuit.FailureCount);
        Assert.Null(circuit.Reason);
    }

    [Fact]
    public async Task ApplyWatchlistSmoothSyncRecovery_NewWatchStateAfterRecovery_IsNoOpAndDoesNotClearLaterBackoff()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "first-recovery-list", new PlaylistWatchlistMetadataInput("First", null, null, 1));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "first-recovery-list", null, 1, null, null, null,
            "backoff", "Recovered stale Watchlist work after its persisted deadline expired.",
            DateTimeOffset.UtcNow, 2, "stale_recovered", 0, 0, DateTimeOffset.UtcNow, null));

        _ = await _repository.ApplyWatchlistSmoothSyncRecoveryAsync();

        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "later-backoff-list", new PlaylistWatchlistMetadataInput("Later", null, null, 1));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "later-backoff-list", null, 1, null, null, null,
            "backoff", "Recovered stale Watchlist work after its persisted deadline expired.",
            DateTimeOffset.UtcNow.AddHours(1), 3, "stale_recovered", 0, 0, DateTimeOffset.UtcNow, null));

        Assert.False(await _repository.ApplyWatchlistSmoothSyncRecoveryAsync());

        var later = await _repository.GetPlaylistWatchStateAsync("spotify", "later-backoff-list");
        Assert.Equal("backoff", later!.LastRunStatus);
        Assert.Equal("stale_recovered", later.CurrentPhase);
        Assert.Equal(3, later.ConsecutiveFailures);
        Assert.Equal(1L, await QueryScalarAsync("SELECT recovery_generation FROM playlist_watch_state WHERE source_id='later-backoff-list';"));
    }

    [Fact]
    public async Task TouchPlaylistWatchHeartbeat_ExtendsDeadlineWithoutChangingPhase()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "heartbeat-list", new PlaylistWatchlistMetadataInput("Heartbeat", null, null, 1));
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "heartbeat-list", null, 1, null, null, null,
            "waiting_for_target_sync", null, null, 0, "waiting_for_target_sync", 3, 10,
            DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddMinutes(5)));

        await _repository.TouchPlaylistWatchHeartbeatAsync(
            "spotify", "heartbeat-list", TimeSpan.FromMinutes(45));
        var afterHeartbeat = await _repository.GetPlaylistWatchStateAsync("spotify", "heartbeat-list");
        Assert.Equal("waiting_for_target_sync", afterHeartbeat!.CurrentPhase);
        Assert.Equal(3, afterHeartbeat.CurrentTrackIndex);
        Assert.True(afterHeartbeat.DeadlineUtc > DateTimeOffset.UtcNow.AddMinutes(40));

        await _repository.UpdatePlaylistWatchProgressAsync(
            "spotify", "heartbeat-list", "selecting_tracks", 7, 10);
        var afterProgress = await _repository.GetPlaylistWatchStateAsync("spotify", "heartbeat-list");
        Assert.Equal("waiting_for_target_sync", afterProgress!.CurrentPhase);
        Assert.Equal(7, afterProgress.CurrentTrackIndex);
        Assert.Equal(10, afterProgress.CurrentTrackTotal);
        Assert.Equal(afterHeartbeat.HeartbeatUtc, afterProgress.HeartbeatUtc);
    }

    [Fact]
    public async Task PlaylistSyncWork_CoalescesToOneJobPerPlaylistTarget()
    {
        await AddPlaylistWithTargetsAsync("refresh-list", ["plex", "jellyfin", "navidrome"]);
        var first = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "refresh-list", "snapshot-1");
        var second = await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "refresh-list", "snapshot-1");

        Assert.Equal(new[] { "jellyfin", "navidrome", "plex" }, first.Select(static job => job.TargetService).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "jellyfin", "navidrome", "plex" }, second.Select(static job => job.TargetService).Order(StringComparer.Ordinal).ToArray());
        Assert.All(first, static job => Assert.Equal("playlist", job.TrackId));
        Assert.Equal("snapshot-1:plex-membership-v2", first.Single(static job => job.TargetService == "plex").SnapshotId);
        Assert.All(first.Where(static job => job.TargetService != "plex"), static job => Assert.Equal("snapshot-1", job.SnapshotId));
        Assert.Equal(3, (await _repository.GetWatchlistSyncJobsAsync("spotify", "refresh-list")).Count);
    }

    [Fact]
    public async Task CompletedPlaylistSnapshot_IsNotScheduledAgainUntilSnapshotChanges()
    {
        await AddPlaylistWithTargetsAsync("revision-list", ["plex"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "revision-list", "snapshot-1");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "revision-worker"));

        Assert.Equal("snapshot-1:plex-membership-v2", claimed.SnapshotId);
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed, "revision-worker", WatchlistAppliedKind.Full, null, null));
        Assert.Empty(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "revision-list", "snapshot-1"));

        var changed = Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "revision-list", "snapshot-2"));
        Assert.Equal("snapshot-2:plex-membership-v2", changed.SnapshotId);
    }

    [Fact]
    public async Task PartialAppliedSnapshot_IsReRequestedForTheSameSnapshot()
    {
        await AddPlaylistWithTargetsAsync("partial-revision-list", ["jellyfin"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "partial-revision-list", "snapshot-s");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "partial-worker"));

        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed, "partial-worker", WatchlistAppliedKind.Partial, "hash-s", "source-s"));
        // A partial applied state is not synced: the next trigger re-requests the same
        // snapshot instead of waiting for a snapshot change (or a catch-up scan).
        Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "partial-revision-list", "snapshot-s"));
        var forced = Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "partial-revision-list", "snapshot-s", force: true));
        Assert.Equal("snapshot-s", forced.SnapshotId);
        var changed = Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "partial-revision-list", "snapshot-s2"));
        Assert.Equal("snapshot-s2", changed.SnapshotId);
        Assert.False(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed with { SnapshotId = "   " },
            "partial-worker",
            WatchlistAppliedKind.Partial,
            null,
            null));
    }

    [Fact]
    public async Task NewMediaServerIdentity_RequestsSyncForPartialAppliedPlaylist()
    {
        await AddPlaylistWithTargetsAsync("catchup-list", ["jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "catchup-list",
            [new PlaylistWatchTrackInsert("track-new", "ISRCNEW000001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "catchup-list",
            new PlaylistWatchTrackVerification("track-new", 201, "identity_verified"));
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "catchup-list",
            "jellyfin",
            "jf-playlist",
            [new PlaylistWatchTargetMembershipWrite("track-new", 201, null, "waiting_for_identity")]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "catchup-list", "snapshot-s");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "catchup-worker"));
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed, "catchup-worker", WatchlistAppliedKind.Partial, null, null));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "catchup-list"));

        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(
                201,
                "jellyfin",
                "jf-item-201",
                FilePath: null,
                UpdatedAtUtc: DateTimeOffset.UtcNow)
        ]);

        var catchUp = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "catchup-list"));
        Assert.Equal("playlist", catchUp.TrackId);
        Assert.Equal("jellyfin", catchUp.TargetService);
        Assert.Equal("pending", catchUp.Status);
        Assert.Equal("snapshot-s", catchUp.SnapshotId);
        // Re-requesting coalesces onto the same durable row instead of duplicating it.
        Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify", "catchup-list", "snapshot-s"));
    }

    [Fact]
    public async Task IdIngestBeforePlaylistLink_ReRequestsOnlyTargetWithUnsyncedMembership()
    {
        const string playlist = "id-before-link";
        const string snapshot = "snapshot-stable";
        await AddPlaylistWithTargetsAsync(playlist, ["navidrome", "plex"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", playlist,
            [new PlaylistWatchTrackInsert("first", "ISRCFIRST0001"),
             new PlaylistWatchTrackInsert("later", "ISRCLATER0001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", playlist, new PlaylistWatchTrackVerification("first", 701, "identity_verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(701, "navidrome", "nav-701", null, DateTimeOffset.UtcNow),
            new MediaServerTrackMetadataUpsertDto(701, "plex", "plex-701", null, DateTimeOffset.UtcNow)
        ]);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", playlist, "navidrome", "nav-playlist",
            [new PlaylistWatchTargetMembershipWrite("first", 701, "nav-701", "playlist_synced")]);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", playlist, "plex", "plex-playlist",
            [new PlaylistWatchTargetMembershipWrite("first", 701, "plex-701", "playlist_synced")]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", playlist, snapshot);
        for (var index = 0; index < 2; index++)
        {
            var job = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
                1, TimeSpan.FromMinutes(1), "initial-worker"));
            Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
                job, "initial-worker", WatchlistAppliedKind.Full, "initial-hash", snapshot));
        }
        Assert.Empty(await _repository.RequestWatchlistTargetSyncAsync("spotify", playlist, snapshot));

        // Both servers have IDs before reconciliation links the second track. Ingest
        // cannot enqueue for a local track not yet attached to this playlist.
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(702, "navidrome", "nav-702", null, DateTimeOffset.UtcNow),
            new MediaServerTrackMetadataUpsertDto(702, "plex", "plex-702", null, DateTimeOffset.UtcNow)
        ]);
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", playlist));
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", playlist, new PlaylistWatchTrackVerification("later", 702, "identity_verified"));
        // The verified library link itself records one sync job per target with a
        // stored matching id (both servers here), in the same transaction — no run
        // trigger needed. Membership for "later" does not exist yet on either server.
        var linkedJobs = await _repository.GetWatchlistSyncJobsAsync("spotify", playlist);
        Assert.Equal(2, linkedJobs.Count);
        Assert.Contains(linkedJobs, job => job.TargetService == "plex");
        Assert.Contains(linkedJobs, job => job.TargetService == "navidrome");

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", playlist, "plex", "plex-playlist",
            [new PlaylistWatchTargetMembershipWrite("first", 701, "plex-701", "playlist_synced"),
             new PlaylistWatchTargetMembershipWrite("later", 702, "plex-702", "playlist_synced")]);

        // The run trigger still re-requests only the target that remains un-synced.
        var requested = Assert.Single(await _repository.RequestWatchlistTargetSyncAsync(
            "spotify", playlist, snapshot));
        Assert.Equal("navidrome", requested.TargetService);
        Assert.Equal(snapshot, requested.SnapshotId);
        Assert.Equal(2, (await _repository.GetWatchlistSyncJobsAsync("spotify", playlist)).Count);

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", playlist, "navidrome", "nav-playlist",
            [new PlaylistWatchTargetMembershipWrite("first", 701, "nav-701", "playlist_synced"),
             new PlaylistWatchTargetMembershipWrite("later", 702, "nav-702", "playlist_synced")]);
        Assert.Empty(await _repository.RequestWatchlistTargetSyncAsync("spotify", playlist, snapshot));
    }

    [Fact]
    public async Task IncompleteTargetMembership_RunTriggerReRequestsWithoutWaitingForSnapshotChange()
    {
        await AddPlaylistWithTargetsAsync("stale-applied-list", ["jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "stale-applied-list",
            [new PlaylistWatchTrackInsert("track-local", "ISRCLOCAL0001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "stale-applied-list",
            new PlaylistWatchTrackVerification("track-local", 301, "identity_verified"));
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "stale-applied-list",
            "jellyfin",
            "jf-playlist",
            [new PlaylistWatchTargetMembershipWrite("track-local", 301, "jf-301", "waiting_for_target")]);
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(
                301,
                "jellyfin",
                "jf-301",
                FilePath: null,
                UpdatedAtUtc: DateTimeOffset.UtcNow)
        ]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "stale-applied-list", "snapshot-applied");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "stale-worker"));
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed, "stale-worker", WatchlistAppliedKind.Partial, null, null));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "stale-applied-list"));

        // Trigger 1 (the next Watchlist run) re-requests the partial target for the same
        // snapshot; requesting again coalesces onto the same row.
        var requested = await _repository.RequestWatchlistTargetSyncAsync(
            "spotify", "stale-applied-list", "snapshot-applied");
        Assert.Single(requested);
        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "stale-applied-list"));
        Assert.Equal("playlist", job.TrackId);
        Assert.Equal("jellyfin", job.TargetService);
        Assert.Equal("snapshot-applied", job.SnapshotId);
        Assert.Single(await _repository.RequestWatchlistTargetSyncAsync(
            "spotify", "stale-applied-list", "snapshot-applied"));
        Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "stale-applied-list"));
    }

    [Fact]
    public async Task IncompleteAppliedTargetState_ReopensPlaylistSyncJob()
    {
        await AddPlaylistWithTargetsAsync("partial-target-list", ["plex"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "partial-target-list",
            [
                new PlaylistWatchTrackInsert("track-1", "ISRC00000001"),
                new PlaylistWatchTrackInsert("track-2", "ISRC00000002")
            ]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "partial-target-list",
            new PlaylistWatchTrackVerification("track-1", 101, "identity_verified"));
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "partial-target-list",
            new PlaylistWatchTrackVerification("track-2", 102, "identity_verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(101, "plex", "plex-track-1", null, DateTimeOffset.UtcNow),
            new MediaServerTrackMetadataUpsertDto(102, "plex", "plex-track-2", null, DateTimeOffset.UtcNow)
        ]);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "partial-target-list",
            "plex",
            "plex-playlist",
            [
                new PlaylistWatchTargetMembershipWrite("track-1", 101, "plex-track-1", "playlist_synced"),
                new PlaylistWatchTargetMembershipWrite("track-2", 102, null, "waiting_for_identity")
            ]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "partial-target-list",
            "snapshot-1");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "repair-worker"));
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            claimed,
            "repair-worker",
            WatchlistAppliedKind.Partial,
            null,
            null));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "partial-target-list"));

        // Trigger 1 re-requests the partially applied target for the same snapshot.
        var requested = await _repository.RequestWatchlistTargetSyncAsync(
            "spotify",
            "partial-target-list",
            "snapshot-1");

        Assert.Single(requested);
        var catchUp = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "partial-target-list"));
        Assert.Equal("playlist", catchUp.TrackId);
        Assert.Equal("plex", catchUp.TargetService);
        Assert.Equal("snapshot-1:plex-membership-v2", catchUp.SnapshotId);
        var catchUpClaimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "catchup-worker"));
        Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            catchUpClaimed,
            "catchup-worker",
            WatchlistAppliedKind.Partial,
            null,
            null));
        Assert.Single(await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "partial-target-list",
            "snapshot-1"));
        Assert.False(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
            catchUpClaimed with { SnapshotId = null },
            "catchup-worker",
            WatchlistAppliedKind.Partial,
            null,
            null));
    }

    [Fact]
    public async Task NewMediaServerIdentities_BatchIntoOneImmediateSyncRequestPerPlaylistTarget()
    {
        await AddPlaylistWithTargetsAsync("batch-id-list", ["jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "batch-id-list",
            [
                new PlaylistWatchTrackInsert("track-a", "ISRCBATCH00001"),
                new PlaylistWatchTrackInsert("track-b", "ISRCBATCH00002"),
                new PlaylistWatchTrackInsert("track-c", "ISRCBATCH00003")
            ]);
        for (var index = 0; index < 3; index++)
        {
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify",
                "batch-id-list",
                new PlaylistWatchTrackVerification(
                    $"track-{(char)('a' + index)}", 501 + index, "identity_verified"));
        }

        var before = DateTimeOffset.UtcNow;
        await _repository.UpsertMediaServerTrackMetadataReturningNewAsync([
            new MediaServerTrackMetadataUpsertDto(501, "jellyfin", "jf-501", null, DateTimeOffset.UtcNow),
            new MediaServerTrackMetadataUpsertDto(502, "jellyfin", "jf-502", null, DateTimeOffset.UtcNow),
            new MediaServerTrackMetadataUpsertDto(503, "jellyfin", "jf-503", null, DateTimeOffset.UtcNow)
        ]);

        // One coalesced request for the playlist-target, due immediately (no debounce):
        // the upsert transaction stored the ids and recorded the request together.
        var job = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "batch-id-list"));
        Assert.Equal("playlist", job.TrackId);
        Assert.Equal("pending", job.Status);
        Assert.True(
            job.NextAttemptUtc <= before.AddSeconds(30),
            $"Expected an immediate due time, got {job.NextAttemptUtc:O} (before={before:O}).");
    }

    [Fact]
    public async Task SyncRequestWhileProcessing_IsNotLostOnCompletion()
    {
        await AddPlaylistWithTargetsAsync("dirty-list", ["jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "dirty-list",
            [new PlaylistWatchTrackInsert("track-dirty", "ISRCdirty00001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "dirty-list",
            new PlaylistWatchTrackVerification("track-dirty", 601, "identity_verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(601, "jellyfin", "jf-601", null, DateTimeOffset.UtcNow)
        ]);

        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "worker-a"));
        Assert.Equal("processing", claimed.Status);

        // A new trigger records its request while the attempt is in flight.
        var requested = await _repository.RequestWatchlistTargetSyncAsync(
            "spotify", "dirty-list", claimed.SnapshotId ?? string.Empty);
        Assert.Single(requested);

        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(claimed.Id, "worker-a"));

        // The in-flight completion must not erase the newer request.
        var survived = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "dirty-list"));
        Assert.Equal("pending", survived.Status);
        Assert.Equal(0, survived.AttemptCount);

        var reclaimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1, TimeSpan.FromMinutes(1), "worker-b"));
        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(reclaimed.Id, "worker-b"));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "dirty-list"));
    }

    [Fact]
    public async Task RequestWatchlistTargetSync_RequiresStoredIdentityAndSelectedTarget()
    {
        await AddPlaylistWithTargetsAsync("gate-list", ["jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "gate-list",
            [new PlaylistWatchTrackInsert("track-gate", "ISRCgate000001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "gate-list",
            new PlaylistWatchTrackVerification("track-gate", 701, "identity_verified"));

        // No stored jellyfin id yet: the run trigger records nothing (trigger 2 will
        // request the sync when the id is stored).
        Assert.Empty(await _repository.RequestWatchlistTargetSyncAsync("spotify", "gate-list", "snapshot-gate"));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "gate-list"));

        // A playlist with every target deselected never requests sync, even with an id.
        await AddPlaylistWithTargetsAsync("gate-off-list", []);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "gate-off-list",
            [new PlaylistWatchTrackInsert("track-off", "ISRCgate000002")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify",
            "gate-off-list",
            new PlaylistWatchTrackVerification("track-off", 702, "identity_verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(702, "jellyfin", "jf-702", null, DateTimeOffset.UtcNow)
        ]);
        Assert.Empty(await _repository.RequestWatchlistTargetSyncAsync("spotify", "gate-off-list", "snapshot-gate"));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "gate-off-list"));
    }

    [Fact]
    public async Task PlaylistWithOneUnconfirmedTarget_IsNotReportedAsFullySynced()
    {
        const string playlistId = "status-all-targets";
        var targets = new[] { "plex", "jellyfin", "navidrome" };
        await AddPlaylistWithTargetsAsync(playlistId, targets);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", playlistId, [new PlaylistWatchTrackInsert("track-1", "ISRCSTATUS0001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", playlistId, new PlaylistWatchTrackVerification("track-1", 400, "verified"));
        await _repository.UpsertMediaServerTrackMetadataAsync(targets
            .Select(target => new MediaServerTrackMetadataUpsertDto(400, target, $"{target}-400", null, DateTimeOffset.UtcNow))
            .ToArray());

        foreach (var target in targets.Take(2))
        {
            await _repository.ReplacePlaylistWatchTargetMembershipAsync(
                "spotify",
                playlistId,
                target,
                $"{target}-playlist",
                [new PlaylistWatchTargetMembershipWrite("track-1", 400, $"{target}-400", "playlist_synced")]);
        }
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            playlistId,
            "navidrome",
            "navidrome-playlist",
            [new PlaylistWatchTargetMembershipWrite("track-1", 400, null, "waiting_for_target")]);

        var partial = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
        Assert.Equal(0, partial.SyncedTrackCount);
        Assert.Equal(1, partial.IncompleteTrackCount);

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            playlistId,
            "navidrome",
            "navidrome-playlist",
            [new PlaylistWatchTargetMembershipWrite("track-1", 400, "navidrome-400", "playlist_synced")]);

        var complete = Assert.Single(await _repository.GetPlaylistWatchlistAsync());
        Assert.Equal(1, complete.SyncedTrackCount);
        Assert.Equal(0, complete.IncompleteTrackCount);
    }

    [Fact]
    public async Task RequestedJobsSurviveRepairWhileMembershipsAreMissing_ThenSettleOnConfirmedSync()
    {
        const string playlistId = "discover-weekly-recovery";
        const string snapshot = "snapshot-applied";
        var targets = new[] { "plex", "jellyfin", "navidrome" };
        await AddPlaylistWithTargetsAsync(playlistId, targets);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            playlistId,
            Enumerable.Range(1, 30)
                .Select(index => new PlaylistWatchTrackInsert($"track-{index}", $"ISRCRECOVERY{index:0000}"))
                .ToArray());

        for (var index = 1; index <= 30; index++)
        {
            var localId = 100 + index;
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify",
                playlistId,
                new PlaylistWatchTrackVerification($"track-{index}", localId, "identity_verified"));
            await _repository.UpsertMediaServerTrackMetadataAsync(targets
                .Select(target => new MediaServerTrackMetadataUpsertDto(
                    localId, target, $"{target}-track-{index}", FilePath: null, UpdatedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-121)))
                .ToArray());
        }

        foreach (var target in targets)
        {
            var writes = Enumerable.Range(1, 30)
                .Select(index => new PlaylistWatchTargetMembershipWrite(
                    $"track-{index}",
                    100 + index,
                    $"{target}-track-{index}",
                    index <= 15 ? "playlist_synced" : "waiting_for_target"))
                .ToArray();
            await _repository.ReplacePlaylistWatchTargetMembershipAsync(
                "spotify", playlistId, target, $"{target}-playlist", writes);
        }

        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", playlistId, snapshot);
        var partiallyCompletedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < targets.Length; index++)
        {
            var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
                1, TimeSpan.FromMinutes(1), "initial-worker"));
            Assert.True(partiallyCompletedTargets.Add(claimed.TargetService));
            Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
                claimed, "initial-worker", WatchlistAppliedKind.Partial, null, null));
        }

        Assert.Equal(targets.Length, partiallyCompletedTargets.Count);

        var driftBeforeRecovery = await _repository.DetectWatchlistStateDriftAsync(10);
        Assert.Equal(targets.Length, driftBeforeRecovery.AppliedWithIncompleteMembership);

        var requested = await _repository.RequestWatchlistTargetSyncAsync("spotify", playlistId, snapshot);
        Assert.Equal(targets.Length, requested.Count);
        var beforeRepair = await _repository.GetWatchlistSyncJobsAsync("spotify", playlistId);
        Assert.Equal(targets.Length, beforeRepair.Count);
        Assert.All(beforeRepair, job => Assert.Equal("pending", job.Status));

        await _repository.RepairWatchlistSyncBacklogAsync(10);

        var afterRepair = await _repository.GetWatchlistSyncJobsAsync("spotify", playlistId);
        Assert.Equal(targets.Length, afterRepair.Count);
        Assert.All(afterRepair, job => Assert.Equal("pending", job.Status));
        Assert.Equal(
            45L,
            Convert.ToInt64(await QueryScalarAsync(@"
SELECT COUNT(*) FROM playlist_watch_target_membership
WHERE source='spotify' AND source_id='discover-weekly-recovery' AND lower(sync_status)<>'playlist_synced';"),
                System.Globalization.CultureInfo.InvariantCulture));

        foreach (var target in targets)
        {
            var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
                1, TimeSpan.FromMinutes(1), "recovery-worker"));
            Assert.Equal(target, claimed.TargetService);
            await _repository.ReplacePlaylistWatchTargetMembershipAsync(
                "spotify",
                playlistId,
                target,
                $"{target}-playlist",
                Enumerable.Range(1, 30)
                    .Select(index => new PlaylistWatchTargetMembershipWrite(
                        $"track-{index}", 100 + index, $"{target}-track-{index}", "playlist_synced"))
                    .ToArray());
            Assert.True(await _repository.CompleteWatchlistPlaylistSyncJobAsync(
                claimed, "recovery-worker", WatchlistAppliedKind.Full, null, null));
        }

        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", playlistId));
        var drift = await _repository.DetectWatchlistStateDriftAsync(10);
        Assert.Equal(0, drift.AppliedWithIncompleteMembership);
        Assert.Equal(0, drift.AppliedWithoutMembership);
    }

    [Fact]
    public async Task PlaylistWatchlist_IncludesDestinationFolderAndQueuedSince()
    {
        await AddPlaylistWithTargetsAsync("folder-state-list", ["plex"]);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "folder-state-list", "track-claimed", ["queue-claim-1"], 42);

        var dto = Assert.Single(await _repository.GetPlaylistWatchlistAsync(),
            item => item.SourceId == "folder-state-list");
        Assert.Equal(42, dto.DestinationFolderId);
        Assert.NotNull(dto.QueuedSinceUtc);
        Assert.True(dto.QueuedSinceUtc!.Value > DateTimeOffset.UtcNow.AddMinutes(-5));

        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "no-folder-dto-list", new PlaylistWatchlistMetadataInput("No Folder", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "no-folder-dto-list",
                DestinationFolderId: null,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        var folderless = Assert.Single(await _repository.GetPlaylistWatchlistAsync(),
            item => item.SourceId == "no-folder-dto-list");
        Assert.Null(folderless.DestinationFolderId);
        Assert.Null(folderless.QueuedSinceUtc);
    }

    [Fact]
    public async Task PlaylistWatchlist_IncludesPerTargetSyncCounts()
    {
        await AddPlaylistWithTargetsAsync("target-counts-list", ["plex", "jellyfin"]);
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "target-counts-list",
            Enumerable.Range(1, 3)
                .Select(index => new PlaylistWatchTrackInsert($"track-{index}", $"ISRC{index:00000000}"))
                .ToArray());
        for (var index = 1; index <= 3; index++)
        {
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify",
                "target-counts-list",
                new PlaylistWatchTrackVerification($"track-{index}", 500 + index, "identity_verified"));
        }

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "target-counts-list",
            "plex",
            "plex-playlist",
            [
                new PlaylistWatchTargetMembershipWrite("track-1", 501, "plex-501", "playlist_synced"),
                new PlaylistWatchTargetMembershipWrite("track-2", 502, "plex-502", "playlist_synced"),
                new PlaylistWatchTargetMembershipWrite("track-3", 503, "plex-503", "waiting_for_target")
            ]);
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify",
            "target-counts-list",
            "jellyfin",
            "jellyfin-playlist",
            [
                new PlaylistWatchTargetMembershipWrite("track-1", 501, "jellyfin-501", "playlist_synced"),
                new PlaylistWatchTargetMembershipWrite("track-2", 502, "jellyfin-502", "waiting_for_target"),
                new PlaylistWatchTargetMembershipWrite("track-3", 503, "jellyfin-503", "waiting_for_target")
            ]);

        var playlist = Assert.Single(await _repository.GetPlaylistWatchlistAsync());

        Assert.Contains("plex", playlist.ConfiguredTargets!);
        Assert.Contains("jellyfin", playlist.ConfiguredTargets!);
        Assert.Equal(2, Assert.Single(playlist.TargetSyncCounts!, count => count.TargetService == "plex").SyncedTrackCount);
        Assert.Equal(1, Assert.Single(playlist.TargetSyncCounts!, count => count.TargetService == "jellyfin").SyncedTrackCount);
    }

    [Fact]
    public async Task RepairWatchlistSyncBacklog_ReopensBlockedJobsBelowAttemptCap()
    {
        await AddPlaylistWithTargetsAsync("blocked-before-cap-list", ["plex"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync(
            "spotify",
            "blocked-before-cap-list",
            "snapshot-1");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "blocked-worker"));
        Assert.True(await _repository.BlockWatchlistSyncJobAsync(
            claimed.Id,
            "blocked-worker",
            "Temporary Plex failure."));
        await ExecuteSqlAsync(
            "UPDATE watchlist_sync_job SET attempt_count=3 WHERE id=@id;",
            ("id", claimed.Id));

        var repaired = await _repository.RepairWatchlistSyncBacklogAsync(10);

        Assert.True(repaired > 0);
        var reopened = Assert.Single(await _repository.GetWatchlistSyncJobsAsync(
            "spotify",
            "blocked-before-cap-list"));
        Assert.Equal("retry", reopened.Status);
        Assert.Equal(3, reopened.AttemptCount);
        Assert.Null(reopened.LeaseOwner);
    }

    [Fact]
    public async Task CloseExpiredWatchlistTargetCircuits_ClosesExpiredCircuit()
    {
        await _repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                "plex",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
                Reason: "Expired Plex pause.",
                FailureCount: 5));

        var closed = await _repository.CloseExpiredWatchlistTargetCircuitsAsync();

        Assert.Equal(1, closed);
        var circuit = await _repository.GetWatchlistTargetCircuitStateAsync("plex");
        Assert.NotNull(circuit);
        Assert.False(circuit.IsOpen);
        Assert.Null(circuit.OpenUntilUtc);
        Assert.Null(circuit.Reason);
        Assert.Equal(0, circuit.FailureCount);
    }

    [Fact]
    public async Task PlaylistSyncWork_ExcludesAttemptedTargetAndLeavesSiblingTargetsClaimable()
    {
        await AddPlaylistWithTargetsAsync("isolated-list", ["plex", "jellyfin", "navidrome"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "isolated-list", "snapshot-1");

        var plex = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "worker-a"));
        Assert.Equal("plex", plex.TargetService);
        Assert.True(await _repository.RetryWatchlistSyncJobAsync(
            plex.Id,
            "worker-a",
            1,
            DateTimeOffset.UtcNow,
            "Plex failed"));

        var jellyfin = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "worker-a",
            [plex.Id]));
        Assert.Equal("jellyfin", jellyfin.TargetService);
        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(jellyfin.Id, "worker-a"));

        var navidrome = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "worker-a",
            [plex.Id, jellyfin.Id]));
        Assert.Equal("navidrome", navidrome.TargetService);
        Assert.True(await _repository.CompleteWatchlistSyncJobAsync(navidrome.Id, "worker-a"));

        var diagnostics = await _repository.GetWatchlistSyncJobsAsync("spotify", "isolated-list");
        var failedPlex = Assert.Single(diagnostics);
        Assert.Equal("plex", failedPlex.TargetService);
        Assert.Equal("retry", failedPlex.Status);
        Assert.Equal("Plex failed", failedPlex.LastError);
    }

    [Fact]
    public async Task TargetSyncClaiming_IsFairAcrossServersAndArtworkMembershipJobTypes()
    {
        await AddPlaylistWithTargetsAsync("fair-list", ["plex", "jellyfin", "navidrome"]);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "fair-list", "snapshot-1");
        foreach (var target in new[] { "plex", "jellyfin", "navidrome" })
        {
            Assert.NotNull(await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
                "spotify", "fair-list", target, "artwork-revision-1"));
        }

        var claimed = new List<WatchlistSyncJobDto>();
        for (var index = 0; index < 6; index++)
        {
            claimed.Add(Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
                6, TimeSpan.FromMinutes(1), $"fair-worker-{index}")));
        }

        Assert.Equal(6, claimed.Count);
        Assert.Equal(3, claimed.Count(static job => job.TrackId == "playlist"));
        Assert.Equal(3, claimed.Count(static job => job.TrackId.StartsWith("artwork:", StringComparison.Ordinal)));
        Assert.Equal(2, claimed.Count(static job => job.TargetService == "plex"));
        Assert.Equal(2, claimed.Count(static job => job.TargetService == "jellyfin"));
        Assert.Equal(2, claimed.Count(static job => job.TargetService == "navidrome"));
    }

    [Fact]
    public async Task RuntimeReset_ClearsEveryRuntimeRowAndPreservesConfigurationAndCandidateCache()
    {
        await AddPlaylistWithTargetsAsync("reset-list", ["plex"]);
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "spotify", "reset-list", "snapshot", JsonSerializer.Serialize(new[] { Candidate("track-1", "Title", "Artist") }),
            4, "identity", "provider", true);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "spotify", "reset-list", "snapshot", 1, null, null, DateTimeOffset.UtcNow,
            "processing", "active", null, 0, "reconciling", 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)));
        await _repository.EnqueueWatchlistReconciliationRequestAsync("all", null, null);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "reset-list", "snapshot");
        _ = await _repository.ClaimDueWatchlistSyncJobsAsync(1, TimeSpan.FromMinutes(15), "active-worker");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync("spotify", "reset-list", "track-1", ["queue-1"], 42);
        await _repository.UpsertWatchlistFinalizationOutboxAsync("queue-1", "{}", ["/music/final.flac"]);
        await ExecuteSqlAsync(@"
INSERT INTO watchlist_scheduler_state(watch_type,active_source) VALUES('playlist','spotify');
INSERT INTO watchlist_source_circuit_state(watch_type,source,is_open) VALUES('playlist','spotify',1);
INSERT INTO watchlist_target_circuit_state(target_service,is_open) VALUES('jellyfin',1);
INSERT INTO artist_watchlist(artist_id,spotify_id,artist_name) VALUES(99,'artist-99','Artist 99');
INSERT INTO artist_watch_state(artist_id,current_phase) VALUES(99,'reconciling');");

        var cleanup = await _repository.ClearWatchlistRuntimeAsync();

        Assert.Equal(1, cleanup.ReconciliationRequestsDeleted);
        Assert.Equal(1, cleanup.SyncJobsDeleted);
        Assert.Equal(1, cleanup.FinalizationOutboxDeleted);
        Assert.Equal(1, cleanup.ClaimsDeleted);
        Assert.Equal(1, cleanup.SchedulerRowsDeleted);
        Assert.Equal(1, cleanup.SourceCircuitsDeleted);
        Assert.Equal(1, cleanup.TargetCircuitsDeleted);
        Assert.Equal(1, cleanup.PlaylistStatesDeleted);
        Assert.Equal(1, cleanup.ArtistStatesDeleted);
        Assert.Equal(0, await CountRowsAsync("watchlist_target_circuit_state"));
        Assert.Equal(0, await CountRowsAsync("watchlist_reconciliation_request"));
        Assert.Equal(0, await CountRowsAsync("watchlist_sync_job"));
        Assert.Equal(0, await CountRowsAsync("watchlist_finalization_outbox"));
        Assert.Equal(0, await CountRowsAsync("playlist_watch_download_claim"));
        Assert.Equal(0, await CountRowsAsync("watchlist_scheduler_state"));
        Assert.Equal(0, await CountRowsAsync("watchlist_source_circuit_state"));
        Assert.Equal(0, await CountRowsAsync("playlist_watch_state"));
        Assert.Equal(0, await CountRowsAsync("artist_watch_state"));
        Assert.Equal(1, await CountRowsAsync("artist_watchlist"));
        Assert.Single(await _repository.GetPlaylistWatchlistAsync(), item => item.SourceId == "reset-list");
        Assert.NotNull(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "reset-list"));
        Assert.NotNull(await _repository.GetPlaylistTrackCandidateCacheAsync("spotify", "reset-list"));
    }

    [Fact]
    public async Task DisabledRuntimeCleanup_PreservesAdmittedDownloadFinalizationState()
    {
        await AddPlaylistWithTargetsAsync("disabled-list", ["plex"]);
        await _repository.EnqueueWatchlistReconciliationRequestAsync("all", null, null);
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "disabled-list", "snapshot");
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync("spotify", "disabled-list", "track-1", ["queue-disabled"], 42);
        await _repository.UpsertWatchlistFinalizationOutboxAsync("queue-disabled", "{}", ["/music/final.flac"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "disabled-list",
            [MissingTrack("track-1", 1)]);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify",
            "disabled-list",
            "track-1",
            "queue-disabled");
        await ExecuteSqlAsync(@"
INSERT INTO watchlist_scheduler_state(watch_type,active_source) VALUES('playlist','spotify');
INSERT INTO watchlist_source_circuit_state(watch_type,source,is_open) VALUES('playlist','spotify',1);
INSERT INTO watchlist_target_circuit_state(target_service,is_open) VALUES('jellyfin',1);");

        var method = typeof(LibraryRepository).GetMethod("ClearDisabledWatchlistRuntimeAsync");
        Assert.NotNull(method);
        var cleanupTask = Assert.IsType<Task<LibraryRepository.WatchlistRuntimeCleanupResult>>(
            method!.Invoke(_repository, [CancellationToken.None]));
        var cleanup = await cleanupTask;

        Assert.Equal(1, cleanup.ReconciliationRequestsDeleted);
        Assert.Equal(1, cleanup.SyncJobsDeleted);
        Assert.Equal(0, cleanup.FinalizationOutboxDeleted);
        Assert.Equal(0, cleanup.ClaimsDeleted);
        Assert.Equal(0, await CountRowsAsync("watchlist_reconciliation_request"));
        Assert.Equal(0, await CountRowsAsync("watchlist_sync_job"));
        Assert.Equal(0, await CountRowsAsync("watchlist_scheduler_state"));
        Assert.Equal(1, await CountRowsAsync("watchlist_finalization_outbox"));
        Assert.Equal(1, await CountRowsAsync("playlist_watch_download_claim"));
        Assert.Equal(1, await CountRowsAsync("playlist_watch_missing_track"));
    }

    [Fact]
    public async Task TargetCircuitState_RoundTripsAndIsKeyedByTargetServiceOnly()
    {
        Assert.Null(await _repository.GetWatchlistTargetCircuitStateAsync("jellyfin"));

        await _repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                "Jellyfin",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(5),
                Reason: "Failed to clear existing Jellyfin playlist items.",
                FailureCount: 5));

        var jellyfinState = await _repository.GetWatchlistTargetCircuitStateAsync("JELLYFIN");
        Assert.NotNull(jellyfinState);
        Assert.Equal("jellyfin", jellyfinState!.TargetService);
        Assert.True(jellyfinState.IsOpen);
        Assert.Equal(5, jellyfinState.FailureCount);
        Assert.Equal("Failed to clear existing Jellyfin playlist items.", jellyfinState.Reason);

        // A different target service is an independent circuit, unaffected by Jellyfin's state --
        // this is the whole point: one down target shouldn't imply anything about the others.
        Assert.Null(await _repository.GetWatchlistTargetCircuitStateAsync("plex"));

        await _repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                "jellyfin",
                IsOpen: false,
                OpenUntilUtc: null,
                Reason: null,
                FailureCount: 0));

        var resetState = await _repository.GetWatchlistTargetCircuitStateAsync("jellyfin");
        Assert.NotNull(resetState);
        Assert.False(resetState!.IsOpen);
        Assert.Equal(0, resetState.FailureCount);
        Assert.Null(resetState.Reason);
    }

    [Fact]
    public async Task SchemaMigration_ReconcilesLegacySyncJobsWithoutAPlaylistSnapshot()
    {
        await AddPlaylistWithTargetsAsync("legacy-sync-list", ["plex", "jellyfin"]);
        await ExecuteSqlAsync(@"
DELETE FROM app_schema_migration WHERE migration_id='watchlist-per-target-playlist-sync-job-v1';
INSERT INTO watchlist_sync_job (
    source, playlist_id, track_id, target_service, queue_uuid, destination_folder_id,
    final_file_paths_json, attempt_count, status, next_attempt_utc, last_error)
VALUES
    ('spotify', 'legacy-sync-list', 'track-a', 'plex', 'queue-a', 42, json_array('/music/a.flac'), 3, 'retry', @nextAttempt, 'old target failure'),
    ('spotify', 'legacy-sync-list', 'track-a', 'jellyfin', 'queue-a', 42, json_array('/music/a.flac'), 1, 'pending', @nextAttempt, NULL),
    ('spotify', 'legacy-sync-list', 'track-b', 'plex', 'queue-b', 42, json_array('/music/b.flac'), 2, 'processing', @nextAttempt, 'old processing row');",
            ("nextAttempt", DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O")));

        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();

        var jobs = await _repository.ClaimDueWatchlistSyncJobsAsync(100, TimeSpan.FromMinutes(1), "migration-worker");
        Assert.DoesNotContain(jobs, item => item.Source == "spotify" && item.PlaylistId == "legacy-sync-list");
        Assert.Contains(
            await _repository.GetWatchlistReconciliationRequestsAsync(),
            request => request.Kind == "playlist"
                       && request.Source == "spotify"
                       && request.Identifier == "legacy-sync-list");
    }

    [Fact]
    public async Task DeploymentRepair_PreservesLegacyCacheAndResetsFalseUnavailableState()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "boomplay", "legacy-list", new PlaylistWatchlistMetadataInput("Legacy", null, null, 1));
        await _repository.AddPlaylistWatchTracksAsync(
            "boomplay", "legacy-list", [new PlaylistWatchTrackInsert("opaque-id", null)]);
        await _repository.MarkPlaylistWatchTrackUnavailableAsync(
            "boomplay", "legacy-list", "opaque-id", null, "not resolvable", "legacy", DateTimeOffset.UtcNow.AddDays(7));
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "boomplay", "legacy-list", "snapshot", JsonSerializer.Serialize(new[] { Candidate("opaque-id", "", "") }),
            0, null, null, false);
        await _repository.UpsertPlaylistWatchStateAsync(new LibraryRepository.PlaylistWatchStateUpsertInput(
            "boomplay", "legacy-list", "snapshot", 1, null, null, DateTimeOffset.UtcNow,
            "backoff", "Unknown Watchlist history status was rejected.", DateTimeOffset.UtcNow.AddHours(1), 4));
        await ExecuteSqlAsync("DELETE FROM app_schema_migration WHERE migration_id='watchlist-reliability-repair-v1';");

        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();

        Assert.NotNull(await _repository.GetPlaylistTrackCandidateCacheAsync("boomplay", "legacy-list"));
        var track = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("boomplay", "legacy-list"));
        Assert.Equal("pending", track.Status);
        var state = await _repository.GetPlaylistWatchStateAsync("boomplay", "legacy-list");
        Assert.NotNull(state);
        Assert.Equal("pending", state!.LastRunStatus);
        Assert.Null(state.NextAttemptUtc);
        Assert.Single(await _repository.GetPlaylistWatchlistAsync(), item => item.SourceId == "legacy-list");
        Assert.Contains(await _repository.GetWatchlistReconciliationRequestsAsync(), request => request.Kind == "all");
    }

    [Fact]
    public async Task LegacyAppleStorefrontRepair_IsIdempotentAndPreservesExistingStorefronts()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "apple",
            "legacy-apple",
            new PlaylistWatchlistMetadataInput("Legacy Apple", null, null, 192));
        await _repository.AddPlaylistWatchlistAsync(
            "apple",
            "existing-apple",
            new PlaylistWatchlistMetadataInput(
                "Existing Apple",
                null,
                null,
                50,
                SourceStorefront: "gb"));

        var repaired = await _repository.BackfillLegacyApplePlaylistStorefrontAsync(" US ");
        var repeated = await _repository.BackfillLegacyApplePlaylistStorefrontAsync("us");

        Assert.Equal(["legacy-apple"], repaired);
        Assert.Empty(repeated);
        Assert.Equal(
            "us",
            (await _repository.GetPlaylistWatchlistEntryAsync("apple", "legacy-apple"))?.SourceStorefront);
        Assert.Equal(
            "gb",
            (await _repository.GetPlaylistWatchlistEntryAsync("apple", "existing-apple"))?.SourceStorefront);
    }

    [Fact]
    public async Task SchemaRepair_QueuesOutdatedCandidateCacheWithoutDeletingIt()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "apple",
            "cached-apple",
            new PlaylistWatchlistMetadataInput(
                "Cached Apple",
                null,
                null,
                1,
                SourceStorefront: "us"));
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            "apple",
            "cached-apple",
            "old-snapshot",
            JsonSerializer.Serialize(new[] { Candidate("track-1", "Track", "Artist") }),
            schemaVersion: 3,
            identityRevision: "old-identity",
            providerReadinessRevision: "old-readiness",
            isComplete: true);

        await new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();

        var preserved = await _repository.GetPlaylistTrackCandidateCacheAsync("apple", "cached-apple");
        Assert.NotNull(preserved);
        Assert.Equal("old-snapshot", preserved!.SnapshotId);
        Assert.Contains(
            await _repository.GetWatchlistReconciliationRequestsAsync(),
            request => request.Kind == "playlist"
                       && request.Source == "apple"
                       && request.Identifier == "cached-apple");
    }

    private static PlaylistTrackCandidate Candidate(string id, string title, string artist)
        => new(id, null, title, artist, string.Empty, null, null, null, []);

    [Fact]
    public async Task DueLedgerOrdering_PlaysPlaylistContainersBeforeArtistContainers()
    {
        // AddPlaylistWatchlistAsync auto-assigns equal priorities, so the two playlist
        // containers order by track position; the artist container (no playlist row) must
        // still sort after every playlist container.
        await AddPlaylistWithTargetsAsync("playlist-a", ["plex"]);
        await AddPlaylistWithTargetsAsync("playlist-b", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "playlist-a",
            [MissingTrack("playlist-a-track", 9)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "playlist-b",
            [MissingTrack("playlist-b-track", 1)]);

        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "artist:777",
            [MissingTrack("artist-track", 1)]);

        var playlists = await _repository.GetPlaylistWatchlistAsync();
        Assert.All(playlists, playlist => Assert.True(playlist.SyncPriority is > 0));

        var dueOrder = (await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync())
            .Select(row => row.SourceId)
            .ToList();

        Assert.Equal(
            new[] { "playlist-b", "playlist-a", "artist:777" },
            dueOrder);
    }

    [Fact]
    public async Task DueLedgerOrdering_PriorityOneAdmitsBeforePriorityTwo()
    {
        await AddPlaylistWithTargetsAsync("priority-two", ["plex"]);
        await AddPlaylistWithTargetsAsync("priority-one", ["plex"]);
        await _repository.UpdatePlaylistWatchlistPrioritiesAsync(
        [
            ("spotify", "priority-one", 1),
            ("spotify", "priority-two", 2),
        ]);
        // The lower-priority playlist's track sits at an earlier source position and was
        // inserted first — ordering must still follow the playlist priority.
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-two",
            [MissingTrack("p2-track", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify",
            "priority-one",
            [MissingTrack("p1-track", 9)]);

        var dueOrder = (await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync())
            .Select(row => row.SourceId)
            .ToList();

        Assert.Equal(
            new[] { "priority-one", "priority-two" },
            dueOrder);
    }

    [Fact]
    public async Task WatchlistQueueStateLookup_ReturnsOnlyRequestedMinimalOwnershipState()
    {
        var now = DateTimeOffset.UtcNow;
        var queued = CreateQueueItem("queue-queued", "queued") with
        {
            PayloadJson = new string('x', 4096),
            UpdatedAt = now
        };
        var completedPending = CreateQueueItem("queue-completed-pending", "completed") with
        {
            FinalizationStatus = "pending",
            EnrichmentStatus = "pending",
            PayloadJson = new string('y', 4096),
            UpdatedAt = now
        };
        await _queueRepository.EnqueueAsync(queued, skipDuplicateCheck: true);
        await _queueRepository.EnqueueAsync(completedPending, skipDuplicateCheck: true);
        await _queueRepository.EnqueueAsync(
            CreateQueueItem("queue-unrelated", "completed"),
            skipDuplicateCheck: true);

        var states = await _queueRepository.GetWatchlistQueueStatesAsync(
            ["QUEUE-QUEUED", "queue-completed-pending", "queue-missing"]);

        Assert.Equal(2, states.Count);
        Assert.Equal("queued", states["queue-queued"].Status);
        Assert.Equal("completed", states["queue-completed-pending"].Status);
        Assert.Equal("pending", states["queue-completed-pending"].EnrichmentStatus);
        Assert.Equal("pending", states["queue-completed-pending"].FinalizationStatus);
        Assert.False(states.ContainsKey("queue-unrelated"));
        Assert.False(states.ContainsKey("queue-missing"));
        Assert.Empty(await _queueRepository.GetWatchlistQueueStatesAsync([]));
    }

    [Fact]
    public async Task WatchlistQueueStateLookup_HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _queueRepository.GetWatchlistQueueStatesAsync(["queue-cancelled"], cancellation.Token));
    }

    [Fact]
    public void WatchlistClaimOwnership_LightweightStateMatchesFullQueueItemPolicy()
    {
        var now = DateTimeOffset.UtcNow;
        var item = CreateQueueItem("queue-policy", "completed") with
        {
            FinalizationStatus = "pending",
            EnrichmentStatus = "running",
            UpdatedAt = now
        };
        var state = new WatchlistQueueState(
            item.QueueUuid,
            item.Status,
            item.EnrichmentStatus,
            item.FinalizationStatus,
            item.UpdatedAt);

        Assert.Equal(
            DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(item, now),
            DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(state, now));
        Assert.True(DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(state, now));
        Assert.False(DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(
            state,
            now.AddMinutes(DownloadQueueRecoveryPolicy.PostDownloadPendingLease.TotalMinutes + 1)));
    }

    [Fact]
    public async Task StaleLedgerQueueOwnership_ReopensAgainstLiveQueueEvidence()
    {
        await AddPlaylistWithTargetsAsync("ownership-live", ["plex"]);
        await AddPlaylistWithTargetsAsync("ownership-vanished", ["plex"]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ownership-live", [MissingTrack("live-track", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ownership-vanished", [MissingTrack("vanished-track", 1)]);

        // Both rows believe they own a live download...
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "ownership-live", "live-track", "queue-live");
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "ownership-vanished", "vanished-track", "queue-vanished");

        // ...but only one queue item still exists in the live queue.
        await _queueRepository.EnqueueAsync(
            CreateQueueItem("queue-live", "queued"),
            CancellationToken.None);
        var liveStatuses = await _queueRepository.GetLiveQueueUuidStatusesAsync(
            ["queue-live", "queue-vanished"]);
        Assert.Single(liveStatuses);
        var ownedUuids = await _repository.GetStaleOwnershipPlaylistWatchMissingTrackQueueUuidsAsync();
        Assert.Equal(2, ownedUuids.Count);

        var stale = ownedUuids.Where(uuid => !liveStatuses.ContainsKey(uuid)).ToList();
        Assert.Equal(["queue-vanished"], stale);
        var reopened = await _repository.ReopenPlaylistWatchMissingTracksByQueueUuidsAsync(
            stale,
            "Queued download no longer owns a live queue item; returned to missing for ordered admission.");
        Assert.Equal(1, reopened);

        var dueAfter = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
        var vanishedRow = Assert.Single(dueAfter, row => row.TrackSourceId == "vanished-track");
        Assert.Equal("missing", vanishedRow.Status);
        Assert.Null(vanishedRow.QueueUuid);
        // The row whose queue item still exists stays 'queued' and must NOT re-enter admission.
        Assert.DoesNotContain(dueAfter, row => row.TrackSourceId == "live-track");
    }

    [Fact]
    public async Task UpdateWatchlistPreferences_ExplicitEmptyAlbumGroups_RoundTripsAsEmptyNotNull()
    {
        // "Spotify's Top Songs" only. The empty list must survive the round trip as an empty
        // list; storing it as NULL would make it indistinguishable from "never configured",
        // which then resolves to the album+single default.
        await _repository.AddWatchlistAsync(4242, "Empty Groups", "artist-empty", null);

        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            PreferenceInput(4242, Array.Empty<string>(), topSongsEnabled: true));

        Assert.True(updated);

        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4242);
        Assert.NotNull(stored.WatchedAlbumGroups);
        Assert.Empty(stored.WatchedAlbumGroups!);
        Assert.True(stored.TopSongsEnabled);
    }

    [Fact]
    public async Task UpdateWatchlistPreferences_NeverConfiguredAlbumGroups_StayNull()
    {
        await _repository.AddWatchlistAsync(4243, "Never Configured", "artist-never", null);

        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            PreferenceInput(4243, null, topSongsEnabled: true));

        Assert.True(updated);

        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4243);
        Assert.Null(stored.WatchedAlbumGroups);
    }

    [Fact]
    public async Task UpdateWatchlistPreferences_GenuineAlbumAndSingleSelection_IsUnchanged()
    {
        // Users who really selected albums and singles must keep exactly that.
        await _repository.AddWatchlistAsync(4244, "Genuine", "artist-genuine", null);

        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            PreferenceInput(4244, new[] { "album", "single" }, topSongsEnabled: true));

        Assert.True(updated);

        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4244);
        Assert.Equal(new[] { "album", "single" }, stored.WatchedAlbumGroups);
    }

    [Fact]
    public async Task UpsertPlaylistWatchPreference_UnspecifiedFields_KeepStoredValues()
    {
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "patch-playlist", 11, "plex", ["plex"], "qobuz", null, "dual_quality",
                "mirror", true, false, AtmosDestinationFolderId: 12));

        var updated = await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "patch-playlist", null, "plex", ["plex"], null, null, null,
                "append", true, false,
                DestinationFolderIdSpecified: false,
                AtmosDestinationFolderIdSpecified: false,
                PreferredEngineSpecified: false,
                DownloadEngineOrderSpecified: false,
                DownloadVariantModeSpecified: false,
                SyncModeSpecified: true,
                RoutingRulesSpecified: false,
                IgnoreRulesSpecified: false));

        Assert.NotNull(updated);
        Assert.Equal(11, updated!.DestinationFolderId);
        Assert.Equal(12, updated.AtmosDestinationFolderId);
        Assert.Equal("qobuz", updated.PreferredEngine);
        Assert.Equal("dual_quality", updated.DownloadVariantMode);
        Assert.Equal("append", updated.SyncMode);
    }

    [Fact]
    public async Task UpdateWatchlistPreferences_UnspecifiedFields_KeepStoredValues()
    {
        await _repository.AddWatchlistAsync(4246, "Patch Artist", "artist-patch-repo", null);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4246, 7, true, ["album"], true, false, "qobuz", null,
                [new PlaylistTrackRoutingRule("artist", "equals", "Radiohead", 7, 0)],
                8, true, "dual_quality", "append", true,
                [new PlaylistTrackBlockRule("title", "contains", "Intro", 0)]));

        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4246, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
                DestinationFolderIdSpecified: false,
                AtmosDestinationFolderIdSpecified: false,
                PreferredEngineSpecified: false,
                DownloadEngineOrderSpecified: false,
                DownloadVariantModeSpecified: false,
                TopSongsSyncModeSpecified: false,
                DestinationFolderOverrideSpecified: false,
                AlbumGroupsSpecified: false,
                TopSongsEnabledSpecified: false,
                LatestReleasesOnlySpecified: false,
                RoutingRulesSpecified: false,
                AtmosDestinationFolderOverrideSpecified: false,
                DownloadDiscographyEnabledSpecified: false,
                IgnoreRulesSpecified: false));

        Assert.True(updated);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4246);
        Assert.Equal(7, stored.DestinationFolderId);
        Assert.True(stored.DestinationFolderOverride);
        Assert.Equal(["album"], stored.WatchedAlbumGroups);
        Assert.True(stored.TopSongsEnabled);
        Assert.False(stored.LatestReleasesOnly);
        Assert.Equal("qobuz", stored.PreferredEngine);
        Assert.Equal("dual_quality", stored.DownloadVariantMode);
        Assert.Equal("append", stored.TopSongsSyncMode);
        Assert.Equal(8, stored.AtmosDestinationFolderId);
        Assert.True(stored.AtmosDestinationFolderOverride);
        Assert.True(stored.DownloadDiscographyEnabled);
        var routing = Assert.Single(stored.RoutingRules!);
        Assert.Equal(("artist", "equals", "Radiohead", 7L), (routing.ConditionField, routing.ConditionOperator, routing.ConditionValue, routing.DestinationFolderId));
        var blocked = Assert.Single(stored.IgnoreRules!);
        Assert.Equal(("title", "contains", "Intro"), (blocked.ConditionField, blocked.ConditionOperator, blocked.ConditionValue));
    }

    [Fact]
    public async Task UpdateWatchlistPreferences_ExplicitNulls_ClearStoredValues()
    {
        await _repository.AddWatchlistAsync(4247, "Clear Artist", "artist-clear-repo", null);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4247, 7, true, ["album"], true, true, "qobuz", null,
                [new PlaylistTrackRoutingRule("artist", "equals", "Radiohead", 7, 0)],
                8, true, "dual_quality", "append", true,
                [new PlaylistTrackBlockRule("title", "contains", "Intro", 0)]));

        // Explicit nulls (flags left at their default true) clear every column.
        var updated = await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4247, null, null, null, null, null, null, null, null, null, null, null, null, null, null));

        Assert.True(updated);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4247);
        Assert.Null(stored.DestinationFolderId);
        Assert.Null(stored.DestinationFolderOverride);
        Assert.Null(stored.WatchedAlbumGroups);
        Assert.Null(stored.TopSongsEnabled);
        Assert.Null(stored.LatestReleasesOnly);
        Assert.Null(stored.PreferredEngine);
        Assert.Null(stored.RoutingRules);
        Assert.Null(stored.AtmosDestinationFolderId);
        Assert.Null(stored.AtmosDestinationFolderOverride);
        Assert.Null(stored.DownloadVariantMode);
        Assert.Null(stored.TopSongsSyncMode);
        Assert.Null(stored.DownloadDiscographyEnabled);
        Assert.Null(stored.IgnoreRules);
    }

    [Fact]
    public async Task UpsertPlaylistWatchPreferences_BatchFailure_RollsBackEveryRow()
    {
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "batch-existing", 5, "plex", ["plex"], null, null, null, null, true, false));
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var trigger = new SqliteCommand("""
                CREATE TRIGGER fail_batch_second
                BEFORE INSERT ON playlist_watch_preferences
                WHEN NEW.source_id = 'batch-failing'
                BEGIN
                    SELECT RAISE(ABORT, 'forced mid-batch failure');
                END;
                """, connection);
            await trigger.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => _repository.UpsertPlaylistWatchPreferencesAsync(
        [
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "batch-first", 6, "plex", ["plex"], null, null, null, null, true, false),
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "batch-failing", 7, "plex", ["plex"], null, null, null, null, true, false)
        ]));

        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-first"));
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-failing"));
        // The pre-existing row is untouched by the rolled-back batch.
        Assert.Equal(5, (await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-existing"))?.DestinationFolderId);
    }

    [Fact]
    public async Task UpsertPlaylistWatchPreferences_InvalidKey_RejectsWholeBatchWithoutWriting()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _repository.UpsertPlaylistWatchPreferencesAsync(
        [
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "batch-valid-before-invalid", 6, "plex", ["plex"], null, null, null, null, true, false),
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                " ", "missing-source", 7, "plex", ["plex"], null, null, null, null, true, false)
        ]));

        // The valid first item must not have been written by the rejected batch.
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-valid-before-invalid"));
    }

    [Fact]
    public async Task UpsertPlaylistWatchPreference_InvalidKey_ReturnsNullWithoutWriting()
    {
        // The single-row overload keeps its null contract for an unusable key; only the
        // batch overload refuses it loudly.
        Assert.Null(await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                " ", "missing-source", 7, "plex", ["plex"], null, null, null, null, true, false)));
        Assert.Null(await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "  ", 7, "plex", ["plex"], null, null, null, null, true, false)));

        Assert.Equal(0L, Convert.ToInt64(await QueryScalarAsync("SELECT COUNT(*) FROM playlist_watch_preferences;")));
    }

    [Fact]
    public async Task UpsertPlaylistWatchPreferences_ReadBackFailure_RollsBackInsteadOfReportingPostCommitFailure()
    {
        await ExecuteSqlAsync("""
            CREATE TRIGGER corrupt_routing_rules_after_insert
            AFTER INSERT ON playlist_watch_preferences
            WHEN NEW.source_id = 'batch-corrupt-read'
            BEGIN
                UPDATE playlist_watch_preferences
                SET routing_rules_json = 'not-json'
                WHERE source_id = 'batch-corrupt-read';
            END;
            """);

        // Reading the saved row back fails (invalid stored JSON). Because the read happens
        // inside the transaction, the batch rolls back: a caller that got an exception can
        // rely on nothing having been committed.
        await Assert.ThrowsAsync<JsonException>(() => _repository.UpsertPlaylistWatchPreferencesAsync(
        [
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "batch-corrupt-read", 6, "plex", ["plex"], null, null, null, null, true, false)
        ]));

        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-corrupt-read"));
    }

    [Fact]
    public async Task GetPlaylistWatchlistEntry_CaseInsensitiveLookup_MatchesLegacySourceSpelling_AndPrefersExactRow()
    {
        // Legacy rows can carry a source spelling that was never normalized to lower case.
        await ExecuteSqlAsync("INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('Spotify', 'legacy-case', 'Legacy');");

        Assert.Null(await _repository.GetPlaylistWatchlistEntryAsync("spotify", "legacy-case"));
        var legacy = await _repository.GetPlaylistWatchlistEntryAsync("spotify", "legacy-case", ignoreSourceIdCase: true);
        Assert.Equal("Legacy", legacy?.Name);

        await ExecuteSqlAsync("INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', 'legacy-case', 'Exact');");
        var exact = await _repository.GetPlaylistWatchlistEntryAsync("spotify", "legacy-case", ignoreSourceIdCase: true);
        Assert.Equal("Exact", exact?.Name);
        var exactIdDifferentCase = await _repository.GetPlaylistWatchlistEntryAsync("spotify", "LEGACY-CASE", ignoreSourceIdCase: true);
        Assert.Equal("Exact", exactIdDifferentCase?.Name);

        // Two rows with the same source and ids differing only by case isolate the
        // source_id ordering branch: the exact id must win in both directions,
        // independent of row insertion order.
        await ExecuteSqlAsync("INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', 'case-id', 'Lower id');");
        await ExecuteSqlAsync("INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', 'CASE-ID', 'Upper id');");
        Assert.Equal("Upper id",
            (await _repository.GetPlaylistWatchlistEntryAsync("spotify", "CASE-ID", ignoreSourceIdCase: true))?.Name);
        Assert.Equal("Lower id",
            (await _repository.GetPlaylistWatchlistEntryAsync("spotify", "case-id", ignoreSourceIdCase: true))?.Name);
    }

    [Fact]
    public async Task WatchlistSchedulerState_HalfActiveMarker_ReadsAndWritesAsNoActiveItem()
    {
        await ExecuteSqlAsync("""
            INSERT INTO watchlist_scheduler_state (watch_type, active_source, active_source_id, active_started_utc)
            VALUES ('playlist', 'spotify', NULL, '2026-01-02T03:04:05+00:00');
            """);

        var state = await _repository.GetWatchlistSchedulerStateAsync("playlist");
        Assert.Null(state?.ActiveSource);
        Assert.Null(state?.ActiveSourceId);
        // A start time without an active item describes nothing and is dropped with it.
        Assert.Null(state?.ActiveStartedUtc);

        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist", "Spotify", null, DateTimeOffset.UtcNow, null));
        var updated = await _repository.GetWatchlistSchedulerStateAsync("playlist");
        Assert.Null(updated?.ActiveSource);
        Assert.Null(updated?.ActiveSourceId);
        Assert.Null(updated?.ActiveStartedUtc);
        // The column itself is cleared, not merely hidden by the reader.
        Assert.Equal(DBNull.Value, await QueryScalarAsync(
            "SELECT active_started_utc FROM watchlist_scheduler_state WHERE watch_type='playlist';"));
    }

    [Fact]
    public async Task WatchlistSchedulerState_CompleteActivePair_RoundTripsStartedTime()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-3);
        var progress = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist", "Spotify", " pl-active ", started, progress));

        var state = await _repository.GetWatchlistSchedulerStateAsync("playlist");
        Assert.Equal("spotify", state?.ActiveSource);
        Assert.Equal("pl-active", state?.ActiveSourceId);
        Assert.Equal(started, state?.ActiveStartedUtc);
        Assert.Equal(progress, state?.LastProgressUtc);
    }

    [Fact]
    public async Task GetPlaylistWatchArtworkStates_ReturnsOnlyRequestedKeys()
    {
        foreach (var (source, sourceId) in new[] { ("spotify", "art-one"), ("spotify", "art-two"), ("deezer", "art-three") })
        {
            await _repository.UpsertPlaylistWatchArtworkStateAsync(
                new PlaylistWatchArtworkStateDto(
                    source, sourceId, null, null, null, null, null, "ready", null, null, $"rev-{sourceId}"));
        }

        var states = await _repository.GetPlaylistWatchArtworkStatesAsync(
            [(" SPOTIFY ", " art-one "), ("spotify", "art-two")]);

        Assert.Equal(2, states.Count);
        Assert.Equal("rev-art-one", states["spotify:art-one"].Revision);
        Assert.Equal("rev-art-two", states["spotify:art-two"].Revision);
        Assert.False(states.ContainsKey("deezer:art-three"));
    }

    private static LibraryRepository.ArtistWatchPreferenceUpdateInput PreferenceInput(
        long artistId,
        IReadOnlyCollection<string>? albumGroups,
        bool topSongsEnabled)
        => new(
            artistId,
            DestinationFolderId: null,
            DestinationFolderOverride: null,
            AlbumGroups: albumGroups,
            TopSongsEnabled: topSongsEnabled,
            LatestReleasesOnly: false,
            PreferredEngine: null,
            DownloadEngineOrder: null,
            RoutingRules: null,
            AtmosDestinationFolderId: null,
            AtmosDestinationFolderOverride: null,
            DownloadVariantMode: null,
            TopSongsSyncMode: null,
            DownloadDiscographyEnabled: false,
            IgnoreRules: null);

    [Fact]
    public async Task IgnoredMembership_ExcludesFullyIgnoredRowsFromDueAndIdentityReads_AcrossReopen()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "ignore-all", new PlaylistWatchlistMetadataInput("Ignored", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ignore-all", [MissingTrack("ignored-track", 1)]);
        Assert.Equal(1, await _repository.CountDuePlaylistWatchMissingTracksAsync());

        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify", "ignore-all", [new PlaylistWatchIgnoreInsert("ignored-track", null)]);

        Assert.Equal(0, await _repository.CountDuePlaylistWatchMissingTracksAsync());
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Empty(await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync());

        // Persistence reopen: the exclusion is read-time, so a fresh repository sees
        // the same eligibility without any migration.
        Assert.Empty(await NewRepository().GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
    }

    [Fact]
    public async Task IgnoredMembership_KeepsSharedRowsEligibleForTheNonIgnoredMember()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "keep-member", new PlaylistWatchlistMetadataInput("Keep", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "ignore-member", new PlaylistWatchlistMetadataInput("Ignore", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ignore-member", [MissingTrack("shared-track", 1)]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "keep-member", [MissingTrack("shared-track", 2)]);
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify", "ignore-member", [new PlaylistWatchIgnoreInsert("shared-track", null)]);

        var due = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
        var row = Assert.Single(due);
        Assert.Equal("shared-track", row.TrackSourceId);
        Assert.Equal("keep-member", row.SourceId);

        var needingIdentity = await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync();
        var identityRow = Assert.Single(needingIdentity, item => item.Id == row.Id);
        Assert.Equal("keep-member", identityRow.SourceId);
    }

    [Fact]
    public async Task IgnoredMembership_UsesEachMembersOwnTrackIdForSharedIdentity()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "ignore-member", new PlaylistWatchlistMetadataInput("Ignore", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "deezer", "keep-member", new PlaylistWatchlistMetadataInput("Keep", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "ignore-member", [MissingTrack("spotify-track", 1, isrc: "USAAA2600999")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "deezer", "keep-member", [MissingTrack("deezer-track", 2, isrc: "USAAA2600999")]);
        var initial = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync();
        Assert.Single(initial);

        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify", "ignore-member", [new PlaylistWatchIgnoreInsert("spotify-track", null)]);

        var row = Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Equal("deezer", row.Source);
        Assert.Equal("keep-member", row.SourceId);
        Assert.Equal("deezer-track", row.TrackSourceId);

        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "deezer", "keep-member", [new PlaylistWatchIgnoreInsert("deezer-track", null)]);
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync());
        Assert.Empty(await _repository.GetPlaylistWatchMissingTracksNeedingIdentityResolutionAsync());
    }

    [Fact]
    public async Task ReleasePlaylistWatchDownloadClaim_ReleasesOnlyTheIgnoredMembership()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "release-a", new PlaylistWatchlistMetadataInput("A", null, null, 1));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "release-b", new PlaylistWatchlistMetadataInput("B", null, null, 1));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "release-a", [MissingTrack("claim-track", 1)]);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "release-a", "claim-track", ["queue-release"], 1);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "release-b", "claim-track", ["queue-release"], 1);
        await _repository.MarkPlaylistWatchMissingTrackQueuedAsync(
            "spotify", "release-a", "claim-track", "queue-release");

        Assert.True(await _repository.ReleasePlaylistWatchDownloadClaimAsync(
            "queue-release", "spotify", "release-a", "claim-track"));

        var claims = await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-release");
        Assert.Equal("cancelled", claims.Single(item => item.SourceId == "release-a").Status);
        Assert.Equal("pending", claims.Single(item => item.SourceId == "release-b").Status);
        // The shared missing record keeps its queued state: releasing one membership
        // must not mark the other owner's work failed.
        var rows = await _repository.GetPlaylistWatchMissingTracksAsync("spotify", "release-a");
        Assert.Equal("queued", Assert.Single(rows).Status);
    }

    private LibraryRepository NewRepository()
        => new(_configuration, NullLogger<LibraryRepository>.Instance);

    private static DownloadQueueItem CreateQueueItem(string queueUuid, string status)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: "qobuz",
            ArtistName: "Artist",
            TrackTitle: queueUuid,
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
            Status: status,
            PayloadJson: null,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private async Task AddPlaylistWithTargetsAsync(string sourceId, IReadOnlyList<string> targets)
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            sourceId,
            new PlaylistWatchlistMetadataInput(sourceId, null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: sourceId,
                DestinationFolderId: 42,
                Service: targets.FirstOrDefault(),
                SyncTargets: targets,
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: true,
                ReuseSavedArtwork: false));
    }

    private async Task SetExpiredProcessingLeaseAsync(long jobId)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
UPDATE watchlist_sync_job
SET status='processing', lease_until_utc=@expired, next_attempt_utc=@expired
WHERE id=@id;";
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("expired", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static PlaylistWatchMissingTrackUpsert MissingTrack(
        string trackId,
        int position,
        string? releaseIdentity = null,
        string? isrc = null,
        string? deezerId = null)
        => new(
            trackId,
            Isrc: isrc,
            SourcePosition: position,
            Title: trackId,
            Artist: "Artist",
            Album: "Album",
            DurationMs: 180000,
            CoverUrl: null,
            DeezerId: deezerId,
            MappingStatus: "mapped",
            SnapshotId: "snapshot",
            CandidateRevision: "candidate",
            ProviderReadinessRevision: "provider",
            ReleaseIdentity: releaseIdentity);

    private async Task<long> CountArtworkJobsAsync(string sourceId, string revision)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT COUNT(*)
FROM watchlist_sync_job
WHERE source='spotify' AND playlist_id=@sourceId AND track_id='artwork:' || @revision;";
        command.Parameters.AddWithValue("sourceId", sourceId);
        command.Parameters.AddWithValue("revision", revision);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task SetReconciliationDueAsync()
        => ExecuteSqlAsync(@"
UPDATE watchlist_reconciliation_request
SET next_attempt_utc=@due
WHERE identifier='leased-list';", ("due", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")));

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> QueryScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task<long> CountRowsAsync(string table)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "watchlist_reconciliation_request", "watchlist_sync_job", "watchlist_finalization_outbox",
            "playlist_watch_download_claim", "watchlist_scheduler_state", "watchlist_source_circuit_state",
            "watchlist_target_circuit_state", "playlist_watch_state", "artist_watch_state", "artist_watchlist",
            "playlist_watch_missing_track"
        };
        Assert.Contains(table, allowed);
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
