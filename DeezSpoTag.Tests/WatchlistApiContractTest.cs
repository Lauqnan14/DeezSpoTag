using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
    private TestConfigRootScope _configScope = default!;
    private LibraryRepository _repository = default!;
    private LibraryConfigStore _configStore = default!;
    private PlaylistVisualService _playlistVisualService = default!;
    private PlatformAuthService _auth = default!;
    private PlaylistSyncService _sync = default!;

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
        _configScope = new TestConfigRootScope(_tempRoot);

        var dbPath = Path.Join(_tempRoot, "library.db");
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
        _playlistVisualService = new PlaylistVisualService(
            new StubHttpClientFactory(),
            new StubWebHostEnvironment(_tempRoot),
            NullLogger<PlaylistVisualService>.Instance);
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
            AppDataPaths.GetDataRoot(new StubWebHostEnvironment(_tempRoot)),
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
            AppDataPaths.GetDataRoot(new StubWebHostEnvironment(_tempRoot)),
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

    private WatchlistApiController CreatePlaylistWatchlistController(BoomplayMetadataService? boomplayMetadataService = null, DeezSpoTag.Services.Download.Queue.DownloadQueueRepository? queueRepository = null)
        => new(new LibraryPlaylistWatchlistDependencies
        {
            Repository = _repository,
            ConfigStore = _configStore,
            PlaylistWatchReconciler = null!,
            PlaylistSyncService = _sync,
            PlaylistVisualService = _playlistVisualService,
            QueueRepository = queueRepository!,
            ProfileResolutionService = CreateProfileResolutionService(),
            BoomplayMetadataService = boomplayMetadataService!
        });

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

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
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
