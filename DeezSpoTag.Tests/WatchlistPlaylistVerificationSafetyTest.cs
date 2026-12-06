using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations;
using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Navidrome;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A failed or unreadable target playlist read must never be taken as proof that tracks left the
/// playlist. These tests drive the real sync path and the real HTTP clients; only the target
/// playlist writer and the server HTTP responses are substituted.
/// </summary>
public sealed class WatchlistPlaylistVerificationSafetyTest
{
    private const string JellyfinPlaylistId = "jf-playlist";

    [Fact]
    public async Task JellyfinPlaylistEntriesResult_DistinguishesFailedReadFromConfirmedEmpty()
    {
        using (var failed = new HttpClient(new StatusHandler(HttpStatusCode.InternalServerError)))
        {
            var result = await new JellyfinApiClient(failed).GetPlaylistEntriesResultAsync(
                "http://jellyfin.test", "key", "user", "playlist-1", CancellationToken.None);
            Assert.Equal(TargetLookupStatus.Transient, result.Status);
            Assert.Null(result.Value);
        }

        using (var empty = new HttpClient(new StatusHandler(HttpStatusCode.OK, """{"Items":[]}""")))
        {
            var result = await new JellyfinApiClient(empty).GetPlaylistEntriesResultAsync(
                "http://jellyfin.test", "key", "user", "playlist-1", CancellationToken.None);
            Assert.Equal(TargetLookupStatus.Success, result.Status);
            Assert.Empty(result.Value!);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"Items":null}""")]
    [InlineData("""{"Items":[{}]}""")]
    [InlineData("""{"Items":[{"Id":""}]}""")]
    [InlineData("""{"Items":[null]}""")]
    [InlineData("""{"Items":[{"Id":"jf-1"},{}]}""")]
    public async Task JellyfinPlaylistEntriesResult_TreatsIncompleteSuccessPayloadsAsInconclusive(string body)
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.OK, body));

        var result = await new JellyfinApiClient(http).GetPlaylistEntriesResultAsync(
            "http://jellyfin.test", "key", "user", "playlist-1", CancellationToken.None);

        Assert.Equal(TargetLookupStatus.Transient, result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task NavidromePlaylistEntriesResult_DistinguishesFailedReadFromConfirmedEmpty()
    {
        using (var failed = new HttpClient(new StatusHandler(HttpStatusCode.InternalServerError)))
        {
            var result = await new NavidromeApiClient(failed).GetPlaylistEntriesResultAsync(
                "http://navidrome.test", "user", "secret", "playlist-1", CancellationToken.None);
            Assert.Equal(TargetLookupStatus.Transient, result.Status);
            Assert.Null(result.Value);
        }

        using (var empty = new HttpClient(new TargetRouter(request => NavidromeRoute(request, entries: [], getPlaylistStatus: null))))
        {
            var result = await new NavidromeApiClient(empty).GetPlaylistEntriesResultAsync(
                "http://navidrome.test", "user", "secret", "playlist-1", CancellationToken.None);
            Assert.Equal(TargetLookupStatus.Success, result.Status);
            Assert.Empty(result.Value!);
        }
    }

    [Fact]
    public async Task NavidromePlaylistEntriesResult_TreatsCountWithoutEntriesAsInconclusive()
    {
        using var http = new HttpClient(new TargetRouter(request => NavidromeRoute(
            request, entries: [], getPlaylistStatus: null, songCount: 1, omitEntries: true)));

        var result = await new NavidromeApiClient(http).GetPlaylistEntriesResultAsync(
            "http://navidrome.test", "user", "secret", "playlist-1", CancellationToken.None);

        Assert.Equal(TargetLookupStatus.Transient, result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task NavidromeCountWithoutEntriesThroughVerifier_PreservesStoredIdentity()
    {
        using var fixture = await VerificationFixture.CreateAsync();
        await fixture.Repository.UpsertMediaServerTrackMetadataAsync([
            new MediaServerTrackMetadataUpsertDto(301, "navidrome", "nd-301", null, DateTimeOffset.UtcNow)
        ]);
        var handler = new TargetRouter(request => NavidromeRoute(
            request, entries: [], getPlaylistStatus: null, songCount: 1, omitEntries: true));
        var service = await fixture.CreateSyncServiceAsync(navidromeHttp: new HttpClient(handler));
        var connection = Activator.CreateInstance(
            typeof(PlaylistSyncService).GetNestedType("NavidromeConnection", BindingFlags.NonPublic)!,
            "http://navidrome.test", "user", "secret")!;

        var (confirmed, _) = await InvokeVerifierAsync(
            service, "ReadVerifiedNavidromeMembershipsAsync", connection,
            [new PlaylistWatchTargetMembership("track-301", 301, "nd-301")]);

        Assert.False(confirmed);
        Assert.Equal(1, await fixture.CountIdentityAsync("navidrome", 301));
    }

    [Fact]
    public async Task FailedNavidromeReadThroughVerifier_PreservesStoredIdentity_WhileConfirmedEmptyClearsIt()
    {
        foreach (var (readStatus, expectedRemaining) in new[]
                 {
                     (HttpStatusCode.InternalServerError, 1L),
                     (HttpStatusCode.NotFound, 1L),
                     (HttpStatusCode.OK, 0L)
                 })
        {
            using var fixture = await VerificationFixture.CreateAsync();
            await fixture.Repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(301, "navidrome", "nd-301", null, DateTimeOffset.UtcNow)
            ]);
            var handler = new TargetRouter(request => NavidromeRoute(
                request,
                entries: [],
                getPlaylistStatus: readStatus == HttpStatusCode.OK ? null : readStatus));
            var service = await fixture.CreateSyncServiceAsync(navidromeHttp: new HttpClient(handler));
            var connection = Activator.CreateInstance(
                typeof(PlaylistSyncService).GetNestedType("NavidromeConnection", BindingFlags.NonPublic)!,
                "http://navidrome.test", "user", "secret")!;

            var (confirmed, _) = await InvokeVerifierAsync(
                service, "ReadVerifiedNavidromeMembershipsAsync", connection,
                [new PlaylistWatchTargetMembership("track-301", 301, "nd-301")]);

            Assert.Equal(readStatus == HttpStatusCode.OK, confirmed);
            Assert.Equal(expectedRemaining, await fixture.CountIdentityAsync("navidrome", 301));
        }
    }

    [Fact]
    public async Task InconclusiveJellyfinReadFailsRetryableWithoutErasingIdentity()
    {
        foreach (var readStatus in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.NotFound })
        {
            using var fixture = await VerificationFixture.CreateAsync();
            await fixture.SeedJellyfinAsync();
            var handler = new TargetRouter(request => JellyfinRoute(request, readStatus, confirmedItemIds: []));
            var sync = await fixture.CreateSyncServiceAsync(jellyfinHttp: new HttpClient(handler));

            var result = await fixture.SyncAsync(sync);

            Assert.False(result.Success, result.Message);
            Assert.Equal(PlaylistSyncResultKind.Retry, result.Kind);
            Assert.Contains("inconclusive", result.Message, StringComparison.Ordinal);
            Assert.Equal(SyncFailureClass.Transport, WatchlistPostDownloadSyncService.ClassifySyncFailureClass(result));
            Assert.Contains("GET /Playlists/jf-playlist/Items", handler.Requests);
            Assert.Equal(1, await fixture.CountIdentityAsync("jellyfin", 301));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"Items":[{}]}""")]
    [InlineData("""{"Items":[{"Id":"jf-301"},{}]}""")]
    public async Task IncompleteJellyfinSuccessPayloadFailsRetryableWithoutErasingIdentity(string body)
    {
        using var fixture = await VerificationFixture.CreateAsync();
        await fixture.SeedJellyfinAsync();
        var handler = new TargetRouter(request => JellyfinRoute(
            request, HttpStatusCode.OK, confirmedItemIds: [], rawItemsBody: body));
        var sync = await fixture.CreateSyncServiceAsync(jellyfinHttp: new HttpClient(handler));

        var result = await fixture.SyncAsync(sync);

        Assert.False(result.Success, result.Message);
        Assert.Equal(PlaylistSyncResultKind.Retry, result.Kind);
        Assert.Contains("inconclusive", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, await fixture.CountIdentityAsync("jellyfin", 301));
    }

    [Fact]
    public async Task ConfirmedJellyfinMembershipSettlesTheTrack()
    {
        using var fixture = await VerificationFixture.CreateAsync();
        await fixture.SeedJellyfinAsync();
        var handler = new TargetRouter(request => JellyfinRoute(request, HttpStatusCode.OK, confirmedItemIds: ["jf-301"]));
        var sync = await fixture.CreateSyncServiceAsync(jellyfinHttp: new HttpClient(handler));

        var result = await fixture.SyncAsync(sync);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, await fixture.CountIdentityAsync("jellyfin", 301));
        var playlist = Assert.Single(await fixture.Repository.GetPlaylistWatchlistAsync());
        Assert.Equal(1, playlist.SyncedTrackCount);
        Assert.Equal(0, playlist.IncompleteTrackCount);
    }

    [Fact]
    public async Task ConfirmedEmptyJellyfinPlaylistStillClearsIdentityForMissingTracks()
    {
        using var fixture = await VerificationFixture.CreateAsync();
        await fixture.SeedJellyfinAsync();
        var handler = new TargetRouter(request => JellyfinRoute(request, HttpStatusCode.OK, confirmedItemIds: []));
        var sync = await fixture.CreateSyncServiceAsync(jellyfinHttp: new HttpClient(handler));

        var result = await fixture.SyncAsync(sync);

        Assert.False(result.Success);
        Assert.Equal(0, await fixture.CountIdentityAsync("jellyfin", 301));
    }

    [Fact]
    public async Task InconclusiveReadsOnlyWriteRetryableFailures_NeverMarkMembershipSynced()
    {
        using var fixture = await VerificationFixture.CreateAsync();
        await fixture.SeedJellyfinAsync();
        var handler = new TargetRouter(request => JellyfinRoute(request, HttpStatusCode.InternalServerError, confirmedItemIds: ["jf-301"]));
        var sync = await fixture.CreateSyncServiceAsync(jellyfinHttp: new HttpClient(handler));

        var result = await fixture.SyncAsync(sync);

        Assert.False(result.Success);
        var playlist = Assert.Single(await fixture.Repository.GetPlaylistWatchlistAsync());
        Assert.Equal(0, playlist.SyncedTrackCount);
    }

    private static HttpResponseMessage JellyfinRoute(
        HttpRequestMessage request,
        HttpStatusCode membershipStatus,
        IReadOnlyList<string> confirmedItemIds,
        string? rawItemsBody = null)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path.EndsWith($"/Playlists/{JellyfinPlaylistId}/Items", StringComparison.Ordinal))
        {
            if (membershipStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(membershipStatus);
            }

            if (rawItemsBody is not null)
            {
                return Json(rawItemsBody);
            }

            var items = string.Join(",", confirmedItemIds.Select(id => $$"""{"Id":"{{id}}"}"""));
            return Json($$"""{"Items":[{{items}}]}""");
        }

        if (request.Method == HttpMethod.Get && path.Contains(JellyfinPlaylistId, StringComparison.Ordinal))
        {
            return Json($$"""{"Id":"{{JellyfinPlaylistId}}","Name":"Verification"}""");
        }

        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private static HttpResponseMessage NavidromeRoute(
        HttpRequestMessage request,
        IReadOnlyList<string> entries,
        HttpStatusCode? getPlaylistStatus,
        int? songCount = null,
        bool omitEntries = false)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/auth/login", StringComparison.Ordinal))
        {
            return Json("""{"token":"jwt-token"}""");
        }

        if (path.EndsWith("/getPlaylist.view", StringComparison.Ordinal))
        {
            if (getPlaylistStatus is { } status)
            {
                return new HttpResponseMessage(status);
            }

            var reportedCount = songCount ?? entries.Count;
            if (omitEntries)
            {
                return Json("{\"subsonic-response\":{\"status\":\"ok\",\"playlist\":{\"id\":\"playlist-1\",\"name\":\"Verification\",\"songCount\":"
                            + reportedCount + "}}}");
            }

            var body = string.Join(",", entries.Select(id =>
                System.Text.Json.JsonSerializer.Serialize(new { id, title = id, artist = "Artist" })));
            return Json("{\"subsonic-response\":{\"status\":\"ok\",\"playlist\":{\"id\":\"playlist-1\",\"name\":\"Verification\",\"songCount\":"
                        + reportedCount + ",\"entry\":[" + body + "]}}}");
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return response;
    }

    private static async Task<(bool Confirmed, object Verified)> InvokeVerifierAsync(
        PlaylistSyncService service,
        string methodName,
        object connection,
        IReadOnlyCollection<PlaylistWatchTargetMembership> expected)
    {
        var method = typeof(PlaylistSyncService).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, new object[] { connection, JellyfinPlaylistId, expected, CancellationToken.None })!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        return ((bool)result.GetType().GetField("Item1")!.GetValue(result)!, result.GetType().GetField("Item2")!.GetValue(result)!);
    }

    /// <summary>
    /// A real library repository, real platform auth, and the real PlaylistSyncService, with one
    /// track verified to a stored Jellyfin or Navidrome identity and a single target playlist.
    /// </summary>
    private sealed class VerificationFixture : IDisposable
    {
        private readonly string _root;
        private readonly string _dbPath;

        private VerificationFixture(string root, string dbPath, LibraryRepository repository)
        {
            _root = root;
            _dbPath = dbPath;
            Repository = repository;
        }

        public LibraryRepository Repository { get; }

        public static async Task<VerificationFixture> CreateAsync()
        {
            var root = Path.Join(Path.GetTempPath(), "watchlist-verification-safety-" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            var dbPath = Path.Join(root, "library.db");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Library"] = $"Data Source={dbPath}",
                    ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(root, "queue.db")}"
                })
                .Build();
            await new LibraryDbService(configuration, NullLogger<LibraryDbService>.Instance).EnsureSchemaAsync();
            var repository = new LibraryRepository(configuration, NullLogger<LibraryRepository>.Instance);
            return new VerificationFixture(root, dbPath, repository);
        }

        public async Task SeedJellyfinAsync()
        {
            await Repository.AddPlaylistWatchlistAsync(
                "spotify", "verify-list", new PlaylistWatchlistMetadataInput("Verification", null, null, 1));
            await Repository.UpsertPlaylistWatchPreferenceAsync(new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "verify-list",
                DestinationFolderId: 7,
                Service: "jellyfin",
                SyncTargets: ["jellyfin"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "append",
                UpdateArtwork: false,
                ReuseSavedArtwork: false));
            await Repository.AddPlaylistWatchTracksAsync(
                "spotify", "verify-list", [new PlaylistWatchTrackInsert("301", "ISRC301")]);
            await Repository.UpdatePlaylistWatchTrackVerificationsAsync(
                "spotify", "verify-list", [new PlaylistWatchTrackVerification("301", 301, "verified")]);
            await Repository.UpsertMediaServerTrackMetadataAsync([
                new MediaServerTrackMetadataUpsertDto(301, "jellyfin", "jf-301", null, DateTimeOffset.UtcNow)
            ]);
            await Repository.UpdatePlaylistWatchTargetPlaylistIdAsync(
                "spotify", "verify-list", "jellyfin", JellyfinPlaylistId);
        }

        public async Task<PlaylistSyncService> CreateSyncServiceAsync(HttpClient? jellyfinHttp = null, HttpClient? navidromeHttp = null)
        {
            var target = new JellyfinLibraryTarget();
            var authRoot = Path.Join(_root, "auth");
            Directory.CreateDirectory(authRoot);
            var auth = new PlatformAuthService(
                new IsolatedWebHost(authRoot),
                NullLogger<PlatformAuthService>.Instance,
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(authRoot)));
            await auth.SaveAsync(new PlatformAuthState
            {
                Jellyfin = new JellyfinAuth { Url = "http://jellyfin.test", ApiKey = "key", UserId = "user" },
                Navidrome = new NavidromeAuth { Url = "http://navidrome.test", Username = "user", Password = "secret" }
            });
            return new PlaylistSyncService(new PlaylistSyncService.PlaylistSyncDependencies
            {
                LibraryRepository = Repository,
                LocalIdentityResolver = new PassthroughLocalTrackAmbiguityResolver(),
                SpotifyMetadataService = null!,
                PlexApiClient = null!,
                JellyfinApiClient = new JellyfinApiClient(jellyfinHttp ?? new HttpClient(new TargetRouter(_ => null))),
                NavidromeApiClient = new NavidromeApiClient(navidromeHttp ?? new HttpClient(new TargetRouter(_ => null))),
                PlaylistSyncEngine = new PlaylistSyncEngine(
                    new PlaylistSyncTargetRegistry([target]),
                    (service, binding, ct) => Repository.GetPlaylistSyncTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, ct),
                    (service, binding, playlistId, ct) => Repository.UpdatePlaylistWatchTargetPlaylistIdAsync(binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                    (service, playlistId, ct) => Task.FromResult<int?>(null)),
                AuthService = auth,
                PlaylistVisualService = null!,
                MediaServerRefreshService = null!,
                MediaServerRefreshOutboxService = new MediaServerRefreshOutboxService(Repository, null!, NullLogger<MediaServerRefreshOutboxService>.Instance),
                SharedIdentityResolver = new SharedIdentityResolver(Repository),
                Logger = NullLogger<PlaylistSyncService>.Instance
            });
        }

        public async Task<PlaylistSyncResult> SyncAsync(PlaylistSyncService sync)
        {
            var playlist = Assert.Single(await Repository.GetPlaylistWatchlistAsync());
            var preference = await Repository.GetPlaylistWatchPreferenceAsync(playlist.Source, playlist.SourceId, CancellationToken.None);
            var candidates = new[]
            {
                new PlaylistTrackCandidate("301", "ISRC301", "Track", "Artist", "Album", null, 180000, false, Array.Empty<string>(), SourcePosition: 1)
            };
            return await sync.SyncAvailablePlaylistTracksAsync(
                playlist, preference, candidates, "jellyfin", force: false, CancellationToken.None);
        }

        public async Task<long> CountIdentityAsync(string service, long trackId)
        {
            await using var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM media_server_track_metadata WHERE service=@service AND track_id=@trackId;";
            command.Parameters.AddWithValue("service", service);
            command.Parameters.AddWithValue("trackId", trackId);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class JellyfinLibraryTarget : IPlaylistSyncTarget
    {
        private readonly Dictionary<string, List<string>> _items = new(StringComparer.Ordinal)
        {
            [JellyfinPlaylistId] = []
        };

        public string TargetId => "jellyfin";
        public PlaylistTargetKind TargetKind => PlaylistTargetKind.Library;

        public Task<bool> IsConnectedAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TargetPlaylistLookup<string>> FindPlaylistAsync(string? playlistId, string name, CancellationToken cancellationToken)
            => Task.FromResult(string.IsNullOrWhiteSpace(playlistId) || !_items.ContainsKey(playlistId)
                ? TargetPlaylistLookup<string>.Missing()
                : TargetPlaylistLookup<string>.Found(playlistId));

        public Task<string?> CreatePlaylistAsync(string name, string? description, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<string?> CreateMissingPlaylistAsync(string name, string? description, IReadOnlyList<string> orderedItemIds, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<TargetPlaylistItemsRead> ReadItemIdsAsync(string playlistId, CancellationToken cancellationToken)
            => Task.FromResult(TargetPlaylistItemsRead.Ok(_items.TryGetValue(playlistId, out var items) ? items : []));

        public Task<PlaylistMembershipWriteResult> WriteMembershipAsync(PlaylistMembershipWrite write, CancellationToken cancellationToken)
        {
            _items[write.PlaylistId] = write.OrderedItemIds.ToList();
            return Task.FromResult(PlaylistMembershipWriteResult.Ok(write.OrderedItemIds.Count, 0));
        }
    }

    private sealed class TargetRouter(Func<HttpRequestMessage, HttpResponseMessage?> route) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(route(request) ?? new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private sealed class StatusHandler(HttpStatusCode status, string? body = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body ?? string.Empty)
            });
    }

    private sealed class IsolatedWebHost : IWebHostEnvironment, IAppDataRootOverride
    {
        public IsolatedWebHost(string root)
        {
            WebRootPath = root;
            ContentRootPath = root;
            AppDataRoot = root;
        }

        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; } = Microsoft.Extensions.Hosting.Environments.Development;
        public string? AppDataRoot { get; set; }
    }
}
