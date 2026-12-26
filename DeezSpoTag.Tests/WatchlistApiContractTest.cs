using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using System.Net.Http;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class WatchlistApiContractTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _visualDataRoot = string.Empty;
    private string _dbPath = string.Empty;
    private TestConfigRootScope _configScope = default!;
    private LibraryRepository _repository = default!;
    private LibraryConfigStore _configStore = default!;
    private PlaylistVisualService _playlistVisualService = default!;
    private PlatformAuthService _auth = default!;
    private PlaylistSyncService _sync = default!;
    private PlaylistSyncScheduleStore _playlistSyncScheduleStore = default!;

    [Fact]
    public void TrackStatusIgnoresLoggedOutTargetsWithoutHidingConnectedFailures()
    {
        var status = new PlaylistWatchTrackStatusDto("track", null, "completed", DateTimeOffset.UtcNow,
            null, null, null, null, null, LocalTrackId: 1,
            TargetService: "plex, jellyfin, navidrome", SyncStatus: "pending",
            SyncedTargetServices: "plex, navidrome", MissingTargetServices: "jellyfin");
        var connected = WatchlistApiController.ApplyConnectedTargetStatus(status, ["plex", "navidrome"]);
        Assert.Equal("playlist_synced", connected.SyncStatus);
        Assert.Equal(string.Empty, connected.MissingTargetServices);
        Assert.DoesNotContain("jellyfin", connected.TargetService);
        var missing = WatchlistApiController.ApplyConnectedTargetStatus(status with
        {
            SyncedTargetServices = "plex", MissingTargetServices = "jellyfin, navidrome"
        }, ["plex", "navidrome"]);
        Assert.NotEqual("playlist_synced", missing.SyncStatus);
        Assert.Equal("navidrome", missing.MissingTargetServices);
    }

    [Fact]
    public void TrackStatusPreservesUnmappedAndMappingRetryWhenNoSyncedTargets()
    {
        var unmapped = new PlaylistWatchTrackStatusDto("track", null, "failed", DateTimeOffset.UtcNow,
            null, null, null, null, null, LocalTrackId: null,
            TargetService: "plex", SyncStatus: "unmapped",
            SyncedTargetServices: "", MissingTargetServices: "");
        Assert.Equal("unmapped",
            WatchlistApiController.ApplyConnectedTargetStatus(unmapped, ["plex"]).SyncStatus);

        var mappingRetry = unmapped with { SyncStatus = "mapping_retry" };
        Assert.Equal("mapping_retry",
            WatchlistApiController.ApplyConnectedTargetStatus(mappingRetry, ["plex"]).SyncStatus);
    }

    [Fact]
    public async Task QueuePresentationMeasurement_EmptyEndpointKeepsResponseAndReportsElapsedTime()
    {
        var logger = new PerformanceLogger();
        var controller = CreatePlaylistWatchlistController();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                    .AddSingleton<Microsoft.Extensions.Logging.ILogger<WatchlistApiController>>(logger).BuildServiceProvider()
            }
        };
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None)).Value));
        var summary = Assert.Single(logger.Summaries);
        Assert.Equal("completed", summary["outcome"]);
        Assert.True(Convert.ToInt64(summary["total_elapsed_ms"]) >= 0);
        Assert.False(summary.ContainsKey("queue_tasks_read"));
        Assert.False(summary.ContainsKey("queue_states_read"));
        Assert.False(summary.ContainsKey("claims_read"));
    }

    [Fact]
    public async Task QueuePresentationMeasurement_SeparateQueueDatabaseReportsActualRowsAndPreservesCancellation()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Queue"] = $"Data Source={Path.Combine(_tempRoot, "queue-measurement.db")}" }).Build();
        var queue = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(config,
            NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        var now = DateTimeOffset.UtcNow;
        var item = new DeezSpoTag.Services.Download.Queue.DownloadQueueItem(
            Id: 0, QueueUuid: "measurement-queue", Engine: "test", ArtistName: "Fixture", TrackTitle: "Synthetic",
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
            SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null,
            DurationMs: null, DestinationFolderId: null, QualityRank: null, QueueOrder: null,
            ContentType: "stereo", FinalizationStatus: null, EnrichmentStatus: null, Status: "queued",
            PayloadJson: "{}", Progress: 0, Downloaded: 0, Failed: 0, Error: null, CreatedAt: now, UpdatedAt: now);
        await queue.EnqueueAsync(item, skipDuplicateCheck: true);
        await queue.EnqueueAsync(new DownloadQueueItem(
            Id: 0,
            QueueUuid: "unrelated-completed",
            Engine: "test",
            ArtistName: "Fixture",
            TrackTitle: "Unrelated completed item",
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
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: null,
            ContentType: "stereo",
            FinalizationStatus: "moved",
            EnrichmentStatus: "completed",
            Status: "completed",
            PayloadJson: new string('x', 8192),
            Progress: 100,
            Downloaded: 1,
            Failed: 0,
            Error: null,
            CreatedAt: now,
            UpdatedAt: now), skipDuplicateCheck: true);
        await _repository.AddPlaylistWatchlistAsync("spotify", "measurement-playlist", new PlaylistWatchlistMetadataInput("Synthetic", null, null, null));
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync("spotify", "measurement-playlist", "track", new[] { item.QueueUuid }, null);
        var logger = new PerformanceLogger();
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        using var services = new ServiceCollection().AddSingleton<Microsoft.Extensions.Logging.ILogger<WatchlistApiController>>(logger).BuildServiceProvider();
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services } };
        var response = Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None));
        var playlist = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(response.Value));
        Assert.Equal(1, playlist.QueuedTrackCount);
        Assert.Equal(0, playlist.DownloadingTrackCount);
        var fields = Assert.Single(logger.Summaries);
        Assert.False(fields.ContainsKey("queue_tasks_read"));
        Assert.Equal(1L, fields["queue_states_read"]);
        Assert.Equal(1L, fields["claims_read"]);
        Assert.True(Convert.ToInt64(fields["queue_lookup_ms"]) >= 0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.GetAll(cancellation.Token));
        Assert.Equal("cancelled", logger.Summaries.Last()["outcome"]);
    }

    [Fact]
    public async Task QueuePresentationCounts_UseOnlyActiveClaimedQueueStates()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_tempRoot, "queue-counts.db")}"
            })
            .Build();
        var queue = new DownloadQueueRepository(config, NullLogger<DownloadQueueRepository>.Instance);
        var now = DateTimeOffset.UtcNow;
        foreach (var (uuid, status) in new[]
                 {
                     ("count-queued", "queued"),
                     ("count-running", "running"),
                     ("count-retry-waiting", "retry_waiting"),
                     ("count-completed", "completed")
                 })
        {
            await queue.EnqueueAsync(CreateQueueItem(uuid, status, now), skipDuplicateCheck: true);
        }
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "count-playlist",
            new PlaylistWatchlistMetadataInput("Counts", null, null, 3));
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "count-playlist",
            "track-queued",
            ["count-queued"],
            null);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "count-playlist",
            "track-running",
            ["count-running"],
            null);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "count-playlist",
            "track-retry-waiting",
            ["count-retry-waiting"],
            null);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "count-playlist",
            "track-completed",
            ["count-completed"],
            null);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "count-playlist",
            "track-missing",
            ["count-missing"],
            null);

        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        var result = Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None));
        var playlist = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(result.Value));

        // Queued + retry-waiting + the completed row still owned for enrichment.
        Assert.Equal(3, playlist.QueuedTrackCount);
        Assert.Equal(1, playlist.DownloadingTrackCount);
    }

    [Fact]
    public async Task QueuePresentationMeasurement_CanBeSkippedForLightweightPlaylistLists()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "lightweight-playlist",
            new PlaylistWatchlistMetadataInput("Lightweight", null, null, null));
        var logger = new PerformanceLogger();
        var controller = CreatePlaylistWatchlistController();
        using var services = new ServiceCollection()
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<WatchlistApiController>>(logger)
            .BuildServiceProvider();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services }
        };

        var response = Assert.IsType<OkObjectResult>(await controller.GetAll(
            CancellationToken.None,
            includeQueueCounts: false));

        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(response.Value));
        var fields = Assert.Single(logger.Summaries);
        Assert.False(fields.ContainsKey("claims_read"));
        Assert.False(fields.ContainsKey("queue_states_read"));
        Assert.False(fields.ContainsKey("queue_tasks_read"));
    }

    [Fact]
    public async Task WatchlistRuntime_QueueFailureDegradesWithoutLosingPlaylists()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "degraded-playlist",
            new PlaylistWatchlistMetadataInput("Degraded", null, null, 1));
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify",
            "degraded-playlist",
            "track",
            ["missing-queue"],
            null);
        var controller = CreatePlaylistWatchlistController();

        var result = Assert.IsType<OkObjectResult>(await controller.GetWatchRuntime(CancellationToken.None));
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

        Assert.False(payload.GetProperty("queueStatusAvailable").GetBoolean());
        Assert.Equal(1, payload.GetProperty("playlists").GetArrayLength());
        var degraded = Assert.Single(payload.GetProperty("playlists").EnumerateArray());
        // No readable queue means neither count is trustworthy; both are reported as zero
        // instead of echoing the persisted pending-claim count.
        Assert.Equal(0, degraded.GetProperty("QueuedTrackCount").GetInt32());
        Assert.Equal(0, degraded.GetProperty("DownloadingTrackCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("claims").GetProperty("orphanedPending").ValueKind);
        var connectedTargets = payload.GetProperty("connectedTargets").EnumerateArray().Select(static target => target.GetString()).ToList();
        Assert.Contains("plex", connectedTargets);
        Assert.Contains("jellyfin", connectedTargets);
        Assert.Contains("navidrome", connectedTargets);
    }

    [Fact]
    public async Task WatchRuntime_PresentationCountsOnlyEnabledPlaylists()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "enabled-problems", new PlaylistWatchlistMetadataInput("Enabled", null, null, 3));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "enabled-problems",
                DestinationFolderId: 42,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "enabled-problems",
            [
                new PlaylistWatchMissingTrackUpsert("enabled-1", null, 1, "Enabled 1", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider"),
                new PlaylistWatchMissingTrackUpsert("enabled-2", null, 2, "Enabled 2", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")
            ]);

        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "disabled-problems", new PlaylistWatchlistMetadataInput("Disabled", null, null, 5));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "disabled-problems",
                DestinationFolderId: null,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "disabled-problems",
            [
                new PlaylistWatchMissingTrackUpsert("disabled-1", null, 1, "Disabled 1", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider"),
                new PlaylistWatchMissingTrackUpsert("disabled-2", null, 2, "Disabled 2", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider"),
                new PlaylistWatchMissingTrackUpsert("disabled-3", null, 3, "Disabled 3", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")
            ]);

        var controller = CreatePlaylistWatchlistController();
        var result = Assert.IsType<OkObjectResult>(await controller.GetWatchRuntime(CancellationToken.None));
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

        Assert.Equal(2, payload.GetProperty("presentation").GetProperty("missing").GetInt32());
    }

    [Fact]
    public async Task WatchRuntime_FallsBackToPersistedPlatformsWhenNoLiveProgress()
    {
        const string platformsJson = """[{"Source":"spotify","Label":"Spotify","TotalPlaylists":2,"HeadsChecked":2,"Unchanged":2,"Changed":0,"New":0,"RequiresExpansion":0,"Failed":0,"Completed":2,"Incomplete":0,"HeadPhaseMs":10,"TotalMs":20,"StartedUtc":"2026-12-09T10:09:58+00:00","CompletedUtc":"2026-12-09T10:11:00+00:00","Prepared":0,"Reconciling":0,"Settled":2,"ReconciliationMs":0}]""";
        var completed = DateTimeOffset.UtcNow;
        await _repository.UpdateWatchlistCycleStateAsync(
            "playlist", "completed", completed.AddMinutes(-5), completed, completed.AddHours(6),
            cancellationToken: CancellationToken.None, lastCyclePlatformsJson: platformsJson);

        var controller = CreatePlaylistWatchlistController();
        var result = Assert.IsType<OkObjectResult>(await controller.GetWatchRuntime(CancellationToken.None));
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);

        var platform = Assert.Single(payload.GetProperty("platforms").EnumerateArray());
        Assert.Equal("spotify", platform.GetProperty("source").GetString());
        Assert.Equal(2, platform.GetProperty("totalPlaylists").GetInt32());
        Assert.Equal(2, platform.GetProperty("completed").GetInt32());
    }

    [Fact]
    public async Task QueuePresentationMeasurement_LoggerResolutionFailureCannotBreakEndpoint()
    {
        var controller = CreatePlaylistWatchlistController();
        controller.ControllerContext = new ControllerContext
        { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = new UnavailableDiagnosticServices() } };
        Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None));
    }
    private sealed class UnavailableDiagnosticServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException("Diagnostic logger unavailable.");
    }

    private sealed class PerformanceLogger : Microsoft.Extensions.Logging.ILogger<WatchlistApiController>
    {
        public List<IReadOnlyDictionary<string, object?>> Summaries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (state is IReadOnlyDictionary<string, object?> fields && fields.ContainsKey("outcome")) Summaries.Add(fields);
        }
    }

    public async Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watchlist-api-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        // The visual service gets its own nested data root: a path-escape regression in
        // its delete/write paths can then only reach inside the disposable _tempRoot.
        _visualDataRoot = Path.Join(_tempRoot, "visual-data");
        _configScope = new TestConfigRootScope(_tempRoot);

        var dbPath = Path.Join(_tempRoot, "library.db");
        _dbPath = dbPath;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={dbPath}"
            })
            .Build();

        var dbService = new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        _repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
        _auth = new PlatformAuthService(new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlatformAuthService>.Instance, DataProtectionProvider.Create(new DirectoryInfo(_tempRoot)));
        await _auth.SaveAsync(new PlatformAuthState
        {
            Plex = new PlexAuth { Url = "http://plex.test", Token = "token", MachineIdentifier = "machine" },
            Jellyfin = new JellyfinAuth { Url = "http://jellyfin.test", ApiKey = "key", UserId = "user" },
            Navidrome = new NavidromeAuth { Url = "http://navidrome.test", Username = "user", Password = "password" }
        });
        _sync = new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
        {
            LibraryRepository = _repository, AuthService = _auth,
            LocalIdentityResolver = null!, SpotifyMetadataService = null!, PlexApiClient = null!,
            JellyfinApiClient = null!, NavidromeApiClient = null!, PlaylistVisualService = null!,
            MediaServerRefreshService = null!,
            SharedIdentityResolver = null!, Logger = NullLogger<PlaylistSyncService>.Instance
        });
        _configStore = new LibraryConfigStore(
            _repository,
            NullLogger<LibraryConfigStore>.Instance,
            new StubHostEnvironment(_tempRoot));
        _playlistVisualService = CreateVisualService();
        _playlistSyncScheduleStore = new PlaylistSyncScheduleStore(
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistSyncScheduleStore>.Instance);
    }

    public Task DisposeAsync()
    {
        try
        {
            _configScope?.Dispose();
            if (!string.IsNullOrWhiteSpace(_tempRoot) && Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task PlaylistWatchlist_AddStatusRemove_IsIdempotent_And_Normalized()
    {
        var controller = CreatePlaylistWatchlistController();

        var addResultOne = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "  SPOTIFY ",
                SourceId: "  pl-123  ",
                Name: "Road Mix",
                ImageUrl: null,
                Description: "desc",
                TrackCount: 42),
            CancellationToken.None);
        var addOkOne = Assert.IsType<OkObjectResult>(addResultOne);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(addOkOne.Value)))
        {
            Assert.Equal("spotify", GetStringProperty(doc.RootElement, "source"));
            Assert.Equal("pl-123", GetStringProperty(doc.RootElement, "sourceId"));
            Assert.Equal("Road Mix", GetStringProperty(doc.RootElement, "name"));
        }

        var addResultTwo = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "spotify",
                SourceId: "pl-123",
                Name: "Road Mix Updated",
                ImageUrl: null,
                Description: null,
                TrackCount: null),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(addResultTwo);

        var allResult = await controller.GetAll(CancellationToken.None);
        var allOk = Assert.IsType<OkObjectResult>(allResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(allOk.Value)))
        {
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.Single(doc.RootElement.EnumerateArray());
            var first = doc.RootElement[0];
            Assert.Equal("spotify", GetStringProperty(first, "source"));
            Assert.Equal("pl-123", GetStringProperty(first, "sourceId"));
            Assert.Equal("Road Mix Updated", GetStringProperty(first, "name"));
        }

        var statusResult = await controller.GetStatus("  SpOtIfY  ", "  pl-123 ", CancellationToken.None);
        var statusOk = Assert.IsType<OkObjectResult>(statusResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(statusOk.Value)))
        {
            Assert.True(GetBooleanProperty(doc.RootElement, "watching"));
        }

        var removeResult = await controller.Remove(" SPOTIFY ", " pl-123 ", CancellationToken.None);
        var removeOk = Assert.IsType<OkObjectResult>(removeResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(removeOk.Value)))
        {
            Assert.True(GetBooleanProperty(doc.RootElement, "removed"));
        }
    }

    [Fact]
    public async Task YouTubePlaylistWatchlist_PersistsCanonicalCollectionAndRemovesMonitor()
    {
        var controller = CreatePlaylistWatchlistController();
        const string id = "VLPLabcdefghij";
        const string url = "https://music.youtube.com/playlist?list=PLabcdefghij";
        Assert.IsType<OkObjectResult>(await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "ytmusic", SourceId: "PLabcdefghij", Name: "YouTube Mix",
                ImageUrl: null, Description: null, TrackCount: 3, SourceUrl: url), CancellationToken.None));
        var all = Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None));
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(all.Value)))
        {
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal(id, GetStringProperty(item, "sourceId"));
            Assert.Equal(url, GetStringProperty(item, "sourceUrl"));
        }
        var status = Assert.IsType<OkObjectResult>(await controller.GetStatus("ytmusic", id, CancellationToken.None));
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(status.Value)))
            Assert.True(GetBooleanProperty(doc.RootElement, "watching"));
        Assert.IsType<BadRequestObjectResult>(await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "ytmusic", SourceId: id, Name: "Wrong URL",
                ImageUrl: null, Description: null, TrackCount: 3,
                SourceUrl: "https://music.youtube.com/playlist?list=PLdifferent"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.Remove("ytmusic", id, CancellationToken.None));
        status = Assert.IsType<OkObjectResult>(await controller.GetStatus("ytmusic", id, CancellationToken.None));
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(status.Value)))
            Assert.False(GetBooleanProperty(doc.RootElement, "watching"));
    }

    [Fact]
    public async Task ApplePlaylistWatchlist_PersistsOriginalUrlAndStorefront()
    {
        var controller = CreatePlaylistWatchlistController();
        const string appleUrl =
            "https://music.apple.com/us/playlist/hip-hop-r-b-throwback/pl.674abcd261d04582b58d6388394cd047";

        var result = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "apple",
                SourceId: "pl.674abcd261d04582b58d6388394cd047",
                Name: "Hip-Hop/R&B Throwback",
                ImageUrl: null,
                Description: null,
                TrackCount: 250,
                SourceUrl: appleUrl,
                SourceStorefront: "gb"),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(appleUrl, GetStringProperty(document.RootElement, "sourceUrl"));
        Assert.Equal("us", GetStringProperty(document.RootElement, "sourceStorefront"));
    }

    [Fact]
    public async Task HomeTrendingWatchlist_AddsEachProviderIndependently()
    {
        var controller = CreatePlaylistWatchlistController();
        const string sentinel = "home-trending-songs";

        // Apple still requires its market, but the sentinel itself is accepted and
        // persists no synthesized playlist URL.
        Assert.IsType<BadRequestObjectResult>(await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "apple", SourceId: sentinel, Name: "Trending songs",
                ImageUrl: null, Description: null, TrackCount: 2), CancellationToken.None));
        var appleResult = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "apple", SourceId: sentinel, Name: "Trending songs",
                ImageUrl: null, Description: null, TrackCount: 2,
                SourceStorefront: "ke"), CancellationToken.None);
        var appleOk = Assert.IsType<OkObjectResult>(appleResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(appleOk.Value)))
        {
            Assert.Equal("ke", GetStringProperty(doc.RootElement, "sourceStorefront"));
            Assert.Null(GetStringProperty(doc.RootElement, "sourceUrl"));
        }

        // Audiomack persists the shown chart market (normalized) for the sentinel.
        var audiomackResult = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "audiomack", SourceId: sentinel, Name: "Trending songs",
                ImageUrl: null, Description: null, TrackCount: 2,
                SourceStorefront: "ke"), CancellationToken.None);
        var audiomackOk = Assert.IsType<OkObjectResult>(audiomackResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(audiomackOk.Value)))
        {
            Assert.Equal("KE", GetStringProperty(doc.RootElement, "sourceStorefront"));
            Assert.Null(GetStringProperty(doc.RootElement, "sourceUrl"));
        }

        // YouTube Music and Spotify accept the sentinel as-is.
        Assert.IsType<OkObjectResult>(await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "ytmusic", SourceId: sentinel, Name: "Trending songs",
                ImageUrl: null, Description: null, TrackCount: 2), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "spotify", SourceId: sentinel, Name: "Trending songs",
                ImageUrl: null, Description: null, TrackCount: 2), CancellationToken.None));

        // All four providers coexist independently under the same sentinel id.
        var all = Assert.IsType<OkObjectResult>(await controller.GetAll(CancellationToken.None));
        using var allDoc = JsonDocument.Parse(JsonSerializer.Serialize(all.Value));
        var items = allDoc.RootElement.EnumerateArray().ToList();
        Assert.Equal(4, items.Count);
        Assert.Equal(
            new[] { "apple", "audiomack", "spotify", "ytmusic" },
            items.Select(item => GetStringProperty(item, "source")).OrderBy(source => source, StringComparer.Ordinal).ToArray());
        Assert.All(items, item => Assert.Equal(sentinel, GetStringProperty(item, "sourceId")));
    }

    [Fact]
    public async Task BoomplayPlaylistWatchlist_PersistsPublicUrlWithResolvedNumericId()
    {
        const string publicUrl = "https://www.boomplay.com/playlists/EQFGpOEkQenBdQefk4jpozq2";
        var environment = new StubWebHostEnvironment(_tempRoot);
        var auth = new PlatformAuthService(
            environment,
            NullLogger<PlatformAuthService>.Instance,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Join(_tempRoot, "keys"))));
        await auth.UpdateAsync(state =>
        {
            state.Boomplay = new BoomplayAuth
            {
                Cookie = "sessionID=authenticated",
                UserAgent = "Mozilla/5.0 TestBrowser/1.0",
                SessionValid = true,
                LastStatus = "session_verified"
            };
            return state.Boomplay;
        });
        var metadata = new BoomplayMetadataService(
            new StubHttpClientFactory("<main id=\"playlistsDetails\" data-cid=\"6990547\"></main>"),
            auth,
            NullLogger<BoomplayMetadataService>.Instance);
        var controller = CreatePlaylistWatchlistController(metadata);

        var result = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "boomplay",
                SourceId: "EQFGpOEkQenBdQefk4jpozq2",
                Name: "Bongo Love",
                ImageUrl: null,
                Description: null,
                TrackCount: 25,
                SourceUrl: publicUrl),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal("6990547", GetStringProperty(document.RootElement, "sourceId"));
        Assert.Equal(publicUrl, GetStringProperty(document.RootElement, "sourceUrl"));
    }

    [Fact]
    public async Task TargetSyncDiagnostics_ReportEachConfiguredServerIndependently()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "target-diagnostics",
            new PlaylistWatchlistMetadataInput("Target diagnostics", null, null, 3));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "target-diagnostics",
                DestinationFolderId: 1,
                Service: "plex",
                SyncTargets: ["plex", "jellyfin", "navidrome"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.EnqueueWatchlistPlaylistSyncJobsAsync("spotify", "target-diagnostics", "snapshot-1");
        var claimed = Assert.Single(await _repository.ClaimDueWatchlistSyncJobsAsync(
            1,
            TimeSpan.FromMinutes(1),
            "diagnostic-worker"));
        Assert.Equal("plex", claimed.TargetService);
        Assert.True(await _repository.RetryWatchlistSyncJobAsync(
            claimed.Id,
            "diagnostic-worker",
            1,
            DateTimeOffset.UtcNow.AddMinutes(1),
            "Plex endpoint rejected the request."));

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify",
            "target-diagnostics",
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(3, document.RootElement.GetArrayLength());
        var plex = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "plex");
        var jellyfin = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "jellyfin");
        var navidrome = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "navidrome");
        Assert.Equal("waiting", GetStringProperty(plex, "state"));
        var plexJobs = plex.EnumerateObject()
            .Single(property => string.Equals(property.Name, "jobs", StringComparison.OrdinalIgnoreCase))
            .Value;
        Assert.Equal(
            "Plex endpoint rejected the request.",
            GetStringProperty(plexJobs[0], "lastError"));
        Assert.Equal("waiting", GetStringProperty(jellyfin, "state"));
        Assert.Equal("waiting", GetStringProperty(navidrome, "state"));
        Assert.All(document.RootElement.EnumerateArray(), item =>
            Assert.Equal("disabled", GetStringProperty(item, "artworkStatus")));
    }

    [Fact]
    public async Task GetStatus_ReturnsActiveStoredVisualForMonitoredPlaylist()
    {
        const string playlistId = "active-artwork-status";
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            playlistId,
            new PlaylistWatchlistMetadataInput("Active artwork", "https://images.example/remote.jpg", null, null));
        var visualDir = Path.Join(
            GetVisualDataRoot(),
            "playlist-visuals",
            "spotify",
            playlistId);
        Directory.CreateDirectory(visualDir);
        await File.WriteAllBytesAsync(Path.Join(visualDir, "cover-active.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        Assert.True(_playlistVisualService.SetActiveVisual("spotify", playlistId, "cover-active.jpg"));

        var result = await CreatePlaylistWatchlistController().GetStatus("spotify", playlistId, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.True(GetBooleanProperty(document.RootElement, "watching"));
        Assert.Contains(
            "/api/library/playlists/spotify/active-artwork-status/visual",
            GetStringProperty(document.RootElement, "imageUrl"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetAll_ArtworkStateLookupUsesStoredSourceSpelling()
    {
        const string playlistId = "artwork-alias-source";
        // A legacy row keeps the unaliased source spelling, and artwork rows are written
        // with that same spelling. An alias-normalized lookup ("itunes" -> "apple") would
        // silently miss it.
        await _repository.AddPlaylistWatchlistAsync(
            "itunes", playlistId, new PlaylistWatchlistMetadataInput("Alias", null, null, 1), CancellationToken.None);
        Assert.NotNull(await _playlistVisualService.StoreUploadedVisualAsync(
            "itunes", playlistId, new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None));
        var changedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        await _repository.UpsertPlaylistWatchArtworkStateAsync(
            new PlaylistWatchArtworkStateDto(
                "itunes", playlistId, null, null, null, null, null, "ready", null, null, "rev-alias", changedUtc),
            CancellationToken.None);

        var result = Assert.IsType<OkObjectResult>(
            await CreatePlaylistWatchlistController().GetAll(CancellationToken.None));
        var item = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(result.Value));
        Assert.Equal("itunes", item.Source);
        Assert.Equal(changedUtc, item.ArtworkChangedUtc);
    }

    [Fact]
    public async Task GetAllAndRuntime_PaddedLegacySourceId_StillResolveArtworkState()
    {
        await ExecuteDatabaseSqlAsync("""
            INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', ' padded-art ', 'Padded');
            """);
        Assert.NotNull(await _playlistVisualService.StoreUploadedVisualAsync(
            "spotify", "padded-art", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None));
        var changedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        // The artwork row is written with the trimmed id, as the repository normalizes it.
        await _repository.UpsertPlaylistWatchArtworkStateAsync(
            new PlaylistWatchArtworkStateDto(
                "spotify", "padded-art", null, null, null, null, null, "ready", null, null, "rev-padded", changedUtc),
            CancellationToken.None);

        var result = Assert.IsType<OkObjectResult>(
            await CreatePlaylistWatchlistController().GetAll(CancellationToken.None));
        var item = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchlistDto>>(result.Value));
        Assert.Equal(" padded-art ", item.SourceId);
        Assert.Equal(changedUtc, item.ArtworkChangedUtc);

        var runtime = Assert.IsType<OkObjectResult>(
            await CreatePlaylistWatchlistController().GetWatchRuntime(CancellationToken.None));
        var payload = JsonSerializer.SerializeToElement(runtime.Value);
        var runtimeItem = Assert.Single(payload.GetProperty("playlists").EnumerateArray());
        Assert.Equal(changedUtc, GetPropertyCaseInsensitive(runtimeItem, "artworkChangedUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task TargetSyncDiagnostics_ReportsArtworkOutcomePerTarget()
    {
        const string playlistId = "artwork-outcomes";
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            playlistId,
            new PlaylistWatchlistMetadataInput("Artwork outcomes", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: playlistId,
                DestinationFolderId: 1,
                Service: "plex",
                SyncTargets: ["plex", "jellyfin", "navidrome"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: true,
                ReuseSavedArtwork: false));
        var visualDir = Path.Join(
            GetVisualDataRoot(),
            "playlist-visuals",
            "spotify",
            playlistId);
        Directory.CreateDirectory(visualDir);
        await File.WriteAllBytesAsync(Path.Join(visualDir, "cover-outcome.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 4, 3, 2]);
        Assert.True(_playlistVisualService.SetActiveVisual("spotify", playlistId, "cover-outcome.jpg"));
        var revision = _playlistVisualService.GetTargetArtworkRevision("spotify", playlistId, "plex");
        Assert.False(string.IsNullOrWhiteSpace(revision));
        await _repository.SetPlaylistWatchArtworkTargetStateAsync(
            "spotify", playlistId, "plex", revision, success: true, error: null);
        Assert.NotNull(await _repository.EnqueueWatchlistPlaylistArtworkSyncJobAsync(
            "spotify", playlistId, "jellyfin", revision!));
        await _repository.SetPlaylistWatchArtworkTargetStateAsync(
            "spotify", playlistId, "navidrome", revision, success: false, error: "Navidrome rejected artwork.");

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify",
            playlistId,
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "plex");
        var jellyfin = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "jellyfin");
        var navidrome = document.RootElement.EnumerateArray()
            .Single(item => GetStringProperty(item, "target") == "navidrome");
        Assert.Equal("applied", GetStringProperty(plex, "artworkStatus"));
        Assert.Equal(revision, GetStringProperty(plex, "artworkAppliedRevision"));
        Assert.Equal("pending", GetStringProperty(jellyfin, "artworkStatus"));
        Assert.Equal("failed", GetStringProperty(navidrome, "artworkStatus"));
        Assert.Equal("Navidrome rejected artwork.", GetStringProperty(navidrome, "artworkLastError"));
    }

    [Fact]
    public async Task TargetSyncDiagnostics_MissingMembershipWithoutJobsIsIncompleteNotWaiting()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "bound-but-incomplete",
            new PlaylistWatchlistMetadataInput("Bound but incomplete", null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "bound-but-incomplete",
                DestinationFolderId: 1,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync(
            "spotify", "bound-but-incomplete", "plex", "plex-playlist-1");
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify",
            "bound-but-incomplete",
            [new PlaylistWatchTrackInsert("track-1", "ISRC00000001")]);

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify",
            "bound-but-incomplete",
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = Assert.Single(document.RootElement.EnumerateArray());

        // No sync job exists, so there is no pending work to wait on. The membership is
        // simply incomplete; presenting Waiting here hides the missing producer transition.
        Assert.Equal("incomplete", GetStringProperty(plex, "state"));
    }

    [Fact]
    public async Task TargetSyncDiagnostics_PendingIdentityWorkWithoutSyncJobIsWaiting()
    {
        await SeedBoundIncompletePlaylistAsync("identity-pending", 77);
        for (var index = 2; index <= 5; index++)
        {
            await _repository.AddPlaylistWatchTracksAsync(
                "spotify", "identity-pending",
                [new PlaylistWatchTrackInsert($"track-{index}", $"ISRC0000000{index}")]);
            await _repository.UpdatePlaylistWatchTrackVerificationAsync(
                "spotify", "identity-pending",
                new PlaylistWatchTrackVerification($"track-{index}", 76 + index, "identity_verified"));
        }
        await _repository.EnqueueMediaServerRefreshAsync(
            1, "plex", ["/synthetic/identity-pending.flac"], [77, 78, 79, 80, 81],
            coalescingDelay: TimeSpan.FromSeconds(-1));

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify", "identity-pending", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = Assert.Single(document.RootElement.EnumerateArray());

        Assert.Equal("waiting", GetStringProperty(plex, "state"));
        Assert.Empty(GetPropertyCaseInsensitive(plex, "jobs").EnumerateArray());
    }

    [Fact]
    public async Task TargetSyncDiagnostics_FailedIdentityWorkWithoutSyncJobIsFailed()
    {
        await SeedBoundIncompletePlaylistAsync("identity-failed", 78);
        await _repository.EnqueueMediaServerRefreshAsync(
            1, "plex", ["/synthetic/identity-failed.flac"], [78],
            coalescingDelay: TimeSpan.FromSeconds(-1));
        var claimed = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(1), "identity-test-worker"));
        Assert.True(await _repository.FailMediaServerRefreshAsync(
            claimed.Id, "identity-test-worker", "Synthetic identity import deadline expired."));

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify", "identity-failed", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = Assert.Single(document.RootElement.EnumerateArray());

        Assert.Equal("failed", GetStringProperty(plex, "state"));
        Assert.Empty(GetPropertyCaseInsensitive(plex, "jobs").EnumerateArray());
    }

    [Fact]
    public async Task TargetSyncDiagnostics_VerifiedMembershipWinsOverHistoricalFailedIdentityWork()
    {
        await SeedBoundIncompletePlaylistAsync("identity-verified", 80);
        await _repository.EnqueueMediaServerRefreshAsync(
            1, "plex", ["/synthetic/identity-verified.flac"], [80],
            coalescingDelay: TimeSpan.FromSeconds(-1));
        var claimed = Assert.Single(await _repository.ClaimDueMediaServerRefreshesAsync(
            1, TimeSpan.FromMinutes(1), "identity-test-worker"));
        Assert.True(await _repository.FailMediaServerRefreshAsync(
            claimed.Id, "identity-test-worker", "Historical synthetic failure."));
        await _repository.ReplacePlaylistWatchTargetMembershipAsync(
            "spotify", "identity-verified", "plex", "plex-playlist-1",
            [new PlaylistWatchTargetMembership("track-1", 80, "plex-item-1")]);

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify", "identity-verified", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = Assert.Single(document.RootElement.EnumerateArray());

        Assert.Equal("completed", GetStringProperty(plex, "state"));
    }

    [Fact]
    public async Task TargetSyncDiagnostics_UnrelatedIdentityWorkDoesNotHideMissingMembership()
    {
        await SeedBoundIncompletePlaylistAsync("identity-unrelated", 79);
        await _repository.EnqueueMediaServerRefreshAsync(
            1, "plex", ["/synthetic/unrelated.flac"], [999],
            coalescingDelay: TimeSpan.FromSeconds(-1));

        var result = await CreatePlaylistWatchlistController().GetTargetSyncJobs(
            "spotify", "identity-unrelated", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var plex = Assert.Single(document.RootElement.EnumerateArray());

        Assert.Equal("incomplete", GetStringProperty(plex, "state"));
    }

    [Fact]
    public async Task PlaylistWatchlist_Add_InvalidRequest_ReturnsBadRequest()
    {
        var controller = CreatePlaylistWatchlistController();

        var result = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "",
                SourceId: "",
                Name: "",
                ImageUrl: null,
                Description: null,
                TrackCount: null),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task PlaylistWatchPreferences_Save_DropsLoggedOutServerSelections()
    {
        await _auth.SaveAsync(new PlatformAuthState());
        await PlaylistWatchPreferences_Save_PersistsMultipleSyncTargetsCore(expectConnected: false);
    }

    [Fact]
    public Task PlaylistWatchPreferences_Save_PersistsMultipleSyncTargets()
        => PlaylistWatchPreferences_Save_PersistsMultipleSyncTargetsCore(expectConnected: true);

    private async Task PlaylistWatchPreferences_Save_PersistsMultipleSyncTargetsCore(bool expectConnected)
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-sync-targets", new PlaylistWatchlistMetadataInput("Sync Targets", null, null, 1), CancellationToken.None);
        var controller = CreatePlaylistWatchlistController();
        var result = await controller.SavePreferences(
            new List<WatchlistApiController.PlaylistWatchPreferenceRequest>
            {
                new(
                    Source: "spotify",
                    SourceId: "pl-sync-targets",
                    FolderId: null,
                    AtmosFolderId: null,
                    Service: "plex",
                    SyncTargets: new List<string> { "plex", "navidrome" },
                    PreferredEngine: null,
                    DownloadEngineOrder: null,
                    DownloadVariantMode: null,
                    SyncMode: "mirror",
                    UpdateArtwork: true,
                    ReuseSavedArtwork: false)
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var preference = await _repository.GetPlaylistWatchPreferenceAsync(
            "spotify",
            "pl-sync-targets",
            CancellationToken.None);
        Assert.NotNull(preference);
        Assert.Equal(expectConnected ? "plex" : "none", preference!.Service);
        if (expectConnected)
        {
            Assert.Equal(new[] { "plex", "navidrome" }, preference.SyncTargets);
        }
        else
        {
            Assert.Null(preference.SyncTargets); // The repository stores no selections as NULL.
        }
    }

    [Fact]
    public async Task PlaylistWatchlist_PriorityOrder_RequiresCompleteOrder_WithoutControllerOwnedSchedulerFocus()
    {
        var controller = CreatePlaylistWatchlistController();

        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "pl-one",
            new PlaylistWatchlistMetadataInput("One", null, null, 10),
            CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify",
            "pl-two",
            new PlaylistWatchlistMetadataInput("Two", null, null, 10),
            CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "boomplay",
            "pl-three",
            new PlaylistWatchlistMetadataInput("Three", null, null, 10),
            CancellationToken.None);

        var partialResult = await controller.UpdatePriorityOrder(
            new List<WatchlistApiController.PlaylistWatchlistPriorityRequest>
            {
                new("spotify", "pl-one"),
                new("boomplay", "pl-three")
            },
            CancellationToken.None);
        var partialBadRequest = Assert.IsType<BadRequestObjectResult>(partialResult);
        Assert.Contains("every monitored playlist", Assert.IsType<string>(partialBadRequest.Value), StringComparison.OrdinalIgnoreCase);

        var result = await controller.UpdatePriorityOrder(
            new List<WatchlistApiController.PlaylistWatchlistPriorityRequest>
            {
                new("spotify", "pl-one"),
                new("boomplay", "pl-three"),
                new("spotify", "pl-two")
            },
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(result);

        var playlists = await _repository.GetPlaylistWatchlistAsync(CancellationToken.None);
        Assert.Collection(
            playlists,
            item =>
            {
                Assert.Equal("spotify", item.Source);
                Assert.Equal("pl-one", item.SourceId);
                Assert.Equal(1, item.SyncPriority);
            },
            item =>
            {
                Assert.Equal("boomplay", item.Source);
                Assert.Equal("pl-three", item.SourceId);
                Assert.Equal(2, item.SyncPriority);
            },
            item =>
            {
                Assert.Equal("spotify", item.Source);
                Assert.Equal("pl-two", item.SourceId);
                Assert.Equal(3, item.SyncPriority);
            });

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync("playlist", CancellationToken.None);
        Assert.Null(scheduler);
    }

    [Fact]
    public async Task PlaylistWatchlist_Add_AppliesSavedGlobalRoutingRules()
    {
        var routeFolder = await AddEligibleFolderAsync("Route Folder", "/music/route");
        var controller = CreatePlaylistWatchlistController();

        var applyResult = await controller.ApplyRoutingRulesGlobally(
            "spotify",
            "template-source",
            new List<PlaylistTrackRoutingRule>
            {
                new("genre", "contains", "Reggae", routeFolder.Id, 0)
            },
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(applyResult);

        var addResult = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "spotify",
                SourceId: "37i9dQZEVXcTTTHAwtPLUs",
                Name: "Test Playlist",
                ImageUrl: null,
                Description: null,
                TrackCount: 50),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(addResult);

        var preference = await _repository.GetPlaylistWatchPreferenceAsync(
            "spotify",
            "37i9dQZEVXcTTTHAwtPLUs",
            CancellationToken.None);
        Assert.NotNull(preference);
        var rule = Assert.Single(preference!.RoutingRules!);
        Assert.Equal("genre", rule.ConditionField);
        Assert.Equal("Reggae", rule.ConditionValue);
        Assert.Equal(routeFolder.Id, rule.DestinationFolderId);
    }

    [Fact]
    public async Task PlaylistWatchlist_Add_DoesNotApplyGlobalRoutingRuleForConfiguredDestinationFolder()
    {
        var defaultFolder = await AddEligibleFolderAsync("Default Folder", "/music/default");
        var routeFolder = await AddEligibleFolderAsync("Route Folder", "/music/route");
        var controller = CreatePlaylistWatchlistController();

        var applyResult = await controller.ApplyRoutingRulesGlobally(
            "spotify",
            "template-source",
            new List<PlaylistTrackRoutingRule>
            {
                new("genre", "contains", "Default", defaultFolder.Id, 0),
                new("genre", "contains", "Route", routeFolder.Id, 1)
            },
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(applyResult);

        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "37i9dQZEVXcTTTHAwtPLUs",
                DestinationFolderId: defaultFolder.Id,
                Service: null,
                SyncTargets: null,
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: null,
                UpdateArtwork: true,
                ReuseSavedArtwork: false,
                RoutingRules: null,
                IgnoreRules: null));

        var addResult = await controller.Add(
            new WatchlistApiController.PlaylistWatchlistRequest(
                Source: "spotify",
                SourceId: "37i9dQZEVXcTTTHAwtPLUs",
                Name: "Test Playlist",
                ImageUrl: null,
                Description: null,
                TrackCount: 50),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(addResult);

        var preference = await _repository.GetPlaylistWatchPreferenceAsync(
            "spotify",
            "37i9dQZEVXcTTTHAwtPLUs",
            CancellationToken.None);
        Assert.NotNull(preference);
        var rule = Assert.Single(preference!.RoutingRules!);
        Assert.Equal("Route", rule.ConditionValue);
        Assert.Equal(routeFolder.Id, rule.DestinationFolderId);
    }

    [Fact]
    public async Task ArtistWatchlist_AddStatusRemove_SpotifyContract_Works()
    {
        var controller = CreatePlaylistWatchlistController();

        var addResult = await controller.AddSpotify(
            new WatchlistApiController.SpotifyWatchlistRequest(
                SpotifyId: "  sp-artist-1 ",
                ArtistName: "Artist One",
                DeezerId: null),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(addResult);

        var statusResult = await controller.GetSpotifyStatus("sp-artist-1", CancellationToken.None);
        var statusOk = Assert.IsType<OkObjectResult>(statusResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(statusOk.Value)))
        {
            Assert.True(GetBooleanProperty(doc.RootElement, "watching"));
        }

        var removeResult = await controller.RemoveSpotify(" sp-artist-1 ", CancellationToken.None);
        var removeOk = Assert.IsType<OkObjectResult>(removeResult);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(removeOk.Value)))
        {
            Assert.True(GetBooleanProperty(doc.RootElement, "removed"));
        }

        var statusAfterRemove = await controller.GetSpotifyStatus("sp-artist-1", CancellationToken.None);
        var statusAfterRemoveOk = Assert.IsType<OkObjectResult>(statusAfterRemove);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(statusAfterRemoveOk.Value)))
        {
            Assert.False(GetBooleanProperty(doc.RootElement, "watching"));
        }
    }

    [Fact]
    public async Task ArtistWatchlist_Add_InvalidRequest_ReturnsBadRequest()
    {
        var controller = CreatePlaylistWatchlistController();

        var result = await controller.Add(
            new WatchlistApiController.WatchlistRequest(
                ArtistId: null,
                ArtistName: string.Empty),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    private async Task<FolderDto> AddEligibleFolderAsync(string displayName, string rootPath)
    {
        var profileId = $"{displayName}-profile";
        var environment = new StubWebHostEnvironment(_tempRoot);
        var profileService = new TaggingProfileService(
            environment,
            NullLogger<TaggingProfileService>.Instance);
        var profiles = await profileService.LoadAsync();
        profiles.Add(new DeezSpoTag.Core.Models.Settings.TaggingProfile
        {
            Id = profileId,
            Name = displayName
        });
        await profileService.SaveAsync(profiles);

        var folder = await _repository.AddFolderAsync(
            new LibraryRepository.FolderUpsertInput(
                RootPath: rootPath,
                DisplayName: displayName,
                Enabled: true,
                LibraryName: "Music",
                DesiredQuality: "flac",
                ConvertEnabled: false,
                ConvertFormat: null,
                ConvertBitrate: null,
                AutoTagProfileId: profileId));

        var activated = folder;
        var enabled = await _repository.UpdateFolderAutoTagEnabledAsync(folder.Id, true);
        Assert.NotNull(enabled);
        return enabled!;
    }

    private AutoTagProfileResolutionService CreateProfileResolutionService()
    {
        var environment = new StubWebHostEnvironment(_tempRoot);
        return new AutoTagProfileResolutionService(
            new TaggingProfileService(environment, NullLogger<TaggingProfileService>.Instance),
            new AutoTagDefaultsStore(environment, NullLogger<AutoTagDefaultsStore>.Instance),
            _repository,
            NullLogger<AutoTagProfileResolutionService>.Instance);
    }

    /// <summary>
    /// The environment the visual service runs under: rooted at the nested disposable data
    /// root while the rest of the test keeps using <see cref="_tempRoot"/>.
    /// </summary>
    private IWebHostEnvironment CreateVisualEnvironment()
        => new StubWebHostEnvironment(_tempRoot) { AppDataRoot = _visualDataRoot };

    private string GetVisualDataRoot()
        => AppDataPaths.GetDataRoot(CreateVisualEnvironment());

    private PlaylistVisualService CreateVisualService()
        => new(
            new StubHttpClientFactory(),
            CreateVisualEnvironment(),
            NullLogger<PlaylistVisualService>.Instance);

    /// <summary>
    /// The smallest WatchlistEngine that can serve a cached-candidate read: only the
    /// library repository and a provider-readiness revision are used on that path.
    /// </summary>
    private WatchlistEngine CreateMinimalWatchlistEngine()
        => new(
            _repository,
            new WatchlistEngine.PlaylistWatchPlatformServices
            {
                SpotifyMetadataService = null!,
                SpotifyPathfinderMetadataClient = null!,
                SpotifyArtistService = null!,
                DeezerClient = null!,
                DeezerGatewayService = null!,
                AppleCatalogService = null!,
                BoomplayMetadataService = null!,
                BoomplayWatchlistMappingService = null!,
                LibraryRecommendationService = null!,
                HttpClientFactory = new StubHttpClientFactory(),
                TidalAccessTokenProvider = null!
            },
            new WatchlistEngine.PlaylistWatchRuntimeServices
            {
                PlaylistVisualService = _playlistVisualService,
                WatchlistQueueAdmissionService = new WatchlistQueueAdmissionService(),
                ActivitiesRealtimeService = null!
            },
            new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(
                NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance),
            serviceProvider: null!,
            localIdentityResolver: new PassthroughLocalTrackAmbiguityResolver(),
            logger: NullLogger<WatchlistEngine>.Instance);

    private static async Task<string> GetProviderReadinessRevisionAsync(WatchlistEngine engine, string source)
        => await (Task<string>)typeof(WatchlistEngine)
            .GetMethod("BuildProviderReadinessRevisionAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(engine, [source])!;

    private async Task SeedBoundIncompletePlaylistAsync(string playlistId, long localTrackId)
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", playlistId, new PlaylistWatchlistMetadataInput(playlistId, null, null, 1));
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: playlistId,
                DestinationFolderId: 1,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
        await _repository.UpdatePlaylistWatchTargetPlaylistIdAsync(
            "spotify", playlistId, "plex", "plex-playlist-1");
        await _repository.AddPlaylistWatchTracksAsync(
            "spotify", playlistId,
            [new PlaylistWatchTrackInsert("track-1", "ISRC00000001")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            "spotify", playlistId,
            new PlaylistWatchTrackVerification("track-1", localTrackId, "identity_verified"));
    }

    private static DownloadQueueItem CreateQueueItem(string queueUuid, string status, DateTimeOffset now)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: "test",
            ArtistName: "Fixture",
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
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: null,
            ContentType: "stereo",
            FinalizationStatus: null,
            EnrichmentStatus: null,
            Status: status,
            PayloadJson: "{}",
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: now,
            UpdatedAt: now);

    [Fact]
    public async Task ArtistWatchlist_Add_RejectsArtistIdThatDoesNotExistInTheLibrary()
    {
        var controller = CreatePlaylistWatchlistController();

        var result = await controller.Add(
            new WatchlistApiController.WatchlistRequest(987654321, "Ghost Artist"),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await _repository.GetWatchlistAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ArtistWatchlist_AddApple_ReusesVerifiedSourceMappingAndWritesProviderIds()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO artist (id, name) VALUES (5150, 'Verified Artist');";
        await command.ExecuteNonQueryAsync();
        await _repository.UpsertArtistSourceIdAsync(
            5150, "deezer", "515151", CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().AddApple(
            new WatchlistApiController.AppleWatchlistRequest("apple-verified", "Verified Artist", null, "515151"),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(await _repository.GetWatchlistAsync(CancellationToken.None));
        Assert.Equal(5150, entry.ArtistId);
        Assert.Equal(
            "apple-verified",
            await _repository.GetArtistSourceIdAsync(5150, "apple", CancellationToken.None));
    }

    [Fact]
    public async Task ArtistWatchlist_AddSpotify_NumericDeezerIdWithoutMapping_DoesNotBecomeArtistPrimaryKey()
    {
        var result = await CreatePlaylistWatchlistController().AddSpotify(
            new WatchlistApiController.SpotifyWatchlistRequest("sp-numeric", "Numeric Artist", "777777"),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(await _repository.GetWatchlistAsync(CancellationToken.None));
        Assert.NotEqual(777777, entry.ArtistId);
        Assert.True(entry.ArtistId < 0);
        Assert.Null(await _repository.GetArtistSourceIdAsync(777777, "spotify", CancellationToken.None));
    }

    [Fact]
    public async Task ArtistWatchlist_AddApple_NumericDeezerIdWithoutMapping_DoesNotBecomeArtistPrimaryKey()
    {
        var result = await CreatePlaylistWatchlistController().AddApple(
            new WatchlistApiController.AppleWatchlistRequest("apple-numeric", "Numeric Artist", null, "888888"),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(await _repository.GetWatchlistAsync(CancellationToken.None));
        Assert.NotEqual(888888, entry.ArtistId);
        Assert.True(entry.ArtistId < 0);
        Assert.Null(await _repository.GetArtistSourceIdAsync(888888, "apple", CancellationToken.None));
    }

    [Fact]
    public async Task ArtistWatchlist_AddDeezer_NumericIdWithoutVerifiedMapping_UsesSyntheticId()
    {
        var result = await CreatePlaylistWatchlistController().AddDeezer(
            new WatchlistApiController.DeezerWatchlistRequest("999999", "Numeric Artist", null),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var entry = Assert.Single(await _repository.GetWatchlistAsync(CancellationToken.None));
        Assert.NotEqual(999999, entry.ArtistId);
        Assert.True(entry.ArtistId < 0);
        Assert.Null(await _repository.GetArtistSourceIdAsync(999999, "deezer", CancellationToken.None));
    }

    [Fact]
    public void PatchValue_JsonDistinguishesAbsentFromExplicitNull()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var omitted = JsonSerializer.Deserialize<WatchlistApiController.PlaylistWatchPreferenceRequest>(
            """{"source":"spotify","sourceId":"pl","service":"plex","syncTargets":["plex"],"updateArtwork":true,"reuseSavedArtwork":false}""",
            options)!;
        Assert.False(omitted.FolderId.IsSpecified);
        Assert.False(omitted.AtmosFolderId.IsSpecified);
        Assert.False(omitted.PreferredEngine.IsSpecified);

        var explicitNull = JsonSerializer.Deserialize<WatchlistApiController.PlaylistWatchPreferenceRequest>(
            """{"source":"spotify","sourceId":"pl","folderId":null,"preferredEngine":null,"service":"plex","syncTargets":["plex"],"updateArtwork":true,"reuseSavedArtwork":false}""",
            options)!;
        Assert.True(explicitNull.FolderId.IsSpecified);
        Assert.Null(explicitNull.FolderId.Value);
        Assert.True(explicitNull.PreferredEngine.IsSpecified);
        Assert.Null(explicitNull.PreferredEngine.Value);

        // Re-serializing an absent patch field must keep it absent instead of writing null,
        // which would turn a partial save into an explicit clear.
        using var omittedRoundTrip = JsonDocument.Parse(JsonSerializer.Serialize(omitted, options));
        Assert.False(omittedRoundTrip.RootElement.TryGetProperty("folderId", out _));
        Assert.False(omittedRoundTrip.RootElement.TryGetProperty("atmosFolderId", out _));
        Assert.False(omittedRoundTrip.RootElement.TryGetProperty("preferredEngine", out _));
        using var nullRoundTrip = JsonDocument.Parse(JsonSerializer.Serialize(explicitNull, options));
        Assert.Equal(JsonValueKind.Null, nullRoundTrip.RootElement.GetProperty("folderId").ValueKind);
        Assert.Equal(JsonValueKind.Null, nullRoundTrip.RootElement.GetProperty("preferredEngine").ValueKind);
    }

    [Fact]
    public void PatchValue_NullAssignmentFromCodeMeansUnspecified()
    {
        PatchValue<long?> fromNull = null;
        Assert.False(fromNull.IsSpecified);

        PatchValue<long?> fromValue = 5;
        Assert.True(fromValue.IsSpecified);
        Assert.Equal(5, fromValue.Value);
    }

    [Fact]
    public async Task ArtistPreferences_PartialSave_PreservesFolderAtmosAndEngine()
    {
        await _repository.AddWatchlistAsync(4245, "Patch Artist", "artist-patch", null, CancellationToken.None);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4245,
                DestinationFolderId: 7,
                DestinationFolderOverride: true,
                AlbumGroups: ["album"],
                TopSongsEnabled: true,
                LatestReleasesOnly: false,
                PreferredEngine: "qobuz",
                DownloadEngineOrder: null,
                RoutingRules: null,
                AtmosDestinationFolderId: 8,
                AtmosDestinationFolderOverride: true,
                DownloadVariantMode: "dual_quality",
                TopSongsSyncMode: "append",
                DownloadDiscographyEnabled: false,
                IgnoreRules: null),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            4245,
            new WatchlistApiController.ArtistWatchlistPreferenceRequest(
                DestinationFolderId: null,
                DestinationFolderOverride: null,
                WatchedArtistAlbumGroup: null,
                WatchArtistTopSongsEnabled: null,
                WatchArtistLatestReleasesOnly: null,
                PreferredEngine: null,
                DownloadEngineOrder: null,
                RoutingRules: null,
                AtmosDestinationFolderId: null,
                AtmosDestinationFolderOverride: null,
                DownloadVariantMode: null,
                TopSongsSyncMode: null,
                DownloadDiscographyEnabled: null,
                BlockRules: null),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(CancellationToken.None), item => item.ArtistId == 4245);
        Assert.Equal(7, stored.DestinationFolderId);
        Assert.Equal(8, stored.AtmosDestinationFolderId);
        Assert.Equal("qobuz", stored.PreferredEngine);
        Assert.Equal("dual_quality", stored.DownloadVariantMode);
        Assert.Equal("append", stored.TopSongsSyncMode);
    }

    [Fact]
    public async Task ArtistPreferences_EmptyAlbumGroupsWithStoredTopSongs_SavesWithoutSpuriousBadRequest()
    {
        await _repository.AddWatchlistAsync(4248, "Top Songs Artist", "artist-top-songs", null, CancellationToken.None);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4248, null, null, ["album"], TopSongsEnabled: true, null, null, null, null, null, null, null, null, null, null),
            CancellationToken.None);

        // Album groups are explicitly emptied while TopSongs is omitted: the row keeps
        // TopSongs=true, so the save is valid and must not be rejected as "no options".
        var result = await CreatePlaylistWatchlistController().SavePreferences(
            4248,
            EmptyArtistPreference() with { WatchedArtistAlbumGroup = Array.Empty<string>() },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4248);
        Assert.Empty(stored.WatchedAlbumGroups!);
        Assert.True(stored.TopSongsEnabled);
    }

    [Fact]
    public async Task ArtistPreferences_CustomEngineOrder_IsValidatedAndPersistedEnabled()
    {
        await _repository.AddWatchlistAsync(4253, "Custom Artist", "artist-custom-order", null, CancellationToken.None);
        var order = DownloadEngineOrderSettings.CreateDefault();
        Assert.False(order.Enabled);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            4253,
            EmptyArtistPreference() with
            {
                PreferredEngine = "custom",
                DownloadEngineOrder = order
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4253);
        Assert.Equal("custom", stored.PreferredEngine);
        Assert.NotNull(stored.DownloadEngineOrder);
        Assert.True(stored.DownloadEngineOrder!.Enabled);
        Assert.False(order.Enabled, "The request order must not be mutated.");
    }

    [Fact]
    public async Task ArtistPreferences_OrderOnlyPartialSave_UsesStoredCustomEngine()
    {
        const long artistId = 4254;
        await _repository.AddWatchlistAsync(artistId, "Stored Custom", "artist-stored-custom", null, CancellationToken.None);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                artistId,
                DestinationFolderId: null,
                DestinationFolderOverride: null,
                AlbumGroups: null,
                TopSongsEnabled: null,
                LatestReleasesOnly: null,
                PreferredEngine: "custom",
                DownloadEngineOrder: null,
                RoutingRules: null,
                AtmosDestinationFolderId: null,
                AtmosDestinationFolderOverride: null,
                DownloadVariantMode: null,
                TopSongsSyncMode: null,
                DownloadDiscographyEnabled: null,
                IgnoreRules: null),
            CancellationToken.None);

        // The request omits PreferredEngine: the stored row is already Custom, so the order
        // must be accepted and persisted instead of being judged against the request's null.
        var result = await CreatePlaylistWatchlistController().SavePreferences(
            artistId,
            EmptyArtistPreference() with { DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault() },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == artistId);
        Assert.Equal("custom", stored.PreferredEngine);
        Assert.NotNull(stored.DownloadEngineOrder);
        Assert.True(stored.DownloadEngineOrder!.Enabled);
    }

    [Fact]
    public async Task PlaylistPreferences_PartialSave_PreservesFolderAtmosAndEngine()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-patch", new PlaylistWatchlistMetadataInput("Patch", null, null, 1), CancellationToken.None);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "pl-patch",
                DestinationFolderId: 7,
                Service: "plex",
                SyncTargets: ["plex"],
                PreferredEngine: "qobuz",
                DownloadEngineOrder: null,
                DownloadVariantMode: "dual_quality",
                SyncMode: "mirror",
                UpdateArtwork: true,
                ReuseSavedArtwork: false,
                AtmosDestinationFolderId: 8),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            new List<WatchlistApiController.PlaylistWatchPreferenceRequest>
            {
                new(
                    Source: "spotify",
                    SourceId: "pl-patch",
                    FolderId: null,
                    AtmosFolderId: null,
                    Service: null,
                    SyncTargets: null,
                    PreferredEngine: null,
                    DownloadEngineOrder: null,
                    DownloadVariantMode: null,
                    SyncMode: "append",
                    UpdateArtwork: null,
                    ReuseSavedArtwork: null)
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-patch", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(7, stored!.DestinationFolderId);
        Assert.Equal(8, stored.AtmosDestinationFolderId);
        Assert.Equal("qobuz", stored.PreferredEngine);
        Assert.Equal("dual_quality", stored.DownloadVariantMode);
        Assert.Equal("append", stored.SyncMode);
    }

    [Fact]
    public async Task PlaylistPreferences_CaseDifferentRequest_SavesUnderMonitoredSpelling()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "Pl-Mixed-Case", new PlaylistWatchlistMetadataInput("Mixed", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            new List<WatchlistApiController.PlaylistWatchPreferenceRequest>
            {
                new(
                    Source: " SPOTIFY ",
                    SourceId: " pl-mixed-case ",
                    FolderId: null,
                    AtmosFolderId: null,
                    Service: "plex",
                    SyncTargets: ["plex"],
                    PreferredEngine: null,
                    DownloadEngineOrder: null,
                    DownloadVariantMode: null,
                    SyncMode: "append",
                    UpdateArtwork: null,
                    ReuseSavedArtwork: null)
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        // The monitored row's spelling is the key the coordinator reads, so the save must
        // land there rather than on a second row named after the request.
        var stored = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "Pl-Mixed-Case", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal("append", stored!.SyncMode);
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-mixed-case", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_LeavingCustom_ClearsStoredOrder()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-leave-custom", new PlaylistWatchlistMetadataInput("Leave Custom", null, null, 1), CancellationToken.None);

        var custom = await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-leave-custom", preferredEngine: "custom", downloadEngineOrder: DownloadEngineOrderSettings.CreateDefault())],
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(custom);
        Assert.NotNull((await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-leave-custom", CancellationToken.None))?.DownloadEngineOrder);

        var switched = await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-leave-custom", preferredEngine: "qobuz")],
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(switched);
        var stored = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-leave-custom", CancellationToken.None);
        Assert.Equal("qobuz", stored!.PreferredEngine);
        Assert.Null(stored.DownloadEngineOrder);
    }

    [Fact]
    public async Task PlaylistPreferences_CustomEngineOrder_IsPersistedEnabled()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-custom-order", new PlaylistWatchlistMetadataInput("Custom Order", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-custom-order", preferredEngine: "custom", downloadEngineOrder: DownloadEngineOrderSettings.CreateDefault())],
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-custom-order", CancellationToken.None);
        Assert.NotNull(stored?.DownloadEngineOrder);
        Assert.True(stored!.DownloadEngineOrder!.Enabled);
        Assert.NotEmpty(stored.DownloadEngineOrder.Engines);
    }

    [Fact]
    public async Task PlaylistPreferences_Validation_DoesNotMutateRequestOrder()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-order-mutation", new PlaylistWatchlistMetadataInput("No Mutation", null, null, 1), CancellationToken.None);
        var order = DownloadEngineOrderSettings.CreateDefault();
        Assert.False(order.Enabled);
        var request = PlaylistPreferenceFor("pl-order-mutation", preferredEngine: "custom", downloadEngineOrder: order);

        Assert.IsType<OkObjectResult>(await CreatePlaylistWatchlistController().SavePreferences([request], CancellationToken.None));

        Assert.False(order.Enabled, "Validation must not flip the caller's request object to enabled.");
    }

    [Fact]
    public async Task PlaylistPreferences_InvalidEngine_ReturnsBadRequestAndPersistsNothing()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-invalid-engine", new PlaylistWatchlistMetadataInput("Engine", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            new List<WatchlistApiController.PlaylistWatchPreferenceRequest>
            {
                new(
                    Source: "spotify",
                    SourceId: "pl-invalid-engine",
                    FolderId: null,
                    AtmosFolderId: null,
                    Service: "plex",
                    SyncTargets: ["plex"],
                    PreferredEngine: "definitely-not-an-engine",
                    DownloadEngineOrder: null,
                    DownloadVariantMode: null,
                    SyncMode: null,
                    UpdateArtwork: null,
                    ReuseSavedArtwork: null)
            },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-invalid-engine", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_UnknownModeValues_AreRejectedWithoutWriting()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-unknown-mode", new PlaylistWatchlistMetadataInput("Unknown mode", null, null, 1), CancellationToken.None);

        // A typo must not be normalized to null and silently clear the stored choice.
        Assert.IsType<BadRequestObjectResult>(await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-unknown-mode") with { SyncMode = "bogus" }], CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-unknown-mode") with { DownloadVariantMode = "bogus" }], CancellationToken.None));

        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-unknown-mode", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_BatchWithInvalidItem_PersistsNoItems()
    {
        var result = await CreatePlaylistWatchlistController().SavePreferences(
            new List<WatchlistApiController.PlaylistWatchPreferenceRequest>
            {
                new(
                    Source: "spotify", SourceId: "batch-first", FolderId: null, AtmosFolderId: null,
                    Service: "plex", SyncTargets: ["plex"], PreferredEngine: null, DownloadEngineOrder: null,
                    DownloadVariantMode: null, SyncMode: null, UpdateArtwork: null, ReuseSavedArtwork: null),
                new(
                    Source: "spotify", SourceId: "batch-second", FolderId: 987654, AtmosFolderId: null,
                    Service: "plex", SyncTargets: ["plex"], PreferredEngine: null, DownloadEngineOrder: null,
                    DownloadVariantMode: null, SyncMode: null, UpdateArtwork: null, ReuseSavedArtwork: null)
            },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-first", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_UnmonitoredPlaylist_ReturnsBadRequestWithoutWriting()
    {
        var result = await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-not-monitored")],
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("not monitored", Assert.IsType<string>(badRequest.Value), StringComparison.OrdinalIgnoreCase);
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-not-monitored", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_MidBatchFailure_RollsBackWholeBatch()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "batch-rollback-first", new PlaylistWatchlistMetadataInput("First", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "batch-rollback-failing", new PlaylistWatchlistMetadataInput("Failing", null, null, 1), CancellationToken.None);
        await ExecuteDatabaseSqlAsync("""
            CREATE TRIGGER fail_second_preference
            BEFORE INSERT ON playlist_watch_preferences
            WHEN NEW.source_id = 'batch-rollback-failing'
            BEGIN
                SELECT RAISE(ABORT, 'forced mid-batch failure');
            END;
            """);

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            CreatePlaylistWatchlistController().SavePreferences(
                [PlaylistPreferenceFor("batch-rollback-first"), PlaylistPreferenceFor("batch-rollback-failing")],
                CancellationToken.None));

        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-rollback-first", CancellationToken.None));
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "batch-rollback-failing", CancellationToken.None));
    }

    [Fact]
    public async Task PlaylistPreferences_ExplicitNulls_ClearStoredValues()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-explicit-clear", new PlaylistWatchlistMetadataInput("Clear", null, null, 1), CancellationToken.None);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "pl-explicit-clear", 7, "plex", ["plex"], "qobuz", null, "dual_quality",
                "mirror", true, false, AtmosDestinationFolderId: 8), CancellationToken.None);

        var request = JsonSerializer.Deserialize<WatchlistApiController.PlaylistWatchPreferenceRequest>(
            """{"source":"spotify","sourceId":"pl-explicit-clear","folderId":null,"atmosFolderId":null,"preferredEngine":null,"downloadVariantMode":null,"syncMode":null}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var result = await CreatePlaylistWatchlistController().SavePreferences([request], CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-explicit-clear", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Null(stored!.DestinationFolderId);
        Assert.Null(stored.AtmosDestinationFolderId);
        Assert.Null(stored.PreferredEngine);
        Assert.Null(stored.DownloadVariantMode);
        Assert.Null(stored.SyncMode);
    }

    [Fact]
    public async Task PlaylistPreferences_OrderWithoutCustomEngine_IsRejectedWithoutWriting()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-order-no-custom", new PlaylistWatchlistMetadataInput("Order", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            [PlaylistPreferenceFor("pl-order-no-custom", preferredEngine: "qobuz", downloadEngineOrder: DownloadEngineOrderSettings.CreateDefault())],
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await _repository.GetPlaylistWatchPreferenceAsync("spotify", "pl-order-no-custom", CancellationToken.None));
    }

    [Fact]
    public async Task ArtistPreferences_PartialSave_PreservesRulesOverridesAndReflectsStoredState()
    {
        await _repository.AddWatchlistAsync(4249, "Partial Artist", "artist-partial-ecc", null, CancellationToken.None);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4249, 7, true, ["album"], true, false, "qobuz", null,
                [new PlaylistTrackRoutingRule("artist", "equals", "Radiohead", 7, 0)],
                8, true, "dual_quality", "append", true,
                [new PlaylistTrackBlockRule("title", "contains", "Intro", 0)]),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            4249, EmptyArtistPreference(), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4249);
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
        Assert.Single(stored.RoutingRules!);
        Assert.Single(stored.IgnoreRules!);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        // The response reports what is stored, not the request's omitted nulls.
        Assert.Equal(7, GetPropertyCaseInsensitive(doc.RootElement, "destinationFolderId").GetInt64());
        Assert.Equal(8, GetPropertyCaseInsensitive(doc.RootElement, "atmosDestinationFolderId").GetInt64());
        Assert.Equal("qobuz", GetPropertyCaseInsensitive(doc.RootElement, "preferredEngine").GetString());
        Assert.Equal("append", GetPropertyCaseInsensitive(doc.RootElement, "topSongsSyncMode").GetString());
        Assert.Equal(JsonValueKind.Array, GetPropertyCaseInsensitive(doc.RootElement, "routingRules").ValueKind);
    }

    [Fact]
    public async Task ArtistPreferences_ExplicitNulls_ClearStoredValues()
    {
        await _repository.AddWatchlistAsync(4251, "Clear Artist", "artist-clear-ecc", null, CancellationToken.None);
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                4251, 7, true, ["album"], true, true, "qobuz", null,
                [new PlaylistTrackRoutingRule("artist", "equals", "Radiohead", 7, 0)],
                8, true, "dual_quality", "append", true,
                [new PlaylistTrackBlockRule("title", "contains", "Intro", 0)]),
            CancellationToken.None);

        var request = JsonSerializer.Deserialize<WatchlistApiController.ArtistWatchlistPreferenceRequest>(
            """
            {"destinationFolderId":null,"destinationFolderOverride":null,"watchedArtistAlbumGroup":null,
             "watchArtistTopSongsEnabled":null,"watchArtistLatestReleasesOnly":null,"preferredEngine":null,
             "routingRules":null,"atmosDestinationFolderId":null,"atmosDestinationFolderOverride":null,
             "downloadVariantMode":null,"topSongsSyncMode":null,"downloadDiscographyEnabled":null,"blockRules":null}
            """,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var result = await CreatePlaylistWatchlistController().SavePreferences(4251, request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4251);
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
    public async Task ArtistPreferences_InvalidEngine_ReturnsBadRequestAndKeepsStoredEngineAndOrder()
    {
        const long artistId = 4255;
        await _repository.AddWatchlistAsync(artistId, "Invalid Engine Artist", "artist-invalid-engine", null, CancellationToken.None);
        var seededOrder = DownloadEngineOrderSettings.CreateDefault();
        seededOrder.Enabled = true;
        await _repository.UpdateWatchlistPreferencesAsync(
            new LibraryRepository.ArtistWatchPreferenceUpdateInput(
                artistId, null, null, null, null, null, "qobuz", seededOrder,
                null, null, null, null, null, null, null),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().SavePreferences(
            artistId,
            EmptyArtistPreference() with { PreferredEngine = "definitely-not-an-engine" },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.IsType<BadRequestObjectResult>(await CreatePlaylistWatchlistController().SavePreferences(
            artistId,
            EmptyArtistPreference() with { DownloadVariantMode = "bogus" },
            CancellationToken.None));
        // The rejections must not have written anything: both the engine and the order
        // that were already stored are still there.
        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == artistId);
        Assert.Equal("qobuz", stored.PreferredEngine);
        Assert.NotNull(stored.DownloadEngineOrder);
        Assert.Equal(
            seededOrder.Engines.Select(static engine => engine.Engine),
            stored.DownloadEngineOrder!.Engines.Select(static engine => engine.Engine));
    }

    [Fact]
    public async Task ArtistPreferences_OrderWithoutCustomEngine_IsRejectedWithoutWriting()
    {
        await _repository.AddWatchlistAsync(4252, "Order Artist", "artist-order-ecc", null, CancellationToken.None);

        foreach (var request in new[]
                 {
                     EmptyArtistPreference() with
                     {
                         PreferredEngine = "qobuz",
                         DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
                     },
                     EmptyArtistPreference() with
                     {
                         DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault()
                     }
                 })
        {
            var result = await CreatePlaylistWatchlistController().SavePreferences(4252, request, CancellationToken.None);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        var stored = Assert.Single(await _repository.GetWatchlistAsync(), item => item.ArtistId == 4252);
        Assert.Null(stored.PreferredEngine);
        Assert.Null(stored.DownloadEngineOrder);
    }

    [Fact]
    public async Task PlaylistPriorityOrder_CaseCollidingIds_ReturnBadRequestInsteadOfServerError()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "dup-id", new PlaylistWatchlistMetadataInput("Lower", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "DUP-ID", new PlaylistWatchlistMetadataInput("Upper", null, null, 1), CancellationToken.None);
        var before = (await _repository.GetPlaylistWatchlistAsync(CancellationToken.None))
            .ToDictionary(item => item.SourceId, item => item.SyncPriority, StringComparer.Ordinal);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            [new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "dup-id"),
             new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "DUP-ID")],
            CancellationToken.None);

        // The rows already collide case-insensitively, so this must be refused by the
        // duplicate-key check itself, not by the later count/duplicate validation.
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("differ only by case", Assert.IsType<string>(badRequest.Value), StringComparison.OrdinalIgnoreCase);
        // Nothing was reordered.
        var after = (await _repository.GetPlaylistWatchlistAsync(CancellationToken.None))
            .ToDictionary(item => item.SourceId, item => item.SyncPriority, StringComparer.Ordinal);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task TriggerOne_MatchesStoredPlaylistIdCaseInsensitively()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "Pl-Case-Stored", new PlaylistWatchlistMetadataInput("Case", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().TriggerOne(
            " SPOTIFY ", " pl-case-stored ", CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task SelectVisual_TraversalFileName_IsRejectedWithoutWritingActiveMarker()
    {
        await _playlistVisualService.StoreUploadedVisualAsync(
            "spotify", "visual-traversal-write", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None);
        var before = _playlistVisualService.GetStoredVisual("spotify", "visual-traversal-write");
        Assert.NotNull(before);

        var result = await CreatePlaylistWatchlistController().SelectVisual(
            "spotify",
            "visual-traversal-write",
            new WatchlistApiController.PlaylistVisualSelectRequest("../outside.png"),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        var after = _playlistVisualService.GetStoredVisual("spotify", "visual-traversal-write");
        Assert.Equal(before!.FilePath, after!.FilePath);
        Assert.False(_playlistVisualService.SetActiveVisual("spotify", "visual-traversal-write", "../outside.png"));
    }

    [Fact]
    public async Task GetVisual_TraversalActiveMarker_DoesNotServeFileOutsideVisualFolder()
    {
        const string source = "spotify";
        const string sourceId = "visual-traversal-read";
        var visualDir = Path.Join(
            GetVisualDataRoot(),
            "playlist-visuals",
            source,
            sourceId);
        Directory.CreateDirectory(visualDir);
        var outsidePath = Path.Join(_tempRoot, "outside.png");
        await File.WriteAllBytesAsync(outsidePath, new byte[] { 9, 9, 9 });
        // The marker must name the existing outside file relative to the real visual
        // directory; a hard-coded "../outside.png" would point at a non-existent file and
        // the denial would be proven only by the file being absent.
        var relativeOutside = Path.GetRelativePath(visualDir, outsidePath);
        Assert.True(relativeOutside.StartsWith("..", StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Join(visualDir, "active.txt"), relativeOutside);

        Assert.Null(_playlistVisualService.GetStoredVisual(source, sourceId));
        Assert.IsType<NotFoundResult>(CreatePlaylistWatchlistController().GetVisual(source, sourceId));
    }

    /// <summary>
    /// The directory two ".." segments reach from the visuals root. It is the parent of the
    /// nested data root, which is the disposable test root itself.
    /// </summary>
    private string GetVisualEscapeTarget()
    {
        var escapeTarget = Path.GetFullPath(Path.Join(GetVisualDataRoot(), "playlist-visuals", "..", ".."));
        Assert.Equal(Path.GetFullPath(_tempRoot), escapeTarget);
        return escapeTarget;
    }

    [Fact]
    public async Task DeleteStoredVisuals_DotSegments_CannotEscapeTheVisualsRoot()
    {
        var dataRoot = GetVisualDataRoot();
        var escapeTarget = GetVisualEscapeTarget();
        var sentinelAtEscapeTarget = Path.Join(escapeTarget, "escape-temp-sentinel.txt");
        Directory.CreateDirectory(dataRoot);
        await File.WriteAllTextAsync(sentinelAtEscapeTarget, "keep");

        _playlistVisualService.DeleteStoredVisuals("..", "..");
        _playlistVisualService.DeleteStoredVisuals(".", ".");
        _playlistVisualService.DeleteStoredVisuals("../..", "....");

        // The service is rooted at the nested data root, so a fully regressed containment
        // check can only reach the disposable test root - never the system temp parent.
        Assert.True(File.Exists(sentinelAtEscapeTarget), "Deletion escaped above the playlist visuals root.");
        Assert.True(Directory.Exists(dataRoot));
    }

    [Fact]
    public async Task DotSegmentSource_CannotReadOrWriteOutsideTheVisualsRoot()
    {
        // The real escape target of two ".." segments, so a broken containment check is
        // caught by an actual read/write there rather than by an unrelated empty directory.
        var escapeTarget = GetVisualEscapeTarget();
        var outsidePath = Path.Join(escapeTarget, "dot-segment-outside.jpg");
        await File.WriteAllBytesAsync(outsidePath, new byte[] { 7, 7, 7 });
        // The marker names the existing outside file: if ".." survived as a segment the
        // read below would resolve this file instead of returning null.
        await File.WriteAllTextAsync(Path.Join(escapeTarget, "active.txt"), Path.GetFileName(outsidePath));

        Assert.Null(_playlistVisualService.GetStoredVisual("..", ".."));

        var stored = await _playlistVisualService.StoreUploadedVisualAsync(
            "..", "..", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Empty(Directory.EnumerateFiles(escapeTarget, "cover-*", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task StoredVisual_DeleteInvalidatesListing_SoDifferentCasingRecreatesANewDirectory()
    {
        // Warm a positive listing of the source directory that contains "warm-id".
        await _playlistVisualService.StoreUploadedVisualAsync(
            "apple", "warm-id", new byte[] { 1 }, "image/png", CancellationToken.None);
        Assert.Null(_playlistVisualService.GetStoredVisual("apple", "other-id"));

        _playlistVisualService.DeleteStoredVisuals("apple", "warm-id");
        await _playlistVisualService.StoreUploadedVisualAsync(
            "apple", "Warm-Id", new byte[] { 2 }, "image/png", CancellationToken.None);

        var resolved = _playlistVisualService.GetStoredVisual("apple", "Warm-Id");
        Assert.NotNull(resolved);
        var sourceDirectory = Path.Join(GetVisualDataRoot(), "playlist-visuals", "apple");
        // A stale listing would match the deleted lower-case entry and resurrect it; the
        // read must land in the newly created directory instead.
        var expectedDirectory = Path.Join(sourceDirectory, "Warm-Id");
        Assert.True(
            resolved!.FilePath.StartsWith(expectedDirectory, StringComparison.Ordinal),
            $"Expected a visual under '{expectedDirectory}' but got '{resolved.FilePath}'.");
        Assert.False(Directory.Exists(Path.Join(sourceDirectory, "warm-id")));
    }

    [Fact]
    public async Task InvalidSegments_DoNotCollideWithARealPlaylistNamedLikeTheReservedPath()
    {
        // "__invalid__" is a legitimate playlist name; the reserved path must use a shape
        // the segment sanitizer can never produce.
        const string reservedName = "__invalid__";
        await _playlistVisualService.StoreUploadedVisualAsync(
            reservedName, reservedName, new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None);
        Assert.NotNull(_playlistVisualService.GetStoredVisual(reservedName, reservedName));

        Assert.Null(_playlistVisualService.GetStoredVisual("..", ".."));
        _playlistVisualService.DeleteStoredVisuals("..", "..");

        // Neither the read nor the delete above may touch the real playlist's artwork.
        Assert.NotNull(_playlistVisualService.GetStoredVisual(reservedName, reservedName));
    }

    [Fact]
    public async Task StoredVisual_AllDotSegments_AreReplacedInsteadOfAddressed()
    {
        // Windows strips trailing dots/spaces, so these would collapse to "." or "".
        var stored = await _playlistVisualService.StoreUploadedVisualAsync(
            "...", ". .", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None);

        Assert.NotNull(stored);
        var visualsRoot = Path.Join(GetVisualDataRoot(), "playlist-visuals");
        var sourceDir = Assert.Single(Directory.EnumerateDirectories(visualsRoot));
        Assert.Equal("___", Path.GetFileName(sourceDir));
        var idDir = Assert.Single(Directory.EnumerateDirectories(sourceDir));
        Assert.Equal("___", Path.GetFileName(idDir));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(visualsRoot),
            directory => Path.GetFileName(directory).Trim(' ', '.').Length == 0);
    }

    [Fact]
    public async Task DeleteStoredVisuals_MissingDirectory_StillInvalidatesCachedListing()
    {
        await _playlistVisualService.StoreUploadedVisualAsync(
            "apple", "warm", new byte[] { 1 }, "image/png", CancellationToken.None);
        Assert.Null(_playlistVisualService.GetStoredVisual("banana", "target")); // caches [apple]
        Directory.Delete(Path.Join(GetVisualDataRoot(), "playlist-visuals", "apple"), recursive: true);

        // The directory is already gone, so the delete has nothing to remove - but the
        // cached listing still names it and must not survive.
        _playlistVisualService.DeleteStoredVisuals("apple", "warm");

        await _playlistVisualService.StoreUploadedVisualAsync(
            "APPLE", "target", new byte[] { 2 }, "image/png", CancellationToken.None);
        var resolved = _playlistVisualService.GetStoredVisual("APPLE", "target");
        Assert.NotNull(resolved);
        Assert.StartsWith(
            Path.Join(GetVisualDataRoot(), "playlist-visuals", "APPLE"),
            resolved!.FilePath,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoredVisual_StaleListingFromAnotherWriter_IsRefreshedInsteadOfTrusted()
    {
        // Two instances over the same root emulate two processes: the writer's
        // invalidation cannot reach the reader's in-memory listing cache.
        var reader = CreateVisualService();
        var writer = CreateVisualService();
        await writer.StoreUploadedVisualAsync(
            "spotify", "warm", new byte[] { 1 }, "image/png", CancellationToken.None);
        Assert.Null(reader.GetStoredVisual("apple", "target")); // caches the pre-create listing

        await writer.StoreUploadedVisualAsync(
            "apple", "target", new byte[] { 2 }, "image/png", CancellationToken.None);

        // Trusting the cached negative would hide the new directory; a miss is re-checked
        // against the filesystem instead.
        Assert.NotNull(reader.GetStoredVisual("APPLE", "target"));
    }

    [Fact]
    public async Task StoredVisual_SourceCasing_ResolvesSameArtwork()
    {
        await _playlistVisualService.StoreUploadedVisualAsync(
            "spotify", "visual-case-source", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None);
        var lower = _playlistVisualService.GetStoredVisual("spotify", "visual-case-source");
        Assert.NotNull(lower);

        var upper = _playlistVisualService.GetStoredVisual("SPOTIFY", "visual-case-source");

        Assert.NotNull(upper);
        Assert.Equal(lower!.FilePath, upper!.FilePath);
        Assert.True(_playlistVisualService.SetActiveVisual("Spotify", "visual-case-source", Path.GetFileName(upper.FilePath)));
    }

    [Fact]
    public async Task PlaylistRuntimeReset_ActiveCoordinatorItem_ReturnsConflictWithoutWritingState()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-reset-race", new PlaylistWatchlistMetadataInput("Reset Race", null, null, 5), CancellationToken.None);
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                Source: "spotify",
                SourceId: "pl-reset-race",
                SnapshotId: "snapshot-before-reset",
                TrackCount: 5,
                BatchNextOffset: null,
                BatchProcessingSnapshotId: null,
                LastCheckedUtc: DateTimeOffset.UtcNow),
            CancellationToken.None);
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "spotify",
                "pl-reset-race",
                DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().ResetPlaylistRuntime(
            "spotify", "pl-reset-race", CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "pl-reset-race", CancellationToken.None);
        Assert.Equal("snapshot-before-reset", state?.SnapshotId);
    }

    [Fact]
    public async Task ResetAndSkip_ActiveCoordinatorItem_ReturnsConflictWithoutWritingState()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-skip-race", new PlaylistWatchlistMetadataInput("Skip Race", null, null, 5), CancellationToken.None);
        await _repository.UpsertPlaylistWatchStateAsync(
            new LibraryRepository.PlaylistWatchStateUpsertInput(
                Source: "spotify",
                SourceId: "pl-skip-race",
                SnapshotId: "snapshot-before-skip",
                TrackCount: 5,
                BatchNextOffset: null,
                BatchProcessingSnapshotId: null,
                LastCheckedUtc: DateTimeOffset.UtcNow),
            CancellationToken.None);
        await _repository.UpsertWatchlistSchedulerStateAsync(
            new LibraryRepository.WatchlistSchedulerStateUpsertInput(
                "playlist",
                "spotify",
                "pl-skip-race",
                DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow),
            CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().ResetPlaylistAndSkip(
            "spotify", "pl-skip-race", CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
        var state = await _repository.GetPlaylistWatchStateAsync("spotify", "pl-skip-race", CancellationToken.None);
        Assert.Equal("snapshot-before-skip", state?.SnapshotId);
    }

    [Fact]
    public async Task SyncSchedule_UnmonitoredPlaylist_ReturnsNotFoundWithoutWriting()
    {
        var result = await CreatePlaylistWatchlistController(scheduleStore: _playlistSyncScheduleStore).SetSyncSchedule(
            new PlaylistSyncScheduleRequest
            {
                Source = "spotify",
                SourcePlaylistId = "schedule-orphan",
                Cadence = "Manual"
            },
            CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Null(await _playlistSyncScheduleStore.GetAsync("spotify", "schedule-orphan", CancellationToken.None));
    }

    [Fact]
    public async Task SyncSchedule_MonitoredPlaylist_IsSavedUnderNormalizedKey()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "schedule-monitored", new PlaylistWatchlistMetadataInput("Scheduled", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController(scheduleStore: _playlistSyncScheduleStore).SetSyncSchedule(
            new PlaylistSyncScheduleRequest
            {
                Source = " SPOTIFY ",
                SourcePlaylistId = " schedule-monitored ",
                Cadence = "Manual"
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(await _playlistSyncScheduleStore.GetAsync("spotify", "schedule-monitored", CancellationToken.None));
    }

    [Fact]
    public async Task SyncSchedule_StoredPlaylistIdDifferentCase_IsAccepted()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "Pl-Case-Stored", new PlaylistWatchlistMetadataInput("Scheduled Case", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController(scheduleStore: _playlistSyncScheduleStore).SetSyncSchedule(
            new PlaylistSyncScheduleRequest
            {
                Source = "spotify",
                SourcePlaylistId = "pl-case-stored",
                Cadence = "Manual"
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        // The schedule is keyed by the monitored row's spelling, not the request's: the
        // scheduler's watched check reads that key and would not recognize the entry
        // otherwise.
        var entry = await _playlistSyncScheduleStore.GetAsync("spotify", "Pl-Case-Stored", CancellationToken.None);
        Assert.NotNull(entry);
        Assert.Equal("Pl-Case-Stored", entry!.SourcePlaylistId);
        Assert.Equal("spotify", entry.SourceService);
    }

    [Fact]
    public async Task SyncSchedule_PaddedLegacyPlaylistId_IsAccepted()
    {
        await ExecuteDatabaseSqlAsync("""
            INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', ' padded-schedule ', 'Padded');
            """);

        var result = await CreatePlaylistWatchlistController(scheduleStore: _playlistSyncScheduleStore).SetSyncSchedule(
            new PlaylistSyncScheduleRequest
            {
                Source = "spotify",
                SourcePlaylistId = "padded-schedule",
                Cadence = "Manual"
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task GetTrackCandidates_MixedCaseRequest_ReadsCacheAndLedgerUnderStoredSpelling()
    {
        const string storedSource = "Spotify";
        const string storedId = "Pl-Mixed-Ledger";
        // Legacy row: stored with its original spelling instead of the normalized one.
        await ExecuteDatabaseSqlAsync(
            $"INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('{storedSource}', '{storedId}', 'Mixed');");

        var engine = CreateMinimalWatchlistEngine();
        var candidates = new[]
        {
            new PlaylistTrackCandidate(
                "track-1", "ISRC-MIXED-1", "Song", "Artist", "Album", null, 180000, false, Array.Empty<string>())
        };
        await _repository.UpsertPlaylistTrackCandidateCacheAsync(
            storedSource,
            storedId,
            "snapshot-mixed",
            JsonSerializer.Serialize(candidates),
            PlaylistCandidateContract.CurrentCacheSchemaVersion,
            PlaylistCandidateContract.BuildIdentityRevision(storedSource, candidates),
            await GetProviderReadinessRevisionAsync(engine, storedSource),
            isComplete: true,
            cancellationToken: CancellationToken.None,
            sourceItemsObserved: candidates.Length);

        await _repository.AddPlaylistWatchTracksAsync(
            storedSource, storedId, [new PlaylistWatchTrackInsert("track-1", "ISRC-MIXED-1")]);
        await _repository.UpdatePlaylistWatchTrackVerificationAsync(
            storedSource, storedId, new PlaylistWatchTrackVerification("track-1", 42, "identity_verified"));
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            storedSource, storedId, [new PlaylistWatchIgnoreInsert("track-1", "ISRC-MIXED-1")], CancellationToken.None);

        var queue = new DownloadQueueRepository(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_tempRoot, "queue-mixed.db")}"
            }).Build(),
            NullLogger<DownloadQueueRepository>.Instance);
        await queue.EnqueueAsync(CreateQueueItem("queue-mixed", "running", DateTimeOffset.UtcNow), skipDuplicateCheck: true);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            storedSource, storedId, "track-1", ["queue-mixed"], 42);

        var controller = CreatePlaylistWatchlistController(
            queueRepository: queue,
            reconciler: new PlaylistWatchReconciler(engine));
        var result = Assert.IsType<OkObjectResult>(
            await controller.GetTrackCandidates("SPOTIFY", "pl-mixed-ledger", CancellationToken.None));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("track-1", GetStringProperty(item, "trackSourceId"));
        // Ignored, verified and claimed rows were all written under the stored spelling;
        // reading them with the request's casing would lose every one of these fields.
        Assert.Equal("blocked", GetStringProperty(item, "locationStatus"));
        Assert.Equal("running", GetStringProperty(item, "watchStatus"));
        Assert.True(GetBooleanProperty(item, "inLocalLibrary"));
    }

    [Fact]
    public async Task AddIgnore_MakesMembershipIneligible_IncludingAnExistingMissingEntry()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-ineligible");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-ignore", new PlaylistWatchlistMetadataInput("Ignored Mix", null, null, 1), CancellationToken.None);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "pl-ignore",
            [new PlaylistWatchMissingTrackUpsert("ignored-1", null, 6, "Ignored Song", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")]);
        Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(CancellationToken.None));

        var response = Assert.IsType<OkObjectResult>(await controller.AddIgnore(
            "SPOTIFY", "pl-ignore",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("ignored-1", "ISRC-IGNORE-1"),
            CancellationToken.None));

        var ignored = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync("spotify", "pl-ignore", CancellationToken.None);
        Assert.Contains("ignored-1", ignored);
        // The missing ledger entry exists, yet the ignored membership is no longer due.
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(CancellationToken.None));
        var statuses = await _repository.GetPlaylistWatchTrackStatusesAsync("spotify", "pl-ignore", CancellationToken.None);
        Assert.Equal("blocked", Assert.Single(statuses.Where(item => item.TrackSourceId == "ignored-1")).Status);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response.Value));
        Assert.Equal(1, document.RootElement.GetProperty("added").GetInt32());
    }

    [Fact]
    public async Task AddIgnore_RepeatedRequestsRemainIdempotent()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-idempotent");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-ignore", new PlaylistWatchlistMetadataInput("Ignored Mix", null, null, 1), CancellationToken.None);

        await controller.AddIgnore("SPOTIFY", "pl-ignore",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("ignored-1", null), CancellationToken.None);
        await controller.AddIgnore("spotify", "PL-IGNORE",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("ignored-1", null), CancellationToken.None);

        var ignored = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync("spotify", "pl-ignore", CancellationToken.None);
        Assert.Single(ignored);
        Assert.Equal("ignored-1", ignored.Single());
    }

    [Fact]
    public async Task AddIgnore_OnASharedMissingRecord_LeavesUnrelatedMembershipEligible()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-shared");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-a", new PlaylistWatchlistMetadataInput("Playlist A", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-b", new PlaylistWatchlistMetadataInput("Playlist B", null, null, 2), CancellationToken.None);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "pl-b",
            [new PlaylistWatchMissingTrackUpsert("shared-1", null, 3, "Shared Song", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")]);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "pl-a",
            [new PlaylistWatchMissingTrackUpsert("shared-1", null, 4, "Shared Song", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")]);

        await controller.AddIgnore("spotify", "pl-a",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("shared-1", null), CancellationToken.None);

        // Playlist A's membership is ignored; the shared record still serves B.
        var due = await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(CancellationToken.None);
        var row = Assert.Single(due);
        Assert.Equal("shared-1", row.TrackSourceId);
        var ignoredA = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync("spotify", "pl-a", CancellationToken.None);
        Assert.Contains("shared-1", ignoredA);
        var ignoredB = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync("spotify", "pl-b", CancellationToken.None);
        Assert.DoesNotContain("shared-1", ignoredB);
    }

    [Fact]
    public async Task RemoveIgnore_RestoresAdmissionEligibility_AndTriggersReconciliation()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-restore");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-restore", new PlaylistWatchlistMetadataInput("Restore Mix", null, null, 1), CancellationToken.None);
        await _repository.UpsertPlaylistWatchMissingTracksAsync(
            "spotify", "pl-restore",
            [new PlaylistWatchMissingTrackUpsert("restore-1", null, 2, "Restore Song", "Artist", "Album", 180000, null, null, "matched", "snapshot", "candidate", "provider")]);
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            "spotify", "pl-restore", [new PlaylistWatchIgnoreInsert("restore-1", null)], CancellationToken.None);
        Assert.Empty(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(CancellationToken.None));

        var first = Assert.IsType<OkObjectResult>(await controller.RemoveIgnore(
            "SPOTIFY", "pl-restore", "restore-1", CancellationToken.None));
        var second = Assert.IsType<OkObjectResult>(await controller.RemoveIgnore(
            "spotify", "pl-restore", "restore-1", CancellationToken.None));

        using var firstDocument = JsonDocument.Parse(JsonSerializer.Serialize(first.Value));
        using var secondDocument = JsonDocument.Parse(JsonSerializer.Serialize(second.Value));
        Assert.True(firstDocument.RootElement.GetProperty("removed").GetBoolean());
        Assert.False(secondDocument.RootElement.GetProperty("removed").GetBoolean());
        var ignored = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync("spotify", "pl-restore", CancellationToken.None);
        Assert.DoesNotContain("restore-1", ignored);
        Assert.Single(await _repository.GetDuePlaylistWatchMissingTracksInPriorityOrderAsync(CancellationToken.None));

        var source = File.ReadAllText(ResolvePlaylistControllerSourcePath());
        var remove = ExtractMethodBody(source, "public async Task<IActionResult> RemoveIgnore(");
        Assert.Contains("TriggerPlaylistOnceAsync", remove, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddIgnore_SoleOwnerClaim_CancelsQueuedWorkThroughTheExistingPath()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-cancel");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue, queueApp: CreateTestQueueApp(queue));
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-cancel", new PlaylistWatchlistMetadataInput("Cancel Mix", null, null, 1), CancellationToken.None);
        await queue.EnqueueAsync(CreateQueueItem("queue-cancel", "queued", DateTimeOffset.UtcNow), skipDuplicateCheck: true);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "pl-cancel", "cancel-1", ["queue-cancel"], 7, CancellationToken.None);

        await controller.AddIgnore("spotify", "pl-cancel",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("cancel-1", null), CancellationToken.None);

        var cancelled = Assert.IsType<DownloadQueueItem>(await queue.GetByUuidAsync("queue-cancel"));
        Assert.Equal("canceled", cancelled.Status);
        var claims = await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-cancel", cancellationToken: CancellationToken.None);
        Assert.Equal("cancelled", Assert.Single(claims).Status);
    }

    [Fact]
    public async Task AddIgnore_SharedOwnerClaim_PreservesWorkForTheOtherOwner()
    {
        var queue = await CreateTestQueueRepositoryAsync("ignore-shared-work");
        var controller = CreatePlaylistWatchlistController(queueRepository: queue);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-keep", new PlaylistWatchlistMetadataInput("Keep Mix", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-drop", new PlaylistWatchlistMetadataInput("Drop Mix", null, null, 2), CancellationToken.None);
        await queue.EnqueueAsync(CreateQueueItem("queue-shared", "queued", DateTimeOffset.UtcNow), skipDuplicateCheck: true);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "pl-keep", "shared-9", ["queue-shared"], 7, CancellationToken.None);
        await _repository.UpsertPlaylistWatchDownloadClaimsAsync(
            "spotify", "pl-drop", "shared-9", ["queue-shared"], 7, CancellationToken.None);

        await controller.AddIgnore("spotify", "pl-drop",
            new WatchlistApiController.PlaylistWatchIgnoreRequest("shared-9", null), CancellationToken.None);

        // The kept owner's claim and its queued file survive the ignored membership.
        var queued = Assert.IsType<DownloadQueueItem>(await queue.GetByUuidAsync("queue-shared"));
        Assert.Equal("queued", queued.Status);
        var claims = await _repository.GetPlaylistWatchDownloadClaimsAsync("queue-shared", cancellationToken: CancellationToken.None);
        Assert.Equal(2, claims.Count);
        Assert.Equal("cancelled", claims.Single(item => item.SourceId == "pl-drop").Status);
        Assert.Equal("pending", claims.Single(item => item.SourceId == "pl-keep").Status);
    }

    private async Task<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository> CreateTestQueueRepositoryAsync(string name)
    {
        var queue = new DeezSpoTag.Services.Download.Queue.DownloadQueueRepository(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(_tempRoot, $"queue-{name}.db")}"
            }).Build(),
            NullLogger<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>.Instance);
        return queue;
    }

    [Fact]
    public async Task PlaylistPriorityOrder_TrimsAndMatchesStoredIdentifiers()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-priority-a", new PlaylistWatchlistMetadataInput("A", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-priority-b", new PlaylistWatchlistMetadataInput("B", null, null, 1), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            new List<WatchlistApiController.PlaylistWatchlistPriorityRequest>
            {
                new(" SPOTIFY ", " pl-priority-b "),
                new("spotify", "pl-priority-a")
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var items = await _repository.GetPlaylistWatchlistAsync(CancellationToken.None);
        Assert.Equal(1, items.Single(item => item.SourceId == "pl-priority-b").SyncPriority);
        Assert.Equal(2, items.Single(item => item.SourceId == "pl-priority-a").SyncPriority);
    }

    [Fact]
    public async Task PlaylistPriorityOrder_LegacyStoredSourceSpelling_IsUpdated()
    {
        // A legacy row keeps its original spelling; the reorder request uses the
        // normalized one. The update must match it instead of silently doing nothing.
        await ExecuteDatabaseSqlAsync("""
            INSERT INTO playlist_watchlist (source, source_id, name, sync_priority)
            VALUES ('Spotify', 'legacy-priority', 'Legacy', 9);
            """);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            [new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "legacy-priority")],
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetPlaylistWatchlistAsync(CancellationToken.None));
        Assert.Equal("Spotify", stored.Source);
        Assert.Equal(1, stored.SyncPriority);
    }

    [Fact]
    public async Task PlaylistPriorityOrder_LegacyWhitespaceStoredId_IsMatched()
    {
        await ExecuteDatabaseSqlAsync("""
            INSERT INTO playlist_watchlist (source, source_id, name, sync_priority)
            VALUES ('spotify', ' padded-id ', 'Padded', 9);
            """);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            [new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "padded-id")],
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        var stored = Assert.Single(await _repository.GetPlaylistWatchlistAsync(CancellationToken.None));
        Assert.Equal(" padded-id ", stored.SourceId);
        Assert.Equal(1, stored.SyncPriority);
    }

    [Fact]
    public async Task PlaylistPriorityOrder_UpdateMatchingNothing_DoesNotReturnOk()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "priority-noop", new PlaylistWatchlistMetadataInput("Noop", null, null, 1), CancellationToken.None);
        // Simulate a concurrent change: the row the controller just read can no longer be
        // updated by the time the update statement runs.
        await ExecuteDatabaseSqlAsync("""
            CREATE TRIGGER ignore_priority_update
            BEFORE UPDATE OF sync_priority ON playlist_watchlist
            WHEN NEW.source_id = 'priority-noop'
            BEGIN
                SELECT RAISE(IGNORE);
            END;
            """);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            [new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "priority-noop")],
            CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task PlaylistPriorityOrder_PartialUpdate_RollsBackAndReturnsConflict()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "priority-ignored", new PlaylistWatchlistMetadataInput("Ignored", null, null, 1), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "priority-applied", new PlaylistWatchlistMetadataInput("Applied", null, null, 1), CancellationToken.None);
        await ExecuteDatabaseSqlAsync("""
            CREATE TRIGGER ignore_priority_update
            BEFORE UPDATE OF sync_priority ON playlist_watchlist
            WHEN NEW.source_id = 'priority-ignored'
            BEGIN
                SELECT RAISE(IGNORE);
            END;
            """);
        var before = (await _repository.GetPlaylistWatchlistAsync(CancellationToken.None))
            .ToDictionary(item => item.SourceId, item => item.SyncPriority);

        var result = await CreatePlaylistWatchlistController().UpdatePriorityOrder(
            [
                new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "priority-ignored"),
                new WatchlistApiController.PlaylistWatchlistPriorityRequest("spotify", "priority-applied")
            ],
            CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
        // The row that did update was rolled back together with the ignored one; a
        // committed partial reorder would change its stored priority.
        var after = (await _repository.GetPlaylistWatchlistAsync(CancellationToken.None))
            .ToDictionary(item => item.SourceId, item => item.SyncPriority);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task RoutingAndIgnoreRules_WhitespaceSourceId_ReturnBadRequestInsteadOfServerError()
    {
        var controller = CreatePlaylistWatchlistController();

        // The preference write refuses an empty key; the endpoints must translate that
        // into a client error rather than letting the ArgumentException become a 500.
        Assert.IsType<BadRequestObjectResult>(
            await controller.SaveRoutingRules("spotify", "   ", [], CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(
            await controller.SaveIgnoreRules("spotify", "   ", [], CancellationToken.None));
    }

    [Fact]
    public async Task GetPreferences_HidesInternalRoutingTemplateAndOrphanedPreferences()
    {
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "global", "__playlist_routing_rules_template__", null, null, null, null, null, null, null,
                true, false), CancellationToken.None);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "orphan-preference", null, null, null, null, null, null, null,
                true, false), CancellationToken.None);
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "monitored-preference", new PlaylistWatchlistMetadataInput("Monitored", null, null, 1), CancellationToken.None);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "monitored-preference", null, null, null, null, null, null, null,
                true, false), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().GetPreferences(CancellationToken.None);

        var items = Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchPreferenceDto>>(
            Assert.IsType<OkObjectResult>(result).Value);
        var item = Assert.Single(items);
        Assert.Equal("monitored-preference", item.SourceId);
    }

    [Fact]
    public async Task GetPreferences_PaddedLegacyWatchlistId_StillListsItsPreference()
    {
        await ExecuteDatabaseSqlAsync("""
            INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', ' padded-pref ', 'Padded');
            """);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                "spotify", "padded-pref", null, null, null, null, null, null, null, true, false), CancellationToken.None);

        var result = await CreatePlaylistWatchlistController().GetPreferences(CancellationToken.None);

        // Preferences store a trimmed id; the padded watchlist row must not hide its own
        // preference as orphaned.
        var item = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<PlaylistWatchPreferenceDto>>(
            Assert.IsType<OkObjectResult>(result).Value));
        Assert.Equal("padded-pref", item.SourceId);
    }

    [Fact]
    public async Task GetWatchRuntime_DoesNotMutateCircuitStateOnGet()
    {
        await _repository.AddPlaylistWatchlistAsync(
            "spotify", "pl-runtime-readonly", new PlaylistWatchlistMetadataInput("Runtime", null, null, 1), CancellationToken.None);
        await _repository.UpsertWatchlistTargetCircuitStateAsync(
            new LibraryRepository.WatchlistTargetCircuitStateUpsertInput(
                TargetService: "plex",
                IsOpen: true,
                OpenUntilUtc: DateTimeOffset.UtcNow.AddMinutes(-5),
                Reason: "expired but should be closed by the worker, not a GET",
                FailureCount: 2),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(await CreatePlaylistWatchlistController().GetWatchRuntime(CancellationToken.None));

        var circuit = await _repository.GetWatchlistTargetCircuitStateAsync("plex", CancellationToken.None);
        Assert.NotNull(circuit);
        Assert.True(circuit!.IsOpen);
    }

    [Fact]
    public async Task GetVisual_AuthorizedContent_IsNotPubliclyCacheable()
    {
        Assert.NotNull(await _playlistVisualService.StoreUploadedVisualAsync(
            "spotify", "visual-cache", new byte[] { 1, 2, 3 }, "image/png", CancellationToken.None));
        var controller = CreatePlaylistWatchlistController();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
        };

        Assert.IsType<PhysicalFileResult>(controller.GetVisual("spotify", "visual-cache"));

        var cacheControl = controller.Response.Headers.CacheControl.ToString();
        Assert.StartsWith("private", cacheControl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("public", cacheControl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SelectVisual_UnconfiguredLibraryDatabase_Returns503()
    {
        // The resolver always supplies a fallback path, so the repository is constructed
        // through the test seam with an explicitly empty connection string to exercise the
        // endpoint's defensive not-configured branch.
        var unconfigured = new LibraryRepository(
            new ConfigurationBuilder().Build(),
            NullLogger<LibraryRepository>.Instance,
            connectionString: string.Empty);
        var controller = CreatePlaylistWatchlistController(repository: unconfigured);

        var result = await controller.SelectVisual(
            "spotify",
            "visual-unconfigured",
            new WatchlistApiController.PlaylistVisualSelectRequest("cover.png"),
            CancellationToken.None);

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, status.StatusCode);
    }

    [Fact]
    public async Task WatchlistHistory_InvalidQueryDate_ReturnsBadRequest()
    {
        var result = await CreatePlaylistWatchlistController().GetHistory(
            limit: null,
            offset: null,
            sinceId: null,
            source: null,
            sourceId: null,
            status: null,
            fromUtc: "not-a-real-date",
            toUtc: null,
            playlist: null,
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void OwnedController_ScopesWatchlistReadsAndUsesRequestCancellation()
    {
        var source = File.ReadAllText(ResolvePlaylistControllerSourcePath());

        var sync = ExtractMethodBody(source, "public async Task<IActionResult> Sync(");
        var compactSync = string.Join(' ', sync.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("ReconcilePlaylistAsync( item, cancellationToken,", compactSync, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken.None", sync, StringComparison.Ordinal);

        var candidates = ExtractMethodBody(source, "public async Task<IActionResult> GetTrackCandidates(");
        Assert.DoesNotContain("GetTasksAsync", candidates, StringComparison.Ordinal);
        // The monitored row keeps its stored spelling, so the exact lookup alone would
        // treat a case-different id as unmonitored.
        Assert.Contains("FindWatchlistItemAsync", candidates, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistWatchlistEntryAsync", candidates, StringComparison.Ordinal);
        // The cache and ledger reads go through the resolved stored spelling rather than
        // the request's casing (falling back to the normalized request for unmonitored rows).
        Assert.Contains("var lookupSource = playlist?.Source ?? normalizedSource;", candidates, StringComparison.Ordinal);
        Assert.Contains("var lookupSourceId = playlist?.SourceId ?? normalizedSourceId;", candidates, StringComparison.Ordinal);
        var compactCandidates = string.Join(' ', candidates.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("GetCachedPlaylistTrackCandidatesAsync( lookupSource, lookupSourceId", compactCandidates, StringComparison.Ordinal);
        Assert.Contains("GetPlaylistWatchTrackStatusesAsync(lookupSource, lookupSourceId", candidates, StringComparison.Ordinal);
        Assert.Contains("GetPlaylistWatchIgnoredTrackIdsAsync(lookupSource, lookupSourceId", candidates, StringComparison.Ordinal);
        Assert.Contains("GetPlaylistWatchDownloadClaimsForPlaylistAsync(lookupSource, lookupSourceId", candidates, StringComparison.Ordinal);

        var schedule = ExtractMethodBody(source, "public async Task<IActionResult> SetSyncSchedule(");
        Assert.Contains("FindWatchlistItemAsync", schedule, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPlaylistWatchlistedAsync", schedule, StringComparison.Ordinal);

        var find = ExtractMethodBody(source, "private async Task<PlaylistWatchlistDto?> FindWatchlistItemAsync(");
        Assert.Contains("GetPlaylistWatchlistEntryAsync", find, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistWatchlistAsync", find, StringComparison.Ordinal);
    }

    [Fact]
    public void GetAll_ReusesBatchArtworkStateLookup()
    {
        var source = File.ReadAllText(ResolvePlaylistControllerSourcePath());
        var getAll = ExtractMethodBody(source, "private async Task<IActionResult> GetAllMeasuredCore(");

        // The list endpoint must use the batch lookup, not one query per playlist.
        Assert.Contains("GetPlaylistWatchArtworkStatesAsync", getAll, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistWatchArtworkStateAsync(", getAll, StringComparison.Ordinal);
        Assert.DoesNotContain("HydratePlaylistVisualAsync", getAll, StringComparison.Ordinal);
    }

    private static string ResolvePlaylistControllerSourcePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !Directory.Exists(Path.Join(directory.FullName, "DeezSpoTag.Web", "Controllers")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Join(
            directory!.FullName,
            "DeezSpoTag.Web",
            "Controllers",
            "Api",
            "LibraryPlaylistWatchlistApiController.cs");
    }

    private static string ExtractMethodBody(string source, string signature)
    {
        var signatureIndex = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(signatureIndex >= 0, $"Method not found: {signature}");
        var bodyStart = source.IndexOf('{', signatureIndex);
        var expressionStart = source.IndexOf("=>", signatureIndex, StringComparison.Ordinal);
        if (expressionStart >= 0 && (bodyStart < 0 || expressionStart < bodyStart))
        {
            var end = source.IndexOf(';', expressionStart);
            Assert.True(end > expressionStart, $"Expression body not terminated: {signature}");
            return source[expressionStart..(end + 1)];
        }

        Assert.True(bodyStart >= 0, $"Method body not found: {signature}");
        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[bodyStart..(index + 1)];
                }
            }
        }

        throw new InvalidOperationException($"Unbalanced method body: {signature}");
    }

    private WatchlistApiController CreatePlaylistWatchlistController(
        BoomplayMetadataService? boomplayMetadataService = null,
        DeezSpoTag.Services.Download.Queue.DownloadQueueRepository? queueRepository = null,
        LibraryRepository? repository = null,
        PlaylistSyncScheduleStore? scheduleStore = null,
        PlaylistWatchReconciler? reconciler = null,
        DeezSpoTag.Services.Download.Shared.DeezSpoTagApp? queueApp = null)
        => new(new LibraryPlaylistWatchlistDependencies
        {
            Repository = repository ?? _repository,
            ConfigStore = _configStore,
            PlaylistWatchReconciler = reconciler ?? null!,
            PlaylistSyncService = _sync,
            PlaylistVisualService = _playlistVisualService,
            QueueRepository = queueRepository!,
            ProfileResolutionService = CreateProfileResolutionService(),
            BoomplayMetadataService = boomplayMetadataService!,
            PlaylistSyncScheduleStore = scheduleStore,
            QueueApp = queueApp
        });

    private static DeezSpoTag.Services.Download.Shared.DeezSpoTagApp CreateTestQueueApp(
        DeezSpoTag.Services.Download.Queue.DownloadQueueRepository queue)
    {
        var settings = new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(
            NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
        var cancellation = new DeezSpoTag.Services.Download.Queue.DownloadCancellationRegistry();
        var listener = new SilentWatchQueueListener();
        var scheduler = new DeezSpoTag.Services.Download.Queue.DownloadRetryScheduler(
            queue, settings, null!, listener, NullLogger<DeezSpoTag.Services.Download.Queue.DownloadRetryScheduler>.Instance,
            cancellation);
        return new DeezSpoTag.Services.Download.Shared.DeezSpoTagApp(
            NullLogger<DeezSpoTag.Services.Download.Shared.DeezSpoTagApp>.Instance,
            new DeezSpoTag.Services.Download.Shared.DeezSpoTagApp.Dependencies(
                settings, listener, scheduler, queue, cancellation, new SilentExecutionGate()),
            new ServiceCollection().BuildServiceProvider());
    }

    private sealed class SilentWatchQueueListener : DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener
    {
        public void Send(string eventName, object? data = null) { }
    }

    private sealed class SilentExecutionGate : DeezSpoTag.Services.Download.Shared.IDownloadQueueExecutionGate
    {
        public Task<DeezSpoTag.Services.Download.Shared.DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DeezSpoTag.Services.Download.Shared.DownloadQueueExecutionDecision(false, "test", "Keep the admitted item queued."));
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public StubHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public StubWebHostEnvironment(string rootPath)
        {
            ContentRootPath = rootPath;
            ContentRootFileProvider = new PhysicalFileProvider(rootPath);
            WebRootPath = rootPath;
            WebRootFileProvider = new PhysicalFileProvider(rootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
        public string? AppDataRoot { get; init; }
    }

    private sealed class StubHttpClientFactory(string responseBody = "") : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpHandler(responseBody));
    }

    private sealed class StubHttpHandler(string responseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody)
            });
    }

    private static WatchlistApiController.PlaylistWatchPreferenceRequest PlaylistPreferenceFor(
        string sourceId,
        string? preferredEngine = null,
        DownloadEngineOrderSettings? downloadEngineOrder = null)
        => new(
            Source: "spotify",
            SourceId: sourceId,
            FolderId: null,
            AtmosFolderId: null,
            Service: "plex",
            SyncTargets: ["plex"],
            PreferredEngine: preferredEngine,
            DownloadEngineOrder: downloadEngineOrder,
            DownloadVariantMode: null,
            SyncMode: null,
            UpdateArtwork: null,
            ReuseSavedArtwork: null);

    private static WatchlistApiController.ArtistWatchlistPreferenceRequest EmptyArtistPreference()
        => new(
            DestinationFolderId: null,
            DestinationFolderOverride: null,
            WatchedArtistAlbumGroup: null,
            WatchArtistTopSongsEnabled: null,
            WatchArtistLatestReleasesOnly: null,
            PreferredEngine: null,
            DownloadEngineOrder: null,
            RoutingRules: null,
            AtmosDestinationFolderId: null,
            AtmosDestinationFolderOverride: null,
            DownloadVariantMode: null,
            TopSongsSyncMode: null,
            DownloadDiscographyEnabled: null,
            BlockRules: null);

    private async Task ExecuteDatabaseSqlAsync(string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.Sqlite.SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static JsonElement GetPropertyCaseInsensitive(JsonElement element, string propertyName)
        => element.EnumerateObject().Single(property =>
            string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? GetStringProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var exact))
        {
            return exact.GetString();
        }

        var pascal = char.ToUpperInvariant(propertyName[0]) + propertyName[1..];
        if (element.TryGetProperty(pascal, out var alternate))
        {
            return alternate.GetString();
        }

        throw new KeyNotFoundException($"Property '{propertyName}' not found.");
    }

    private static bool GetBooleanProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var exact))
        {
            return exact.GetBoolean();
        }

        var pascal = char.ToUpperInvariant(propertyName[0]) + propertyName[1..];
        if (element.TryGetProperty(pascal, out var alternate))
        {
            return alternate.GetBoolean();
        }

        throw new KeyNotFoundException($"Property '{propertyName}' not found.");
    }
}
