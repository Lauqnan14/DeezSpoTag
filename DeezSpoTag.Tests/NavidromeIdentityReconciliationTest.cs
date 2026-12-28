using System;
using System.Linq;
using DeezSpoTag.Core.Models.Settings;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NavidromeIdentityReconciliationTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private LibraryRepository _repository = default!;

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "navidrome-identity-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Join(_tempRoot, "library.db");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = $"Data Source={_dbPath}"
        }).Build();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
        _repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_tempRoot, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ReconciliationPersistsChangedIdAndLeavesUnchangedAndAmbiguousIdsIntact()
    {
        await SeedIdAsync(1, "old-id");
        await SeedIdAsync(2, "same-id");
        await SeedIdAsync(3, "ambiguous-a");
        await SeedIdAsync(4, "ambiguous-b");
        var before = await _repository.GetMediaServerItemIdsByTrackIdsAsync("navidrome", [1, 2, 3, 4]);
        var index = BuildIndex([
            new(1, "/music/Artist/One.flac", "Artist/One.flac", "One", "Artist", "Album", 120000, "old-id", 1000),
            new(2, "/music/Artist/Two.flac", "Artist/Two.flac", "Two", "Artist", "Album", 120000, "same-id", 1000),
            new(3, "/music/Artist/Shared.flac", "Artist/Shared.flac", "Shared", "Artist", "Album", 120000, "ambiguous-a", 1000),
            new(4, "/music/Artist/Shared.flac", "Artist/Shared.flac", "Shared", "Artist", "Album", 120000, "ambiguous-b", 1000)
        ]);

        var service = new MediaServerLibraryRefreshService(null!, null!, null!, null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var candidateType = typeof(MediaServerLibraryRefreshService).GetNestedType("TargetTrackIdentityCandidate", BindingFlags.NonPublic)!;
        var candidates = Array.CreateInstance(candidateType, 3);
        candidates.SetValue(Candidate(candidateType, "new-id", "/music/Artist/One.flac", "One"), 0);
        candidates.SetValue(Candidate(candidateType, "same-id", "/music/Artist/Two.flac", "Two"), 1);
        candidates.SetValue(Candidate(candidateType, "ambiguous-new", "/music/Artist/Shared.flac", "Shared"), 2);
        var ingest = typeof(MediaServerLibraryRefreshService).GetMethod("IngestTargetTracksAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)ingest.Invoke(service, ["navidrome", null, candidates, index, CancellationToken.None])!;

        var after = await _repository.GetMediaServerItemIdsByTrackIdsAsync("navidrome", [1, 2, 3, 4]);
        Assert.Equal("new-id", after[1]);
        Assert.Equal("same-id", after[2]);
        Assert.Equal("ambiguous-a", after[3]);
        Assert.Equal("ambiguous-b", after[4]);
        Assert.Equal(1, MediaServerRefreshOutboxService.CountChangedMappings(before, after));
        Assert.Equal(0, MediaServerRefreshOutboxService.CountChangedMappings(after, after));
    }

    [Fact]
    public async Task ReconciliationImportsCanonicalIdentityFromRequestedFolderOnly()
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = @"
PRAGMA foreign_keys=OFF;
INSERT INTO folder(id,root_path,display_name,enabled,desired_quality_value) VALUES
    (7,'/music/stereo','Stereo',1,'flac'),
    (8,'/music/atmos','Atmos',1,'atmos');
INSERT INTO artist(id,name) VALUES(1,'Artist');
INSERT INTO album(id,artist_id,title) VALUES(1,1,'Album');
INSERT INTO track(id,album_id,title,duration_ms) VALUES(1902,1,'Song',120000);
INSERT INTO audio_file(id,path,relative_path,folder_id,size,duration_ms,quality_rank,audio_variant) VALUES
    (1,'/music/stereo/Artist/Album/old.flac','Artist/Album/old.flac',7,1000,120000,10,'stereo'),
    (2,'/music/stereo/Artist/Album/preferred.flac','Artist/Album/preferred.flac',7,2000,120000,20,'stereo'),
    (3,'/music/atmos/Artist/Album/song.m4a','Artist/Album/song.m4a',8,3000,120000,30,'atmos');
INSERT INTO track_local(track_id,audio_file_id) VALUES(1902,1),(1902,2),(1902,3);";
            await seed.ExecuteNonQueryAsync();
        }

        var scopedTracks = await _repository.GetTargetServerIdentityLocalTracksAsync("navidrome", 7);
        var selected = Assert.Single(scopedTracks);
        Assert.Equal("/music/stereo/Artist/Album/preferred.flac", selected.AbsolutePath);
        var before = await _repository.GetMediaServerItemIdsByTrackIdsAsync("navidrome", [1902]);
        var index = BuildIndex(scopedTracks);
        var service = new MediaServerLibraryRefreshService(null!, null!, null!, null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var candidateType = typeof(MediaServerLibraryRefreshService).GetNestedType("TargetTrackIdentityCandidate", BindingFlags.NonPublic)!;
        var candidates = Array.CreateInstance(candidateType, 1);
        candidates.SetValue(Candidate(candidateType, "navidrome-1902", "/music/stereo/Artist/Album/preferred.flac", "Song"), 0);
        var ingest = typeof(MediaServerLibraryRefreshService).GetMethod("IngestTargetTracksAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)ingest.Invoke(service, ["navidrome", 7L, candidates, index, CancellationToken.None])!;

        var after = await _repository.GetMediaServerItemIdsByTrackIdsAsync("navidrome", [1902]);
        Assert.Equal("navidrome-1902", after[1902]);
        Assert.Equal(1, MediaServerRefreshOutboxService.CountChangedMappings(before, after));
    }

    [Fact]
    public async Task SuccessfulReconciliationRemovesOnlyUnseenUnambiguousIds()
    {
        await SeedIdAsync(1, "removed");
        await SeedIdAsync(2, "still-present");
        await SeedIdAsync(3, "ambiguous");
        var index = BuildIndex([
            new(1, "/music/One.flac", "One.flac", "One", "Artist", "Album", 120000, "removed", 1000),
            new(2, "/music/Two.flac", "Two.flac", "Two", "Artist", "Album", 120000, "still-present", 1000),
            new(3, "/music/Three.flac", "Three.flac", "Three", "Artist", "Album", 120000, "ambiguous", 1000)
        ]);
        ((HashSet<string>)index.GetType().GetProperty("ObservedTargetItemIds")!.GetValue(index)!).Add("still-present");
        ((HashSet<long>)index.GetType().GetProperty("AmbiguousTrackIds")!.GetValue(index)!).Add(3);
        var service = new MediaServerLibraryRefreshService(null!, null!, null!, null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var complete = typeof(MediaServerLibraryRefreshService).GetMethod("RemoveStaleTargetIdentitiesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)complete.Invoke(service, ["navidrome", index, CancellationToken.None])!;
        var after = await _repository.GetMediaServerItemIdsByTrackIdsAsync("navidrome", [1, 2, 3]);
        Assert.False(after.ContainsKey(1));
        Assert.Equal("still-present", after[2]);
        Assert.Equal("ambiguous", after[3]);
    }

    [Theory]
    [InlineData("plex", false)]
    [InlineData("jellyfin", false)]
    [InlineData("plex", true)]
    [InlineData("jellyfin", true)]
    public async Task OrdinaryFetchReconcilesCompleteCoverageButPreservesIdsOnFailure(string target, bool unavailable)
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT INTO folder(id,root_path,display_name,enabled) VALUES(7,'/music','Music',1);
                INSERT INTO artist(id,name) VALUES(1,'Artist');
                INSERT INTO album(id,artist_id,title) VALUES(1,1,'Album');
                INSERT INTO track(id,album_id,title,duration_ms) VALUES(1,1,'Song',120000);
                INSERT INTO audio_file(id,path,relative_path,folder_id,size,duration_ms) VALUES(1,'/music/Song.flac','Song.flac',7,1000,120000);
                INSERT INTO track_local(track_id,audio_file_id) VALUES(1,1);
                """;
            await seed.ExecuteNonQueryAsync();
        }
        await _repository.UpsertMediaServerTrackMetadataAsync([new(1,target,"old-id","/music/Song.flac",DateTimeOffset.UtcNow)]);
        using var handler = new IdentityListingHandler(unavailable);
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(null!,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, http), new JellyfinApiClient(http),
            new NavidromeApiClient(http), _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var method = typeof(MediaServerLibraryRefreshService).GetMethod(
            target == "plex" ? "UpdatePlexTrackMetadataIndexAsync" : "UpdateJellyfinTrackMetadataIndexAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object?[] args = target == "plex"
            ? [new PlexAuth {Url="http://server",Token="token"}, new List<PlexLibrarySection> { new() {Key="1",Title="Music",Type="artist"} },7L,null,CancellationToken.None]
            : [new JellyfinAuth {Url="http://server",ApiKey="token",UserId="user"},7L,null,CancellationToken.None];
        if (unavailable)
            await Assert.ThrowsAsync<HttpRequestException>(() => (Task)method.Invoke(service,args)!);
        else
            await (Task)method.Invoke(service,args)!;
        var mapped = await _repository.GetMediaServerItemIdsByTrackIdsAsync(target,[1]);
        Assert.Equal(unavailable ? "old-id" : "new-id",mapped[1]);
        Assert.True(handler.TrackRequests > 0);
    }

    private sealed class IdentityListingHandler(bool unavailable, bool timeout = false) : HttpMessageHandler
    {
        public int TrackRequests { get; private set; }
        public Func<Task>? BeforeTracks { get; set; }
        public bool ShortPages { get; set; }
        public bool RepeatPage { get; set; }
        public bool? Scanning { get; set; } = false;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var xml = path.StartsWith("/library/sections", StringComparison.Ordinal);
            string payload;
            if (path.Contains("auth/login", StringComparison.Ordinal))
                payload = """{"token":"token"}""";
            else if (path.Contains("VirtualFolders", StringComparison.Ordinal))
                payload = "[]";
            else if (path.Contains("ScheduledTasks", StringComparison.Ordinal))
                payload = Scanning is null ? "{}" : Scanning == true
                    ? """[{"Key":"RefreshLibrary","State":"Running"}]""" : "[]";
            else if (path == "/library/sections")
                payload = """<MediaContainer><Directory key="1" title="Music" type="artist" refreshing="0" /></MediaContainer>""";
            else if (path.Contains("getScanStatus", StringComparison.Ordinal))
                payload = """{"subsonic-response":{"status":"ok","scanStatus":{"scanning":false}}}""";
            else
            {
                TrackRequests++;
                if (BeforeTracks is not null) await BeforeTracks();
                if (timeout) throw new TaskCanceledException("Track listing timed out.");
                if (unavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var query = request.RequestUri.Query;
                var first = query.Contains("StartIndex=0", StringComparison.Ordinal)
                    || query.Contains("Container-Start=0", StringComparison.Ordinal)
                    || query.Contains("_start=0", StringComparison.Ordinal);
                var second = query.Contains("StartIndex=1", StringComparison.Ordinal)
                    || query.Contains("Container-Start=1", StringComparison.Ordinal)
                    || query.Contains("_start=1", StringComparison.Ordinal);
                var hasTrack = first || RepeatPage || (ShortPages && second);
                var other = ShortPages && second && !RepeatPage;
                var id = other ? "other-id" : "new-id";
                var file = other ? "/music/Other.flac" : "/music/Song.flac";
                if (xml)
                    payload = hasTrack ? $"<MediaContainer><Track ratingKey='{id}' title='Song' duration='120000'><Media><Part file='{file}' size='1000' /></Media></Track></MediaContainer>" : "<MediaContainer/>";
                else if (path.Contains("api/song", StringComparison.Ordinal))
                    payload = hasTrack ? $"[{{\"id\":\"{id}\",\"title\":\"Song\",\"path\":\"{file}\",\"duration\":120}}]" : "[]";
                else
                    payload = hasTrack ? $"{{\"Items\":[{{\"Id\":\"{id}\",\"Name\":\"Song\",\"Path\":\"{file}\",\"RunTimeTicks\":1200000000}}]}}" : "{\"Items\":[]}";
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, xml ? "application/xml" : "application/json")
            };
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("completed")]
    [InlineData("failed")]
    public async Task PlexMissingIdentitySweep_DoesNotCreateOrReopenScanWithoutFileDelivery(string? previousStatus)
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        var service = new MediaServerLibraryRefreshService(auth, null!, null!, null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        long? previousJobId = null;
        if (previousStatus is not null)
        {
            await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
            var previous = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
                1, TimeSpan.FromMinutes(5), "previous-worker"));
            previousJobId = previous.Id;
            if (previousStatus == "completed")
            {
                Assert.True(await _repository.CompleteMediaServerRefreshAsync(previous.Id, "previous-worker"));
            }
            else
            {
                Assert.True(await _repository.FailMediaServerRefreshAsync(previous.Id, "previous-worker", "Plex offline"));
                await using var connection = new SqliteConnection($"Data Source={_dbPath}");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE media_server_refresh_outbox SET updated_at=datetime('now','-1 hour');";
                await command.ExecuteNonQueryAsync();
            }
        }

        var sweep = typeof(MediaServerRefreshOutboxService).GetMethod(
            "QueueMissingFolderIdentitiesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        // Repeated idle cycles and a worker restart must not manufacture another Plex scan
        // simply because Plex has not supplied an ID. Only file-delivery/change events do so.
        await (Task)sweep.Invoke(outbox, [CancellationToken.None])!;
        var restarted = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        await (Task)sweep.Invoke(restarted, [CancellationToken.None])!;

        var rows = await _repository.GetMediaServerRefreshOutboxSummariesAsync();
        if (previousJobId is null)
        {
            Assert.Empty(rows);
        }
        else
        {
            var persisted = await _repository.GetMediaServerRefreshOutboxAsync(previousJobId.Value);
            Assert.Equal(previousStatus, persisted!.Status);
            Assert.Single(rows);
        }
    }

    [Fact]
    public async Task MonitoredPlaylistMissingIdentity_ImportsIdScanlesslyWithoutPriorDelivery()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "playlist-recovery", new PlaylistWatchlistMetadataInput("Playlist recovery", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "playlist-recovery",
                DestinationFolderId: 7,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync(
            "spotify", "playlist-recovery", "plex", "plex-playlist-1");
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "playlist-recovery",
            [new PlaylistWatchTrackInsert("track-1", "ISRC00000001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", "playlist-recovery",
            new PlaylistWatchTrackVerification("track-1", 1, "identity_verified"));
        Assert.Empty(await _repository.GetWatchlistSyncJobsAsync("spotify", "playlist-recovery"));
        Assert.Empty(await _repository.GetMediaServerRefreshOutboxSummariesAsync());

        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);

        // Missing Plex ID alone is not scan evidence: without an active sync job the
        // worker creates no refresh job and submits no scan.
        await outbox.QueueMissingPlaylistIdentitiesAsync(["plex"], CancellationToken.None);
        Assert.Equal(0, handler.RefreshCount);
        Assert.Empty(await _repository.GetMediaServerRefreshOutboxSummariesAsync());
        Assert.Empty(await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]));

        // Once playlist sync is active for this playlist, the due scanless probe
        // imports the already-indexed ID without any library refresh.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO watchlist_sync_job(source,playlist_id,track_id,target_service,status,next_attempt_utc)
                VALUES('spotify','playlist-recovery','playlist','plex','pending',CURRENT_TIMESTAMP);
                """;
            await command.ExecuteNonQueryAsync();
        }

        await outbox.QueueMissingPlaylistIdentitiesAsync(["plex"], CancellationToken.None);

        Assert.Equal(0, handler.RefreshCount);
        Assert.Empty(await _repository.GetMediaServerRefreshOutboxSummariesAsync());
        Assert.Equal("plex-track-1", (await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]))[1]);
        var syncJob = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "playlist-recovery"));
        Assert.Equal("plex", syncJob.TargetService);
        Assert.Equal("pending", syncJob.Status);
        Assert.True(
            syncJob.NextAttemptUtc <= DateTimeOffset.UtcNow.AddSeconds(30),
            $"Batch sync should be due immediately after the id fetch, was {syncJob.NextAttemptUtc:o}.");

        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", "playlist-recovery", "plex", "plex-playlist-1",
            [new PlaylistWatchTargetMembership("track-1", 1, "plex-track-1")]);
        var status = Assert.Single(await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "playlist-recovery"));
        Assert.True(string.IsNullOrWhiteSpace(status.MissingTargetServices));
    }

    [Fact]
    public async Task PlexDeliveredFileNotification_StillScansDestinationAndImportsIdsAfterIdleSweep()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var sweep = typeof(MediaServerRefreshOutboxService).GetMethod(
            "QueueMissingFolderIdentitiesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)sweep.Invoke(outbox, [CancellationToken.None])!;
        Assert.Empty(await _repository.GetMediaServerRefreshOutboxSummariesAsync());
        Assert.Equal(0, handler.RefreshCount);

        // This is the notification used by the verified post-move ingestion path. Unlike an
        // idle missing-ID sweep, it must still produce a destination-scoped scan and ID import.
        await outbox.EnqueueAsync(7, ["/music/Song.flac"], CancellationToken.None);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        Assert.Equal(1, handler.RefreshCount);
        var submitted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(submitted.ScanSubmittedUtc);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var identityJob = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [identityJob, CancellationToken.None])!;

        Assert.Equal(1, handler.RefreshCount);
        Assert.Equal("completed", (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.Status);
        var identities = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]);
        Assert.Equal("plex-track-1", identities[1]);
    }

    [Fact]
    public async Task MixedCoveragePlexRefresh_ImportsCoveredIdsWithoutWaitingForUnmappablePaths()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // One covered file and one file no section/mapping covers, in a single batch.
        // The unmappable file must not prevent the covered file's scan and id import.
        await _repository.EnqueueMediaServerRefreshAsync(
            7, "plex", ["/music/Song.flac", "/bogus/Other.flac"], [1, 2], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var identityJob = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [identityJob, CancellationToken.None])!;

        var identities = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]);
        Assert.Equal("plex-track-1", identities[1]);
    }

    [Fact]
    public async Task PlexRefreshWithoutAnyCoveringMapping_IsConfigurationBlockedWithoutBurningAttempts()
    {
        await SeedRefreshLibraryAsync();
        // Deliberately no Plex path mapping covers the changed file, and the only
        // section lives elsewhere, so neither mapping nor identity cover applies.
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler { SectionLocation = "/other-root" };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        // No mapping can appear by itself, but the job must not burn attempts or hot-loop:
        // it persists a configuration-blocked reason and rechecks on the identity-import
        // cadence (attempt count unchanged), so a mapping learned later unblocks it
        // without 20-second polling forever.
        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.Equal(0, persisted.AttemptCount);
        Assert.True(persisted.NextAttemptUtc > DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Contains("configuration-blocked", persisted.LastError);
        Assert.Contains("no library section or root mapping covers", persisted.LastError);
    }

    [Fact]
    public async Task FailedFolderRefreshBecomesEligibleAgainAfterCooldown()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        var service = new MediaServerLibraryRefreshService(auth,null!,null!,null!,_repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository,service,NullLogger<MediaServerRefreshOutboxService>.Instance);
        await _repository.EnqueueMediaServerRefreshAsync(7,"jellyfin",["/music/Song.flac"],[1],TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1,TimeSpan.FromMinutes(5),"worker"));
        Assert.True(await _repository.FailMediaServerRefreshAsync(job.Id,"worker","offline"));
        var queue = typeof(MediaServerRefreshOutboxService).GetMethod("QueueMissingFolderIdentitiesAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await (Task)queue.Invoke(outbox,[CancellationToken.None])!;
        Assert.Equal("failed",(await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.Status);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET updated_at=datetime('now','-11 minutes');";
            await command.ExecuteNonQueryAsync();
        }
        await (Task)queue.Invoke(outbox,[CancellationToken.None])!;
        Assert.Equal("pending",(await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.Status);
    }

    [Fact]
    public void JellyfinFailureClassification_SeparatesTransportAuthenticationAndOther()
    {
        Assert.Equal(MediaServerRefreshOutboxService.JellyfinFailureKind.Transport,
            MediaServerRefreshOutboxService.ClassifyJellyfinFailure(
                new HttpRequestException("Connection refused (server:8096)")));
        Assert.Equal(MediaServerRefreshOutboxService.JellyfinFailureKind.Transport,
            MediaServerRefreshOutboxService.ClassifyJellyfinFailure(null, "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        Assert.Equal(MediaServerRefreshOutboxService.JellyfinFailureKind.Authentication,
            MediaServerRefreshOutboxService.ClassifyJellyfinFailure(null, "Jellyfin returned 401 Unauthorized"));
        Assert.Equal(MediaServerRefreshOutboxService.JellyfinFailureKind.None,
            MediaServerRefreshOutboxService.ClassifyJellyfinFailure(new InvalidOperationException("boom")));
        Assert.True(MediaServerRefreshOutboxService.ResolveJellyfinUnavailableDelay(1, MediaServerRefreshOutboxService.JellyfinFailureKind.Transport) >= TimeSpan.FromSeconds(30));
        Assert.NotEqual(
            MediaServerRefreshOutboxService.ResolveJellyfinUnavailableDelay(1, MediaServerRefreshOutboxService.JellyfinFailureKind.Transport),
            MediaServerRefreshOutboxService.ResolveJellyfinUnavailableDelay(2, MediaServerRefreshOutboxService.JellyfinFailureKind.Transport));
        Assert.Equal(TimeSpan.FromMinutes(10),
            MediaServerRefreshOutboxService.ResolveJellyfinUnavailableDelay(1, MediaServerRefreshOutboxService.JellyfinFailureKind.Authentication));
    }

    [Fact]
    public async Task JellyfinTransportFailure_SetsSharedWindowAndGateReschedulesWithoutNetwork()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new RefusingHttpHandler();
        var service = new MediaServerLibraryRefreshService(auth, null!,
            new JellyfinApiClient(new HttpClient(handler)), null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "jellyfin", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.True(persisted.NextAttemptUtc > DateTimeOffset.UtcNow.AddSeconds(20),
            $"Next attempt {persisted.NextAttemptUtc:O} should be beyond the 20s poll cadence.");
        Assert.True(outbox.JellyfinUnavailableUntilUtc > DateTimeOffset.UtcNow);
        Assert.Contains("/music/Song.flac", persisted.ChangedFilePaths);
        var requestsAfterFirstFailure = handler.Requests;
        Assert.True(requestsAfterFirstFailure > 0);

        // Force the job due inside the outage window: the gate must reschedule it
        // locally with zero additional network attempts.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 minute'), status='pending', lease_owner=NULL, lease_until_utc=NULL;";
            await command.ExecuteNonQueryAsync();
        }

        var dueJob = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [dueJob, CancellationToken.None])!;
        Assert.Equal(requestsAfterFirstFailure, handler.Requests);
        persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.True(persisted.NextAttemptUtc > DateTimeOffset.UtcNow);
        Assert.Contains("/music/Song.flac", persisted.ChangedFilePaths);
    }

    [Fact]
    public async Task PlexMissingPlaylistIdentity_QueueMissingCreatesNoScanJobOrRefreshCall()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO playlist_watch_preferences(source,source_id,destination_folder_id,service,sync_targets_json)
                VALUES('deezer','pl-plex',7,'plex','["plex"]');
                INSERT INTO playlist_watch_track(source,source_id,track_source_id,local_track_id,status)
                VALUES('deezer','pl-plex','t1',1,'downloaded');
                INSERT INTO watchlist_sync_job(source,playlist_id,track_id,target_service,status,next_attempt_utc)
                VALUES('deezer','pl-plex','playlist','plex','pending',CURRENT_TIMESTAMP);
                """;
            await command.ExecuteNonQueryAsync();
        }

        await outbox.QueueMissingPlaylistIdentitiesAsync(["plex"], CancellationToken.None);

        Assert.Equal(0, handler.RefreshCount);
        var rows = await _repository.GetMediaServerRefreshOutboxSummariesAsync();
        Assert.DoesNotContain(rows, row => row.Service == "plex");
    }

    [Fact]
    public async Task JellyfinOutage_WithOverOneThousandDueJobs_BoundsNetworkAttemptsAndReschedulesAll()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new RefusingHttpHandler();
        var service = new MediaServerLibraryRefreshService(auth, null!,
            new JellyfinApiClient(new HttpClient(handler)), null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        const int jobCount = 1005;
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            var values = string.Join(",", Enumerable.Range(0, jobCount)
                .Select(index => $"({710000 + index},'/bulk/f{index}','Bulk {index}',1)"));
            command.CommandText = $"INSERT INTO folder(id,root_path,display_name,enabled) VALUES{values};";
            await command.ExecuteNonQueryAsync();
        }

        for (var index = 0; index < jobCount; index++)
        {
            await _repository.EnqueueMediaServerRefreshAsync(
                710000 + index, "jellyfin", [$"/bulk/f{index}/song.flac"], [1], TimeSpan.Zero);
        }

        // First due job discovers the outage (the only network attempts).
        var first = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [first, CancellationToken.None])!;
        var requestsAfterFirst = handler.Requests;
        Assert.True(requestsAfterFirst > 0);
        Assert.True(outbox.JellyfinUnavailableUntilUtc > DateTimeOffset.UtcNow);

        // Startup drain of the remaining due backlog: every job must hit the shared
        // gate and reschedule locally, with no further network attempts.
        var processed = 1;
        while (true)
        {
            var batch = await _repository.ClaimDueMediaServerRefreshesAsync(
                25, TimeSpan.FromMinutes(5), owner);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var job in batch)
            {
                await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
                processed++;
            }

            Assert.True(processed <= jobCount + 25, "Drain claimed more jobs than were seeded.");
        }

        Assert.Equal(jobCount, processed);
        Assert.Equal(requestsAfterFirst, handler.Requests);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM media_server_refresh_outbox
                WHERE target_service='jellyfin' AND status='retry' AND datetime(next_attempt_utc) > datetime('now');
                """;
            Assert.Equal(jobCount, Convert.ToInt32(await command.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task WatchlistHandoff_IntegratedOneScanImportsIdAndWakesSyncWithoutSecondScan()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "playlist-integrated", new PlaylistWatchlistMetadataInput("Integrated", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify", SourceId: "playlist-integrated", DestinationFolderId: 7,
                Service: "plex", SyncTargets: ["plex"], PreferredEngine: null,
                DownloadEngineOrder: null, DownloadVariantMode: null, SyncMode: "mirror",
                UpdateArtwork: false, ReuseSavedArtwork: false));
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync(
            "spotify", "playlist-integrated", "plex", "plex-playlist-1");
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", "playlist-integrated",
            [new PlaylistWatchTrackInsert("track-1", "ISRC00000001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", "playlist-integrated",
            new PlaylistWatchTrackVerification("track-1", 1, "identity_verified"));
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO playlist_watch_download_claim(source,source_id,track_source_id,queue_uuid,destination_folder_id,status)
                VALUES('spotify','playlist-integrated','track-1','q-integrated',7,'pending');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service,
            NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField(
            "_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod(
            "ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Pre-ingestion marker, then verified-ingestion transition. No Plex job may
        // exist before promotion.
        var owned = await _repository.RegisterWatchlistFinalizedPathsBeforeIngestionAsync(
            "q-integrated", null, ["/music/Song.flac"], 7);
        Assert.Equal(["/music/Song.flac"], owned);
        Assert.True(await _repository.MarkWatchlistPlexHandoffPromotableAsync(
            "q-integrated", 7, ["/music/Song.flac"]));
        Assert.Empty(await _repository.GetMediaServerRefreshOutboxSummariesAsync());

        // The existing post-ingestion persist step must not demote the handoff.
        await _repository.UpsertWatchlistFinalizationOutboxAsync(
            "q-integrated", null, ["/music/Song.flac"], CancellationToken.None);
        Assert.Equal("promotable",
            (await _repository.GetWatchlistFinalizationOutboxByUuidAsync("q-integrated"))!.PlexHandoffState);

        // Finalization promotion: exactly one coalesced Plex job.
        Assert.Equal(1, await _repository.PromoteVerifiedWatchlistPlexBatchAsync(["q-integrated"]));
        Assert.Equal(0, await _repository.PromoteVerifiedWatchlistPlexBatchAsync(["q-integrated"]));
        var summary = Assert.Single(await _repository.GetMediaServerRefreshOutboxSummariesAsync());
        Assert.Equal("plex", summary.Service);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }

        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        Assert.Equal(1, handler.RefreshCount);
        Assert.NotNull((await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.ScanSubmittedUtc);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }

        var identityJob = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [identityJob, CancellationToken.None])!;

        Assert.Equal("completed", (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.Status);
        Assert.Equal("plex-track-1", (await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]))[1]);
        var syncJob = Assert.Single(await _repository.GetWatchlistSyncJobsAsync("spotify", "playlist-integrated"));
        Assert.Equal("plex", syncJob.TargetService);
        Assert.Equal("pending", syncJob.Status);
        Assert.True(syncJob.NextAttemptUtc <= DateTimeOffset.UtcNow.AddSeconds(30));

        // Unchanged follow-up: missing-ID reconciliation creates no second scan.
        await outbox.QueueMissingPlaylistIdentitiesAsync(["plex"], CancellationToken.None);
        Assert.Equal(1, handler.RefreshCount);
        Assert.Equal(0, await _repository.PromoteVerifiedWatchlistPlexBatchAsync(["q-integrated"]));
    }

    private sealed class RefusingHttpHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            throw new HttpRequestException("Connection refused (server:8096)");
        }
    }

    [Fact]
    public async Task RequestedTrackCompletionDoesNotWaitForUnrelatedMissingFolderTracks()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new IdentityListingHandler(false);
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(auth,null!,new JellyfinApiClient(http),null!,_repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository,service,NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7,"jellyfin",["/music/Song.flac"],[1],TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1,TimeSpan.FromMinutes(5),owner));
        Assert.True(await _repository.MarkMediaServerRefreshScanSubmittedAsync(job.Id,owner,DateTimeOffset.UtcNow));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await (Task)process.Invoke(outbox,[job,CancellationToken.None])!;
        Assert.Equal("completed",(await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!.Status);
        var coverage = Assert.Single(await _repository.GetTargetServerIdentityCoverageAsync(["jellyfin"],7));
        Assert.Equal(1,coverage.MappedTracks);
        Assert.Equal(1,coverage.MissingTracks);
    }

    [Fact]
    public async Task FetchReportsTimeoutAndPreservesIdsButHonoursCallerCancellation()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerTrackMetadataAsync([new(1,"jellyfin","old-id","/music/Song.flac",DateTimeOffset.UtcNow)]);
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new IdentityListingHandler(false, timeout: true);
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(auth,null!,new JellyfinApiClient(http),null!,_repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var result = await service.FetchTargetIdentitiesAsync("jellyfin",7,false,CancellationToken.None);
        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Equal("old-id",(await _repository.GetMediaServerItemIdsByTrackIdsAsync("jellyfin",[1]))[1]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.FetchTargetIdentitiesAsync("jellyfin",7,false,cancelled.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestsAddedDuringFetchingSurviveCompletionAndRetry(bool unavailable)
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new IdentityListingHandler(unavailable);
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(auth,null!,new JellyfinApiClient(http),null!,_repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository,service,NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7,"jellyfin",["/music/Song.flac"],[1],TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1,TimeSpan.FromMinutes(5),owner));
        Assert.True(await _repository.MarkMediaServerRefreshScanSubmittedAsync(job.Id,owner,DateTimeOffset.UtcNow));
        handler.BeforeTracks = () => _repository.EnqueueMediaServerRefreshAsync(7,"jellyfin",["/music/Other.flac"],[2],TimeSpan.Zero);
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await (Task)process.Invoke(outbox,[job,CancellationToken.None])!;
        var remaining = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal(unavailable ? "retry" : "pending",remaining.Status);
        Assert.Contains(2L,remaining.RequestedTrackIds);
        Assert.Contains("/music/Other.flac",remaining.ChangedFilePaths);
        if (!unavailable)
        {
            Assert.DoesNotContain(1L,remaining.RequestedTrackIds);
            Assert.Null(remaining.ScanSubmittedUtc);
        }
    }

    [Theory]
    [InlineData("plex", false)]
    [InlineData("jellyfin", false)]
    [InlineData("navidrome", false)]
    [InlineData("plex", true)]
    [InlineData("jellyfin", true)]
    [InlineData("navidrome", true)]
    public async Task PagingHandlesShortPagesAndRejectsNonAdvancingPages(string target, bool repeat)
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerTrackMetadataAsync([new(2,target,"old-id","/music/Other.flac",DateTimeOffset.UtcNow)]);
        using var handler = new IdentityListingHandler(false) { ShortPages = true, RepeatPage = repeat };
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(null!,new PlexApiClient(NullLogger<PlexApiClient>.Instance,http),
            new JellyfinApiClient(http),new NavidromeApiClient(http),_repository,NullLogger<MediaServerLibraryRefreshService>.Instance);
        var method = typeof(MediaServerLibraryRefreshService).GetMethod("Update" + (target == "plex" ? "Plex" : target == "jellyfin" ? "Jellyfin" : "Navidrome") + "TrackMetadataIndexAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        object?[] args = target switch
        {
            "plex" => [new PlexAuth {Url="http://server",Token="token"},new List<PlexLibrarySection>{new(){Key="1",Title="Music",Type="artist"}},7L,null,CancellationToken.None],
            "jellyfin" => [new JellyfinAuth {Url="http://server",ApiKey="token",UserId="user"},7L,null,CancellationToken.None],
            _ => [new NavidromeAuth {Url="http://server",Username="user",Password="secret"},7L,null,CancellationToken.None]
        };
        if (repeat) await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)method.Invoke(service,args)!);
        else await (Task)method.Invoke(service,args)!;
        var mapped = await _repository.GetMediaServerItemIdsByTrackIdsAsync(target,[1,2]);
        Assert.Equal("new-id",mapped[1]);
        Assert.Equal(repeat ? "old-id" : "other-id",mapped[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task UnseenIdsArePrunedOnlyWhenTheServerScanIsIdle(bool? scanning)
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerTrackMetadataAsync([new(2,"jellyfin","old-id","/music/Other.flac",DateTimeOffset.UtcNow)]);
        using var handler = new IdentityListingHandler(false) {Scanning = scanning};
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(null!,null!,new JellyfinApiClient(http),null!,_repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var method = typeof(MediaServerLibraryRefreshService).GetMethod("UpdateJellyfinTrackMetadataIndexAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        await (Task)method.Invoke(service,[new JellyfinAuth {Url="http://server",ApiKey="token",UserId="user"},7L,null,CancellationToken.None])!;
        var mapped = await _repository.GetMediaServerItemIdsByTrackIdsAsync("jellyfin",[1,2]);
        Assert.Equal("new-id",mapped[1]);
        Assert.Equal(scanning != false,mapped.ContainsKey(2));
    }

    [Fact]
    public async Task ResetWaitsForActiveFetchBeforeDeletingIdsAndCanBeCancelledWhileWaiting()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerTrackMetadataAsync([new(1,"jellyfin","old-id","/music/Song.flac",DateTimeOffset.UtcNow)]);
        var auth = await CreateJellyfinAuthAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new IdentityListingHandler(false) {BeforeTracks = async () => {entered.TrySetResult();await release.Task;} };
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(auth,null!,new JellyfinApiClient(http),null!,_repository,NullLogger<MediaServerLibraryRefreshService>.Instance);
        var active = service.FetchTargetIdentitiesAsync("jellyfin",7,false,CancellationToken.None,[1]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancelled = new CancellationTokenSource();
        var reset = service.FetchTargetIdentitiesAsync("jellyfin",7,true,cancelled.Token);
        try
        {
            Assert.False(reset.IsCompleted);
            Assert.Equal("old-id",(await _repository.GetMediaServerItemIdsByTrackIdsAsync("jellyfin",[1]))[1]);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset);
        }
        finally {release.TrySetResult();}
        Assert.True((await active).Success);
    }

    [Fact]
    public async Task StoredButUnverifiedIdsDoNotCompleteRefreshWork()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerTrackMetadataAsync([new(2,"jellyfin","old-id","/music/Other.flac",DateTimeOffset.UtcNow)]);
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new IdentityListingHandler(false) {Scanning = null};
        using var http = new HttpClient(handler);
        var service = new MediaServerLibraryRefreshService(auth,null!,new JellyfinApiClient(http),null!,_repository,NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository,service,NullLogger<MediaServerRefreshOutboxService>.Instance);
        await _repository.EnqueueMediaServerRefreshAsync(7,"jellyfin",["/music/Other.flac"],[2],TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1,TimeSpan.FromMinutes(5),"worker"));
        var verify = typeof(MediaServerRefreshOutboxService).GetMethod("RefreshAndVerifyRequestedIdentitiesAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var work = (Task)verify.Invoke(outbox,[job,CancellationToken.None])!;
        await work;
        var result = work.GetType().GetProperty("Result")!.GetValue(work)!;
        Assert.False((bool)result.GetType().GetProperty("IsComplete")!.GetValue(result)!);
        Assert.Equal("old-id",(await _repository.GetMediaServerItemIdsByTrackIdsAsync("jellyfin",[2]))[2]);
    }

    private async Task SeedRefreshLibraryAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO folder(id,root_path,display_name,enabled) VALUES(7,'/music','Music',1);
            INSERT INTO artist(id,name) VALUES(1,'Artist');
            INSERT INTO album(id,artist_id,title) VALUES(1,1,'Album');
            INSERT INTO track(id,album_id,title,duration_ms) VALUES(1,1,'Song',120000),(2,1,'Other',120000);
            INSERT INTO audio_file(id,path,relative_path,folder_id,size,duration_ms) VALUES
                (1,'/music/Song.flac','Song.flac',7,1000,120000),(2,'/music/Other.flac','Other.flac',7,1000,120000);
            INSERT INTO track_local(track_id,audio_file_id) VALUES(1,1),(2,2);
            """;
        await seed.ExecuteNonQueryAsync();
    }


    [Fact]
    public async Task DisabledPlexAutomaticScan_LeavesJobPendingWithoutHttpScan()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = false } };
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        Assert.Equal(0, handler.RefreshCount);
        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Null(persisted.ScanSubmittedUtc);
        Assert.Contains("disabled", persisted.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WholeLibraryRefreshSuccess_MarksScanSubmittedInsteadOfSubmissionRetry()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreateJellyfinAuthAsync();
        using var handler = new IdentityListingHandler(false);
        var service = new MediaServerLibraryRefreshService(auth, null!,
            new JellyfinApiClient(new HttpClient(handler)), null!, _repository,
            NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "jellyfin", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(persisted.ScanSubmittedUtc);
    }

    [Fact]
    public async Task UnmappedPlexScope_StaysPendingAndNeverScansAllLibraries()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        Assert.Equal(0, handler.RefreshCount);
        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Null(persisted.ScanSubmittedUtc);
        Assert.Contains("mapping", persisted.LastError, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task ScopedPlexChain_ScansChangedDirectoryAndImportsTrackId()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        var afterSubmit = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(afterSubmit.ScanSubmittedUtc);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second') WHERE id=$id;";
            command.Parameters.AddWithValue("$id", job.Id);
            await command.ExecuteNonQueryAsync();
        }
        await (Task)process.Invoke(outbox, [afterSubmit, CancellationToken.None])!;

        Assert.Equal(1, handler.RefreshCount);
        Assert.Contains("/library/sections/7/refresh", handler.RefreshUrl, StringComparison.Ordinal);
        Assert.Contains("path=%2Fmusic", handler.RefreshUrl, StringComparison.Ordinal);
        // A restart after submission resumes identity verification without submitting another scan.
        Assert.Equal(1, handler.RefreshCount);
        Assert.Contains(handler.Urls, url => url.Contains("/library/sections/7/all", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IdentityCoverPlexChain_ScansWithoutAnyStoredMapping()
    {
        await SeedRefreshLibraryAsync();
        // No mapping row: same-host section location /music literally covers the
        // changed file, so the scoped scan submits by identity cover.
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var afterSubmit = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(afterSubmit.ScanSubmittedUtc);
        Assert.Equal(1, handler.RefreshCount);
        Assert.Contains("path=%2Fmusic", handler.RefreshUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlexScanSubmittedLongAgo_DoesNotFailAtSubmissionDeadlineAfterScanFinishes()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Other.flac"], [2], TimeSpan.Zero);

        // A large destination scan was submitted 30 minutes ago and has only just
        // finished indexing: its submission-based deadline is already in the past,
        // but the post-scan identity window must run from the finish, not fail at once.
        var submittedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET scan_submitted_utc=@submitted, deadline_utc=@deadline;";
            command.Parameters.AddWithValue("@submitted", submittedAt.ToString("O"));
            command.Parameters.AddWithValue("@deadline", submittedAt.AddMinutes(10).ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.True(persisted.DeadlineUtc > DateTimeOffset.UtcNow,
            $"Deadline was not extended from scan finish: {persisted.DeadlineUtc:O}");
    }

    [Fact]
    public async Task PlexScanStillRunning_BindsAlreadyIndexedTrackIdsIncrementally()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new ScopedPlexHandler { SectionRefreshing = true };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac", "/music/Other.flac"], [1, 2], TimeSpan.Zero);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET scan_submitted_utc=@submitted, deadline_utc=@deadline;";
            command.Parameters.AddWithValue("@submitted", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
            command.Parameters.AddWithValue("@deadline", DateTimeOffset.UtcNow.AddMinutes(9).ToString("O"));
            await command.ExecuteNonQueryAsync();
        }
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        // The scan is still running, but the already-indexed track must be bound now
        // instead of waiting for the whole scan to finish.
        var mapped = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1, 2]);
        Assert.True(mapped.TryGetValue(1, out var plexId) && !string.IsNullOrWhiteSpace(plexId));
        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.Contains("Waiting for the plex scan to finish indexing", persisted.LastError, StringComparison.Ordinal);
    }

    private sealed class ScopedPlexHandler : HttpMessageHandler
    {
        public int RefreshCount { get; private set; }
        public string? RefreshUrl { get; private set; }
        public List<string> Urls { get; } = new();
        public string SectionLocation { get; set; } = "/music";
        public bool SectionRefreshing { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Urls.Add(url);
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = $"<MediaContainer><Directory key='7' type='artist' title='Music' refreshing='{(SectionRefreshing ? "1" : "0")}'><Location path='{SectionLocation}'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                RefreshCount++;
                RefreshUrl = url;
                payload = "<MediaContainer/>";
            }
            else
            {
                payload = "<MediaContainer><Track ratingKey='plex-track-1' title='Song' duration='120000'><Media><Part file='/music/Song.flac' size='1000'/></Media></Track></MediaContainer>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload)
            });
        }
    }


    [Fact]
    public async Task DisabledExpiredJob_RemainsPendingInsteadOfBeingFailed()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = false } };
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET deadline_utc=datetime('now','-1 hour');";
            await command.ExecuteNonQueryAsync();
        }
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotEqual("failed", persisted.Status);
        Assert.Null(persisted.DeadlineUtc);
        Assert.Contains("disabled", persisted.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.True(persisted.NextAttemptUtc > DateTimeOffset.UtcNow,
            $"next_attempt={persisted.NextAttemptUtc:O} now={DateTimeOffset.UtcNow:O}");
        Assert.Equal(0, handler.RefreshCount);
    }

    [Fact]
    public async Task PartialScopedSubmission_IsNotCountedAsSubmitted()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music2", "/music/B", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new PartialFailurePlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);

        var first = await service.RequestDestinationLibraryRefreshAsync(
            "plex", 7, ["/music/A/Song.flac", "/music/B/Song.flac"], CancellationToken.None);

        Assert.False(first.AllSucceeded);
        Assert.Equal(["/music/B/Song.flac"], first.FailedPaths);
        Assert.Equal(2, handler.Attempts);

        handler.FailOther = false;
        var retry = await service.RequestDestinationLibraryRefreshAsync(
            "plex", 7, first.FailedPaths, CancellationToken.None);

        Assert.True(retry.AllSucceeded);
        Assert.Equal(3, handler.Attempts);
    }

    [Fact]
    public async Task MissingDestinationFolder_NeverFansOutToAllLibraries()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestDestinationLibraryRefreshAsync(
            "plex", 9999, ["/music/Song.flac"], CancellationToken.None));
        Assert.Equal(0, handler.RefreshCount);
    }


    [Fact]
    public async Task DisableExpiryReEnable_ResumesScopedScanAndImportsIds()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = false } };
        using var handler = new ScopedPlexHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET deadline_utc=datetime('now','-1 hour');";
            await command.ExecuteNonQueryAsync();
        }
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        var disabled = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Null(disabled.DeadlineUtc);
        Assert.Null(disabled.ScanSubmittedUtc);
        Assert.Equal(0, handler.RefreshCount);

        settings.Current.PlexAutomaticLibraryScanEnabled = true;
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var reclaimed = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [reclaimed, CancellationToken.None])!;
        var submitted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.True(submitted.ScanSubmittedUtc.HasValue,
            $"status={submitted.Status} error={submitted.LastError} enabled={service.IsAutomaticScanEnabled("plex")} refresh={handler.RefreshCount}");
        Assert.Equal(1, handler.RefreshCount);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var reclaimedAgain = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [reclaimedAgain, CancellationToken.None])!;

        var finalJob = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("completed", finalJob.Status);
        var ids = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1]);
        Assert.Equal("plex-track-1", ids[1]);
    }


    [Fact]
    public async Task SubmissionPersistsDeadline_AndExpiredDeadlineFailsBounded()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music2", "/music/B", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = false } };
        using var handler = new PartialFailurePlexHandler { FailOther = false };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await _repository.EnqueueMediaServerRefreshAsync(
            7, "plex", ["/music/A/Song.flac", "/music/B/Song.flac"], [1], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));

        // Disabled pass clears the original deadline and submits no scan.
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        var disabled = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Null(disabled.DeadlineUtc);
        Assert.Null(disabled.ScanSubmittedUtc);

        // Re-enabling and re-claiming submits the scoped scan, which must persist a fresh deadline.
        settings.Current.PlexAutomaticLibraryScanEnabled = true;
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var reclaimed = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [reclaimed, CancellationToken.None])!;

        var submitted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(submitted.ScanSubmittedUtc);
        Assert.NotNull(submitted.DeadlineUtc);
        Assert.True(submitted.DeadlineUtc > DateTimeOffset.UtcNow.AddMinutes(9));

        // A provider that never exposes IDs must fail terminally when that persisted window expires.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET deadline_utc=datetime('now','-1 hour'), next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var expired = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [expired, CancellationToken.None])!;

        var finalJob = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("failed", finalJob.Status);
        Assert.Contains("did not expose", finalJob.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RestartWithOverlappingSections_RetriesOnlyRejectedScope()
    {
        await SeedRefreshLibraryAsync();
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new OverlappingSectionsPlexHandler { FailSection = "9" };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outboxBeforeRestart = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processBefore = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerBefore = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxBeforeRestart)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [1], TimeSpan.Zero);
        var jobBefore = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerBefore));

        await (Task)processBefore.Invoke(outboxBeforeRestart, [jobBefore, CancellationToken.None])!;

        var afterFirstPass = (await _repository.GetMediaServerRefreshOutboxAsync(jobBefore.Id))!;
        Assert.Equal("retry", afterFirstPass.Status);
        Assert.Null(afterFirstPass.ScanSubmittedUtc);
        Assert.Equal(["7|/music"], afterFirstPass.SubmittedScanScopes);
        Assert.Equal(2, handler.RefreshUrls.Count);
        Assert.Contains(handler.RefreshUrls, url => url.Contains("/sections/7/refresh", StringComparison.Ordinal));
        Assert.Contains(handler.RefreshUrls, url => url.Contains("/sections/9/refresh", StringComparison.Ordinal));
        var firstPassCount = handler.RefreshUrls.Count;

        // Simulate a process restart: a fresh outbox service with a new lease owner,
        // loading durable scope state from the database.
        handler.FailSection = null;
        var outboxAfterRestart = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processAfter = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerAfter = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxAfterRestart)!;
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var jobAfter = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfter));
        Assert.Equal(afterFirstPass.SubmittedScanScopes, jobAfter.SubmittedScanScopes);
        await (Task)processAfter.Invoke(outboxAfterRestart, [jobAfter, CancellationToken.None])!;

        var retryUrls = handler.RefreshUrls.Skip(firstPassCount).ToList();
        Assert.DoesNotContain(retryUrls, url => url.Contains("/sections/7/refresh", StringComparison.Ordinal));
        Assert.Contains(retryUrls, url => url.Contains("/sections/9/refresh", StringComparison.Ordinal));
    }



    [Fact]
    public async Task ReenqueueAfterCompletion_ClearsSubmittedScopeState()
    {
        await SeedRefreshLibraryAsync();
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET status='completed', submitted_scan_scopes_json='[\"7|/music\"]', submitted_scope_paths_json='{\"7|/music\":{\"/music/Song.flac\":\"1000|\"}}';";
            await command.ExecuteNonQueryAsync();
        }

        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Other.flac"], [3], TimeSpan.Zero);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT status,submitted_scan_scopes_json,submitted_scope_paths_json FROM media_server_refresh_outbox";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("pending", reader.GetString(0));
            Assert.Equal("[]", reader.GetString(1));
            Assert.Equal("{}", reader.GetString(2));
        }
    }


    [Fact]
    public async Task ExpiredDeadlineWithUnresolvableScope_RetriesOnPollIntervalNotHotLoop()
    {
        await SeedRefreshLibraryAsync();
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new CountingPlexRefreshHandler();
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/Song.flac"], [1], TimeSpan.Zero);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET deadline_utc=datetime('now','-1 hour');";
            await command.ExecuteNonQueryAsync();
        }
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));

        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;

        var persisted = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", persisted.Status);
        Assert.True(persisted.NextAttemptUtc > DateTimeOffset.UtcNow,
            $"next_attempt={persisted.NextAttemptUtc:O} now={DateTimeOffset.UtcNow:O}");
    }


    [Fact]
    public async Task LegacyOutboxSchema_GainsSubmittedScopesColumnWithDefault()
    {
        var dbPath = Path.Join(_tempRoot, "legacy-outbox.db");
        await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE media_server_refresh_outbox (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    destination_folder_id INTEGER NOT NULL,
                    target_service TEXT NOT NULL,
                    changed_file_paths_json TEXT NOT NULL,
                    requested_track_ids_json TEXT NOT NULL DEFAULT '[]',
                    status TEXT NOT NULL DEFAULT 'pending',
                    attempt_count INTEGER NOT NULL DEFAULT 0,
                    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    lease_owner TEXT,
                    lease_until_utc TEXT,
                    last_error TEXT,
                    deadline_utc TEXT,
                    scan_submitted_utc TEXT,
                    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UNIQUE (destination_folder_id, target_service)
                );
                INSERT INTO media_server_refresh_outbox
                    (destination_folder_id,target_service,changed_file_paths_json)
                    VALUES (7,'plex','[\"/music/Song.flac\"]');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
        }).Build();
        await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();

        await using var check = new SqliteConnection($"Data Source={dbPath}");
        await check.OpenAsync();
        await using var checkCommand = check.CreateCommand();
        checkCommand.CommandText = "SELECT submitted_scan_scopes_json,submitted_scope_paths_json FROM media_server_refresh_outbox WHERE id=1;";
        await using var checkReader = await checkCommand.ExecuteReaderAsync();
        Assert.True(await checkReader.ReadAsync());
        Assert.Equal("[]", checkReader.GetString(0));
        Assert.Equal("{}", checkReader.GetString(1));
    }


    [Fact]
    public async Task NewFileInAcceptedDirectory_ForcesRescanAndImportsIdAfterRestart()
    {
        await SeedRefreshLibraryAsync();
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO track(id,album_id,title,duration_ms) VALUES(3,1,'NewSong',120000),(4,1,'Other',120000);
                INSERT INTO audio_file(id,path,relative_path,folder_id,size,duration_ms) VALUES
                    (3,'/music/A/NewSong.flac','A/NewSong.flac',7,1000,120000),
                    (4,'/music/B/Other.flac','B/Other.flac',7,1000,120000);
                INSERT INTO track_local(track_id,audio_file_id) VALUES(3,3),(4,4);
                """;
            await command.ExecuteNonQueryAsync();
        }
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music2", "/music/B", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new NewFileScopeHandler { FailSection = "9" };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outboxBefore = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processBefore = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerBefore = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxBefore)!;
        await _repository.EnqueueMediaServerRefreshAsync(
            7, "plex", ["/music/A/Song.flac", "/music/B/Other.flac"], [1, 4], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerBefore));

        await (Task)processBefore.Invoke(outboxBefore, [job, CancellationToken.None])!;

        var afterFirst = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("retry", afterFirst.Status);
        Assert.Equal(["7|/music"], afterFirst.SubmittedScanScopes);
        Assert.Equal(["/music/A/Song.flac"], afterFirst.SubmittedScopePaths["7|/music"].Keys);
        var firstPassCount = handler.RefreshUrls.Count;

        // A genuinely new file arrives in the already-accepted /music directory while the job is pending.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/NewSong.flac"], [2], TimeSpan.Zero);

        // Simulate a restart: fresh outbox/lease owner and all sections now healthy.
        handler.FailSection = null;
        var outboxAfter = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processAfter = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerAfter = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxAfter)!;
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var reclaimed = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfter));
        await (Task)processAfter.Invoke(outboxAfter, [reclaimed, CancellationToken.None])!;

        var retryUrls = handler.RefreshUrls.Skip(firstPassCount).ToList();
        Assert.Contains(retryUrls, url => url.Contains("/sections/7/refresh", StringComparison.Ordinal));
        Assert.Contains(retryUrls, url => url.Contains("/sections/9/refresh", StringComparison.Ordinal));
        var afterRescan = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Contains("/music/A/NewSong.flac", afterRescan.SubmittedScopePaths["7|/music"].Keys);
        Assert.Contains("/music/B/Other.flac", afterRescan.SubmittedScopePaths["9|/music2"].Keys);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }
        var forIdentity = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfter));
        await (Task)processAfter.Invoke(outboxAfter, [forIdentity, CancellationToken.None])!;

        var ids = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [1, 3, 4]);
        Assert.Equal("plex-track-1", ids[1]);
        Assert.Equal("plex-track-3", ids[3]);
        Assert.Equal("plex-track-4", ids[4]);
    }

    private sealed class NewFileScopeHandler : HttpMessageHandler
    {
        public string? FailSection { get; set; }
        public List<string> RefreshUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = "<MediaContainer><Directory key='7' type='artist' title='A'><Location path='/music'/></Directory><Directory key='9' type='artist' title='B'><Location path='/music2'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                RefreshUrls.Add(url);
                var fail = FailSection is not null && url.Contains($"/sections/{FailSection}/", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
                {
                    Content = new StringContent("<MediaContainer/>")
                });
            }
            else
            {
                payload = "<MediaContainer>"
                    + "<Track ratingKey='plex-track-1' title='Song' duration='120000'><Media><Part file='/music/Song.flac' size='1000'/></Media></Track>"
                    + "<Track ratingKey='plex-track-3' title='NewSong' duration='120000'><Media><Part file='/music/A/NewSong.flac' size='1000'/></Media></Track>"
                    + "<Track ratingKey='plex-track-4' title='Other' duration='120000'><Media><Part file='/music/B/Other.flac' size='1000'/></Media></Track>"
                    + "</MediaContainer>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }



    [Fact]
    public async Task ReEnrichedActiveFile_RescansAfterRestartWhileDuplicateDeliveryDoesNot()
    {
        await SeedRefreshLibraryAsync();
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO track(id,album_id,title,duration_ms) VALUES(5,1,'Shared',120000);
                INSERT INTO audio_file(id,path,relative_path,folder_id,size,mtime,duration_ms) VALUES
                    (5,'/music/A/Song.flac','A/Song.flac',7,1000,'2026-11-17T00:00:00Z',120000);
                INSERT INTO track_local(track_id,audio_file_id) VALUES(5,5);
                """;
            await command.ExecuteNonQueryAsync();
        }
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new SharedDirectoryScopeHandler { FailSection = null, ExposeIds = false };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task AdvanceDueAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }

        // Pass 1: both sections accept the scan; the job enters identity wait without exposed IDs.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        Assert.Equal(2, handler.RefreshUrls.Count);
        var afterAccept = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(afterAccept.ScanSubmittedUtc);

        // Duplicate delivery of the unchanged file must not trigger another scan.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);
        await AdvanceDueAsync();
        var duplicatePass = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [duplicatePass, CancellationToken.None])!;
        Assert.Equal(2, handler.RefreshUrls.Count);

        // The file is enriched in place: ingestion records the new version and re-enqueues the same path.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE audio_file SET mtime='2026-11-18T00:00:00Z' WHERE path='/music/A/Song.flac';";
            await command.ExecuteNonQueryAsync();
        }
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);

        // Restart: a fresh outbox instance re-claims durable state and rescans for the enriched generation.
        var outboxAfterRestart = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processAfterRestart = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerAfterRestart = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxAfterRestart)!;
        await AdvanceDueAsync();
        var afterEnrichment = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [afterEnrichment, CancellationToken.None])!;
        Assert.Equal(4, handler.RefreshUrls.Count);

        // The enriched file's identity is imported and the job completes.
        handler.ExposeIds = true;
        await AdvanceDueAsync();
        var finalPass = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [finalPass, CancellationToken.None])!;
        var finalJob = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("completed", finalJob.Status);
        var ids = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [5]);
        Assert.Equal("plex-track-5", ids[5]);
    }


    [Fact]
    public async Task PartialRescanRejection_RetriesOnlyRejectedSectionAfterRestart()
    {
        await SeedRefreshLibraryAsync();
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO track(id,album_id,title,duration_ms) VALUES(5,1,'Shared',120000);
                INSERT INTO audio_file(id,path,relative_path,folder_id,size,mtime,duration_ms) VALUES
                    (5,'/music/A/Song.flac','A/Song.flac',7,1000,'2026-11-17T00:00:00Z',120000);
                INSERT INTO track_local(track_id,audio_file_id) VALUES(5,5);
                """;
            await command.ExecuteNonQueryAsync();
        }
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new SharedDirectoryScopeHandler { FailSection = null, ExposeIds = false };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task AdvanceDueAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }

        // Both sections accept version 1; the job enters identity wait.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        Assert.Equal(2, handler.RefreshUrls.Count);

        // Enrichment produces version 2 and is re-enqueued.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE audio_file SET mtime='2026-11-18T00:00:00Z' WHERE path='/music/A/Song.flac';";
            await command.ExecuteNonQueryAsync();
        }
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);

        // The rescan is partially rejected: section 7 accepts version 2, section 9 rejects it.
        handler.FailSection = "9";
        await AdvanceDueAsync();
        var rescan = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [rescan, CancellationToken.None])!;
        Assert.Equal(4, handler.RefreshUrls.Count);
        var afterRejection = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.NotNull(afterRejection.ScanSubmittedUtc);
        Assert.Equal("1000|2026-11-18T00:00:00Z", afterRejection.SubmittedScopePaths["7|/music"]["/music/A/Song.flac"]);
        Assert.Equal("1000|2026-11-17T00:00:00Z", afterRejection.SubmittedScopePaths["9|/music"]["/music/A/Song.flac"]);
        var rescanCount = handler.RefreshUrls.Count;

        // After a restart only the rejected section is retried; section 7 keeps its acceptance.
        handler.FailSection = null;
        var outboxAfterRestart = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processAfterRestart = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerAfterRestart = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxAfterRestart)!;
        await AdvanceDueAsync();
        var retry = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [retry, CancellationToken.None])!;
        var retryUrls = handler.RefreshUrls.Skip(rescanCount).ToList();
        Assert.Contains(retryUrls, url => url.Contains("/sections/9/refresh", StringComparison.Ordinal));
        Assert.DoesNotContain(retryUrls, url => url.Contains("/sections/7/refresh", StringComparison.Ordinal));

        // Identity waiting resumes once both scopes cover the current version.
        handler.ExposeIds = true;
        await AdvanceDueAsync();
        var finalPass = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [finalPass, CancellationToken.None])!;
        var finalJob = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal("completed", finalJob.Status);
        var ids = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [5]);
        Assert.Equal("plex-track-5", ids[5]);
    }

    [Fact]
    public async Task AlternatingSectionFailures_BindCoverageToTheSectionThatAcceptedIt()
    {
        await SeedRefreshLibraryAsync();
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO track(id,album_id,title,duration_ms) VALUES(5,1,'Shared',120000),(6,1,'SharedNew',120000);
                INSERT INTO audio_file(id,path,relative_path,folder_id,size,duration_ms) VALUES
                    (5,'/music/A/Song.flac','A/Song.flac',7,1000,120000),
                    (6,'/music/A/NewSong.flac','A/NewSong.flac',7,1000,120000);
                INSERT INTO track_local(track_id,audio_file_id) VALUES(5,5),(6,6);
                """;
            await command.ExecuteNonQueryAsync();
        }
        await _repository.UpsertMediaServerPathMappingAsync("plex", "/music", "/music/A", CancellationToken.None);
        var auth = await CreatePlexAuthAsync();
        var settings = new MutableSettingsService { Current = { PlexAutomaticLibraryScanEnabled = true } };
        using var handler = new SharedDirectoryScopeHandler { FailSection = "9" };
        var service = new MediaServerLibraryRefreshService(auth,
            new PlexApiClient(NullLogger<PlexApiClient>.Instance, new HttpClient(handler)),
            null!, null!, _repository, NullLogger<MediaServerLibraryRefreshService>.Instance, settings);
        var outbox = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var owner = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outbox)!;
        var process = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task AdvanceDueAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE media_server_refresh_outbox SET next_attempt_utc=datetime('now','-1 second');";
            await command.ExecuteNonQueryAsync();
        }

        // Pass 1: section 7 accepts the shared directory, section 9 rejects it.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/Song.flac"], [5], TimeSpan.Zero);
        var job = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [job, CancellationToken.None])!;
        Assert.Equal(2, handler.RefreshUrls.Count);
        var passOneCount = handler.RefreshUrls.Count;

        // A new file arrives in the shared directory while the job stays pending.
        await _repository.EnqueueMediaServerRefreshAsync(7, "plex", ["/music/A/NewSong.flac"], [6], TimeSpan.Zero);

        // Pass 2: this time section 7 rejects the rescan while section 9 accepts.
        handler.FailSection = "7";
        await AdvanceDueAsync();
        var second = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), owner));
        await (Task)process.Invoke(outbox, [second, CancellationToken.None])!;
        var afterSecond = (await _repository.GetMediaServerRefreshOutboxAsync(job.Id))!;
        Assert.Equal(["/music/A/Song.flac"], afterSecond.SubmittedScopePaths["7|/music"].Keys);
        Assert.True(
            afterSecond.SubmittedScopePaths["9|/music"].Keys.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(["/music/A/NewSong.flac", "/music/A/Song.flac"], StringComparer.OrdinalIgnoreCase),
            "section 9 accepted the scan covering both files in the shared directory");
        var passTwoCount = handler.RefreshUrls.Count;

        // Pass 3: both healthy. Section 7 never accepted the scan covering the new file,
        // so it must be resubmitted; section 9 did accept it and must be skipped.
        handler.FailSection = null;
        var outboxAfterRestart = new MediaServerRefreshOutboxService(_repository, service, NullLogger<MediaServerRefreshOutboxService>.Instance);
        var processAfterRestart = typeof(MediaServerRefreshOutboxService).GetMethod("ProcessJobAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var ownerAfterRestart = (string)typeof(MediaServerRefreshOutboxService).GetField("_leaseOwner", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(outboxAfterRestart)!;
        await AdvanceDueAsync();
        var third = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [third, CancellationToken.None])!;
        var passThreeUrls = handler.RefreshUrls.Skip(passTwoCount).ToList();

        Assert.Contains(passThreeUrls, url => url.Contains("/sections/7/refresh", StringComparison.Ordinal));
        Assert.DoesNotContain(passThreeUrls, url => url.Contains("/sections/9/refresh", StringComparison.Ordinal));

        await AdvanceDueAsync();
        var fourth = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(1, TimeSpan.FromMinutes(5), ownerAfterRestart));
        await (Task)processAfterRestart.Invoke(outboxAfterRestart, [fourth, CancellationToken.None])!;
        var ids = await _repository.GetMediaServerItemIdsByTrackIdsAsync("plex", [5, 6]);
        Assert.Equal("plex-track-5", ids[5]);
        Assert.Equal("plex-track-6", ids[6]);
    }

    private sealed class SharedDirectoryScopeHandler : HttpMessageHandler
    {
        public string? FailSection { get; set; }
        public bool ExposeIds { get; set; } = true;
        public List<string> RefreshUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = "<MediaContainer><Directory key='7' type='artist' title='A'><Location path='/music'/></Directory><Directory key='9' type='artist' title='B'><Location path='/music'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                RefreshUrls.Add(url);
                var fail = FailSection is not null && url.Contains($"/sections/{FailSection}/", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
                {
                    Content = new StringContent("<MediaContainer/>")
                });
            }
            else
            {
                payload = ExposeIds
                    ? "<MediaContainer>"
                        + "<Track ratingKey='plex-track-5' title='Shared' duration='120000'><Media><Part file='/music/A/Song.flac' size='1000'/></Media></Track>"
                        + "<Track ratingKey='plex-track-6' title='SharedNew' duration='120000'><Media><Part file='/music/A/NewSong.flac' size='1000'/></Media></Track>"
                        + "</MediaContainer>"
                    : "<MediaContainer/>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private sealed class OverlappingSectionsPlexHandler : HttpMessageHandler
    {
        public string? FailSection { get; set; }
        public List<string> RefreshUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = "<MediaContainer><Directory key='7' type='artist' title='A'><Location path='/music'/></Directory><Directory key='9' type='artist' title='B'><Location path='/music'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                RefreshUrls.Add(url);
                var fail = FailSection is not null && url.Contains($"/sections/{FailSection}/", StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
                {
                    Content = new StringContent("<MediaContainer/>")
                });
            }
            else
            {
                payload = "<MediaContainer/>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private sealed class MutableSettingsService : DeezSpoTag.Services.Settings.ISettingsService
    {
        public DeezSpoTagSettings Current { get; set; } = new();
        public DeezSpoTagSettings LoadSettings() => Current;
        public void SaveSettings(DeezSpoTagSettings settings) => Current = settings;
    }

    private sealed class PartialFailurePlexHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public bool FailOther { get; set; } = true;
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Urls.Add(url);
            string payload;
            if (url.Contains("/library/sections?", StringComparison.Ordinal) && !url.Contains("/all", StringComparison.Ordinal))
            {
                payload = "<MediaContainer><Directory key='7' type='artist' title='Music'><Location path='/music'/></Directory><Directory key='9' type='artist' title='Other'><Location path='/music2'/></Directory></MediaContainer>";
            }
            else if (url.Contains("/refresh", StringComparison.Ordinal))
            {
                Attempts++;
                if (FailOther && url.Contains("%2Fmusic2", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                }
                payload = "<MediaContainer/>";
            }
            else
            {
                payload = "<MediaContainer/>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private async Task<PlatformAuthService> CreatePlexAuthAsync()
    {
        var auth = new PlatformAuthService(new TestEnvironment(_tempRoot), NullLogger<PlatformAuthService>.Instance,
            new EphemeralDataProtectionProvider());
        await auth.SaveAsync(new PlatformAuthState { Plex = new() { Url = "http://plex.local:32400", Token = "token" } });
        return auth;
    }

    private sealed class CountingPlexRefreshHandler : HttpMessageHandler
    {
        public int RefreshCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/refresh", StringComparison.Ordinal))
            {
                RefreshCount++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });
        }
    }

    private async Task<PlatformAuthService> CreateJellyfinAuthAsync()
    {
        var auth = new PlatformAuthService(new TestEnvironment(_tempRoot),NullLogger<PlatformAuthService>.Instance,
            new EphemeralDataProtectionProvider());
        await auth.SaveAsync(new PlatformAuthState { Jellyfin = new() {Url="http://server",ApiKey="token",UserId="user"} });
        return auth;
    }

    private sealed class TestEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public TestEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = root;
            AppDataRoot = root;
        }

        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot { get; }
    }

    private async Task SeedIdAsync(long trackId, string targetId)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO media_server_track_metadata (track_id,service,target_item_id,updated_at_utc) VALUES (@id,'navidrome',@target,'2026-08-01T00:00:00Z');";
        command.Parameters.AddWithValue("id", trackId);
        command.Parameters.AddWithValue("target", targetId);
        await command.ExecuteNonQueryAsync();
    }

    private static object BuildIndex(IReadOnlyList<TargetServerIdentityLocalTrackDto> tracks)
    {
        var type = typeof(MediaServerLibraryRefreshService).GetNestedType("TargetIdentityLocalIndex", BindingFlags.NonPublic)!;
        return type.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [tracks, null, null, true])!;
    }

    private static object Candidate(Type type, string id, string path, string title)
        => Activator.CreateInstance(type, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
            binder: null, args: [id, path, title, "Artist", "Album", 120000, 1000L], culture: null)!;
}
